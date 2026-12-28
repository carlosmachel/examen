using Examen.Agents.Providers;
using Examen.Cli;
using Examen.Core.Domain;
using Examen.Infrastructure.Persistence;
using Examen.Orchestrator.Application;
using Microsoft.Extensions.AI;
using Spectre.Console;

namespace Examen.Tests;

public sealed class ExamenCliTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceRoot;
    private readonly string _stateDir;

    public ExamenCliTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-cli-tests-{Guid.NewGuid():N}");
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
    public async Task Cli_RejectsStateDirEqualOrInsideWorkspace_AndWorkspaceInsideStateDir()
    {
        var app = TestCliApp.Create();

        // 1. Same directory
        var (codeEqual, _, errEqual) = await InvokeAsync(
            app,
            "init", "--workspace", _workspaceRoot, "--state-dir", _workspaceRoot,
            "--id", "WI-BAD-1", "--title", "Same dir", "--spec", "docs/spec.md", "--adr", "docs/adr.md");

        Assert.Equal(CliExitCodes.PlaneOrPathViolation, codeEqual);
        Assert.Contains("Control Plane", errEqual);

        // 2. State dir inside workspace
        var stateInsideWorkspace = Path.Combine(_workspaceRoot, ".examen-state");
        var (codeInside, _, errInside) = await InvokeAsync(
            app,
            "init", "--workspace", _workspaceRoot, "--state-dir", stateInsideWorkspace,
            "--id", "WI-BAD-2", "--title", "State inside workspace", "--spec", "docs/spec.md", "--adr", "docs/adr.md");

        Assert.Equal(CliExitCodes.PlaneOrPathViolation, codeInside);
        Assert.Contains("must not be inside Data Plane", errInside);

        // 3. Workspace inside state dir
        var workspaceInsideState = Path.Combine(_stateDir, "nested-repo");
        Directory.CreateDirectory(workspaceInsideState);
        var (codeParent, _, errParent) = await InvokeAsync(
            app,
            "init", "--workspace", workspaceInsideState, "--state-dir", _stateDir,
            "--id", "WI-BAD-3", "--title", "Workspace inside state", "--spec", "docs/spec.md", "--adr", "docs/adr.md");

        Assert.Equal(CliExitCodes.PlaneOrPathViolation, codeParent);
        Assert.Contains("must not be inside Control Plane", errParent);
    }

    [Fact]
    public async Task Cli_RejectsStateDirUnderIntermediateWorkspaceSymlink()
    {
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "nested"));
        var alias = Path.Combine(_tempRoot, "alias");
        try
        {
            Directory.CreateSymbolicLink(alias, _workspaceRoot);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            return;
        }
        var statePath = Path.Combine(alias, "nested");

        var (code, _, error) = await InvokeAsync(
            TestCliApp.Create(),
            "init", "--workspace", _workspaceRoot, "--state-dir", statePath,
            "--id", "WI-BYPASS", "--title", "Symlink overlap", "--spec", "docs/spec.md", "--adr", "docs/adr.md");

        Assert.Equal(CliExitCodes.PlaneOrPathViolation, code);
        Assert.Contains("must not be inside Data Plane", error);
        Assert.False(Directory.Exists(Path.Combine(statePath, "work-items")));
    }

    [Fact]
    public void ControlDataPlaneGuard_AllowsSiblingPrefixDirectories()
    {
        var siblingState = Path.Combine(_tempRoot, "repo-target-state");
        var resolved = ControlDataPlaneGuard.ValidateAndResolve(_workspaceRoot, siblingState);

        Assert.Equal(Path.GetFullPath(_workspaceRoot), resolved.WorkspaceRoot);
        Assert.Equal(Path.GetFullPath(siblingState), resolved.StateRoot);
        Assert.Equal(Path.Combine(resolved.StateRoot, "work-items"), resolved.WorkItemsDirectory);
        Assert.Equal(Path.Combine(resolved.StateRoot, "logs"), resolved.LogsDirectory);
        Assert.Equal(Path.Combine(resolved.StateRoot, "worktrees"), resolved.WorktreesDirectory);
    }

    [Fact]
    public async Task Cli_EndToEndFlow_WithStub_PersistsStateAndLogsInStateDir_AndLeavesWorkspaceClean()
    {
        CreateMinimalDotNetTestProject(_workspaceRoot);
        var app = TestCliApp.Create();

        // init (HITL 1)
        var (initCode, initOut, initErr) = await InvokeAsync(
            app,
            "init",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-CLI-01",
            "--title", "Sample target check",
            "--spec", "docs/spec.md",
            "--adr", "docs/adr/001.md",
            "--target", "dotnet:.:app");

        Assert.Equal(CliExitCodes.Success, initCode);
        Assert.Equal(string.Empty, initErr);
        Assert.Contains("AwaitingSpecApproval", initOut);

        // approve-spec
        var (approveCode, approveOut, approveErr) = await InvokeAsync(
            app,
            "approve-spec",
            "--state-dir", _stateDir,
            "--id", "WI-CLI-01",
            "--actor", "carlos");

        Assert.Equal(CliExitCodes.Success, approveCode);
        Assert.Equal(string.Empty, approveErr);
        Assert.Contains("Implementing", approveOut);

        // run --stub --no-worktree (real dotnet build + dotnet test via ProcessBuildVerifier on non-git workspace)
        var (runCode, runOut, runErr) = await InvokeAsync(
            app,
            "run",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-CLI-01",
            "--stub",
            "--no-worktree");

        Assert.Equal(CliExitCodes.Success, runCode);
        Assert.Equal(string.Empty, runErr);
        Assert.Contains("State:    AwaitingAcceptance", runOut);
        Assert.Contains("Build=True, Tests=True", runOut);

        // status
        var (statusCode, statusOut, statusErr) = await InvokeAsync(
            app,
            "status",
            "--state-dir", _stateDir,
            "--id", "WI-CLI-01");

        Assert.Equal(CliExitCodes.Success, statusCode);
        Assert.Equal(string.Empty, statusErr);
        Assert.Contains("State:    AwaitingAcceptance", statusOut);
        Assert.Contains("AcceptanceEvidence", statusOut);
        Assert.Contains(Path.Combine(_stateDir, "logs"), statusOut);

        // accept (HITL 2)
        var (acceptCode, acceptOut, acceptErr) = await InvokeAsync(
            app,
            "accept",
            "--state-dir", _stateDir,
            "--id", "WI-CLI-01",
            "--actor", "carlos");

        Assert.Equal(CliExitCodes.Success, acceptCode);
        Assert.Equal(string.Empty, acceptErr);
        Assert.Contains("Final state: 'Accepted'", acceptOut);

        // Verify Control Plane files exist in --state-dir
        var stateFile = Path.Combine(_stateDir, "work-items", "WI-CLI-01.json");
        Assert.True(File.Exists(stateFile));

        var logFiles = Directory.GetFiles(Path.Combine(_stateDir, "logs"), "*.log");
        Assert.True(logFiles.Length >= 2, $"Expected build and test log files in state-dir/logs, found {logFiles.Length}.");

        // Verify Data Plane (--workspace) has zero examen state or log artifacts
        Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, ".examen")));
        Assert.Empty(Directory.GetFiles(_workspaceRoot, "*.log", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_workspaceRoot, "WI-CLI-01.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Cli_Run_WithFakeChatClient_WiresNativeLlmCodingAgent_AndFixesWorkspaceCode()
    {
        CreateBrokenDotNetBuildProject(_workspaceRoot);

        LlmProviderOptions? capturedOptions = null;
        var env = new Dictionary<string, string?>
        {
            [AzureOpenAiOptions.EndpointEnvVar] = "https://example.openai.azure.com/",
            [AzureOpenAiOptions.DeploymentNameEnvVar] = "gpt-5-mini",
            [AzureOpenAiOptions.ApiKeyEnvVar] = "fake-test-key"
        };

        var fakeClient = new ScriptedFakeChatClient(
        [
            (_, _, _) =>
            {
                var editCall = new FunctionCallContent(
                    "fix-compile-error",
                    "edit_file",
                    new Dictionary<string, object?>
                    {
                        ["relativePath"] = "Broken.cs",
                        ["oldText"] = "    public int Value => MissingSymbol;",
                        ["newText"] = "    public int Value => 42;"
                    });

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [editCall])));
            },
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Fixed compile error in Broken.cs."))),
            // ADR-009: Review reuses the same IChatClient when Coding and Review resolve identical options.
            (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                """{"summary":"Verified Broken.cs fix.","findings":[]}""")))
        ]);

        var app = TestCliApp.Create(
            getEnvironmentVariable: key => env.TryGetValue(key, out var v) ? v : null,
            chatClientFactory: options =>
            {
                capturedOptions = options;
                return fakeClient;
            });

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app,
            "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-CLI-LLM", "--title", "Fix Broken.cs", "--spec", "spec.md", "--adr", "adr.md",
            "--target", "dotnet:.")).ExitCode);

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app,
            "approve-spec", "--state-dir", _stateDir, "--id", "WI-CLI-LLM")).ExitCode);

        var (runCode, runOut, runErr) = await InvokeAsync(
            app,
            "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-CLI-LLM", "--no-worktree");

        Assert.Equal(CliExitCodes.Success, runCode);
        Assert.Equal(string.Empty, runErr);
        Assert.Contains("Mode:     native-llm", runOut);
        Assert.Contains("State:    AwaitingAcceptance", runOut);

        Assert.NotNull(capturedOptions);
        Assert.Equal(AzureOpenAiChatClientProvider.DefaultProviderId, capturedOptions.Provider);
        Assert.Equal("https://example.openai.azure.com/", capturedOptions.Endpoint);
        Assert.Equal("gpt-5-mini", capturedOptions.Model);
        Assert.Equal("fake-test-key", capturedOptions.ApiKey);
        Assert.Equal(ExamenAgentRole.Coding, capturedOptions.Role);

        var fixedCode = await File.ReadAllTextAsync(Path.Combine(_workspaceRoot, "Broken.cs"));
        Assert.Contains("=> 42;", fixedCode);
    }

    [Fact]
    public async Task Cli_Run_WithoutStubAndMissingAzureEnvVars_ReturnsConfigurationError()
    {
        var app = TestCliApp.Create(getEnvironmentVariable: _ => null);

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app,
            "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-NO-ENV", "--title", "Missing env", "--spec", "spec.md", "--adr", "adr.md")).ExitCode);

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app,
            "approve-spec", "--state-dir", _stateDir, "--id", "WI-NO-ENV")).ExitCode);

        var (runCode, _, runErr) = await InvokeAsync(
            app,
            "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-NO-ENV", "--no-worktree");

        Assert.Equal(CliExitCodes.ConfigurationError, runCode);
        Assert.Contains(AzureOpenAiOptions.EndpointEnvVar, runErr);
        Assert.Contains(AzureOpenAiOptions.DeploymentNameEnvVar, runErr);
        Assert.Contains("--stub", runErr);
    }

    [Fact]
    public async Task Cli_RequestChanges_Resume_Reject_AndInvalidTransition_WorkDeterministically()
    {
        var app = TestCliApp.Create();
        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));

        // 1. request-changes from AwaitingAcceptance
        var itemForChanges = WorkItemContext.Create("WI-CHANGES", "Request changes test");
        itemForChanges.SubmitForSpecApproval("spec.md", "adr.md");
        itemForChanges.ApproveSpec();
        itemForChanges.BeginVerification();
        itemForChanges.RecordVerificationSuccess(new AcceptanceEvidence(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: "1 file changed",
            ExecutionOutput: "OK",
            CollectedAtUtc: DateTimeOffset.UtcNow));
        await store.SaveAsync(itemForChanges);

        var (changesCode, changesOut, _) = await InvokeAsync(
            app,
            "request-changes", "--state-dir", _stateDir, "--id", "WI-CHANGES", "--feedback", "Add edge case test");

        Assert.Equal(CliExitCodes.Success, changesCode);
        Assert.Contains("Implementing", changesOut);
        var reloadedChanges = await store.LoadAsync("WI-CHANGES");
        Assert.Equal(WorkItemState.Implementing, reloadedChanges?.State);
        Assert.Equal("Add edge case test", reloadedChanges?.LastFailureReason);

        // 2. resume from EscalatedToHuman (with --return-to-spec)
        var escalatedItem = WorkItemContext.Create("WI-ESC", "Escalated test", maxAttempts: 1);
        escalatedItem.SubmitForSpecApproval("spec.md", "adr.md");
        escalatedItem.ApproveSpec();
        escalatedItem.BeginVerification();
        escalatedItem.RecordVerificationFailure("Build failed");
        await store.SaveAsync(escalatedItem);

        var (resumeCode, resumeOut, _) = await InvokeAsync(
            app,
            "resume", "--state-dir", _stateDir, "--id", "WI-ESC", "--guidance", "Revise spec contract", "--return-to-spec");

        Assert.Equal(CliExitCodes.Success, resumeCode);
        Assert.Contains("AwaitingSpecApproval", resumeOut);

        // 3. reject + invalid transition after reject
        var (rejectCode, rejectOut, _) = await InvokeAsync(
            app,
            "reject", "--state-dir", _stateDir, "--id", "WI-ESC", "--reason", "Superseded");

        Assert.Equal(CliExitCodes.Success, rejectCode);
        Assert.Contains("Final state: 'Rejected'", rejectOut);

        var (invalidCode, _, invalidErr) = await InvokeAsync(
            app,
            "approve-spec", "--state-dir", _stateDir, "--id", "WI-ESC");

        Assert.Equal(CliExitCodes.DomainStateError, invalidCode);
        Assert.Contains("[STATE ERROR]", invalidErr);
    }

    [Fact]
    public void AzureOpenAiOptions_FromEnvironment_ValidatesEndpointAndOptionalApiKey()
    {
        var withDefaultCred = AzureOpenAiOptions.FromEnvironment(key => key switch
        {
            AzureOpenAiOptions.EndpointEnvVar => "https://my-resource.openai.azure.com",
            AzureOpenAiOptions.DeploymentNameEnvVar => "gpt-4.1",
            _ => null
        });

        Assert.Equal("https://my-resource.openai.azure.com/", withDefaultCred.Endpoint);
        Assert.Equal("gpt-4.1", withDefaultCred.DeploymentName);
        Assert.Null(withDefaultCred.ApiKey);

        var cognitiveServices = AzureOpenAiOptions.FromEnvironment(key => key switch
        {
            AzureOpenAiOptions.EndpointEnvVar => "https://my-resource.cognitiveservices.azure.com/",
            AzureOpenAiOptions.DeploymentNameEnvVar => "gpt-5-mini",
            _ => null
        });

        Assert.Equal("https://my-resource.cognitiveservices.azure.com/", cognitiveServices.Endpoint);

        Assert.Throws<InvalidOperationException>(() => AzureOpenAiOptions.FromEnvironment(key => key switch
        {
            AzureOpenAiOptions.EndpointEnvVar => "not-a-uri",
            AzureOpenAiOptions.DeploymentNameEnvVar => "gpt-4.1",
            _ => null
        }));
    }

    [Theory]
    [InlineData("https://my-resource.openai.azure.com/openai/v1")]
    [InlineData("https://my-resource.openai.azure.com/openai/v1/")]
    [InlineData("https://my-resource.openai.azure.com/openai/deployments/gpt-5/chat/completions")]
    [InlineData("https://my-resource.cognitiveservices.azure.com/openai")]
    [InlineData("https://my-foundry.services.ai.azure.com/api/projects/my-project")]
    public async Task AzureOpenAiOptions_AndFactory_FailFastOnEndpointsContainingApiPaths(string invalidEndpoint)
    {
        var optionsEx = Assert.Throws<InvalidOperationException>(() => AzureOpenAiOptions.FromEnvironment(key => key switch
        {
            AzureOpenAiOptions.EndpointEnvVar => invalidEndpoint,
            AzureOpenAiOptions.DeploymentNameEnvVar => "gpt-5-mini",
            _ => null
        }));
        Assert.Contains("base URL", optionsEx.Message, StringComparison.OrdinalIgnoreCase);

        var examenEx = Assert.Throws<InvalidOperationException>(() =>
            AzureOpenAiChatClientFactory.Create(new AzureOpenAiOptions(invalidEndpoint, "gpt-5-mini", "fake-key")));
        Assert.Contains("base URL", examenEx.Message, StringComparison.OrdinalIgnoreCase);

        var app = TestCliApp.Create(getEnvironmentVariable: key => key switch
        {
            AzureOpenAiOptions.EndpointEnvVar => invalidEndpoint,
            AzureOpenAiOptions.DeploymentNameEnvVar => "gpt-5-mini",
            _ => null
        });

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app,
            "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", $"WI-EP-{Math.Abs(invalidEndpoint.GetHashCode())}", "--title", "Endpoint check", "--spec", "spec.md", "--adr", "adr.md")).ExitCode);

        var id = $"WI-EP-{Math.Abs(invalidEndpoint.GetHashCode())}";
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", id)).ExitCode);

        var (runCode, _, runErr) = await InvokeAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", id, "--no-worktree");

        Assert.Equal(CliExitCodes.ConfigurationError, runCode);
        Assert.Contains("base URL", runErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AzureOpenAiOptions_AndFactory_SupportChatAndResponsesApiModes_AndRejectInvalidMode()
    {
        // Default mode -> ChatCompletions
        var defaultOpts = AzureOpenAiOptions.FromEnvironment(key => key switch
        {
            AzureOpenAiOptions.EndpointEnvVar => "https://my-resource.openai.azure.com/",
            AzureOpenAiOptions.DeploymentNameEnvVar => "gpt-5-mini",
            _ => null
        });
        Assert.Equal(AzureOpenAiApiMode.ChatCompletions, defaultOpts.ApiMode);

        // Explicit 'chat-completions'
        var chatOpts = AzureOpenAiOptions.FromEnvironment(key => key switch
        {
            AzureOpenAiOptions.EndpointEnvVar => "https://my-resource.openai.azure.com/",
            AzureOpenAiOptions.DeploymentNameEnvVar => "gpt-5-mini",
            AzureOpenAiOptions.ApiModeEnvVar => "chat-completions",
            _ => null
        });
        Assert.Equal(AzureOpenAiApiMode.ChatCompletions, chatOpts.ApiMode);

        // Explicit 'responses'
        var responsesOpts = AzureOpenAiOptions.FromEnvironment(key => key switch
        {
            AzureOpenAiOptions.EndpointEnvVar => "https://my-resource.openai.azure.com/",
            AzureOpenAiOptions.DeploymentNameEnvVar => "gpt-6-astra",
            AzureOpenAiOptions.ApiKeyEnvVar => "test-api-key",
            AzureOpenAiOptions.ApiModeEnvVar => "responses",
            _ => null
        });
        Assert.Equal(AzureOpenAiApiMode.Responses, responsesOpts.ApiMode);

        // Factory constructs IChatClient cleanly for both modes (API key and DefaultAzureCredential)
        using var chatClient = AzureOpenAiChatClientFactory.Create(chatOpts with { ApiKey = "test-api-key" });
        using var responsesClientWithKey = AzureOpenAiChatClientFactory.Create(responsesOpts);
        using var responsesClientWithEntra = AzureOpenAiChatClientFactory.Create(responsesOpts with { ApiKey = null });
        Assert.NotNull(chatClient);
        Assert.NotNull(responsesClientWithKey);
        Assert.NotNull(responsesClientWithEntra);

        // Invalid API mode -> InvalidOperationException + CLI ConfigurationError
        Assert.Throws<InvalidOperationException>(() => AzureOpenAiOptions.FromEnvironment(key => key switch
        {
            AzureOpenAiOptions.EndpointEnvVar => "https://my-resource.openai.azure.com/",
            AzureOpenAiOptions.DeploymentNameEnvVar => "gpt-6-astra",
            AzureOpenAiOptions.ApiModeEnvVar => "assistants-v99",
            _ => null
        }));

        var app = TestCliApp.Create(getEnvironmentVariable: key => key switch
        {
            AzureOpenAiOptions.EndpointEnvVar => "https://my-resource.openai.azure.com/",
            AzureOpenAiOptions.DeploymentNameEnvVar => "gpt-6-astra",
            AzureOpenAiOptions.ApiModeEnvVar => "invalid-mode",
            _ => null
        });

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app,
            "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-BAD-MODE", "--title", "Bad API mode", "--spec", "spec.md", "--adr", "adr.md")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-BAD-MODE")).ExitCode);

        var (runCode, _, runErr) = await InvokeAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-BAD-MODE", "--no-worktree");
        Assert.Equal(CliExitCodes.ConfigurationError, runCode);
        Assert.Contains(AzureOpenAiOptions.ApiModeEnvVar, runErr);
    }

    [Fact]
    public async Task CliConsoleRenderer_AnsiMode_EscapesStepBracketsAndDynamicMarkupSafely()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var ansiConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(stdout)
        });

        var renderer = new CliConsoleRenderer(stdout, stderr, ansiConsole);

        var item = WorkItemContext.Create(
            "WI-ANSI-01",
            "Render [brackets] safely",
            verificationTargets: [new VerificationTarget("dotnet", ".", Label: "app[core]")]);
        item.SubmitForSpecApproval("docs/specs/wi-ansi.md", "docs/adr/wi-ansi.md");
        item.ApproveSpec();
        item.BeginVerification();

        var steps = new[]
        {
            new VerificationStepResult(
                StepName: "build",
                CommandHeader: "dotnet build --nologo",
                Succeeded: true,
                ExitCode: 0,
                TimedOut: false,
                Duration: TimeSpan.FromSeconds(1.23),
                Summary: "[build] SUCCEEDED (exit=0) [ok]",
                LogFilePath: "/tmp/logs/[build]-001.log"),
            new VerificationStepResult(
                StepName: "test",
                CommandHeader: "dotnet test --no-build --nologo",
                Succeeded: true,
                ExitCode: 0,
                TimedOut: false,
                Duration: TimeSpan.FromSeconds(2.34),
                Summary: "[test] SUCCEEDED (exit=0) [all green]",
                LogFilePath: "/tmp/logs/[test]-002.log")
        };

        var evidence = new AcceptanceEvidence(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: "Verified [repo] | Modified 2 file(s): src/[App].cs, tests/[App]Tests.cs",
            ExecutionOutput: "[build] OK; [test] OK",
            CollectedAtUtc: DateTimeOffset.UtcNow,
            VerificationSteps: steps,
            VerifiedTargets: ["app[core]"]);

        item.RecordVerificationSuccess(evidence);
        item.AttachWorkspaceIsolation(new WorkspaceIsolationInfo(
            SourceRepositoryRoot: "/tmp/repo",
            WorktreePath: "/tmp/state/worktrees/wi-ansi-01",
            BranchName: "examen/wi-ansi-01[test]",
            BaseCommitSha: "abc1234",
            IsActive: true));

        await renderer.WriteRunSummaryAsync(item, useStub: false);
        await renderer.WriteStatusAsync(item);
        await renderer.WriteGrillSessionHeaderAsync("Grill [Session]", item.Id, item.Title, useStub: false, maxRounds: 8);
        await renderer.WriteGrillRoundQuestionsAsync(1, 8, ["Use [XML] or [JSON]? (Recomendado)"]);
        await renderer.WriteGrillCompletionAsync(
            "Grill [Done]",
            item,
            "Consolidated [Spec] and [ADR] cleanly.",
            "/tmp/repo/docs/specs/[wi].md",
            "/tmp/repo/docs/adr/[wi].md",
            new ControlDataPlanePaths("/tmp/repo", "/tmp/state", "/tmp/state/work-items", "/tmp/state/logs", "/tmp/state/worktrees"),
            "Run approve-spec [--id WI-ANSI-01].");

        var rendered = stdout.ToString();
        Assert.Contains("Step [build]", rendered);
        Assert.Contains("Step [test]", rendered);
        Assert.Contains("Verified [repo]", rendered);
        Assert.Contains("examen/wi-ansi-01[test] (active)", rendered);
        Assert.Contains("Consolidated [Spec] and [ADR] cleanly.", rendered);
    }

    [Fact]
    public async Task CliConsoleRenderer_Status_ShowsFailedAttemptsForItemThatPassedOnSecondAttempt()
    {
        var item = CreateItemThatPassedOnSecondAttempt("WI-FAILED-ATTEMPTS");

        using var plainOut = new StringWriter();
        using var plainErr = new StringWriter();
        await new CliConsoleRenderer(plainOut, plainErr).WriteStatusAsync(item);

        using var ansiOut = new StringWriter();
        using var ansiErr = new StringWriter();
        var ansiConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(ansiOut)
        });
        await new CliConsoleRenderer(ansiOut, ansiErr, ansiConsole).WriteStatusAsync(item);

        var plain = plainOut.ToString();
        Assert.Contains("Failed attempts: 1/3", plain);
        Assert.DoesNotContain("\nAttempts:", plain);

        var ansi = ansiOut.ToString();
        Assert.Contains("Failed attempts", ansi);
        Assert.Contains("1/3", ansi);
    }

    private static WorkItemContext CreateItemThatPassedOnSecondAttempt(string id)
    {
        var item = WorkItemContext.Create(id, "Passed on second attempt", maxAttempts: 3);
        item.SubmitForSpecApproval("docs/specs/wi.md", "docs/adr/wi.md");
        item.ApproveSpec();
        item.BeginVerification();
        item.RecordVerificationFailure("Build error CS0103");
        item.BeginVerification();
        item.RecordVerificationSuccess(new AcceptanceEvidence(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: "1 file changed",
            ExecutionOutput: "OK",
            CollectedAtUtc: new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero)));
        return item;
    }

    [Fact]
    public async Task Cli_Init_DuplicateWorkItemId_ReturnsDomainStateError()
    {
        var app = TestCliApp.Create();

        var first = await InvokeAsync(
            app,
            "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-DUP-01", "--title", "First init", "--spec", "spec.md", "--adr", "adr.md");

        Assert.Equal(CliExitCodes.Success, first.ExitCode);

        var second = await InvokeAsync(
            app,
            "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-DUP-01", "--title", "Second init", "--spec", "spec.md", "--adr", "adr.md");

        Assert.Equal(CliExitCodes.DomainStateError, second.ExitCode);
        Assert.Contains("[STATE ERROR]", second.Stderr);
        Assert.Contains("already exists", second.Stderr);
    }

    [Fact]
    public async Task Cli_Run_OnNonGitWorkspaceWithoutNoWorktreeFlag_FailsFastWithActionableError()
    {
        var app = TestCliApp.Create();

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app,
            "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-NONGIT-01", "--title", "Non-git check", "--spec", "spec.md", "--adr", "adr.md")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app,
            "approve-spec", "--state-dir", _stateDir, "--id", "WI-NONGIT-01")).ExitCode);

        var (runCode, _, runErr) = await InvokeAsync(
            app,
            "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-NONGIT-01", "--stub");

        Assert.Equal(CliExitCodes.DomainStateError, runCode);
        Assert.Contains("[WORKSPACE ISOLATION ERROR]", runErr);
        Assert.Contains("--no-worktree", runErr);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        ExamenCliApp app,
        params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await app.RunAsync(args, stdout, stderr);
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
            namespace CliSampleTarget.Tests;

            public sealed class SmokeTests
            {
                [Fact]
                public void Passes() => Assert.True(true);
            }
            """;

        File.WriteAllText(Path.Combine(projectDir, "CliSampleTarget.Tests.csproj"), csproj);
        File.WriteAllText(Path.Combine(projectDir, "SmokeTests.cs"), testCode);
    }

    private static void CreateBrokenDotNetBuildProject(string projectDir)
    {
        Directory.CreateDirectory(projectDir);

        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """;

        const string brokenCode = """
            namespace BrokenCliTarget;

            public sealed class Broken
            {
                public int Value => MissingSymbol;
            }
            """;

        File.WriteAllText(Path.Combine(projectDir, "BrokenCliTarget.csproj"), csproj);
        File.WriteAllText(Path.Combine(projectDir, "Broken.cs"), brokenCode);
    }

    private sealed class ScriptedFakeChatClient : IChatClient
    {
        private readonly Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>> _handlers;

        public ScriptedFakeChatClient(
            IEnumerable<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>> handlers)
        {
            _handlers = new Queue<Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>>>(handlers);
        }

        public ChatClientMetadata Metadata { get; } = new("CliScriptedFakeChatClient");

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

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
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
