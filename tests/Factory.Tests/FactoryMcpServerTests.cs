using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Factory.Core.Domain;
using Factory.Infrastructure.Git;
using Factory.Infrastructure.Persistence;
using Factory.Mcp;
using Factory.Mcp.Prompts;
using Factory.Mcp.Resources;
using Factory.Mcp.Tools;
using Factory.Orchestrator.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Factory.Tests;

public sealed class FactoryMcpServerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _repoRoot;
    private readonly string _stateDir;

    public FactoryMcpServerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sf-mcp-tests-{Guid.NewGuid():N}");
        _repoRoot = Path.Combine(_tempRoot, "repo");
        _stateDir = Path.Combine(_tempRoot, "state");
        Directory.CreateDirectory(_repoRoot);
        Directory.CreateDirectory(_stateDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp test directories.
        }
    }

    [Fact]
    public async Task McpProtocol_ExposesAll10Tools_2Prompts_2Resources_AndEnforcesHitlOverJsonRpc()
    {
        InitializeCleanDotNetGitRepo(_repoRoot, withLargeOutputApp: false);

        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Logging.ClearProviders();
        FactoryMcpHostBuilder
            .AddFactoryMcpServices(builder.Services)
            .WithStreamServerTransport(
                clientToServer.Reader.AsStream(),
                serverToClient.Writer.AsStream());

        using var host = builder.Build();
        await host.StartAsync();

        try
        {
            var transport = new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(),
                serverOutput: serverToClient.Reader.AsStream());

            await using var client = await McpClient.CreateAsync(transport);

            var tools = await client.ListToolsAsync();
            var toolByName = tools.ToDictionary(static t => t.Name, StringComparer.Ordinal);

            string[] expectedTools =
            [
                "factory_init",
                "factory_approve_spec",
                "factory_run",
                "factory_status",
                "factory_diff",
                "factory_smoke_test",
                "factory_accept",
                "factory_request_changes",
                "factory_resume",
                "factory_reject"
            ];

            Assert.Equal(expectedTools.Length, toolByName.Count);
            foreach (var name in expectedTools)
            {
                Assert.True(toolByName.ContainsKey(name), $"Expected MCP tool '{name}' to be registered.");
            }

            Assert.True(toolByName["factory_approve_spec"].ProtocolTool.Annotations?.DestructiveHint);
            Assert.True(toolByName["factory_accept"].ProtocolTool.Annotations?.DestructiveHint);
            Assert.True(toolByName["factory_reject"].ProtocolTool.Annotations?.DestructiveHint);
            Assert.True(toolByName["factory_request_changes"].ProtocolTool.Annotations?.DestructiveHint);
            Assert.True(toolByName["factory_resume"].ProtocolTool.Annotations?.DestructiveHint);
            Assert.True(toolByName["factory_status"].ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.True(toolByName["factory_diff"].ProtocolTool.Annotations?.ReadOnlyHint);

            var prompts = await client.ListPromptsAsync();
            var promptNames = prompts.Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("factory_grill_protocol", promptNames);
            Assert.Contains("factory_acceptance_protocol", promptNames);

            var grillPrompt = await client.GetPromptAsync(
                "factory_grill_protocol",
                new Dictionary<string, object?>
                {
                    ["idea"] = "Add JSON export",
                    ["workspacePath"] = _repoRoot,
                    ["stateDir"] = _stateDir,
                    ["workItemId"] = "WI-MCP-01"
                });
            Assert.NotEmpty(grillPrompt.Messages);
            var grillPromptText = Assert.IsType<TextContentBlock>(grillPrompt.Messages[0].Content).Text;
            Assert.Contains("WI-MCP-01", grillPromptText);
            Assert.Contains("factory_init", grillPromptText);
            Assert.Contains("HITL Checkpoint 1", grillPromptText);

            var acceptancePrompt = await client.GetPromptAsync(
                "factory_acceptance_protocol",
                new Dictionary<string, object?>
                {
                    ["workItemId"] = "WI-MCP-01",
                    ["stateDir"] = _stateDir
                });
            var acceptanceText = Assert.IsType<TextContentBlock>(acceptancePrompt.Messages[0].Content).Text;
            Assert.Contains("factory_smoke_test", acceptanceText);
            Assert.Contains("humanApprovalConfirmed: true", acceptanceText);

            var resources = await client.ListResourcesAsync();
            var resourceUris = resources.Select(static r => r.Uri).ToHashSet(StringComparer.Ordinal);
            Assert.Contains(FactoryMcpResources.GrillSpecTemplateUri, resourceUris);
            Assert.Contains(FactoryMcpResources.WorkflowRulesUri, resourceUris);

            var templateRes = await client.ReadResourceAsync(FactoryMcpResources.GrillSpecTemplateUri);
            var templateText = Assert.IsType<TextResourceContents>(templateRes.Contents[0]).Text;
            Assert.Contains("Spec Template", templateText);
            Assert.Contains("ADR Template", templateText);

            var rulesRes = await client.ReadResourceAsync(FactoryMcpResources.WorkflowRulesUri);
            var rulesText = Assert.IsType<TextResourceContents>(rulesRes.Contents[0]).Text;
            Assert.Contains("MaxAttempts = 3", rulesText);
            Assert.Contains("humanApprovalConfirmed: true", rulesText);

            // Real JSON-RPC call to HITL-protected tool without humanApprovalConfirmed must return IsError=true.
            var initResult = await client.CallToolAsync(
                "factory_init",
                new Dictionary<string, object?>
                {
                    ["workspacePath"] = _repoRoot,
                    ["stateDir"] = _stateDir,
                    ["workItemId"] = "WI-RPC-01",
                    ["title"] = "RPC HITL check",
                    ["artifacts"] = new { specPath = "docs/specs/wi-rpc-01.md", adrPath = "docs/adr/wi-rpc-01.md" }
                });
            Assert.False(initResult.IsError ?? false);

            var blockedApprove = await client.CallToolAsync(
                "factory_approve_spec",
                new Dictionary<string, object?>
                {
                    ["stateDir"] = _stateDir,
                    ["workItemId"] = "WI-RPC-01",
                    ["actor"] = "carlos",
                    ["humanApprovalConfirmed"] = false
                });
            Assert.True(blockedApprove.IsError);
            var errorBlock = Assert.IsType<TextContentBlock>(blockedApprove.Content[0]);
            Assert.Contains("humanApprovalConfirmed", errorBlock.Text);
        }
        finally
        {
            await clientToServer.Writer.CompleteAsync();
            await serverToClient.Writer.CompleteAsync();
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task McpTools_FullStubLifecycle_InitApproveRunStatusDiffSmokeRequestChangesAndAcceptMerge()
    {
        InitializeCleanDotNetGitRepo(_repoRoot, withLargeOutputApp: false);
        WriteUncommittedSpecAndAdr(_repoRoot, "docs/specs/wi-mcp-e2e.md", "docs/adr/wi-mcp-e2e.md");

        var tools = CreateTools();

        // 1) factory_init
        var initJson = await tools.InitAsync(
            _repoRoot,
            _stateDir,
            "WI-MCP-E2E",
            "End-to-end MCP flow",
            new FactorySpecArtifacts("docs/specs/wi-mcp-e2e.md", "docs/adr/wi-mcp-e2e.md"),
            new FactoryInitToolOptions(Actor: "carlos"));
        using (var initDoc = JsonDocument.Parse(initJson))
        {
            Assert.Equal("AwaitingSpecApproval", initDoc.RootElement.GetProperty("state").GetString());
            Assert.Equal("mcp:carlos", initDoc.RootElement.GetProperty("actor").GetString());
        }

        // 2) factory_approve_spec (HITL 1)
        var approveJson = await tools.ApproveSpecAsync(_stateDir, "WI-MCP-E2E", "carlos", humanApprovalConfirmed: true);
        using (var approveDoc = JsonDocument.Parse(approveJson))
        {
            Assert.Equal("Implementing", approveDoc.RootElement.GetProperty("state").GetString());
            Assert.Equal("mcp:carlos", approveDoc.RootElement.GetProperty("actor").GetString());
        }

        // 3) factory_run (stub mode inside isolated worktree)
        var runJson = await tools.RunAsync(
            _repoRoot,
            _stateDir,
            "WI-MCP-E2E",
            new FactoryRunToolOptions(UseStub: true));
        string worktreePath;
        using (var runDoc = JsonDocument.Parse(runJson))
        {
            Assert.Equal("AwaitingAcceptance", runDoc.RootElement.GetProperty("state").GetString());
            worktreePath = runDoc.RootElement.GetProperty("workspaceIsolation").GetProperty("worktreePath").GetString()!;
            Assert.True(Directory.Exists(worktreePath));
            Assert.True(runDoc.RootElement.GetProperty("finOps").GetProperty("executionHistory").GetArrayLength() >= 3);
        }

        // 4) factory_status
        var statusJson = await tools.StatusAsync(_stateDir, "WI-MCP-E2E");
        using (var statusDoc = JsonDocument.Parse(statusJson))
        {
            Assert.Equal("AwaitingAcceptance", statusDoc.RootElement.GetProperty("state").GetString());
            Assert.False(string.IsNullOrWhiteSpace(
                statusDoc.RootElement.GetProperty("evidence").GetProperty("reviewSummary").GetString()));
            var actors = statusDoc.RootElement.GetProperty("transitions")
                .EnumerateArray()
                .Select(static t => t.GetProperty("actor").GetString())
                .ToArray();
            Assert.Contains("mcp:carlos", actors);

            // Regression: status payload must map the real AcceptanceEvidence / StateTransition members.
            var evidence = statusDoc.RootElement.GetProperty("evidence");
            Assert.True(evidence.GetProperty("buildSucceeded").GetBoolean());
            Assert.True(evidence.GetProperty("testsSucceeded").GetBoolean());
            Assert.True(evidence.GetProperty("isSufficientForAcceptance").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(evidence.GetProperty("executionOutput").GetString()));
            Assert.True(evidence.GetProperty("collectedAtUtc").GetDateTimeOffset() > DateTimeOffset.MinValue);
            Assert.Equal(JsonValueKind.Array, evidence.GetProperty("steps").ValueKind);
            Assert.All(
                statusDoc.RootElement.GetProperty("transitions").EnumerateArray(),
                static t => Assert.True(t.GetProperty("occurredAtUtc").GetDateTimeOffset() > DateTimeOffset.MinValue));
        }

        // 5) factory_diff (statOnly=true and statOnly=false)
        await File.WriteAllTextAsync(Path.Combine(worktreePath, "smoke-note.txt"), "isolated-change\n");
        var diffStatJson = await tools.DiffAsync(_stateDir, "WI-MCP-E2E", statOnly: true);
        using (var diffStatDoc = JsonDocument.Parse(diffStatJson))
        {
            Assert.Contains("smoke-note.txt", diffStatDoc.RootElement.GetProperty("diff").GetString());
        }

        var diffFullJson = await tools.DiffAsync(_stateDir, "WI-MCP-E2E", statOnly: false);
        using (var diffFullDoc = JsonDocument.Parse(diffFullJson))
        {
            Assert.Contains("isolated-change", diffFullDoc.RootElement.GetProperty("diff").GetString());
        }

        // 6) factory_smoke_test (real dotnet --version inside isolated worktree)
        var smokeJson = await SmokeTestAsync(tools, "WI-MCP-E2E", "dotnet", ["--version"]);
        using (var smokeDoc = JsonDocument.Parse(smokeJson))
        {
            Assert.True(smokeDoc.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal(0, smokeDoc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.False(smokeDoc.RootElement.GetProperty("outputTruncated").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(smokeDoc.RootElement.GetProperty("output").GetString()));
            var logPath = smokeDoc.RootElement.GetProperty("logFilePath").GetString();
            Assert.NotNull(logPath);
            Assert.True(File.Exists(logPath));
            Assert.StartsWith(Path.GetFullPath(Path.Combine(_stateDir, "logs")), Path.GetFullPath(logPath));
        }

        // 7) factory_request_changes -> re-run -> factory_accept (merge: true)
        var reqChangesJson = await tools.RequestChangesAsync(_stateDir, "WI-MCP-E2E", "Please double-check README", "carlos", humanApprovalConfirmed: true);
        using (var rcDoc = JsonDocument.Parse(reqChangesJson))
        {
            Assert.Equal("Implementing", rcDoc.RootElement.GetProperty("state").GetString());
            Assert.Equal("mcp:carlos", rcDoc.RootElement.GetProperty("actor").GetString());
        }

        var rerunJson = await tools.RunAsync(
            _repoRoot,
            _stateDir,
            "WI-MCP-E2E",
            new FactoryRunToolOptions(UseStub: true));
        using (var rerunDoc = JsonDocument.Parse(rerunJson))
        {
            Assert.Equal("AwaitingAcceptance", rerunDoc.RootElement.GetProperty("state").GetString());
        }

        var acceptJson = await tools.AcceptAsync(_stateDir, "WI-MCP-E2E", "mcp:carlos", humanApprovalConfirmed: true, merge: true);
        using (var acceptDoc = JsonDocument.Parse(acceptJson))
        {
            Assert.Equal("Accepted", acceptDoc.RootElement.GetProperty("state").GetString());
            Assert.Equal("mcp:carlos", acceptDoc.RootElement.GetProperty("actor").GetString());
            Assert.True(acceptDoc.RootElement.GetProperty("mergedIntoSource").GetBoolean());
            Assert.Equal("factory/wi-mcp-e2e", acceptDoc.RootElement.GetProperty("branchName").GetString());
        }

        Assert.True(File.Exists(Path.Combine(_repoRoot, "smoke-note.txt")));
        Assert.False(Directory.Exists(worktreePath));
    }

    [Fact]
    public async Task McpTools_ResumeAndReject_WorkCorrectly_AndCleanUpWorktreeOnReject()
    {
        InitializeCleanDotNetGitRepo(_repoRoot, withLargeOutputApp: false);
        WriteUncommittedSpecAndAdr(_repoRoot, "docs/specs/wi-mcp-esc.md", "docs/adr/wi-mcp-esc.md");

        var tools = CreateTools();
        await tools.InitAsync(
            _repoRoot,
            _stateDir,
            "WI-MCP-ESC",
            "Escalation and reject test",
            new FactorySpecArtifacts("docs/specs/wi-mcp-esc.md", "docs/adr/wi-mcp-esc.md"),
            new FactoryInitToolOptions(MaxAttempts: 1));
        await tools.ApproveSpecAsync(_stateDir, "WI-MCP-ESC", "carlos", humanApprovalConfirmed: true);

        // Run once to create active isolated worktree, then simulate EscalatedToHuman via store to test resume + reject.
        var runJson = await tools.RunAsync(_repoRoot, _stateDir, "WI-MCP-ESC", new FactoryRunToolOptions(UseStub: true));
        string worktreePath;
        using (var doc = JsonDocument.Parse(runJson))
        {
            worktreePath = doc.RootElement.GetProperty("workspaceIsolation").GetProperty("worktreePath").GetString()!;
        }

        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var item = (await store.LoadAsync("WI-MCP-ESC"))!;
        item.RequestChanges("Need fix", "mcp:carlos");
        item.BeginVerification("stub");
        item.RecordVerificationFailure("Simulated failure to escalate");
        await store.SaveAsync(item);
        Assert.Equal(WorkItemState.EscalatedToHuman, item.State);

        // Resume to Implementing
        var resumeImplJson = await tools.ResumeAsync(_stateDir, "WI-MCP-ESC", "Fix null check", "carlos", humanApprovalConfirmed: true, returnToSpecApproval: false);
        using (var r1 = JsonDocument.Parse(resumeImplJson))
        {
            Assert.Equal("Implementing", r1.RootElement.GetProperty("state").GetString());
            Assert.Equal("mcp:carlos", r1.RootElement.GetProperty("actor").GetString());
        }

        // Escalate again and resume with returnToSpecApproval: true
        item = (await store.LoadAsync("WI-MCP-ESC"))!;
        item.BeginVerification("stub");
        item.RecordVerificationFailure("Escalate again");
        await store.SaveAsync(item);

        var resumeSpecJson = await tools.ResumeAsync(_stateDir, "WI-MCP-ESC", "Clarify spec", "carlos", humanApprovalConfirmed: true, returnToSpecApproval: true);
        using (var r2 = JsonDocument.Parse(resumeSpecJson))
        {
            Assert.Equal("AwaitingSpecApproval", r2.RootElement.GetProperty("state").GetString());
        }

        // Reject requires humanApprovalConfirmed=true
        await Assert.ThrowsAsync<McpException>(() =>
            tools.RejectAsync(_stateDir, "WI-MCP-ESC", "Out of scope", "carlos", humanApprovalConfirmed: false));

        var stillAwaiting = (await store.LoadAsync("WI-MCP-ESC"))!;
        Assert.Equal(WorkItemState.AwaitingSpecApproval, stillAwaiting.State);

        var rejectJson = await tools.RejectAsync(_stateDir, "WI-MCP-ESC", "Out of scope", "carlos", humanApprovalConfirmed: true);
        using (var rejDoc = JsonDocument.Parse(rejectJson))
        {
            Assert.Equal("Rejected", rejDoc.RootElement.GetProperty("state").GetString());
            Assert.Equal("mcp:carlos", rejDoc.RootElement.GetProperty("actor").GetString());
            Assert.Equal("factory/wi-mcp-esc", rejDoc.RootElement.GetProperty("rolledBackBranch").GetString());
        }

        Assert.False(Directory.Exists(worktreePath));
    }

    [Fact]
    public async Task HitlAntiBypass_RejectsFalseConfirmationOrBlankActor_WithoutMutatingFsm()
    {
        InitializeCleanDotNetGitRepo(_repoRoot, withLargeOutputApp: false);
        var tools = CreateTools();

        await tools.InitAsync(
            _repoRoot,
            _stateDir,
            "WI-HITL-01",
            "HITL guard test",
            new FactorySpecArtifacts("docs/spec.md", "docs/adr.md"));

        await Assert.ThrowsAsync<McpException>(() =>
            tools.ApproveSpecAsync(_stateDir, "WI-HITL-01", "carlos", humanApprovalConfirmed: false));
        await Assert.ThrowsAsync<McpException>(() =>
            tools.ApproveSpecAsync(_stateDir, "WI-HITL-01", "   ", humanApprovalConfirmed: true));
        await Assert.ThrowsAsync<McpException>(() =>
            tools.ApproveSpecAsync(_stateDir, "WI-HITL-01", "mcp:  ", humanApprovalConfirmed: true));

        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var unchanged = (await store.LoadAsync("WI-HITL-01"))!;
        Assert.Equal(WorkItemState.AwaitingSpecApproval, unchanged.State);

        await tools.ApproveSpecAsync(_stateDir, "WI-HITL-01", "carlos", humanApprovalConfirmed: true);
        await tools.RunAsync(_repoRoot, _stateDir, "WI-HITL-01", new FactoryRunToolOptions(UseStub: true, NoWorktree: true));

        await Assert.ThrowsAsync<McpException>(() =>
            tools.AcceptAsync(_stateDir, "WI-HITL-01", "carlos", humanApprovalConfirmed: false));
        await Assert.ThrowsAsync<McpException>(() =>
            tools.AcceptAsync(_stateDir, "WI-HITL-01", "", humanApprovalConfirmed: true));

        var stillWaiting = (await store.LoadAsync("WI-HITL-01"))!;
        Assert.Equal(WorkItemState.AwaitingAcceptance, stillWaiting.State);
    }

    // Regression: request_changes/resume reset FailedAttemptCount, so without the HITL guard an autonomous client
    // could loop run -> EscalatedToHuman -> resume -> run and defeat MaxAttempts.
    [Fact]
    public async Task HitlAntiBypass_RequestChangesAndResume_RequireConfirmation_WithoutMutatingFsm()
    {
        InitializeCleanDotNetGitRepo(_repoRoot, withLargeOutputApp: false);
        var tools = CreateTools();
        const string id = "WI-HITL-LOOP";

        await tools.InitAsync(
            _repoRoot,
            _stateDir,
            id,
            "HITL loop guard",
            new FactorySpecArtifacts("docs/spec.md", "docs/adr.md"),
            new FactoryInitToolOptions(MaxAttempts: 1));
        await tools.ApproveSpecAsync(_stateDir, id, "carlos", humanApprovalConfirmed: true);
        await tools.RunAsync(_repoRoot, _stateDir, id, new FactoryRunToolOptions(UseStub: true, NoWorktree: true));

        await using var rpc = await InProcessMcpSession.StartAsync();

        // factory_request_changes: blocked (direct false, blank actor, JSON-RPC false and missing) without FSM mutation.
        var beforeRequestChanges = await tools.StatusAsync(_stateDir, id);
        Assert.Contains("\"evidence\"", beforeRequestChanges);
        await Assert.ThrowsAsync<McpException>(() =>
            tools.RequestChangesAsync(_stateDir, id, "Loop", "carlos", humanApprovalConfirmed: false));
        await Assert.ThrowsAsync<McpException>(() =>
            tools.RequestChangesAsync(_stateDir, id, "Loop", "  ", humanApprovalConfirmed: true));
        await AssertRpcToolBlockedAsync(rpc.Client, "factory_request_changes", RequestChangesArgs(id, confirmed: false));
        await AssertRpcToolBlockedAsync(rpc.Client, "factory_request_changes", RequestChangesArgs(id, confirmed: null));
        Assert.Equal(beforeRequestChanges, await tools.StatusAsync(_stateDir, id));

        var allowedRequestChanges = await rpc.Client.CallToolAsync("factory_request_changes", RequestChangesArgs(id, confirmed: true));
        Assert.False(allowedRequestChanges.IsError ?? false);
        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var item = (await store.LoadAsync(id))!;
        Assert.Equal(WorkItemState.Implementing, item.State);
        Assert.Equal(0, item.FailedAttemptCount);
        Assert.Equal("mcp:carlos", item.TransitionHistory[^1].Actor);

        item.BeginVerification("stub");
        item.RecordVerificationFailure("Simulated failure to escalate");
        await store.SaveAsync(item);
        Assert.Equal(WorkItemState.EscalatedToHuman, item.State);

        // factory_resume: blocked the same way, then allowed with explicit confirmation.
        var beforeResume = await tools.StatusAsync(_stateDir, id);
        await Assert.ThrowsAsync<McpException>(() =>
            tools.ResumeAsync(_stateDir, id, "Keep going", "carlos", humanApprovalConfirmed: false));
        await Assert.ThrowsAsync<McpException>(() =>
            tools.ResumeAsync(_stateDir, id, "Keep going", "", humanApprovalConfirmed: true));
        await AssertRpcToolBlockedAsync(rpc.Client, "factory_resume", ResumeArgs(id, confirmed: false));
        await AssertRpcToolBlockedAsync(rpc.Client, "factory_resume", ResumeArgs(id, confirmed: null));
        Assert.Equal(beforeResume, await tools.StatusAsync(_stateDir, id));

        var allowedResume = await rpc.Client.CallToolAsync("factory_resume", ResumeArgs(id, confirmed: true));
        Assert.False(allowedResume.IsError ?? false);
        var resumed = (await store.LoadAsync(id))!;
        Assert.Equal(WorkItemState.Implementing, resumed.State);
        Assert.Equal(0, resumed.FailedAttemptCount);
        Assert.Equal("mcp:carlos", resumed.TransitionHistory[^1].Actor);
    }

    private Dictionary<string, object?> RequestChangesArgs(string workItemId, bool? confirmed) =>
        WithConfirmation(
            new Dictionary<string, object?>
            {
                ["stateDir"] = _stateDir,
                ["workItemId"] = workItemId,
                ["feedback"] = "Loop again",
                ["actor"] = "carlos"
            },
            confirmed);

    private Dictionary<string, object?> ResumeArgs(string workItemId, bool? confirmed) =>
        WithConfirmation(
            new Dictionary<string, object?>
            {
                ["stateDir"] = _stateDir,
                ["workItemId"] = workItemId,
                ["guidance"] = "Keep going",
                ["actor"] = "carlos"
            },
            confirmed);

    private static Dictionary<string, object?> WithConfirmation(Dictionary<string, object?> args, bool? confirmed)
    {
        if (confirmed.HasValue)
        {
            args["humanApprovalConfirmed"] = confirmed.Value;
        }

        return args;
    }

    private static async Task AssertRpcToolBlockedAsync(McpClient client, string toolName, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(toolName, args);
        Assert.True(result.IsError, $"Expected '{toolName}' to be blocked by the HITL guard over JSON-RPC.");
    }

    private sealed class InProcessMcpSession : IAsyncDisposable
    {
        private readonly Pipe _clientToServer;
        private readonly Pipe _serverToClient;
        private readonly IHost _host;

        private InProcessMcpSession(Pipe clientToServer, Pipe serverToClient, IHost host, McpClient client)
        {
            _clientToServer = clientToServer;
            _serverToClient = serverToClient;
            _host = host;
            Client = client;
        }

        public McpClient Client { get; }

        public static async Task<InProcessMcpSession> StartAsync()
        {
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();

            var builder = Host.CreateEmptyApplicationBuilder(settings: null);
            builder.Logging.ClearProviders();
            FactoryMcpHostBuilder
                .AddFactoryMcpServices(builder.Services, ConfirmationFlagEnvironment)
                .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream());

            var host = builder.Build();
            await host.StartAsync();

            var transport = new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(),
                serverOutput: serverToClient.Reader.AsStream());
            var client = await McpClient.CreateAsync(transport);
            return new InProcessMcpSession(clientToServer, serverToClient, host, client);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _clientToServer.Writer.CompleteAsync();
            await _serverToClient.Writer.CompleteAsync();
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task SmokeTest_SecurityBoundaries_EnforceStateWorktreeAllowlistPathTraversalAndTruncation()
    {
        InitializeCleanDotNetGitRepo(_repoRoot, withLargeOutputApp: true);
        var tools = CreateTools();

        // 1) Reject outside allowed state (AwaitingSpecApproval)
        await tools.InitAsync(
            _repoRoot,
            _stateDir,
            "WI-SMOKE-01",
            "Smoke security",
            new FactorySpecArtifacts("docs/spec.md", "docs/adr.md"));

        var stateEx = await Assert.ThrowsAsync<McpException>(() =>
            SmokeTestAsync(tools, "WI-SMOKE-01", "dotnet", ["--version"]));
        Assert.Contains("AwaitingAcceptance", stateEx.Message);

        // 2) Reject when run with NoWorktree=true (no active worktree)
        await tools.ApproveSpecAsync(_stateDir, "WI-SMOKE-01", "carlos", humanApprovalConfirmed: true);
        await tools.RunAsync(_repoRoot, _stateDir, "WI-SMOKE-01", new FactoryRunToolOptions(UseStub: true, NoWorktree: true));

        var noWorktreeEx = await Assert.ThrowsAsync<McpException>(() =>
            SmokeTestAsync(tools, "WI-SMOKE-01", "dotnet", ["--version"]));
        Assert.Contains("worktree", noWorktreeEx.Message, StringComparison.OrdinalIgnoreCase);

        // 3) Create a second item with a real isolated worktree in AwaitingAcceptance
        await tools.InitAsync(
            _repoRoot,
            _stateDir,
            "WI-SMOKE-02",
            "Smoke worktree security",
            new FactorySpecArtifacts("docs/spec.md", "docs/adr.md"));
        await tools.ApproveSpecAsync(_stateDir, "WI-SMOKE-02", "carlos", humanApprovalConfirmed: true);
        await tools.RunAsync(_repoRoot, _stateDir, "WI-SMOKE-02", new FactoryRunToolOptions(UseStub: true));

        // 3a) Reject executables not in allowlist & executables containing path separators
        await Assert.ThrowsAsync<McpException>(() => SmokeTestAsync(tools, "WI-SMOKE-02", "sh", ["-c", "echo pwn"]));
        await Assert.ThrowsAsync<McpException>(() => SmokeTestAsync(tools, "WI-SMOKE-02", "/bin/sh", ["-c", "echo pwn"]));
        await Assert.ThrowsAsync<McpException>(() => SmokeTestAsync(tools, "WI-SMOKE-02", "./dotnet", ["--version"]));
        await Assert.ThrowsAsync<McpException>(() => SmokeTestAsync(tools, "WI-SMOKE-02", "../dotnet", ["--version"]));
        await Assert.ThrowsAsync<McpException>(() => SmokeTestAsync(tools, "WI-SMOKE-02", @"C:\dotnet.exe", ["--version"]));

        // 3b) Reject invalid path-containing entries in FACTORY_MCP_ALLOWED_SMOKE_COMMANDS
        var toolsWithBadEnv = CreateTools(name =>
            name == FactorySmokeTestService.AllowedCommandsEnvVar ? "/usr/bin/env" : null);
        await Assert.ThrowsAsync<McpException>(() =>
            SmokeTestAsync(toolsWithBadEnv, "WI-SMOKE-02", "dotnet", ["--version"]));

        // 3c) Reject path traversal in relativeWorkingDirectory
        await Assert.ThrowsAsync<McpException>(() =>
            SmokeTestAsync(tools, "WI-SMOKE-02", "dotnet", ["--version"], relativeWorkingDirectory: "../"));

        // 3d) Reject invalid timeoutSeconds (> 120 or <= 0)
        await Assert.ThrowsAsync<McpException>(() =>
            SmokeTestAsync(tools, "WI-SMOKE-02", "dotnet", ["--version"], timeoutSeconds: 0));
        await Assert.ThrowsAsync<McpException>(() =>
            SmokeTestAsync(tools, "WI-SMOKE-02", "dotnet", ["--version"], timeoutSeconds: 121));

        // 4) Real execution generating > 12 KB stdout via `dotnet run --project LargeOutputApp --no-build`
        var largeJson = await SmokeTestAsync(
            tools,
            "WI-SMOKE-02",
            "dotnet",
            ["run", "--project", "LargeOutputApp", "--no-build"]);

        using var largeDoc = JsonDocument.Parse(largeJson);
        Assert.True(largeDoc.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.Equal(0, largeDoc.RootElement.GetProperty("exitCode").GetInt32());
        Assert.True(largeDoc.RootElement.GetProperty("outputTruncated").GetBoolean());

        var returnedOutput = largeDoc.RootElement.GetProperty("output").GetString()!;
        Assert.True(
            Encoding.UTF8.GetByteCount(returnedOutput) <= FactorySmokeTestService.MaxReturnedOutputBytes,
            $"Returned output exceeded 8 KB ({Encoding.UTF8.GetByteCount(returnedOutput)} bytes).");
        Assert.Contains("truncated at 8 KB", returnedOutput);

        var fullLogPath = largeDoc.RootElement.GetProperty("logFilePath").GetString()!;
        Assert.True(File.Exists(fullLogPath));
        var fullLogContent = await File.ReadAllTextAsync(fullLogPath);
        Assert.Contains("END-OF-LARGE-SMOKE-OUTPUT", fullLogContent);
        Assert.True(Encoding.UTF8.GetByteCount(fullLogContent) > 12_000);
    }

    [Fact]
    public async Task SmokeTest_EscalatedToHumanWithActiveWorktree_RunsAllowedCommand_AndHonorsTimeoutBounds()
    {
        InitializeCleanDotNetGitRepo(_repoRoot, withLargeOutputApp: false);
        var tools = CreateTools();

        await tools.InitAsync(
            _repoRoot,
            _stateDir,
            "WI-SMOKE-ESC",
            "Smoke from escalation",
            new FactorySpecArtifacts("docs/spec.md", "docs/adr.md"),
            new FactoryInitToolOptions(MaxAttempts: 1));
        await tools.ApproveSpecAsync(_stateDir, "WI-SMOKE-ESC", "carlos", humanApprovalConfirmed: true);
        await tools.RunAsync(_repoRoot, _stateDir, "WI-SMOKE-ESC", new FactoryRunToolOptions(UseStub: true));

        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var item = (await store.LoadAsync("WI-SMOKE-ESC"))!;
        item.RequestChanges("Need fix", "mcp:carlos");
        item.BeginVerification("stub");
        item.RecordVerificationFailure("Simulated failure to escalate");
        await store.SaveAsync(item);
        Assert.Equal(WorkItemState.EscalatedToHuman, item.State);
        Assert.True(item.WorkspaceIsolation is { IsActive: true });
        Assert.True(Directory.Exists(item.WorkspaceIsolation.WorktreePath));

        var defaultJson = await SmokeTestAsync(tools, "WI-SMOKE-ESC", "dotnet", ["--version"]);
        using (var doc = JsonDocument.Parse(defaultJson))
        {
            var root = doc.RootElement;
            Assert.Equal("EscalatedToHuman", root.GetProperty("workItemState").GetString());
            Assert.True(root.GetProperty("succeeded").GetBoolean());
            Assert.Equal(0, root.GetProperty("exitCode").GetInt32());
            Assert.False(root.GetProperty("timedOut").GetBoolean());
            Assert.Equal(FactorySmokeTestService.DefaultTimeoutSeconds, root.GetProperty("timeoutSeconds").GetInt32());
            Assert.Equal(30, FactorySmokeTestService.DefaultTimeoutSeconds);
            Assert.Equal(
                Path.GetFullPath(item.WorkspaceIsolation.WorktreePath),
                root.GetProperty("worktreePath").GetString());
            var logPath = root.GetProperty("logFilePath").GetString()!;
            Assert.True(File.Exists(logPath));
            Assert.StartsWith(Path.GetFullPath(Path.Combine(_stateDir, "logs")), Path.GetFullPath(logPath));
        }

        // Upper bound (120s) is accepted; 121 is rejected by the existing security test.
        var maxJson = await SmokeTestAsync(tools, "WI-SMOKE-ESC", "dotnet", ["--version"], timeoutSeconds: 120);
        using (var doc = JsonDocument.Parse(maxJson))
        {
            Assert.True(doc.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal(FactorySmokeTestService.MaxTimeoutSeconds, doc.RootElement.GetProperty("timeoutSeconds").GetInt32());
            Assert.Equal(120, FactorySmokeTestService.MaxTimeoutSeconds);
        }
    }

    [Fact]
    public async Task SmokeTest_CommandOutlivingTimeout_ReturnsTimedOut_KillsProcessTree_TruncatesOutput_AndPersistsLog()
    {
        InitializeCleanDotNetGitRepo(_repoRoot, withLargeOutputApp: false);
        var (executable, arguments, childPidFile) = CreateNoisySpawnChildAndSleepCommand(lineCount: 400, sleepSeconds: 30);
        var tools = CreateTools(name =>
            name == FactorySmokeTestService.AllowedCommandsEnvVar ? executable : null);

        await tools.InitAsync(
            _repoRoot,
            _stateDir,
            "WI-SMOKE-TIMEOUT",
            "Smoke timeout",
            new FactorySpecArtifacts("docs/spec.md", "docs/adr.md"));
        await tools.ApproveSpecAsync(_stateDir, "WI-SMOKE-TIMEOUT", "carlos", humanApprovalConfirmed: true);
        await tools.RunAsync(_repoRoot, _stateDir, "WI-SMOKE-TIMEOUT", new FactoryRunToolOptions(UseStub: true));

        var stopwatch = Stopwatch.StartNew();
        var json = await SmokeTestAsync(tools, "WI-SMOKE-TIMEOUT", executable, arguments, timeoutSeconds: 2);
        stopwatch.Stop();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("succeeded").GetBoolean());
        Assert.True(root.GetProperty("timedOut").GetBoolean());
        Assert.False(root.TryGetProperty("exitCode", out var exitCode) && exitCode.ValueKind != JsonValueKind.Null);
        Assert.Equal(2, root.GetProperty("timeoutSeconds").GetInt32());
        Assert.Contains("TIMED_OUT", root.GetProperty("summary").GetString());
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(20),
            $"Smoke test should stop at its 2s timeout instead of waiting for the 30s child (took {stopwatch.Elapsed}).");

        Assert.True(root.GetProperty("outputTruncated").GetBoolean());
        var returnedOutput = root.GetProperty("output").GetString()!;
        Assert.True(Encoding.UTF8.GetByteCount(returnedOutput) <= FactorySmokeTestService.MaxReturnedOutputBytes);
        Assert.Contains("truncated at 8 KB", returnedOutput);

        var logPath = root.GetProperty("logFilePath").GetString()!;
        Assert.StartsWith(Path.GetFullPath(Path.Combine(_stateDir, "logs")), Path.GetFullPath(logPath));
        var fullLog = await File.ReadAllTextAsync(logPath);
        Assert.Contains("TimedOut: True", fullLog);
        Assert.Contains("SMOKE_TIMEOUT_LINE_0400", fullLog);
        Assert.True(Encoding.UTF8.GetByteCount(fullLog) > FactorySmokeTestService.MaxReturnedOutputBytes);

        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.Exists(childPidFile), "Expected the smoke command to record its child PID before timing out.");
            var childPid = int.Parse(await File.ReadAllTextAsync(childPidFile), System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(
                await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(3)),
                $"Expected child process {childPid} to be killed with the entire process tree.");
        }
    }

    [Fact]
    public void SmokeTest_Utf8Truncation_NeverSplitsMultiByteCharacters()
    {
        var emojiPayload = string.Concat(Enumerable.Repeat("🚀✅", 3000)); // > 20 KB UTF-8
        var (truncated, wasTruncated) = FactorySmokeTestService.TruncateUtf8Safely(
            emojiPayload,
            FactorySmokeTestService.MaxReturnedOutputBytes,
            "/tmp/smoke.log");

        Assert.True(wasTruncated);
        Assert.True(Encoding.UTF8.GetByteCount(truncated) <= FactorySmokeTestService.MaxReturnedOutputBytes);
        Assert.DoesNotContain('\uFFFD', truncated);
        Assert.Contains("/tmp/smoke.log", truncated);
    }

    [Fact]
    public void PromptsAndResources_DirectMethods_ContainExpectedProtocolsAndTemplates()
    {
        var grill = FactoryMcpPrompts.GrillProtocol("Add CLI flag", "/repo", "/state", "WI-99");
        Assert.Contains("WI-99", grill);
        Assert.Contains("factory://guides/grill-spec-template", grill);
        Assert.Contains("factory_init", grill);

        var accept = FactoryMcpPrompts.AcceptanceProtocol("WI-99", "/state");
        Assert.Contains("factory_status", accept);
        Assert.Contains("factory_diff", accept);
        Assert.Contains("factory_smoke_test", accept);
        Assert.Contains("factory_accept", accept);

        Assert.Contains("Grill Readiness Criteria", FactoryMcpResources.GetGrillSpecTemplate());
        Assert.Contains("ProtectedPathPolicy", FactoryMcpResources.GetWorkflowRules());
        Assert.Equal(FactoryMcpResources.GuidesUriPrefix + "grill-spec-template", FactoryMcpResources.GrillSpecTemplateUri);
        Assert.Equal("factory://guides/workflow-rules", FactoryMcpResources.WorkflowRulesUri);
        Assert.Throws<InvalidOperationException>(() => EmbeddedGuideReader.Read("missing-guide"));
    }

    // Direct (non-RPC) tool calls have no MCP client to elicit from, so they exercise the ADR-012 guard that
    // ADR-013 keeps as the explicit 'confirmation-flag' opt-in.
    private static FactoryMcpTools CreateTools(Func<string, string?>? envReader = null) =>
        new(
            new FactoryWorkItemApplicationService(),
            new FactoryRunApplicationService(envReader),
            new FactorySmokeTestService(envReader),
            new FactoryMcpHitlOptions(FactoryMcpHitlMode.ConfirmationFlag),
            new GitWorktreeManager());

    private Task<string> SmokeTestAsync(
        FactoryMcpTools tools,
        string workItemId,
        string executable,
        string[] arguments,
        string? relativeWorkingDirectory = null,
        int? timeoutSeconds = null) =>
        tools.SmokeTestAsync(
            _stateDir,
            workItemId,
            executable,
            new FactorySmokeTestToolOptions(arguments, relativeWorkingDirectory, timeoutSeconds),
            actor: "carlos",
            humanApprovalConfirmed: true);

    private static Func<string, string?> ConfirmationFlagEnvironment =>
        static name => name == FactoryMcpHitlOptions.EnvironmentVariable ? FactoryMcpHitlOptions.ConfirmationFlagValue : null;

    // Emits > 8 KB of stdout, then spawns a long-lived child and records its PID so the test can
    // prove the whole process tree died. The PID file path travels as an argument, never interpolated into script text.
    private (string Executable, string[] Arguments, string ChildPidFile) CreateNoisySpawnChildAndSleepCommand(
        int lineCount,
        int sleepSeconds)
    {
        var childPidFile = Path.Combine(_tempRoot, "smoke-timeout-child.pid");
        var lines = lineCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sleep = sleepSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (OperatingSystem.IsWindows())
        {
            return (
                "cmd.exe",
                ["/c", $"for /L %i in (1,1,{lines}) do @echo SMOKE_TIMEOUT_LINE_0%i xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx & echo 0 > \"{childPidFile}\" & ping -n {sleepSeconds + 1} 127.0.0.1 > nul"],
                childPidFile);
        }

        const string script =
            "i=1; while [ $i -le \"$2\" ]; do printf 'SMOKE_TIMEOUT_LINE_%04d xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\\n' $i; i=$((i+1)); done; " +
            "sleep \"$3\" & CHILD_PID=$!; printf '%s' \"$CHILD_PID\" > \"$1\"; wait \"$CHILD_PID\"";
        return ("sh", ["-c", script, "sh", childPidFile, lines, sleep], childPidFile);
    }

    private static async Task<bool> WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }

    private static void WriteUncommittedSpecAndAdr(string repoRoot, string specRel, string adrRel)
    {
        var specPath = Path.Combine(repoRoot, specRel);
        var adrPath = Path.Combine(repoRoot, adrRel);
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(adrPath)!);
        File.WriteAllText(specPath, "# Spec\n\nMCP test spec.\n");
        File.WriteAllText(adrPath, "# ADR\n\nMCP test ADR.\n");
    }

    private static void InitializeCleanDotNetGitRepo(string repoRoot, bool withLargeOutputApp)
    {
        Directory.CreateDirectory(repoRoot);
        File.WriteAllText(
            Path.Combine(repoRoot, ".gitignore"),
            "bin/\nobj/\n");

        File.WriteAllText(
            Path.Combine(repoRoot, "Sample.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);

        File.WriteAllText(
            Path.Combine(repoRoot, "Class1.cs"),
            "namespace Sample; public static class Class1 { public static int Value => 42; }\n");

        if (withLargeOutputApp)
        {
            var appDir = Path.Combine(repoRoot, "LargeOutputApp");
            Directory.CreateDirectory(appDir);
            File.WriteAllText(
                Path.Combine(appDir, "LargeOutputApp.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(
                Path.Combine(appDir, "Program.cs"),
                """
                Console.WriteLine(new string('A', 12500));
                Console.WriteLine("END-OF-LARGE-SMOKE-OUTPUT");
                """);

            File.WriteAllText(
                Path.Combine(repoRoot, "Sample.slnx"),
                """
                <Solution>
                  <Project Path="Sample.csproj" />
                  <Project Path="LargeOutputApp/LargeOutputApp.csproj" />
                </Solution>
                """);
        }

        RunGit(repoRoot, "init", "-b", "main");
        RunGit(repoRoot, "config", "user.email", "test@example.com");
        RunGit(repoRoot, "config", "user.name", "Test User");
        RunGit(repoRoot, "add", ".");
        RunGit(repoRoot, "commit", "-m", "chore: initial sample repo");
    }

    private static void RunGit(string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(
            process.ExitCode == 0,
            $"git {string.Join(' ', args)} failed ({process.ExitCode}): {stdout} {stderr}");
    }
}
