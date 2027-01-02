using Examen.Agents.Native;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Security;
using Microsoft.Extensions.AI;

namespace Examen.Tests;

public sealed class NativeGrillAgentTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceRoot;

    public NativeGrillAgentTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-grill-agent-tests-{Guid.NewGuid():N}");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void WorkspaceAciToolkit_CreateReadOnlyTools_ExposesOnlyListFilesAndReadFile()
    {
        var toolkit = new WorkspaceAciToolkit(new SafePathGuard(_workspaceRoot));
        var readOnlyNames = toolkit.CreateReadOnlyTools()
            .Select(t => t.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["list_files", "read_file"], readOnlyNames);
    }

    [Fact]
    public async Task RunTurnAsync_ExposesStrictlyTwoReadOnlyTools_RunsReadFile_AndParsesNeedsMoreInfoAndReadyToDraft()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "README.md"), "# Repo2Mermaid\nParses .slnx and .csproj files.\n");

        IReadOnlyList<string>? observedToolNames = null;
        string? observedReadResult = null;

        var fakeClient = new ScriptedFakeChatClient(
        [
            // Round 1, call 1: model invokes read_file
            (_, options, _) =>
            {
                observedToolNames = options?.Tools?.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                var readCall = new FunctionCallContent(
                    "grill-read-1",
                    "read_file",
                    new Dictionary<string, object?> { ["relativePath"] = "README.md" });

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [readCall]))
                {
                    Usage = new UsageDetails { InputTokenCount = 120, OutputTokenCount = 20, TotalTokenCount = 140 }
                });
            },
            // Round 1, call 2: model returns NeedsMoreInfo JSON
            (messages, _, _) =>
            {
                observedReadResult = messages
                    .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                    .Select(r => r.Result?.ToString())
                    .LastOrDefault();

                const string json = """
                    {
                      "status": "needs_more_info",
                      "questions": [
                        "Should external NuGet package references be excluded from the Mermaid graph?",
                        "What exit code should be returned when a cyclic reference is detected?"
                      ]
                    }
                    """;

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, json))
                {
                    Usage = new UsageDetails { InputTokenCount = 180, OutputTokenCount = 40, TotalTokenCount = 220 }
                });
            },
            // Round 2: model returns ReadyToDraft wrapped in ```json fence
            (_, _, _) =>
            {
                const string fencedJson = """
                    ```json
                    {
                      "status": "ready_to_draft",
                      "questions": [],
                      "spec_markdown": "# Spec: Repo2Mermaid\n\nExclude NuGet packages; focus on project references.",
                      "adr_markdown": "# ADR: Repo2Mermaid\n\nUse XML parsing for .csproj and .slnx.",
                      "summary": "Scoped Repo2Mermaid MVP with cycle detection."
                    }
                    ```
                    """;

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, fencedJson))
                {
                    Usage = new UsageDetails { InputTokenCount = 250, OutputTokenCount = 90, TotalTokenCount = 340 }
                });
            }
        ]);

        var agent = new NativeGrillAgent(fakeClient, new SafePathGuard(_workspaceRoot));

        // Round 1
        var round1 = await agent.RunTurnAsync(new GrillSessionRequest(
            WorkItemId: "WI-R2M-01",
            Title: "Repo2Mermaid CLI",
            InitialIdea: "Build a CLI that parses .slnx/.csproj and outputs a Mermaid graph.",
            History: [],
            RoundNumber: 1,
            MaxRounds: 5,
            ForceFinalize: false));

        Assert.Equal(GrillTurnStatus.NeedsMoreInfo, round1.Status);
        Assert.Equal(2, round1.Questions.Count);
        Assert.Null(round1.Draft);
        Assert.Equal(2, round1.IterationsUsed);
        Assert.NotNull(round1.TokenUsage);
        Assert.Equal(300, round1.TokenUsage.InputTokens);
        Assert.Equal(60, round1.TokenUsage.OutputTokens);
        Assert.Equal(360, round1.TokenUsage.TotalTokens);

        // Strictly 2 read-only tools exposed (never write_file, edit_file, or shell)
        Assert.Equal(["list_files", "read_file"], observedToolNames);
        Assert.NotNull(observedReadResult);
        Assert.Contains("Repo2Mermaid", observedReadResult);

        // Round 2
        var history = new[]
        {
            new GrillExchange(1, round1.Questions, "Exclude NuGet packages; exit code 2 on cycle.")
        };

        var round2 = await agent.RunTurnAsync(new GrillSessionRequest(
            WorkItemId: "WI-R2M-01",
            Title: "Repo2Mermaid CLI",
            InitialIdea: "Build a CLI that parses .slnx/.csproj and outputs a Mermaid graph.",
            History: history,
            RoundNumber: 2,
            MaxRounds: 5,
            ForceFinalize: false));

        Assert.Equal(GrillTurnStatus.ReadyToDraft, round2.Status);
        Assert.NotNull(round2.Draft);
        Assert.Contains("# Spec: Repo2Mermaid", round2.Draft.SpecMarkdown);
        Assert.Contains("# ADR: Repo2Mermaid", round2.Draft.AdrMarkdown);
        Assert.Contains("cycle detection", round2.Draft.Summary);
        Assert.NotNull(round2.TokenUsage);
        Assert.Equal(340, round2.TokenUsage.TotalTokens);
    }

    [Theory]
    [InlineData("This is plain prose with no JSON at all.")]
    [InlineData("{ \"status\": \"ready_to_draft\", \"spec_markdown\": \"only spec, missing adr\" }")]
    [InlineData("{ \"status\": \"needs_more_info\", \"questions\": [] }")]
    [InlineData("{ \"status\": \"unknown_status\" }")]
    public async Task RunTurnAsync_ReturnsFailed_WhenModelReturnsInvalidOrIncompleteJson(string badResponse)
    {
        var fakeClient = new ScriptedFakeChatClient(
            [(_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, badResponse)))]);

        var agent = new NativeGrillAgent(fakeClient, new SafePathGuard(_workspaceRoot));
        var result = await agent.RunTurnAsync(new GrillSessionRequest(
            "WI-BAD-JSON", "Bad JSON test", "Idea", [], RoundNumber: 1, MaxRounds: 5));

        Assert.Equal(GrillTurnStatus.Failed, result.Status);
        Assert.Null(result.Draft);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public async Task RunTurnAsync_SpecOnlyRequestAcceptsMissingAdrAndAlwaysReturnsNullAdr()
    {
        string? capturedInstructions = null;
        string? capturedPrompt = null;
        var fakeClient = new ScriptedFakeChatClient(
        [
            (messages, options, _) =>
            {
                capturedInstructions = options?.Instructions;
                capturedPrompt = string.Join("\n", messages.Select(message => message.Text));
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    """{ "status": "ready_to_draft", "spec_markdown": "# Required Spec", "summary": "Spec only" }""")));
            }
        ]);

        var agent = new NativeGrillAgent(fakeClient, new SafePathGuard(_workspaceRoot));
        var result = await agent.RunTurnAsync(new GrillSessionRequest(
            "WI-NO-ADR",
            "Tactical change",
            "Implement a small behavior.",
            [],
            RoundNumber: 1,
            MaxRounds: 1,
            ForceFinalize: true,
            IncludeAdr: false));

        Assert.Equal(GrillTurnStatus.ReadyToDraft, result.Status);
        Assert.Equal("# Required Spec", result.Draft!.SpecMarkdown);
        Assert.Null(result.Draft.AdrMarkdown);
        Assert.NotNull(capturedInstructions);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("IncludeAdr", capturedInstructions);
        Assert.Contains("durable", capturedInstructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("omit \"adr_markdown\"", capturedPrompt);
    }

    [Fact]
    public async Task RunTurnAsync_SpecOnlyRequestIgnoresUnsolicitedAdrMarkdown()
    {
        const string response = """
            {
              "status": "ready_to_draft",
              "spec_markdown": "# Required Spec",
              "adr_markdown": "# Unsolicited ADR",
              "summary": "Spec only"
            }
            """;
        var fakeClient = new ScriptedFakeChatClient(
            [(_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, response)))]);
        var agent = new NativeGrillAgent(fakeClient, new SafePathGuard(_workspaceRoot));

        var result = await agent.RunTurnAsync(new GrillSessionRequest(
            "WI-UNSOLICITED-ADR",
            "Spec-only change",
            "Implement a small behavior.",
            [],
            RoundNumber: 1,
            MaxRounds: 1,
            ForceFinalize: true,
            IncludeAdr: false));

        Assert.Equal(GrillTurnStatus.ReadyToDraft, result.Status);
        Assert.Equal("# Required Spec", result.Draft!.SpecMarkdown);
        Assert.Null(result.Draft.AdrMarkdown);
    }

    [Fact]
    public async Task RunTurnAsync_ReturnsFailed_WhenForceFinalizeStillReturnsNeedsMoreInfo()
    {
        const string json = """{ "status": "needs_more_info", "questions": ["One more question?"] }""";
        var fakeClient = new ScriptedFakeChatClient(
            [(_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, json)))]);

        var agent = new NativeGrillAgent(fakeClient, new SafePathGuard(_workspaceRoot));
        var result = await agent.RunTurnAsync(new GrillSessionRequest(
            "WI-FORCE-FAIL", "Force test", "Idea", [], RoundNumber: 5, MaxRounds: 5, ForceFinalize: true));

        Assert.Equal(GrillTurnStatus.Failed, result.Status);
        Assert.Contains("ForceFinalize", result.ErrorMessage);
    }

    [Fact]
    public async Task RunTurnAsync_ParsesFencedJson_ContainingNestedMermaidAndCodeFencesEndingWithBrace()
    {
        const string fencedWithNestedCodeBlocks = """
            ```json
            {
              "status": "ready_to_draft",
              "questions": [],
              "spec_markdown": "# Spec: Graph\n\n```mermaid\ngraph TD\n  A --> B\n```\n\n```json\n{\"ok\": true}\n```",
              "adr_markdown": "# ADR: Graph\n\n```csharp\nrecord Node(string Id) { }\n```",
              "summary": "Parsed fenced JSON with nested code blocks."
            }
            ```
            """;

        var fakeClient = new ScriptedFakeChatClient(
            [(_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, fencedWithNestedCodeBlocks)))]);

        var agent = new NativeGrillAgent(fakeClient, new SafePathGuard(_workspaceRoot));
        var result = await agent.RunTurnAsync(new GrillSessionRequest(
            "WI-NESTED-FENCE", "Nested Fence Test", "Include mermaid and json snippets.", [], RoundNumber: 1, MaxRounds: 5));

        Assert.Equal(GrillTurnStatus.ReadyToDraft, result.Status);
        Assert.NotNull(result.Draft);
        Assert.Contains("```mermaid", result.Draft.SpecMarkdown);
        Assert.Contains("{\"ok\": true}", result.Draft.SpecMarkdown);
        Assert.Contains("record Node(string Id) { }", result.Draft.AdrMarkdown);
    }

    [Fact]
    public async Task RunTurnAsync_RevisionPromptAndInstructions_EnforceGroundingSameLanguageAndSingleAtomicQuestion()
    {
        Assert.Contains("list_files", NativeGrillAgentOptions.DefaultSystemInstructions);
        Assert.Contains(".slnx", NativeGrillAgentOptions.DefaultSystemInstructions);
        Assert.Contains("same language", NativeGrillAgentOptions.DefaultSystemInstructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("EXACTLY 1", NativeGrillAgentOptions.DefaultSystemInstructions);

        string? capturedPrompt = null;
        string? capturedInstructions = null;

        var fakeClient = new ScriptedFakeChatClient(
        [
            (messages, options, _) =>
            {
                capturedInstructions = options?.Instructions;
                capturedPrompt = string.Join("\n", messages.Select(m => m.Text));
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    """
                    {
                      "status": "ready_to_draft",
                      "questions": [],
                      "spec_markdown": "# Spec Revisada\n\nUsa XDocument para .slnx.",
                      "adr_markdown": "# ADR Revisada\n\nParser XML.",
                      "summary": "Spec e ADR revisadas em portugues."
                    }
                    """)));
            }
        ]);

        var agent = new NativeGrillAgent(fakeClient, new SafePathGuard(_workspaceRoot));
        var result = await agent.RunTurnAsync(new GrillSessionRequest(
            WorkItemId: "WI-REV-PROMPT",
            Title: "Repo2Mermaid",
            InitialIdea: "Gerar diagrama Mermaid de projetos .NET.",
            History: [],
            RoundNumber: 1,
            MaxRounds: 8,
            ForceFinalize: false,
            ExistingSpecMarkdown: "# Spec Antiga\n\nAssume .sln texto.",
            ExistingAdrMarkdown: "# ADR Antiga\n\nRegex em .sln.",
            RevisionFeedback: "O repo usa .slnx em XML; corrigir a spec e a ADR em portugues."));

        Assert.Equal(GrillTurnStatus.ReadyToDraft, result.Status);
        Assert.NotNull(capturedInstructions);
        Assert.Contains("MANDATORY WORKSPACE GROUNDING", capturedInstructions);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("Mode: spec-revision", capturedPrompt);
        Assert.Contains("# Spec Antiga", capturedPrompt);
        Assert.Contains("# ADR Antiga", capturedPrompt);
        Assert.Contains("O repo usa .slnx em XML", capturedPrompt);
        Assert.Contains("list_files", capturedPrompt);
        Assert.Contains("same language", capturedPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("EXACTLY 1", capturedPrompt);
    }

    [Fact]
    public async Task RunTurnAsync_ReturnsTimedOut_WhenExecutionExceedsTimeout()
    {
        var slowClient = new ScriptedFakeChatClient(
            fallbackHandler: async (_, _, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "{}"));
            });

        var agent = new NativeGrillAgent(
            slowClient,
            new SafePathGuard(_workspaceRoot),
            new NativeGrillAgentOptions(executionTimeout: TimeSpan.FromMilliseconds(120)));

        var result = await agent.RunTurnAsync(new GrillSessionRequest(
            "WI-GRILL-TO", "Timeout test", "Idea", [], RoundNumber: 1, MaxRounds: 5));

        Assert.Equal(GrillTurnStatus.TimedOut, result.Status);
        Assert.Contains("timed out", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunTurnAsync_ReturnsFailed_WhenModelExceedsMaxIterationsPerRequest()
    {
        var callCount = 0;
        var loopingClient = new ScriptedFakeChatClient(
            fallbackHandler: (_, _, _) =>
            {
                callCount++;
                var call = new FunctionCallContent(
                    $"list-{callCount}",
                    "list_files",
                    new Dictionary<string, object?> { ["relativePath"] = "." });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
            });

        var agent = new NativeGrillAgent(
            loopingClient,
            new SafePathGuard(_workspaceRoot),
            new NativeGrillAgentOptions(maxIterationsPerRequest: 2));

        var result = await agent.RunTurnAsync(new GrillSessionRequest(
            "WI-GRILL-LOOP", "Loop test", "Idea", [], RoundNumber: 1, MaxRounds: 5));

        Assert.Equal(GrillTurnStatus.Failed, result.Status);
        Assert.Equal(2, result.IterationsUsed);
        Assert.Equal(2, callCount);
        Assert.Contains("MaximumIterationsPerRequest", result.ErrorMessage);
    }

    private sealed class ScriptedFakeChatClient : IChatClient
    {
        private readonly Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>> _handlers;
        private readonly Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>? _fallbackHandler;

        public ScriptedFakeChatClient(
            IEnumerable<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>>? handlers = null,
            Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>? fallbackHandler = null)
        {
            _handlers = handlers is null
                ? new Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>>()
                : new Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>>(handlers);
            _fallbackHandler = fallbackHandler;
        }

        public ChatClientMetadata Metadata { get; } = new("GrillScriptedFakeChatClient");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_handlers.Count > 0)
            {
                return _handlers.Dequeue()(messages, options, cancellationToken);
            }

            if (_fallbackHandler is not null)
            {
                return _fallbackHandler(messages, options, cancellationToken);
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{}")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
