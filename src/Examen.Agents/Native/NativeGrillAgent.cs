using System.Globalization;
using System.Text;
using System.Text.Json;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Examen.Agents.Native;

/// <summary>
/// Strictly read-only grill agent built on Microsoft.Agents.AI (<see cref="ChatClientAgent"/>)
/// and Microsoft.Extensions.AI (<see cref="IChatClient"/> + <see cref="FunctionInvokingChatClient"/>).
/// Exposes only <c>list_files</c> and <c>read_file</c>; never modifies the workspace directly.
/// </summary>
public sealed class NativeGrillAgent : IGrillAgent
{
    private readonly IChatClient _chatClient;
    private readonly IWorkspacePathGuard _pathGuard;
    private readonly NativeGrillAgentOptions _options;
    private readonly IProgress<string>? _progress;

    public NativeGrillAgent(
        IChatClient chatClient,
        IWorkspacePathGuard pathGuard,
        NativeGrillAgentOptions? options = null,
        IProgress<string>? progress = null)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        _pathGuard = pathGuard ?? throw new ArgumentNullException(nameof(pathGuard));
        _options = options ?? new NativeGrillAgentOptions();
        _progress = progress;
    }

    public async Task<GrillTurnResult> RunTurnAsync(
        GrillSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (cancellationToken.IsCancellationRequested)
        {
            return new GrillTurnResult(
                Status: GrillTurnStatus.Cancelled,
                Questions: [],
                Draft: null,
                IterationsUsed: 0,
                TokenUsage: null,
                ErrorMessage: "Grill turn was cancelled before starting.");
        }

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
            progressVerb: "Thinking",
            scopeLabel: $"round {request.RoundNumber}/{request.MaxRounds}");
        var functionInvokingClient = new FunctionInvokingChatClient(tracker)
        {
            MaximumIterationsPerRequest = _options.MaxIterationsPerRequest
        };

        var agent = new ChatClientAgent(
            functionInvokingClient,
            new ChatClientAgentOptions
            {
                Name = nameof(NativeGrillAgent),
                Description = "Strictly read-only interactive grilling agent (HITL 1).",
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
                    tracker.IterationsUsed,
                    tokenUsage,
                    $"Grill agent reached MaximumIterationsPerRequest ({_options.MaxIterationsPerRequest}) without producing a structured response.");
            }

            return ParseStructuredResponse(response.Text, request, tracker.IterationsUsed, tokenUsage);
        }
        catch (OperationCanceledException)
        {
            var tokenUsage = tracker.GetTokenUsage();
            if (cancellationToken.IsCancellationRequested)
            {
                return new GrillTurnResult(
                    Status: GrillTurnStatus.Cancelled,
                    Questions: [],
                    Draft: null,
                    IterationsUsed: tracker.IterationsUsed,
                    TokenUsage: tokenUsage,
                    ErrorMessage: "Grill turn was cancelled by caller.");
            }

            return new GrillTurnResult(
                Status: GrillTurnStatus.TimedOut,
                Questions: [],
                Draft: null,
                IterationsUsed: tracker.IterationsUsed,
                TokenUsage: tokenUsage,
                ErrorMessage: $"Grill agent timed out after {_options.ExecutionTimeout.TotalSeconds:0.##}s.");
        }
        catch (Exception ex)
        {
            return CreateFailedResult(
                tracker.IterationsUsed,
                tracker.GetTokenUsage(),
                $"Grill agent failed unexpectedly: {ex.Message}");
        }
    }

    private static string BuildPrompt(GrillSessionRequest request)
    {
        var isRevision = !string.IsNullOrWhiteSpace(request.RevisionFeedback)
            || !string.IsNullOrWhiteSpace(request.ExistingSpecMarkdown)
            || !string.IsNullOrWhiteSpace(request.ExistingAdrMarkdown);

        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"Work Item ID: {request.WorkItemId}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"Title: {request.Title}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"Mode: {(isRevision ? "spec-revision" : "initial-grill")}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"Round: {request.RoundNumber}/{request.MaxRounds}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"ForceFinalize: {(request.ForceFinalize ? "true" : "false")}");

        AppendSection(builder, "Initial Idea:", request.InitialIdea);
        AppendSection(builder, "Human Revision Feedback (must be fully resolved):", request.RevisionFeedback);
        AppendSection(builder, "Existing Spec Markdown (revise while preserving valid decisions):", request.ExistingSpecMarkdown);
        AppendSection(builder, "Existing ADR Markdown (revise while preserving valid decisions):", request.ExistingAdrMarkdown);
        AppendHistory(builder, request.History);
        AppendGuidelines(builder, request, isRevision);

        return builder.ToString();
    }

    private static void AppendSection(StringBuilder builder, string header, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        builder.AppendLine();
        builder.AppendLine(header);
        builder.AppendLine(content.Trim());
    }

    private static void AppendHistory(StringBuilder builder, IReadOnlyList<GrillExchange>? history)
    {
        if (history is not { Count: > 0 })
        {
            return;
        }

        builder.AppendLine();
        builder.AppendLine("Previous Grilling Rounds:");
        foreach (var exchange in history)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"--- Round {exchange.RoundNumber} ---");
            builder.AppendLine("Questions asked:");
            for (var i = 0; i < exchange.Questions.Count; i++)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"{i + 1}. {exchange.Questions[i]}");
            }

            builder.AppendLine("Human answer:");
            builder.AppendLine(exchange.HumanAnswer);
        }
    }

    private static void AppendGuidelines(StringBuilder builder, GrillSessionRequest request, bool isRevision)
    {
        builder.AppendLine();
        builder.AppendLine("Mandatory Guidelines:");
        if (request.RoundNumber == 1 || isRevision)
        {
            builder.AppendLine("- Call list_files and read_file on key repository/structure files (.slnx, .sln, .csproj, package.json, README.md, etc.) before making assumptions about stack, language, or file formats.");
        }

        builder.AppendLine("- Reply in the exact same language used by the user in Initial Idea / Human Revision Feedback.");
        if (isRevision)
        {
            builder.AppendLine("- Preserve valid decisions from the existing Spec and ADR, when present, while resolving every point raised in Human Revision Feedback.");
        }

        builder.AppendLine(request.IncludeAdr
            ? "- Include a durable ADR for architectural decisions, contracts, boundaries, and trade-offs; do not include brittle source line numbers or private implementation details."
            : "- ADR is not requested: omit \"adr_markdown\" or set it to null.");

        var adrRequirement = request.IncludeAdr ? " and \"adr_markdown\"" : string.Empty;
        var closingInstruction = request.ForceFinalize
            ? $"Finalization is requested now. You MUST return JSON with status=\"ready_to_draft\", complete \"spec_markdown\"{adrRequirement}, and \"summary\"."
            : $"Return strictly a single JSON object with either status=\"needs_more_info\" (containing EXACTLY 1 short, atomic, non-compound question in \"questions\", with concise options and a recommended default when helpful) or status=\"ready_to_draft\" (with complete spec_markdown{adrRequirement} and summary).";
        builder.Append(closingInstruction);
    }

    private static GrillTurnResult ParseStructuredResponse(
        string? rawText,
        GrillSessionRequest request,
        int iterationsUsed,
        AgentTokenUsage? tokenUsage)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return CreateFailedResult(
                iterationsUsed,
                tokenUsage,
                "Grill agent returned an empty response instead of the required JSON payload.");
        }

        var jsonPayload = StructuredJsonExtractor.ExtractJsonObject(rawText);
        if (string.IsNullOrWhiteSpace(jsonPayload))
        {
            return CreateFailedResult(
                iterationsUsed,
                tokenUsage,
                "Grill agent response did not contain a valid JSON object.");
        }

        try
        {
            using var document = JsonDocument.Parse(jsonPayload);
            return ParseJsonRoot(document.RootElement, request, iterationsUsed, tokenUsage);
        }
        catch (JsonException ex)
        {
            return CreateFailedResult(
                iterationsUsed,
                tokenUsage,
                $"Grill agent returned malformed JSON: {ex.Message}");
        }
    }

    private static GrillTurnResult ParseJsonRoot(
        JsonElement root,
        GrillSessionRequest request,
        int iterationsUsed,
        AgentTokenUsage? tokenUsage)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return CreateFailedResult(
                iterationsUsed,
                tokenUsage,
                "Grill agent JSON payload must be a JSON object.");
        }

        var statusRaw = StructuredJsonExtractor.TryGetString(root, "status")?.Trim();
        if (string.IsNullOrWhiteSpace(statusRaw))
        {
            return CreateFailedResult(
                iterationsUsed,
                tokenUsage,
                "Grill agent JSON payload is missing required field 'status'.");
        }

        if (string.Equals(statusRaw, "needs_more_info", StringComparison.OrdinalIgnoreCase))
        {
            return ParseNeedsMoreInfo(root, request, iterationsUsed, tokenUsage);
        }

        if (string.Equals(statusRaw, "ready_to_draft", StringComparison.OrdinalIgnoreCase))
        {
            return ParseReadyToDraft(root, request, iterationsUsed, tokenUsage);
        }

        return CreateFailedResult(
            iterationsUsed,
            tokenUsage,
            $"Grill agent returned unsupported status '{statusRaw}'. Expected 'needs_more_info' or 'ready_to_draft'.");
    }

    private static GrillTurnResult ParseNeedsMoreInfo(
        JsonElement root,
        GrillSessionRequest request,
        int iterationsUsed,
        AgentTokenUsage? tokenUsage)
    {
        if (request.ForceFinalize)
        {
            return CreateFailedResult(
                iterationsUsed,
                tokenUsage,
                "Grill agent returned 'needs_more_info' even though ForceFinalize was requested.");
        }

        var questions = StructuredJsonExtractor.TryGetStringArray(root, "questions");
        if (questions.Count == 0)
        {
            return CreateFailedResult(
                iterationsUsed,
                tokenUsage,
                "Grill agent returned status 'needs_more_info' without any questions.");
        }

        return new GrillTurnResult(
            Status: GrillTurnStatus.NeedsMoreInfo,
            Questions: questions,
            Draft: null,
            IterationsUsed: iterationsUsed,
            TokenUsage: tokenUsage,
            ErrorMessage: null);
    }

    private static GrillTurnResult ParseReadyToDraft(
        JsonElement root,
        GrillSessionRequest request,
        int iterationsUsed,
        AgentTokenUsage? tokenUsage)
    {
        var specMarkdown = StructuredJsonExtractor.TryGetString(root, "spec_markdown", "specMarkdown");
        var adrMarkdown = StructuredJsonExtractor.TryGetString(root, "adr_markdown", "adrMarkdown");
        var summary = StructuredJsonExtractor.TryGetString(root, "summary");

        if (string.IsNullOrWhiteSpace(specMarkdown)
            || (request.IncludeAdr && string.IsNullOrWhiteSpace(adrMarkdown)))
        {
            return CreateFailedResult(
                iterationsUsed,
                tokenUsage,
                request.IncludeAdr
                    ? "Grill agent returned status 'ready_to_draft' with missing 'spec_markdown' or 'adr_markdown'."
                    : "Grill agent returned status 'ready_to_draft' with missing 'spec_markdown'.");
        }

        var effectiveAdrMarkdown = request.IncludeAdr ? adrMarkdown!.Trim() : null;
        var effectiveSummary = string.IsNullOrWhiteSpace(summary)
            ? BuildFallbackSummary(request)
            : summary.Trim();

        return new GrillTurnResult(
            Status: GrillTurnStatus.ReadyToDraft,
            Questions: [],
            Draft: new GrillDraft(specMarkdown.Trim(), effectiveAdrMarkdown, effectiveSummary),
            IterationsUsed: iterationsUsed,
            TokenUsage: tokenUsage,
            ErrorMessage: null);
    }

    private static string BuildFallbackSummary(GrillSessionRequest request) =>
        request.IncludeAdr
            ? $"Drafted Spec and ADR for '{request.WorkItemId}' ({request.Title})."
            : $"Drafted Spec for '{request.WorkItemId}' ({request.Title}).";

    private static GrillTurnResult CreateFailedResult(
        int iterationsUsed,
        AgentTokenUsage? tokenUsage,
        string errorMessage) =>
        new(
            Status: GrillTurnStatus.Failed,
            Questions: [],
            Draft: null,
            IterationsUsed: iterationsUsed,
            TokenUsage: tokenUsage,
            ErrorMessage: errorMessage);
}
