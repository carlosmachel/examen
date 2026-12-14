using System.Globalization;
using System.Text;
using Examen.Agents.Providers;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Core.Security;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Examen.Agents.Native;

/// <summary>
/// Class A (in-process) coding agent built on Microsoft.Agents.AI (<see cref="ChatClientAgent"/>)
/// and Microsoft.Extensions.AI (<see cref="IChatClient"/> + <see cref="FunctionInvokingChatClient"/>).
/// Strictly confined to workspace file tools with bounded iterations, timeout, and size limits.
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

        var tracker = new AgentInvocationTrackingChatClient(
            _chatClient,
            _options.MaxIterationsPerRequest,
            _progress,
            progressVerb: "Thinking",
            scopeLabel: $"attempt {request.AttemptNumber}/{request.Context.MaxAttempts}");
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
            return CreateUnexpectedFailureResult(ex, toolkit, tracker);
        }
    }

    // ADR-017: deterministic auth/config failures surface as ConfigurationError so the engine fails fast instead
    // of burning attempts; raw SDK messages are redacted because they end up in persisted telemetry.
    private AgentExecutionResult CreateUnexpectedFailureResult(
        Exception exception,
        WorkspaceAciToolkit toolkit,
        AgentInvocationTrackingChatClient tracker)
    {
        var isConfigurationError = LlmProviderErrorClassifier.TryFindConfigurationError(exception, out var cause);
        var errorMessage = isConfigurationError
            ? $"Coding agent provider configuration error: {ProviderDiagnosticsSanitizer.RedactSecrets(cause.Message)}"
            : $"Coding agent failed unexpectedly: {ProviderDiagnosticsSanitizer.RedactSecrets(exception.Message)}";

        return new AgentExecutionResult(
            Succeeded: false,
            StopReason: isConfigurationError ? AgentStopReason.ConfigurationError : AgentStopReason.Failed,
            Summary: Truncate(errorMessage, _options.MaxSummaryLength),
            ModifiedFiles: toolkit.GetModifiedFiles(),
            IterationsUsed: tracker.IterationsUsed,
            TokenUsage: tracker.GetTokenUsage(),
            ErrorMessage: errorMessage);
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

        AppendWorkspaceDocument(builder, "SPEC", context.SpecPath);
        AppendWorkspaceDocument(builder, "ADR", context.AdrPath);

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

    private void AppendWorkspaceDocument(StringBuilder builder, string label, string? relativePath)
    {
        var content = WorkspaceDocumentReader.TryReadBoundedText(_pathGuard, relativePath, _options.MaxReadBytes);
        if (content is null)
        {
            return;
        }

        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"=== {label} ({relativePath}) ===");
        builder.AppendLine(content);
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
}
