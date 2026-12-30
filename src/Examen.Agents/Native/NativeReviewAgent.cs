using System.Globalization;
using System.Text;
using System.Text.Json;
using Examen.Agents.Providers;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Core.Security;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Examen.Agents.Native;

/// <summary>
/// Strictly read-only adversarial semantic review agent (ADR-009).
/// Exposes only <c>list_files</c> and <c>read_file</c> in a clean context separate from the coding agent.
/// </summary>
public sealed class NativeReviewAgent : IReviewAgent
{
    private const string CodingStandardsPath = "docs/CODING-STANDARDS.md";

    private readonly IChatClient _chatClient;
    private readonly IWorkspacePathGuard _pathGuard;
    private readonly NativeReviewAgentOptions _options;
    private readonly IProgress<string>? _progress;

    public NativeReviewAgent(
        IChatClient chatClient,
        IWorkspacePathGuard pathGuard,
        NativeReviewAgentOptions? options = null,
        IProgress<string>? progress = null)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        _pathGuard = pathGuard ?? throw new ArgumentNullException(nameof(pathGuard));
        _options = options ?? new NativeReviewAgentOptions();
        _progress = progress;
    }

    public async Task<ReviewResult> ReviewAsync(
        ReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Context);
        ArgumentNullException.ThrowIfNull(request.VerificationEvidence);

        if (cancellationToken.IsCancellationRequested)
        {
            return CreateFailedResult(AgentStopReason.Cancelled, "Review was cancelled before starting.", tokenUsage: null, iterationsUsed: 0);
        }

        _progress?.Report("Reviewing changes against Spec and ADR when present...");

        var toolkitOptions = new NativeCodingAgentOptions(
            maxIterationsPerRequest: _options.MaxIterationsPerRequest,
            executionTimeout: _options.ExecutionTimeout,
            maxListEntries: _options.MaxListEntries,
            maxReadLines: _options.MaxReadLines,
            maxReadBytes: _options.MaxReadBytes);

        var toolkit = new WorkspaceAciToolkit(_pathGuard, toolkitOptions, _progress);
        var readOnlyTools = toolkit.CreateReadOnlyTools();

        var tracker = new AgentInvocationTrackingChatClient(
            _chatClient,
            _options.MaxIterationsPerRequest,
            _progress,
            progressVerb: "Reviewing",
            scopeLabel: $"attempt {request.AttemptNumber}/{request.Context.MaxAttempts}");
        var functionInvokingClient = new FunctionInvokingChatClient(tracker)
        {
            MaximumIterationsPerRequest = _options.MaxIterationsPerRequest
        };

        var agent = new ChatClientAgent(
            functionInvokingClient,
            new ChatClientAgentOptions
            {
                Name = nameof(NativeReviewAgent),
                Description = "Strictly read-only adversarial semantic review agent (ADR-009).",
                ChatOptions = new ChatOptions
                {
                    Instructions = _options.SystemInstructions,
                    Tools = [.. readOnlyTools]
                }
            });

        var prompt = BuildPrompt(request);

        using var timeoutCts = new CancellationTokenSource(_options.ExecutionTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var response = await agent.RunAsync(prompt, cancellationToken: linkedCts.Token).ConfigureAwait(false);
            var tokenUsage = tracker.GetTokenUsage();

            if (tracker.HitIterationLimit)
            {
                return CreateFailedResult(
                    AgentStopReason.MaxIterationsReached,
                    $"Review agent reached MaximumIterationsPerRequest ({_options.MaxIterationsPerRequest}) without producing a structured verdict.",
                    tokenUsage,
                    tracker.IterationsUsed);
            }

            return ParseStructuredResponse(response.Text, tokenUsage, tracker.IterationsUsed);
        }
        catch (OperationCanceledException)
        {
            var tokenUsage = tracker.GetTokenUsage();
            return cancellationToken.IsCancellationRequested
                ? CreateFailedResult(AgentStopReason.Cancelled, "Review was cancelled by caller.", tokenUsage, tracker.IterationsUsed)
                : CreateFailedResult(AgentStopReason.TimedOut, $"Review agent timed out after {_options.ExecutionTimeout.TotalSeconds:0.##}s.", tokenUsage, tracker.IterationsUsed);
        }
        catch (Exception ex)
        {
            return CreateUnexpectedFailureResult(ex, tracker);
        }
    }

    // ADR-017: a misconfigured review provider must not reject verified work; ConfigurationError lets the engine
    // fail fast while keeping Evidence. Raw SDK messages are redacted because they end up in persisted telemetry.
    private static ReviewResult CreateUnexpectedFailureResult(Exception exception, AgentInvocationTrackingChatClient tracker)
    {
        if (LlmProviderErrorClassifier.TryFindConfigurationError(exception, out var cause))
        {
            return CreateFailedResult(
                AgentStopReason.ConfigurationError,
                $"Review agent provider configuration error: {ProviderDiagnosticsSanitizer.RedactSecrets(cause.Message)}",
                tracker.GetTokenUsage(),
                tracker.IterationsUsed);
        }

        return CreateFailedResult(
            AgentStopReason.Failed,
            $"Review agent failed unexpectedly: {ProviderDiagnosticsSanitizer.RedactSecrets(exception.Message)}",
            tracker.GetTokenUsage(),
            tracker.IterationsUsed);
    }

    private string BuildPrompt(ReviewRequest request)
    {
        var context = request.Context;
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"Work Item: {context.Id} - {context.Title}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"Attempt: {request.AttemptNumber}/{context.MaxAttempts}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"Verification DiffSummary: {request.VerificationEvidence.DiffSummary}");

        AppendModifiedFiles(builder, request.ModifiedFiles);
        AppendWorkspaceDocument(builder, "SPEC", context.SpecPath);
        AppendWorkspaceDocument(builder, "ADR", context.AdrPath);
        AppendWorkspaceDocument(builder, "CODING-STANDARDS", CodingStandardsPath);

        builder.AppendLine();
        builder.Append(
            "Inspect the workspace files using list_files and read_file, verify full compliance with Spec, and ADR when present, and real automated test coverage, " +
            "and return strictly a single JSON object with \"summary\" and \"findings\".");
        return builder.ToString();
    }

    private static void AppendModifiedFiles(StringBuilder builder, IReadOnlyList<string>? modifiedFiles)
    {
        if (modifiedFiles is not { Count: > 0 })
        {
            return;
        }

        builder.AppendLine();
        builder.AppendLine("Modified Files:");
        foreach (var file in modifiedFiles)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- {file}");
        }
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

    private static ReviewResult ParseStructuredResponse(string? rawText, AgentTokenUsage? tokenUsage, int iterationsUsed)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return CreateFailedResult(AgentStopReason.Failed, "Review agent returned an empty response instead of the required JSON payload.", tokenUsage, iterationsUsed);
        }

        var jsonPayload = StructuredJsonExtractor.ExtractJsonObject(rawText);
        if (string.IsNullOrWhiteSpace(jsonPayload))
        {
            return CreateFailedResult(AgentStopReason.Failed, "Review agent response did not contain a valid JSON object.", tokenUsage, iterationsUsed);
        }

        try
        {
            using var document = JsonDocument.Parse(jsonPayload);
            return ParseJsonRoot(document.RootElement, tokenUsage, iterationsUsed);
        }
        catch (JsonException ex)
        {
            return CreateFailedResult(AgentStopReason.Failed, $"Review agent returned malformed JSON: {ex.Message}", tokenUsage, iterationsUsed);
        }
    }

    private static ReviewResult ParseJsonRoot(JsonElement root, AgentTokenUsage? tokenUsage, int iterationsUsed)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return CreateFailedResult(AgentStopReason.Failed, "Review agent JSON payload must be a JSON object.", tokenUsage, iterationsUsed);
        }

        var summary = StructuredJsonExtractor.TryGetString(root, "summary")?.Trim();
        if (!StructuredJsonExtractor.TryGetPropertyIgnoreCase(root, "findings", out var findingsElement)
            || findingsElement.ValueKind != JsonValueKind.Array)
        {
            return CreateFailedResult(AgentStopReason.Failed, "Review agent JSON payload is missing required array field 'findings'.", tokenUsage, iterationsUsed);
        }

        if (!TryParseFindings(findingsElement, out var findings, out var parseError))
        {
            return CreateFailedResult(AgentStopReason.Failed, parseError!, tokenUsage, iterationsUsed);
        }

        var effectiveSummary = string.IsNullOrWhiteSpace(summary) ? BuildFallbackSummary(findings) : summary;

        return new ReviewResult(
            Succeeded: true,
            Summary: effectiveSummary,
            Findings: findings,
            StopReason: AgentStopReason.Completed,
            ErrorMessage: null,
            TokenUsage: tokenUsage,
            IterationsUsed: iterationsUsed);
    }

    private static bool TryParseFindings(JsonElement findingsArray, out List<ReviewFinding> findings, out string? error)
    {
        findings = [];
        error = null;

        foreach (var element in findingsArray.EnumerateArray())
        {
            if (!TryParseSingleFinding(element, out var finding, out error))
            {
                return false;
            }

            findings.Add(finding!);
        }

        return true;
    }

    private static bool TryParseSingleFinding(JsonElement element, out ReviewFinding? finding, out string? error)
    {
        finding = null;
        error = null;

        if (element.ValueKind != JsonValueKind.Object)
        {
            error = "Each item in review 'findings' must be a JSON object.";
            return false;
        }

        var severityRaw = StructuredJsonExtractor.TryGetString(element, "severity")?.Trim();
        if (!TryParseSeverity(severityRaw, out var severity))
        {
            error = $"Unsupported review finding severity '{severityRaw ?? "(missing)"}'. Expected 'blocking' or 'warning'.";
            return false;
        }

        var title = StructuredJsonExtractor.TryGetString(element, "title")?.Trim();
        var description = StructuredJsonExtractor.TryGetString(element, "description")?.Trim();
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(description))
        {
            error = "Each review finding must provide a non-empty 'title' or 'description'.";
            return false;
        }

        var filePath = StructuredJsonExtractor.TryGetString(element, "file_path", "filePath")?.Trim();
        finding = new ReviewFinding(
            Severity: severity,
            Title: string.IsNullOrWhiteSpace(title) ? "Review finding" : title,
            Description: string.IsNullOrWhiteSpace(description) ? title! : description,
            FilePath: string.IsNullOrWhiteSpace(filePath) ? null : filePath);

        return true;
    }

    private static bool TryParseSeverity(string? raw, out ReviewSeverity severity)
    {
        if (string.Equals(raw, "blocking", StringComparison.OrdinalIgnoreCase))
        {
            severity = ReviewSeverity.Blocking;
            return true;
        }

        if (string.Equals(raw, "warning", StringComparison.OrdinalIgnoreCase))
        {
            severity = ReviewSeverity.Warning;
            return true;
        }

        severity = default;
        return false;
    }

    private static string BuildFallbackSummary(List<ReviewFinding> findings)
    {
        var blockingCount = findings.Count(static f => f.Severity == ReviewSeverity.Blocking);
        if (blockingCount > 0)
        {
            return $"Review rejected with {blockingCount} blocking finding(s).";
        }

        return findings.Count > 0
            ? $"Review approved with {findings.Count} warning(s)."
            : "Review approved with no findings.";
    }

    private static ReviewResult CreateFailedResult(
        AgentStopReason stopReason,
        string errorMessage,
        AgentTokenUsage? tokenUsage,
        int iterationsUsed) =>
        new(
            Succeeded: false,
            Summary: errorMessage,
            Findings: [],
            StopReason: stopReason,
            ErrorMessage: errorMessage,
            TokenUsage: tokenUsage,
            IterationsUsed: iterationsUsed);
}
