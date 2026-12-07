using System.Globalization;
using System.Text;
using System.Text.Json;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Factory.Agents.Native;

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

        var tracker = new GrillTrackingChatClient(
            _chatClient,
            _options.MaxIterationsPerRequest,
            _progress,
            $"round {request.RoundNumber}/{request.MaxRounds}");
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
                return new GrillTurnResult(
                    Status: GrillTurnStatus.Failed,
                    Questions: [],
                    Draft: null,
                    IterationsUsed: tracker.IterationsUsed,
                    TokenUsage: tokenUsage,
                    ErrorMessage: $"Grill agent reached MaximumIterationsPerRequest ({_options.MaxIterationsPerRequest}) without producing a structured response.");
            }

            return ParseStructuredResponse(
                response.Text,
                request,
                tracker.IterationsUsed,
                tokenUsage);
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
            return new GrillTurnResult(
                Status: GrillTurnStatus.Failed,
                Questions: [],
                Draft: null,
                IterationsUsed: tracker.IterationsUsed,
                TokenUsage: tracker.GetTokenUsage(),
                ErrorMessage: $"Grill agent failed unexpectedly: {ex.Message}");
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
            builder.AppendLine("- Preserve valid decisions from the existing Spec and ADR while resolving every point raised in Human Revision Feedback.");
        }

        var closingInstruction = request.ForceFinalize
            ? "Finalization is requested now. You MUST return JSON with status=\"ready_to_draft\" and complete \"spec_markdown\", \"adr_markdown\", and \"summary\"."
            : "Return strictly a single JSON object with either status=\"needs_more_info\" (containing EXACTLY 1 short, atomic, non-compound question in \"questions\", with concise options and a recommended default when helpful) or status=\"ready_to_draft\" (with complete spec_markdown, adr_markdown, and summary).";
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

        var jsonPayload = ExtractJsonPayload(rawText);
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

        var statusRaw = TryGetString(root, "status")?.Trim();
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

        var questions = TryGetStringArray(root, "questions");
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
        var specMarkdown = TryGetString(root, "spec_markdown", "specMarkdown");
        var adrMarkdown = TryGetString(root, "adr_markdown", "adrMarkdown");
        var summary = TryGetString(root, "summary");

        if (string.IsNullOrWhiteSpace(specMarkdown) || string.IsNullOrWhiteSpace(adrMarkdown))
        {
            return CreateFailedResult(
                iterationsUsed,
                tokenUsage,
                "Grill agent returned status 'ready_to_draft' with missing 'spec_markdown' or 'adr_markdown'.");
        }

        var effectiveSummary = string.IsNullOrWhiteSpace(summary)
            ? $"Drafted Spec and ADR for '{request.WorkItemId}' ({request.Title})."
            : summary.Trim();

        return new GrillTurnResult(
            Status: GrillTurnStatus.ReadyToDraft,
            Questions: [],
            Draft: new GrillDraft(specMarkdown.Trim(), adrMarkdown.Trim(), effectiveSummary),
            IterationsUsed: iterationsUsed,
            TokenUsage: tokenUsage,
            ErrorMessage: null);
    }

    private static string? ExtractJsonPayload(string rawText)
    {
        var trimmed = rawText.Trim();

        // Support fenced markdown blocks like ```json ... ``` or ``` ... ```
        // Use LastIndexOf so internal fenced code blocks inside spec_markdown/adr_markdown don't truncate early.
        var fenceStart = trimmed.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart >= 0)
        {
            var lineEnd = trimmed.IndexOf('\n', fenceStart + 3);
            if (lineEnd > fenceStart)
            {
                var fenceEnd = trimmed.LastIndexOf("```", StringComparison.Ordinal);
                if (fenceEnd > lineEnd)
                {
                    var fenced = trimmed[(lineEnd + 1)..fenceEnd].Trim();
                    if (fenced.StartsWith('{') && fenced.EndsWith('}'))
                    {
                        return fenced;
                    }
                }
            }
        }

        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            return trimmed;
        }

        var firstBrace = trimmed.IndexOf('{');
        var lastBrace = trimmed.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
        {
            return trimmed[firstBrace..(lastBrace + 1)];
        }

        return null;
    }

    private static string? TryGetString(JsonElement obj, params string[] names)
    {
        foreach (var property in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String)
                {
                    return property.Value.GetString();
                }
            }
        }

        return null;
    }

    private static List<string> TryGetStringArray(JsonElement obj, string name)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Array)
            {
                return ExtractNonEmptyStrings(property.Value);
            }
        }

        return [];
    }

    private static List<string> ExtractNonEmptyStrings(JsonElement arrayElement)
    {
        var items = new List<string>();
        foreach (var element in arrayElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = element.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                items.Add(text);
            }
        }

        return items;
    }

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

    private sealed class GrillTrackingChatClient : DelegatingChatClient
    {
        private readonly int _maxIterations;
        private readonly IProgress<string>? _progress;
        private readonly string _roundLabel;
        private readonly Lock _sync = new();
        private int _iterationsUsed;
        private long _inputTokens;
        private long _outputTokens;
        private long _totalTokens;
        private bool _hasTokenUsage;
        private bool _previousTurnRequestedTools;
        private bool _hitIterationLimit;

        public GrillTrackingChatClient(
            IChatClient innerClient,
            int maxIterations,
            IProgress<string>? progress,
            string roundLabel)
            : base(innerClient)
        {
            _maxIterations = maxIterations;
            _progress = progress;
            _roundLabel = roundLabel;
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

            _progress?.Report($"Thinking ({_roundLabel}, turn {currentIteration}/{_maxIterations})...");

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
