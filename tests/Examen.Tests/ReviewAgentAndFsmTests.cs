using Examen.Agents.Native;
using Examen.Agents.Providers;
using Examen.Agents.Stubs;
using Examen.Cli;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Persistence;
using Examen.Infrastructure.Security;
using Examen.Orchestrator.Engine;
using Examen.Orchestrator.Simulation;
using Microsoft.Extensions.AI;
using Spectre.Console;

namespace Examen.Tests;

public sealed class ReviewAgentAndFsmTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceRoot;
    private readonly string _stateDir;

    public ReviewAgentAndFsmTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-review-tests-{Guid.NewGuid():N}");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        _stateDir = Path.Combine(_tempRoot, "state");
        Directory.CreateDirectory(_workspaceRoot);
        Directory.CreateDirectory(_stateDir);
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
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void WorkItemContext_VerifyingToReviewingToAwaitingAcceptance_PersistsReviewSummary()
    {
        var item = CreateImplementingWorkItem("WI-REV-FSM-01", maxAttempts: 3);
        item.BeginVerification();

        var evidence = CreateCompleteEvidence();
        item.BeginReview(evidence);

        Assert.Equal(WorkItemState.Reviewing, item.State);
        Assert.True(item.CanRunAutonomousStep);
        Assert.NotNull(item.Evidence);

        item.RecordReviewApproved("Spec and ADR verified; 1 minor warning noted.");

        Assert.Equal(WorkItemState.AwaitingAcceptance, item.State);
        Assert.Equal("Spec and ADR verified; 1 minor warning noted.", item.Evidence?.ReviewSummary);
        Assert.Null(item.LastFailureReason);
        Assert.Equal(
            [WorkItemState.AwaitingSpecApproval, WorkItemState.Implementing, WorkItemState.Verifying, WorkItemState.Reviewing, WorkItemState.AwaitingAcceptance],
            item.TransitionHistory.Select(t => t.To).ToArray());
    }

    [Fact]
    public void WorkItemContext_ReviewRejected_ConsumesAttempt_AndEscalatesAtMaxAttempts()
    {
        var item = CreateImplementingWorkItem("WI-REV-FSM-02", maxAttempts: 2);

        // Attempt 1 rejected in Reviewing -> Implementing (FailedAttemptCount = 1)
        item.BeginVerification();
        item.BeginReview(CreateCompleteEvidence());
        item.RecordReviewRejected("Fake stub detected in Parser.cs");

        Assert.Equal(WorkItemState.Implementing, item.State);
        Assert.Equal(1, item.FailedAttemptCount);
        Assert.Equal("Fake stub detected in Parser.cs", item.LastFailureReason);
        Assert.Null(item.Evidence);

        // Attempt 2 rejected in Reviewing -> EscalatedToHuman (FailedAttemptCount = 2)
        item.BeginVerification();
        item.BeginReview(CreateCompleteEvidence());
        item.RecordReviewRejected("Empty test UnitTest1.Test1 still present");

        Assert.Equal(WorkItemState.EscalatedToHuman, item.State);
        Assert.Equal(2, item.FailedAttemptCount);
        Assert.Equal("Empty test UnitTest1.Test1 still present", item.LastFailureReason);
        Assert.Null(item.Evidence);
    }

    [Fact]
    public async Task WorkflowEngine_ReviewApprovedWithWarnings_AdvancesToAwaitingAcceptance_WithoutWastingAttempt()
    {
        var store = new JsonFileWorkItemStore(_stateDir);
        var item = CreateImplementingWorkItem("WI-REV-WARN", maxAttempts: 3);
        await store.SaveAsync(item);

        var warningResult = new ReviewResult(
            Succeeded: true,
            Summary: "All spec requirements implemented and tested.",
            Findings:
            [
                new ReviewFinding(
                    ReviewSeverity.Warning,
                    "Minor naming polish",
                    "Consider renaming helper variable 'x' to 'nodeCount'.",
                    "src/Parser.cs")
            ]);

        var engine = new WorkflowEngine(
            store,
            new StubCodingAgent(),
            new SimulatedBuildVerifier([]),
            new StubReviewAgent(warningResult));

        var finalContext = await engine.RunAutonomousLoopAsync(item.Id);

        Assert.Equal(WorkItemState.AwaitingAcceptance, finalContext.State);
        Assert.Equal(0, finalContext.FailedAttemptCount);
        Assert.NotNull(finalContext.Evidence?.ReviewSummary);
        Assert.Contains("All spec requirements implemented and tested.", finalContext.Evidence.ReviewSummary);
        Assert.Contains("Warnings (1)", finalContext.Evidence.ReviewSummary);
        Assert.Contains("Minor naming polish (src/Parser.cs)", finalContext.Evidence.ReviewSummary);
    }

    [Fact]
    public async Task WorkflowEngine_ReviewBlockingFinding_RetriesWithFeedbackAndApprovesOnSecondAttempt()
    {
        var store = new JsonFileWorkItemStore(_stateDir);
        var item = CreateImplementingWorkItem("WI-REV-RETRY", maxAttempts: 3);
        await store.SaveAsync(item);

        var codingAgent = new RecordingCodingAgent(["src/Parser.cs"]);
        var reviewAgent = new ScriptedReviewAgent(
        [
            new ReviewResult(
                Succeeded: true,
                Summary: "Found fake stub implementation.",
                Findings:
                [
                    new ReviewFinding(
                        ReviewSeverity.Blocking,
                        "Fake stub detected",
                        "Parse() returns a hardcoded placeholder string instead of parsing .slnx XML.",
                        "src/Parser.cs"),
                    new ReviewFinding(
                        ReviewSeverity.Warning,
                        "Doc comment",
                        "Add XML doc comment on public class.",
                        "src/Parser.cs")
                ]),
            new ReviewResult(
                Succeeded: true,
                Summary: "Real .slnx XML parser and tests verified.",
                Findings: [])
        ]);

        var engine = new WorkflowEngine(store, codingAgent, new SimulatedBuildVerifier([]), reviewAgent);
        var finalContext = await engine.RunAutonomousLoopAsync(item.Id);

        Assert.Equal(WorkItemState.AwaitingAcceptance, finalContext.State);
        Assert.Equal(1, finalContext.FailedAttemptCount);
        Assert.Equal(2, codingAgent.Requests.Count);
        Assert.Null(codingAgent.Requests[0].PreviousFailureSummary);
        Assert.NotNull(codingAgent.Requests[1].PreviousFailureSummary);
        Assert.Contains("Fake stub detected", codingAgent.Requests[1].PreviousFailureSummary);
        Assert.Contains("src/Parser.cs", codingAgent.Requests[1].PreviousFailureSummary);
        Assert.Contains("Real .slnx XML parser and tests verified.", finalContext.Evidence?.ReviewSummary);
    }

    [Fact]
    public async Task WorkflowEngine_ReviewRejectsUntilMaxAttempts_EscalatesToHuman()
    {
        var store = new JsonFileWorkItemStore(_stateDir);
        var item = CreateImplementingWorkItem("WI-REV-ESC", maxAttempts: 2);
        await store.SaveAsync(item);

        var alwaysReject = new StubReviewAgent(new ReviewResult(
            Succeeded: true,
            Summary: "Still missing tests.",
            Findings:
            [
                new ReviewFinding(ReviewSeverity.Blocking, "Trivial test", "UnitTest1.Test1 has no assertions.", "tests/UnitTest1.cs")
            ]));

        var engine = new WorkflowEngine(store, new StubCodingAgent(), new SimulatedBuildVerifier([]), alwaysReject);
        var escalated = await engine.RunAutonomousLoopAsync(item.Id);

        Assert.Equal(WorkItemState.EscalatedToHuman, escalated.State);
        Assert.Equal(2, escalated.FailedAttemptCount);
        Assert.Contains("Trivial test", escalated.LastFailureReason);
        Assert.Null(escalated.Evidence);
    }

    [Fact]
    public async Task WorkflowEngine_WithoutReviewAgent_MaintainsDirectVerifyingToAwaitingAcceptanceCompatibility()
    {
        var store = new JsonFileWorkItemStore(_stateDir);
        var item = CreateImplementingWorkItem("WI-REV-COMPAT", maxAttempts: 2);
        await store.SaveAsync(item);

        var engine = new WorkflowEngine(store, new StubCodingAgent(), new SimulatedBuildVerifier([]), reviewAgent: null);
        var completed = await engine.RunAutonomousLoopAsync(item.Id);

        Assert.Equal(WorkItemState.AwaitingAcceptance, completed.State);
        Assert.Null(completed.Evidence?.ReviewSummary);
        Assert.DoesNotContain(completed.TransitionHistory, t => t.To == WorkItemState.Reviewing);
    }

    [Fact]
    public async Task NativeReviewAgent_UsesStrictlyReadOnlyTools_InjectsDocs_AndParsesFencedFindings()
    {
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "docs", "specs"));
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "docs", "adr"));
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "src"));
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "docs", "specs", "wi-rev.md"), "# Spec\nParse .slnx XML.");
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "docs", "adr", "009.md"), "# ADR\nNo external libs.");
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "docs", "CODING-STANDARDS.md"), "# Standards\nS3776 <= 15.");
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "src", "Stub.cs"), "public class Stub { public string Run() => \"TODO\"; }");

        IReadOnlyList<string>? observedToolNames = null;
        string? observedPrompt = null;

        var fakeClient = new ScriptedFakeChatClient(
        [
            (messages, options, _) =>
            {
                observedToolNames = options?.Tools?.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                observedPrompt = string.Join("\n", messages.Select(m => m.Text));
                var readCall = new FunctionCallContent(
                    "rev-read-1",
                    "read_file",
                    new Dictionary<string, object?> { ["relativePath"] = "src/Stub.cs" });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [readCall])));
            },
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                """
                ```json
                {
                  "summary": "Stub detected in src/Stub.cs.",
                  "findings": [
                    {
                      "severity": "blocking",
                      "title": "Placeholder implementation",
                      "description": "Stub.Run() returns hardcoded TODO instead of parsing .slnx.",
                      "file_path": "src/Stub.cs"
                    },
                    {
                      "severity": "warning",
                      "title": "Formatting",
                      "description": "Consider sealed class.",
                      "file_path": "src/Stub.cs"
                    }
                  ]
                }
                ```
                """)))
        ]);

        var item = CreateImplementingWorkItem("WI-REV-NATIVE", specPath: "docs/specs/wi-rev.md", adrPath: "docs/adr/009.md");
        var agent = new NativeReviewAgent(fakeClient, new SafePathGuard(_workspaceRoot));

        var result = await agent.ReviewAsync(new ReviewRequest(
            Context: item,
            AttemptNumber: 1,
            VerificationEvidence: CreateCompleteEvidence(),
            ModifiedFiles: ["src/Stub.cs"]));

        Assert.Equal(["list_files", "read_file"], observedToolNames);
        Assert.NotNull(observedPrompt);
        Assert.Contains("Parse .slnx XML.", observedPrompt);
        Assert.Contains("No external libs.", observedPrompt);
        Assert.Contains("S3776 <= 15.", observedPrompt);
        Assert.Contains("src/Stub.cs", observedPrompt);

        Assert.True(result.Succeeded);
        Assert.True(result.HasBlockingFindings);
        Assert.False(result.IsApproved);
        Assert.Equal(2, result.Findings.Count);
        Assert.Equal(ReviewSeverity.Blocking, result.Findings[0].Severity);
        Assert.Equal("src/Stub.cs", result.Findings[0].FilePath);
        Assert.Equal(ReviewSeverity.Warning, result.Findings[1].Severity);
    }

    [Fact]
    public async Task NativeReviewAgent_SpecOnlyWorkItemIsGroundedWithoutRequiringAnAdr()
    {
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "docs"));
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "docs", "spec.md"), "# Required Spec\nAcceptance criteria.");
        string? capturedInstructions = null;
        string? capturedPrompt = null;
        var client = new ScriptedFakeChatClient(
        [
            (messages, options, _) =>
            {
                capturedInstructions = options?.Instructions;
                capturedPrompt = string.Join("\n", messages.Select(static message => message.Text));
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    """{ "summary": "Clean", "findings": [] }""")));
            }
        ]);
        var item = CreateImplementingWorkItem("WI-REV-SPEC-ONLY", specPath: "docs/spec.md", adrPath: null);
        var result = await new NativeReviewAgent(client, new SafePathGuard(_workspaceRoot))
            .ReviewAsync(new ReviewRequest(item, 1, CreateCompleteEvidence()));

        Assert.True(result.IsApproved);
        Assert.NotNull(capturedInstructions);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("Spec, EVERY architectural decision in the ADR when present", capturedInstructions);
        Assert.Contains("Required Spec", capturedPrompt);
        Assert.DoesNotContain("=== ADR", capturedPrompt);
        Assert.Contains("Spec, and ADR when present", capturedPrompt);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("{ \"summary\": \"Missing findings array\" }")]
    [InlineData("{ \"summary\": \"Bad severity\", \"findings\": [{ \"severity\": \"critical\", \"title\": \"Oops\", \"description\": \"Invalid\" }] }")]
    public async Task NativeReviewAgent_MalformedOrInvalidPayload_FailsClosedSafely(string payload)
    {
        var fakeClient = new ScriptedFakeChatClient(
        [
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, payload)))
        ]);

        var item = CreateImplementingWorkItem("WI-REV-BADJSON");
        var agent = new NativeReviewAgent(fakeClient, new SafePathGuard(_workspaceRoot));

        var result = await agent.ReviewAsync(new ReviewRequest(item, 1, CreateCompleteEvidence()));

        Assert.False(result.Succeeded);
        Assert.False(result.IsApproved);
        Assert.Equal(AgentStopReason.Failed, result.StopReason);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public async Task CliConsoleRenderer_RendersReviewSummary_InBothAnsiAndPlainModes_WithBracketsEscaped()
    {
        var item = CreateImplementingWorkItem("WI-REV-RENDER");
        item.BeginVerification();
        item.BeginReview(CreateCompleteEvidence());
        item.RecordReviewApproved("Approved [Spec/ADR] | Warnings (1): Check [Parser] edge case.");

        // 1. ANSI Spectre.Console mode (must not throw markup parse error on [brackets])
        using var ansiOut = new StringWriter();
        using var ansiErr = new StringWriter();
        var ansiConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(ansiOut)
        });
        ansiConsole.Profile.Width = 140;

        var ansiRenderer = new CliConsoleRenderer(ansiOut, ansiErr, ansiConsole);
        await ansiRenderer.WriteRunSummaryAsync(item, useStub: false);
        await ansiRenderer.WriteStatusAsync(item);

        var ansiRendered = ansiOut.ToString();
        Assert.Contains("ReviewSummary", ansiRendered);
        Assert.Contains("Approved [Spec/ADR]", ansiRendered);
        Assert.Contains("Check [Parser] edge case.", ansiRendered);

        // 2. Plain-text mode
        using var plainOut = new StringWriter();
        using var plainErr = new StringWriter();
        var plainRenderer = new CliConsoleRenderer(plainOut, plainErr);
        await plainRenderer.WriteRunSummaryAsync(item, useStub: false);
        await plainRenderer.WriteStatusAsync(item);

        var plainRendered = plainOut.ToString();
        Assert.Contains("ReviewSummary: Approved [Spec/ADR]", plainRendered);
        Assert.Contains("ReviewSummary:  Approved [Spec/ADR]", plainRendered);
    }

    [Fact]
    public async Task Cli_Run_RoutesCodingAndReviewToDistinctProvidersModels_AndDisposesBothClients()
    {
        CreateMinimalPassingDotNetProject(_workspaceRoot);
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "spec.md"), "# Spec\nKeep tests green.");
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "adr.md"), "# ADR\nSimple project.");

        var env = new Dictionary<string, string?>
        {
            [LlmProviderOptions.ProviderEnvVar] = "openai-compatible",
            [LlmProviderOptions.EndpointEnvVar] = "http://localhost:11434/v1",
            [LlmProviderOptions.ModelEnvVar] = "qwen-coder-32b",
            ["EXAMEN_REVIEW_LLM_PROVIDER"] = "openai",
            ["EXAMEN_REVIEW_LLM_API_KEY"] = "sk-review-test",
            ["EXAMEN_REVIEW_LLM_MODEL"] = "gpt-5-reviewer"
        };

        var createdClients = new List<(LlmProviderOptions Options, TrackingDisposableChatClient Client)>();
        var app = TestCliApp.Create(
            getEnvironmentVariable: key => env.TryGetValue(key, out var val) ? val : null,
            chatClientFactory: options =>
            {
                var responseText = options.Role == ExamenAgentRole.Review
                    ? """{"summary":"Reviewed cleanly by separate reviewer model.","findings":[{"severity":"warning","title":"Style","description":"Nice job."}]}"""
                    : "Coding pass completed cleanly.";

                var client = new TrackingDisposableChatClient(responseText);
                createdClients.Add((options, client));
                return client;
            });

        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-MULTI-REV", "--title", "Multi-model coding+review", "--spec", "spec.md", "--adr", "adr.md")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-MULTI-REV")).ExitCode);

        var runResult = await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-MULTI-REV", "--no-worktree");

        Assert.Equal(CliExitCodes.Success, runResult.ExitCode);
        Assert.Equal(2, createdClients.Count);
        Assert.Equal(ExamenAgentRole.Coding, createdClients[0].Options.Role);
        Assert.Equal("openai-compatible", createdClients[0].Options.Provider);
        Assert.Equal("qwen-coder-32b", createdClients[0].Options.Model);
        Assert.Equal(ExamenAgentRole.Review, createdClients[1].Options.Role);
        Assert.Equal("openai", createdClients[1].Options.Provider);
        Assert.Equal("gpt-5-reviewer", createdClients[1].Options.Model);
        Assert.True(createdClients[0].Client.IsDisposed);
        Assert.True(createdClients[1].Client.IsDisposed);

        Assert.Contains("State:    AwaitingAcceptance", runResult.Stdout);
        Assert.Contains("ReviewSummary: Reviewed cleanly by separate reviewer model.", runResult.Stdout);
    }

    [Fact]
    public async Task Cli_Run_WithSkipReviewFlag_BypassesReviewRoleAndReviewState()
    {
        CreateMinimalPassingDotNetProject(_workspaceRoot);
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "spec.md"), "# Spec\nSkip review test.");
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "adr.md"), "# ADR\nSkip review test.");

        var env = new Dictionary<string, string?>
        {
            [LlmProviderOptions.ProviderEnvVar] = "openai",
            [LlmProviderOptions.ApiKeyEnvVar] = "sk-coding-only",
            [LlmProviderOptions.ModelEnvVar] = "gpt-5-mini",
            // Intentionally invalid review config to prove --skip-review does not resolve Review role
            ["EXAMEN_REVIEW_LLM_PROVIDER"] = "openai",
            ["EXAMEN_REVIEW_LLM_API_MODE"] = "invalid-mode-should-not-be-read"
        };

        var createdRoles = new List<ExamenAgentRole>();
        var app = TestCliApp.Create(
            getEnvironmentVariable: key => env.TryGetValue(key, out var val) ? val : null,
            chatClientFactory: options =>
            {
                createdRoles.Add(options.Role);
                return new TrackingDisposableChatClient("Coding complete.");
            });

        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-SKIP-REV", "--title", "Skip review", "--spec", "spec.md", "--adr", "adr.md")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-SKIP-REV")).ExitCode);

        var runResult = await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-SKIP-REV", "--skip-review", "--no-worktree");

        Assert.Equal(CliExitCodes.Success, runResult.ExitCode);
        Assert.Equal([ExamenAgentRole.Coding], createdRoles);
        Assert.Contains("State:    AwaitingAcceptance", runResult.Stdout);
        Assert.DoesNotContain("ReviewSummary:", runResult.Stdout);
    }

    private static WorkItemContext CreateImplementingWorkItem(
        string id,
        int maxAttempts = 3,
        string specPath = "docs/specs/spec.md",
        string? adrPath = "docs/adr/009.md")
    {
        var item = WorkItemContext.Create(id, $"Title for {id}", maxAttempts);
        item.SubmitForSpecApproval(specPath, adrPath);
        item.ApproveSpec();
        return item;
    }

    private static AcceptanceEvidence CreateCompleteEvidence() =>
        new(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: "Deterministic verification succeeded for 1 target(s): dotnet:.",
            ExecutionOutput: "[build] SUCCEEDED; [test] SUCCEEDED",
            CollectedAtUtc: DateTimeOffset.UtcNow);

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeCliAsync(
        ExamenCliApp app,
        params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await app.RunAsync(args, stdout, stderr);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static void CreateMinimalPassingDotNetProject(string projectDir)
    {
        Directory.CreateDirectory(projectDir);

        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
              </ItemGroup>
              <ItemGroup>
                <Using Include="Xunit" />
              </ItemGroup>
            </Project>
            """;

        const string testCode = """
            public sealed class SmokeTests
            {
                [Fact]
                public void Sanity_Passes() => Assert.True(true);
            }
            """;

        File.WriteAllText(Path.Combine(projectDir, "SampleApp.csproj"), csproj);
        File.WriteAllText(Path.Combine(projectDir, "SmokeTests.cs"), testCode);
    }

    private sealed class RecordingCodingAgent(IReadOnlyList<string> modifiedFiles) : ICodingAgent
    {
        public List<AgentExecutionRequest> Requests { get; } = [];

        public Task<AgentExecutionResult> ExecuteAsync(
            AgentExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AgentExecutionResult(
                Succeeded: true,
                StopReason: AgentStopReason.Completed,
                Summary: $"Attempt {request.AttemptNumber} completed.",
                ModifiedFiles: modifiedFiles,
                IterationsUsed: 1));
        }
    }

    private sealed class ScriptedReviewAgent(IEnumerable<ReviewResult> scriptedResults) : IReviewAgent
    {
        private readonly Queue<ReviewResult> _results = new(scriptedResults);

        public Task<ReviewResult> ReviewAsync(
            ReviewRequest request,
            CancellationToken cancellationToken = default)
        {
            if (_results.Count == 0)
            {
                throw new InvalidOperationException("No scripted review result remaining.");
            }

            return Task.FromResult(_results.Dequeue());
        }
    }

    private sealed class ScriptedFakeChatClient(
        IEnumerable<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>> turns) : IChatClient
    {
        private readonly Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>> _turns = new(turns);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (_turns.Count == 0)
            {
                throw new InvalidOperationException("No scripted LLM turn remaining.");
            }

            return _turns.Dequeue()(messages, options, cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class TrackingDisposableChatClient(string responseText) : IChatClient
    {
        public bool IsDisposed { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseText)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => IsDisposed = true;
    }
}
