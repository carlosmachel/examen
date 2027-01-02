using Examen.Agents.Providers;
using Examen.Cli;
using Examen.Core.Domain;
using Examen.Infrastructure.Persistence;
using Microsoft.Extensions.AI;

namespace Examen.Tests;

public sealed class ExamenCliGrillTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceRoot;
    private readonly string _stateDir;

    public ExamenCliGrillTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-cli-grill-tests-{Guid.NewGuid():N}");
        _workspaceRoot = Path.Combine(_tempRoot, "repo-target");
        _stateDir = Path.Combine(_tempRoot, "examen-state");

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
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public async Task Grill_WithStub_CompletesFullAdr001Lifecycle_GrillApproveRunAccept()
    {
        CreateMinimalDotNetTestProject(_workspaceRoot);
        var app = TestCliApp.Create();

        // 1. Interactive grill --stub (1 round of questions -> human answers -> ReadyToDraft)
        var (grillCode, grillOut, grillErr) = await InvokeAsync(
            app,
            stdinText: "Only project-to-project refs; deterministic alphabetical output.\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-R2M-01",
            "--title", "Repo2Mermaid MVP",
            "--idea", "Generate Mermaid dependency graph from .slnx and .csproj.",
            "--target", "dotnet:.:cli",
            "--actor", "carlos",
            "--stub");

        Assert.Equal(CliExitCodes.Success, grillCode);
        Assert.Equal(string.Empty, grillErr);
        Assert.Contains("Grill Round 1/8", grillOut);
        Assert.Contains("AwaitingSpecApproval", grillOut);
        Assert.Contains("approve-spec", grillOut);

        // Verify Spec and ADR were written in workspace at default paths
        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "wi-r2m-01.md");
        var adrPath = Path.Combine(_workspaceRoot, "docs", "adr", "wi-r2m-01.md");
        Assert.True(File.Exists(specPath));
        Assert.True(File.Exists(adrPath));
        Assert.Contains("Only project-to-project refs", await File.ReadAllTextAsync(specPath));
        Assert.Contains("Repo2Mermaid MVP", await File.ReadAllTextAsync(adrPath));

        // Verify WorkItemContext persisted in Control Plane (--state-dir)
        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var loaded = await store.LoadAsync("WI-R2M-01");
        Assert.NotNull(loaded);
        Assert.Equal(WorkItemState.AwaitingSpecApproval, loaded.State);
        Assert.Equal("docs/specs/wi-r2m-01.md", loaded.SpecPath);
        Assert.Equal("docs/adr/wi-r2m-01.md", loaded.AdrPath);

        // 2. approve-spec -> run --stub -> accept (complete ADR-001 lifecycle!)
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app, null, "approve-spec", "--state-dir", _stateDir, "--id", "WI-R2M-01", "--actor", "carlos")).ExitCode);

        var (runCode, runOut, runErr) = await InvokeAsync(
            app, null, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-R2M-01", "--stub", "--no-worktree");
        Assert.Equal(CliExitCodes.Success, runCode);
        Assert.Equal(string.Empty, runErr);
        Assert.Contains("State:    AwaitingAcceptance", runOut);

        var (acceptCode, acceptOut, acceptErr) = await InvokeAsync(
            app, null, "accept", "--state-dir", _stateDir, "--id", "WI-R2M-01", "--actor", "carlos");
        Assert.Equal(CliExitCodes.Success, acceptCode);
        Assert.Equal(string.Empty, acceptErr);
        Assert.Contains("Final state: 'Accepted'", acceptOut);
    }

    [Fact]
    public async Task Grill_WithFakeChatClient_WiresNativeGrillAgent_AndWritesArtifacts()
    {
        var env = new Dictionary<string, string?>
        {
            [AzureOpenAiOptions.EndpointEnvVar] = "https://foundry.openai.azure.com/",
            [AzureOpenAiOptions.DeploymentNameEnvVar] = "gpt-5-mini",
            [AzureOpenAiOptions.ApiKeyEnvVar] = "fake-key"
        };

        var fakeClient = new ScriptedFakeChatClient(
        [
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                """{ "status": "needs_more_info", "questions": ["Target .NET version?"] }"""))),
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                """
                {
                  "status": "ready_to_draft",
                  "questions": [],
                  "spec_markdown": "# Spec: Native Grill\n\nTargets .NET 10.",
                  "adr_markdown": "# ADR: Native Grill\n\nUse System.Xml.Linq.",
                  "summary": "Ready for HITL 1."
                }
                """)))
        ]);

        var app = TestCliApp.Create(
            getEnvironmentVariable: key => env.TryGetValue(key, out var v) ? v : null,
            chatClientFactory: _ => fakeClient);

        var (code, stdout, stderr) = await InvokeAsync(
            app,
            stdinText: ".NET 10 only.\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-NATIVE-GRILL",
            "--title", "Native Grill Wiring",
            "--idea", "Test real wiring without live API.");

        Assert.Equal(CliExitCodes.Success, code);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("Target .NET version?", stdout);
        Assert.Contains("AwaitingSpecApproval", stdout);
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "docs", "specs", "wi-native-grill.md")));
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "docs", "adr", "wi-native-grill.md")));
    }

    [Theory]
    [InlineData("/cancel\n")]
    [InlineData("")]
    public async Task Grill_CancelOrEof_WritesNoWorkspaceFilesAndNoState(string stdinInput)
    {
        var app = TestCliApp.Create();

        var (code, stdout, _) = await InvokeAsync(
            app,
            stdinText: stdinInput,
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-CANCELLED",
            "--title", "Aborted grill",
            "--idea", "Should not persist.",
            "--stub");

        Assert.Equal(CliExitCodes.Cancelled, code);
        Assert.Contains("cancelled", stdout, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(_workspaceRoot, "docs", "specs", "wi-cancelled.md")));
        Assert.False(File.Exists(Path.Combine(_workspaceRoot, "docs", "adr", "wi-cancelled.md")));
        Assert.False(File.Exists(Path.Combine(_stateDir, "work-items", "WI-CANCELLED.json")));
    }

    [Fact]
    public async Task Grill_DoneCommand_ForcesFinalizationAndWritesArtifacts()
    {
        var app = TestCliApp.Create();

        var (code, stdout, stderr) = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-DONE",
            "--title", "Quick finalize",
            "--idea", "Finalize immediately via /done.",
            "--stub");

        Assert.Equal(CliExitCodes.Success, code);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("AwaitingSpecApproval", stdout);
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "docs", "specs", "wi-done.md")));
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "docs", "adr", "wi-done.md")));
    }

    [Fact]
    public async Task Grill_NoAdr_WritesOnlySpecAndRejectsAdrOptionCombination()
    {
        var app = TestCliApp.Create();
        var (code, output, error) = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-NO-ADR",
            "--title", "Spec only",
            "--idea", "Create a tactical feature.",
            "--no-adr",
            "--stub");

        Assert.Equal(CliExitCodes.Success, code);
        Assert.Equal(string.Empty, error);
        Assert.Contains("ADR:      (none)", output);
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "docs", "specs", "wi-no-adr.md")));
        Assert.False(File.Exists(Path.Combine(_workspaceRoot, "docs", "adr", "wi-no-adr.md")));
        var item = await new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items")).LoadAsync("WI-NO-ADR");
        Assert.Null(item!.AdrPath);

        var conflict = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-CONFLICT",
            "--title", "Invalid options",
            "--idea", "Invalid option combination.",
            "--no-adr",
            "--adr", "docs/adr/wi-conflict.md",
            "--stub");
        Assert.Equal(CliExitCodes.UsageError, conflict.ExitCode);
        Assert.Contains("[USAGE ERROR]", conflict.Stderr);
        Assert.False(File.Exists(Path.Combine(_workspaceRoot, "docs", "specs", "wi-conflict.md")));
    }

    [Fact]
    public async Task ReviseSpec_SpecOnlyItem_UpdatesOnlySpec()
    {
        var app = TestCliApp.Create();
        var init = await InvokeAsync(
            app,
            null,
            "init",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-REV-SPEC-ONLY",
            "--title", "Spec-only revision",
            "--spec", "docs/specs/spec-only.md");
        Assert.Equal(CliExitCodes.Success, init.ExitCode);

        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "spec-only.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        await File.WriteAllTextAsync(specPath, "# Original Spec\n");

        var revised = await InvokeAsync(
            app,
            stdinText: "Focus on the documented acceptance criteria.\n",
            "revise-spec",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-REV-SPEC-ONLY",
            "--feedback", "Clarify the required behavior.",
            "--stub");

        Assert.Equal(CliExitCodes.Success, revised.ExitCode);
        Assert.Contains("ADR:      (none)", revised.Stdout);
        Assert.Contains("Clarify the required behavior.", await File.ReadAllTextAsync(specPath));
        Assert.False(File.Exists(Path.Combine(_workspaceRoot, "docs", "adr", "spec-only.md")));
        var item = await new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items")).LoadAsync("WI-REV-SPEC-ONLY");
        Assert.Null(item!.AdrPath);
        Assert.Equal(WorkItemState.AwaitingSpecApproval, item.State);
    }

    [Fact]
    public async Task Grill_MaxRoundsReached_TriggersForceFinalizeAutomaticallyOnFinalRound()
    {
        var env = new Dictionary<string, string?>
        {
            [AzureOpenAiOptions.EndpointEnvVar] = "https://foundry.openai.azure.com/",
            [AzureOpenAiOptions.DeploymentNameEnvVar] = "gpt-5-mini",
            [AzureOpenAiOptions.ApiKeyEnvVar] = "fake-key"
        };

        var capturedPrompts = new List<string>();
        var fakeClient = new ScriptedFakeChatClient(
        [
            (messages, _, _) =>
            {
                capturedPrompts.Add(string.Join("\n", messages.Select(m => m.Text)));
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    """{ "status": "needs_more_info", "questions": ["Any performance constraints?"] }""")));
            },
            (messages, _, _) =>
            {
                capturedPrompts.Add(string.Join("\n", messages.Select(m => m.Text)));
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    """
                    {
                      "status": "ready_to_draft",
                      "questions": [],
                      "spec_markdown": "# Spec: MaxRounds\n\nSub-second execution.",
                      "adr_markdown": "# ADR: MaxRounds\n\nStream XML parsing.",
                      "summary": "Finalized automatically at max rounds."
                    }
                    """)));
            }
        ]);

        var app = TestCliApp.Create(
            getEnvironmentVariable: key => env.TryGetValue(key, out var v) ? v : null,
            chatClientFactory: _ => fakeClient);

        var (code, stdout, stderr) = await InvokeAsync(
            app,
            stdinText: "Must run in under 1 second.\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-MAX-ROUNDS",
            "--title", "Max Rounds Auto Finalize",
            "--idea", "Verify ForceFinalize at max-rounds.",
            "--max-rounds", "2");

        Assert.Equal(CliExitCodes.Success, code);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("AwaitingSpecApproval", stdout);
        Assert.Equal(2, capturedPrompts.Count);
        Assert.Contains("ForceFinalize: false", capturedPrompts[0]);
        Assert.Contains("ForceFinalize: true", capturedPrompts[1]);
        Assert.Contains("Round: 2/2", capturedPrompts[1]);
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "docs", "specs", "wi-max-rounds.md")));
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "docs", "adr", "wi-max-rounds.md")));
    }

    [Fact]
    public async Task Grill_RefusesToOverwriteExistingSpecOrAdrWithoutForce_AndAllowsWithForce()
    {
        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "existing.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        await File.WriteAllTextAsync(specPath, "original spec");

        var app = TestCliApp.Create();

        var withoutForce = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-OVERWRITE",
            "--title", "Overwrite guard",
            "--idea", "Should block overwrite.",
            "--spec", "docs/specs/existing.md",
            "--adr", "docs/adr/new-adr.md",
            "--stub");

        Assert.Equal(CliExitCodes.DomainStateError, withoutForce.ExitCode);
        Assert.Contains("--force", withoutForce.Stderr);
        Assert.Equal("original spec", await File.ReadAllTextAsync(specPath));
        Assert.False(File.Exists(Path.Combine(_stateDir, "work-items", "WI-OVERWRITE.json")));

        var withForce = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-OVERWRITE",
            "--title", "Overwrite allowed",
            "--idea", "Overwrite explicitly authorized.",
            "--spec", "docs/specs/existing.md",
            "--adr", "docs/adr/new-adr.md",
            "--force",
            "--stub");

        Assert.Equal(CliExitCodes.Success, withForce.ExitCode);
        Assert.Contains("Overwrite allowed", await File.ReadAllTextAsync(specPath));
    }

    [Fact]
    public async Task Grill_RejectsControlDataPlaneViolation_DuplicateId_AndMissingAzureEnvVars()
    {
        var app = TestCliApp.Create(getEnvironmentVariable: _ => null);

        // 1. Control/Data Plane violation
        var overlap = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", Path.Combine(_workspaceRoot, ".examen"),
            "--id", "WI-OVERLAP",
            "--title", "Overlap",
            "--idea", "Invalid planes",
            "--stub");
        Assert.Equal(CliExitCodes.PlaneOrPathViolation, overlap.ExitCode);

        // 2. Missing Azure env vars without --stub
        var missingEnv = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-NO-ENV",
            "--title", "No env",
            "--idea", "Missing credentials");
        Assert.Equal(CliExitCodes.ConfigurationError, missingEnv.ExitCode);
        Assert.Contains(AzureOpenAiOptions.EndpointEnvVar, missingEnv.Stderr);

        // 3. Duplicate ID
        var first = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-DUP-GRILL",
            "--title", "First",
            "--idea", "First idea",
            "--stub");
        Assert.Equal(CliExitCodes.Success, first.ExitCode);

        var duplicate = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-DUP-GRILL",
            "--title", "Second",
            "--idea", "Second idea",
            "--force",
            "--stub");
        Assert.Equal(CliExitCodes.DomainStateError, duplicate.ExitCode);
        Assert.Contains("already exists", duplicate.Stderr);
    }

    [Fact]
    public async Task ReviseSpec_WithStub_TransitionsThroughDraftBackToAwaitingSpecApproval_AndUpdatesFilesAtomically()
    {
        var app = TestCliApp.Create();

        var grill = await InvokeAsync(
            app,
            stdinText: "Initial scope.\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-REV-01",
            "--title", "Repo2Mermaid Revision",
            "--idea", "Gerar grafo Mermaid de projetos .NET.",
            "--actor", "carlos",
            "--stub");

        Assert.Equal(CliExitCodes.Success, grill.ExitCode);

        var (revCode, revOut, revErr) = await InvokeAsync(
            app,
            stdinText: "Usar XDocument para ler .slnx XML.\n",
            "revise-spec",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-REV-01",
            "--feedback", "O arquivo .slnx e XML, nao .sln texto.",
            "--actor", "carlos",
            "--stub");

        Assert.Equal(CliExitCodes.Success, revCode);
        Assert.Equal(string.Empty, revErr);
        Assert.Contains("Spec revision completed", revOut);
        Assert.Contains("AwaitingSpecApproval", revOut);

        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "wi-rev-01.md");
        var adrPath = Path.Combine(_workspaceRoot, "docs", "adr", "wi-rev-01.md");
        var updatedSpec = await File.ReadAllTextAsync(specPath);
        var updatedAdr = await File.ReadAllTextAsync(adrPath);

        Assert.Contains("O arquivo .slnx e XML, nao .sln texto.", updatedSpec);
        Assert.Contains("Usar XDocument para ler .slnx XML.", updatedSpec);
        Assert.Contains("O arquivo .slnx e XML, nao .sln texto.", updatedAdr);
        Assert.Empty(Directory.GetFiles(_workspaceRoot, "*.tmp", SearchOption.AllDirectories));

        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var loaded = await store.LoadAsync("WI-REV-01");
        Assert.NotNull(loaded);
        Assert.Equal(WorkItemState.AwaitingSpecApproval, loaded.State);

        var transitions = loaded.TransitionHistory.Select(t => (t.From, t.To)).ToArray();
        Assert.Equal(
            [
                (WorkItemState.Draft, WorkItemState.AwaitingSpecApproval),
                (WorkItemState.AwaitingSpecApproval, WorkItemState.Draft),
                (WorkItemState.Draft, WorkItemState.AwaitingSpecApproval)
            ],
            transitions);
    }

    [Fact]
    public async Task ReviseSpec_Cancel_PreservesOriginalWorkspaceFilesAndState()
    {
        var app = TestCliApp.Create();

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-REV-CANCEL",
            "--title", "Cancel Revision",
            "--idea", "Original idea.",
            "--stub")).ExitCode);

        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "wi-rev-cancel.md");
        var adrPath = Path.Combine(_workspaceRoot, "docs", "adr", "wi-rev-cancel.md");
        var originalSpec = await File.ReadAllTextAsync(specPath);
        var originalAdr = await File.ReadAllTextAsync(adrPath);

        var (code, stdout, _) = await InvokeAsync(
            app,
            stdinText: "/cancel\n",
            "revise-spec",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-REV-CANCEL",
            "--feedback", "Should be cancelled",
            "--stub");

        Assert.Equal(CliExitCodes.Cancelled, code);
        Assert.Contains("cancelled", stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(originalSpec, await File.ReadAllTextAsync(specPath));
        Assert.Equal(originalAdr, await File.ReadAllTextAsync(adrPath));

        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var loaded = await store.LoadAsync("WI-REV-CANCEL");
        Assert.NotNull(loaded);
        Assert.Equal(WorkItemState.AwaitingSpecApproval, loaded.State);
        Assert.Single(loaded.TransitionHistory);
    }

    [Fact]
    public async Task ReviseSpec_RejectsInvalidState_ControlDataPlaneOverlap_AndPathTraversalSpecPath()
    {
        var app = TestCliApp.Create();

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app,
            stdinText: "/done\n",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-REV-STATE",
            "--title", "State Check",
            "--idea", "Idea",
            "--stub")).ExitCode);

        // 1. Control/Data Plane overlap rejected
        var overlap = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "revise-spec",
            "--workspace", _workspaceRoot,
            "--state-dir", Path.Combine(_workspaceRoot, ".state"),
            "--id", "WI-REV-STATE",
            "--feedback", "Feedback",
            "--stub");
        Assert.Equal(CliExitCodes.PlaneOrPathViolation, overlap.ExitCode);

        // 2. Non-AwaitingSpecApproval state rejected with DomainStateError
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app, null, "approve-spec", "--state-dir", _stateDir, "--id", "WI-REV-STATE")).ExitCode);

        var wrongState = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "revise-spec",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-REV-STATE",
            "--feedback", "Too late",
            "--stub");
        Assert.Equal(CliExitCodes.DomainStateError, wrongState.ExitCode);
        Assert.Contains("AwaitingSpecApproval", wrongState.Stderr);

        // 3. Traversal SpecPath in persisted state blocked by SafePathGuard
        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var tampered = WorkItemContext.Create("WI-REV-TRAVERSAL", "Tampered spec path");
        tampered.SubmitForSpecApproval("../escape.md", "docs/adr/ok.md");
        await store.SaveAsync(tampered);

        var traversal = await InvokeAsync(
            app,
            stdinText: "/done\n",
            "revise-spec",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-REV-TRAVERSAL",
            "--feedback", "Fix",
            "--stub");
        Assert.Equal(CliExitCodes.PlaneOrPathViolation, traversal.ExitCode);
    }

    [Fact]
    public async Task CliProgressIndicator_WritesPeriodicallyToStderr_AndStopsCleanlyAfterDispose()
    {
        using var stderr = new StringWriter();

        await using (CliProgressIndicator.Start(stderr, "Waiting for model...", TimeSpan.FromMilliseconds(35)))
        {
            await Task.Delay(140);
        }

        var snapshotAfterDispose = stderr.ToString();
        Assert.Contains("[progress] Waiting for model...", snapshotAfterDispose);

        await Task.Delay(120);
        Assert.Equal(snapshotAfterDispose, stderr.ToString());
    }

    [Fact]
    public async Task Cli_GrillWithDelayedFakeChatClient_EmitsProgressToStderrOnly()
    {
        var env = new Dictionary<string, string?>
        {
            [AzureOpenAiOptions.EndpointEnvVar] = "https://foundry.openai.azure.com/",
            [AzureOpenAiOptions.DeploymentNameEnvVar] = "gpt-5-mini",
            [AzureOpenAiOptions.ApiKeyEnvVar] = "fake-key"
        };

        var delayedClient = new ScriptedFakeChatClient(
        [
            async (_, _, ct) =>
            {
                await Task.Delay(130, ct);
                return new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    """
                    {
                      "status": "ready_to_draft",
                      "questions": [],
                      "spec_markdown": "# Spec: Progress\n\nOK.",
                      "adr_markdown": "# ADR: Progress\n\nOK.",
                      "summary": "Done."
                    }
                    """));
            }
        ]);

        var app = TestCliApp.Create(
            getEnvironmentVariable: key => env.TryGetValue(key, out var v) ? v : null,
            chatClientFactory: _ => delayedClient,
            progressInterval: TimeSpan.FromMilliseconds(35));

        var (code, stdout, stderr) = await InvokeAsync(
            app,
            stdinText: "",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-PROGRESS",
            "--title", "Progress UX",
            "--idea", "Verify stderr progress heartbeat.");

        Assert.Equal(CliExitCodes.Success, code);
        Assert.Contains("[progress] ", stderr);
        Assert.True(
            stderr.Contains("Waiting for model...", StringComparison.Ordinal)
            || stderr.Contains("Thinking (round 1/8, turn 1/8 |", StringComparison.Ordinal),
            $"Expected stderr progress status update, got: '{stderr}'");
        Assert.DoesNotContain("[progress]", stdout);
        Assert.DoesNotContain("\u001b[", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliProgressIndicator_UpdatesLiveStatusViaIProgress_OnStderrOnly()
    {
        using var stderr = new StringWriter();

        await using (var indicator = CliProgressIndicator.Start(stderr, "Waiting for model...", TimeSpan.FromMilliseconds(35)))
        {
            ((IProgress<string>)indicator).Report("Reading docs/specs/wi-r2m-01.md...");
            await Task.Delay(120);
        }

        var output = stderr.ToString();
        Assert.Contains("[progress] Reading docs/specs/wi-r2m-01.md...", output);
        Assert.DoesNotContain("\u001b[", output, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        ExamenCliApp app,
        string? stdinText,
        params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var stdin = stdinText is not null ? new StringReader(stdinText) : null;
        var exitCode = await app.RunAsync(args, stdout, stderr, stdin);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static void CreateMinimalDotNetTestProject(string projectDir)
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
            namespace GrillTarget.Tests;

            public sealed class SmokeTests
            {
                [Fact]
                public void Passes() => Assert.True(true);
            }
            """;

        File.WriteAllText(Path.Combine(projectDir, "GrillTarget.Tests.csproj"), csproj);
        File.WriteAllText(Path.Combine(projectDir, "SmokeTests.cs"), testCode);
    }

    private sealed class ScriptedFakeChatClient : IChatClient
    {
        private readonly Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>> _handlers;

        public ScriptedFakeChatClient(
            IEnumerable<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>> handlers)
        {
            _handlers = new Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>>(handlers);
        }

        public ChatClientMetadata Metadata { get; } = new("CliGrillFakeChatClient");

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
