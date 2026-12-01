using System.Text;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Factory.Agents.Native;

/// <summary>
/// Class A (in-process) coding agent built on Microsoft.Agents.AI (<see cref="ChatClientAgent"/>)
/// and Microsoft.Extensions.AI (<see cref="IChatClient"/> + <see cref="FunctionInvokingChatClient"/>).
/// Strictly confined to the 4 workspace file tools with bounded iterations, timeout, and size limits.
/// </summary>
public sealed class NativeLlmCodingAgent : ICodingAgent
{
    private readonly IChatClient _chatClient;
    private readonly IWorkspacePathGuard _pathGuard;
    private readonly NativeCodingAgentOptions _options;

    public NativeLlmCodingAgent(
        IChatClient chatClient,
        IWorkspacePathGuard pathGuard,
        NativeCodingAgentOptions? options = null)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        _pathGuard = pathGuard ?? throw new ArgumentNullException(nameof(pathGuard));
        _options = options ?? new NativeCodingAgentOptions();
    }

    public async Task<AgentExecutionResult> ExecuteAsync(
        AgentExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Context);

        if (cancellationToken.IsCancellationRequested)
        {
            return new AgentExecutionResult(
                Succeeded: false,
                StopReason: AgentStopReason.Cancelled,
                Summary: "Coding agent execution was cancelled before starting.",
                ModifiedFiles: [],
                IterationsUsed: 0,
                TokenUsage: null,
                ErrorMessage: "Execution cancelled.");
        }

        var toolkit = new WorkspaceAciToolkit(_pathGuard, _options);
        var tools = toolkit.CreateTools();

        var tracker = new ExecutionTrackingChatClient(_chatClient, _options.MaxIterationsPerRequest);
        var functionInvokingClient = new FunctionInvokingChatClient(tracker)
        {
            MaximumIterationsPerRequest = _options.MaxIterationsPerRequest
        };

        var agent = new ChatClientAgent(
            functionInvokingClient,
            new ChatClientAgentOptions
            {
                Name = nameof(NativeLlmCodingAgent),
                Description = "Confined in-process coding agent with minimal file ACI.",
                ChatOptions = new ChatOptions
                {
                    Instructions = _options.SystemInstructions,
                    Tools = [.. tools]
                }
            });

        var prompt = BuildPrompt(request);

        using var timeoutCts = new CancellationTokenSource(_options.ExecutionTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var response = await agent.RunAsync(prompt, cancellationToken: linkedCts.Token).ConfigureAwait(false);
            var modifiedFiles = toolkit.GetModifiedFiles();
            var tokenUsage = tracker.GetTokenUsage();

            if (tracker.HitIterationLimit)
            {
                var limitReason = $"Agent reached MaximumIterationsPerRequest ({_options.MaxIterationsPerRequest}) without completing.";
                return new AgentExecutionResult(
                    Succeeded: false,
                    StopReason: AgentStopReason.MaxIterationsReached,
                    Summary: Truncate(limitReason, _options.MaxSummaryLength),
                    ModifiedFiles: modifiedFiles,
                    IterationsUsed: tracker.IterationsUsed,
                    TokenUsage: tokenUsage,
                    ErrorMessage: limitReason);
            }

            var rawSummary = string.IsNullOrWhiteSpace(response.Text)
                ? $"Completed attempt {request.AttemptNumber} for '{request.Context.Id}' ({modifiedFiles.Count} file(s) modified)."
                : response.Text.Trim();

            return new AgentExecutionResult(
                Succeeded: true,
                StopReason: AgentStopReason.Completed,
                Summary: Truncate(rawSummary, _options.MaxSummaryLength),
                ModifiedFiles: modifiedFiles,
                IterationsUsed: tracker.IterationsUsed,
                TokenUsage: tokenUsage,
                ErrorMessage: null);
        }
        catch (OperationCanceledException)
        {
            var modifiedFiles = toolkit.GetModifiedFiles();
            var tokenUsage = tracker.GetTokenUsage();

            if (cancellationToken.IsCancellationRequested)
            {
                const string cancelledMessage = "Coding agent execution was cancelled by caller.";
                return new AgentExecutionResult(
                    Succeeded: false,
                    StopReason: AgentStopReason.Cancelled,
                    Summary: cancelledMessage,
                    ModifiedFiles: modifiedFiles,
                    IterationsUsed: tracker.IterationsUsed,
                    TokenUsage: tokenUsage,
                    ErrorMessage: cancelledMessage);
            }

            var timeoutMessage = $"Coding agent timed out after {_options.ExecutionTimeout.TotalSeconds:0.##}s.";
            return new AgentExecutionResult(
                Succeeded: false,
                StopReason: AgentStopReason.TimedOut,
                Summary: timeoutMessage,
                ModifiedFiles: modifiedFiles,
                IterationsUsed: tracker.IterationsUsed,
                TokenUsage: tokenUsage,
                ErrorMessage: timeoutMessage);
        }
        catch (Exception ex)
        {
            var modifiedFiles = toolkit.GetModifiedFiles();
            var tokenUsage = tracker.GetTokenUsage();
            var errorMessage = $"Coding agent failed unexpectedly: {ex.Message}";

            return new AgentExecutionResult(
                Succeeded: false,
                StopReason: AgentStopReason.Failed,
                Summary: Truncate(errorMessage, _options.MaxSummaryLength),
                ModifiedFiles: modifiedFiles,
                IterationsUsed: tracker.IterationsUsed,
                TokenUsage: tokenUsage,
                ErrorMessage: errorMessage);
        }
    }

    private static string BuildPrompt(AgentExecutionRequest request)
    {
        var context = request.Context;
        var builder = new StringBuilder();
        builder.AppendLine($"Work Item: {context.Id} - {context.Title}");
        builder.AppendLine($"Attempt: {request.AttemptNumber}/{context.MaxAttempts}");

        if (!string.IsNullOrWhiteSpace(context.SpecPath))
        {
            builder.AppendLine($"Spec: {context.SpecPath}");
        }

        if (!string.IsNullOrWhiteSpace(context.AdrPath))
        {
            builder.AppendLine($"ADR: {context.AdrPath}");
        }

        if (context.VerificationTargets.Count > 0)
        {
            builder.AppendLine("Verification Targets:");
            foreach (var target in context.VerificationTargets)
            {
                builder.AppendLine($"- {target.DisplayLabel} (stack={target.Stack}, dir={target.WorkingDirectory})");
            }
        }

        if (!string.IsNullOrWhiteSpace(request.PreviousFailureSummary))
        {
            builder.AppendLine();
            builder.AppendLine("Previous verification failure summary (address this root cause):");
            builder.AppendLine(request.PreviousFailureSummary.Trim());
        }

        builder.AppendLine();
        builder.Append("Apply the required code changes using only the workspace file tools, then summarize what changed.");
        return builder.ToString();
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        return maxLength <= 3
            ? value[..maxLength]
            : string.Concat(value.AsSpan(0, maxLength - 3), "...");
    }

    private sealed class ExecutionTrackingChatClient : DelegatingChatClient
    {
        private readonly int _maxIterations;
        private readonly Lock _sync = new();
        private int _iterationsUsed;
        private long _inputTokens;
        private long _outputTokens;
        private long _totalTokens;
        private bool _hasTokenUsage;
        private bool _previousTurnRequestedTools;
        private bool _hitIterationLimit;

        public ExecutionTrackingChatClient(IChatClient innerClient, int maxIterations)
            : base(innerClient)
        {
            _maxIterations = maxIterations;
        }

        public int IterationsUsed
        {
            get
            {
                lock (_sync)
                {
                    return _iterationsUsed;
                }
            }
        }

        public bool HitIterationLimit
        {
            get
            {
                lock (_sync)
                {
                    return _hitIterationLimit;
                }
            }
        }

        public AgentTokenUsage? GetTokenUsage()
        {
            lock (_sync)
            {
                if (!_hasTokenUsage)
                {
                    return null;
                }

                return new AgentTokenUsage(_inputTokens, _outputTokens, _totalTokens);
            }
        }

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_sync)
            {
                var toolsStrippedAfterToolCall = _previousTurnRequestedTools
                    && (options?.Tools is null || options.Tools.Count == 0);

                if (toolsStrippedAfterToolCall || _iterationsUsed >= _maxIterations)
                {
                    _hitIterationLimit = true;
                    return new ChatResponse(new ChatMessage(
                        ChatRole.Assistant,
                        "Stopped: maximum iterations per request reached."));
                }

                _iterationsUsed++;
            }

            var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);

            var hasToolCalls = response.Messages.Any(message =>
                message.Contents.OfType<FunctionCallContent>().Any());

            lock (_sync)
            {
                _previousTurnRequestedTools = hasToolCalls;

                if (response.Usage is { } usage)
                {
                    _hasTokenUsage = true;
                    _inputTokens += usage.InputTokenCount ?? 0;
                    _outputTokens += usage.OutputTokenCount ?? 0;
                    _totalTokens += usage.TotalTokenCount
                        ?? ((usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0));
                }
            }

            return response;
        }
    }
}
