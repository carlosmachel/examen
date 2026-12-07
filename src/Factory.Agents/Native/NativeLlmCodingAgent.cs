using System.Globalization;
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
    private readonly IProgress<string>? _progress;

    public NativeLlmCodingAgent(
        IChatClient chatClient,
        IWorkspacePathGuard pathGuard,
        NativeCodingAgentOptions? options = null,
        IProgress<string>? progress = null)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        _pathGuard = pathGuard ?? throw new ArgumentNullException(nameof(pathGuard));
        _options = options ?? new NativeCodingAgentOptions();
        _progress = progress;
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

        var toolkit = new WorkspaceAciToolkit(_pathGuard, _options, _progress);
        var tools = toolkit.CreateTools();

        var tracker = new ExecutionTrackingChatClient(
            _chatClient,
            _options.MaxIterationsPerRequest,
            _progress,
            $"attempt {request.AttemptNumber}/{request.Context.MaxAttempts}");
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

    private string BuildPrompt(AgentExecutionRequest request)
    {
        var context = request.Context;
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"Work Item: {context.Id} - {context.Title}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"Attempt: {request.AttemptNumber}/{context.MaxAttempts}");

        if (!string.IsNullOrWhiteSpace(context.SpecPath))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"Spec: {context.SpecPath}");
        }

        if (!string.IsNullOrWhiteSpace(context.AdrPath))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"ADR: {context.AdrPath}");
        }

        if (context.VerificationTargets.Count > 0)
        {
            builder.AppendLine("Verification Targets:");
            foreach (var target in context.VerificationTargets)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"- {target.DisplayLabel} (stack={target.Stack}, dir={target.WorkingDirectory})");
            }
        }

        var specContent = TryReadWorkspaceDocument(context.SpecPath);
        if (specContent is not null)
        {
            builder.AppendLine();
            builder.AppendLine(CultureInfo.InvariantCulture, $"=== SPEC ({context.SpecPath}) ===");
            builder.AppendLine(specContent);
        }

        var adrContent = TryReadWorkspaceDocument(context.AdrPath);
        if (adrContent is not null)
        {
            builder.AppendLine();
            builder.AppendLine(CultureInfo.InvariantCulture, $"=== ADR ({context.AdrPath}) ===");
            builder.AppendLine(adrContent);
        }

        if (!string.IsNullOrWhiteSpace(request.PreviousFailureSummary))
        {
            builder.AppendLine();
            builder.AppendLine("Previous verification failure or human guidance (address this root cause):");
            builder.AppendLine(request.PreviousFailureSummary.Trim());
        }

        builder.AppendLine();
        builder.Append("Apply the required code changes and real automated tests using only the workspace file tools, then summarize what changed.");
        return builder.ToString();
    }

    private string? TryReadWorkspaceDocument(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        try
        {
            var resolved = _pathGuard.ResolvePath(relativePath.Trim());
            var safeFullPath = _pathGuard.ResolveWithinRoot(_pathGuard.RootDirectory, resolved);
            if (!File.Exists(safeFullPath))
            {
                return null;
            }

            var buffer = new StringBuilder();
            var bytesRead = 0;
            var truncated = false;

            using var reader = new StreamReader(safeFullPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var lineBytes = Encoding.UTF8.GetByteCount(line) + 1;
                if (bytesRead + lineBytes > _options.MaxReadBytes)
                {
                    if (bytesRead == 0)
                    {
                        var maxChars = Math.Max(32, _options.MaxReadBytes - 32);
                        buffer.AppendLine(line.Length > maxChars ? line[..maxChars] : line);
                    }

                    truncated = true;
                    break;
                }

                buffer.AppendLine(line);
                bytesRead += lineBytes;
            }

            if (truncated)
            {
                buffer.Append(CultureInfo.InvariantCulture, $"[TRUNCATED: Document exceeded {_options.MaxReadBytes} bytes; use read_file with startLine/endLine for remaining sections.]");
            }

            return buffer.ToString().TrimEnd('\r', '\n');
        }
        catch (Exception ex) when (ex is WorkspacePathViolationException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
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
        private readonly IProgress<string>? _progress;
        private readonly string _attemptLabel;
        private readonly Lock _sync = new();
        private int _iterationsUsed;
        private long _inputTokens;
        private long _outputTokens;
        private long _totalTokens;
        private bool _hasTokenUsage;
        private bool _previousTurnRequestedTools;
        private bool _hitIterationLimit;

        public ExecutionTrackingChatClient(
            IChatClient innerClient,
            int maxIterations,
            IProgress<string>? progress,
            string attemptLabel)
            : base(innerClient)
        {
            _maxIterations = maxIterations;
            _progress = progress;
            _attemptLabel = attemptLabel;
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

            int currentIteration;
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
                currentIteration = _iterationsUsed;
            }

            _progress?.Report($"Thinking ({_attemptLabel}, turn {currentIteration}/{_maxIterations})...");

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
