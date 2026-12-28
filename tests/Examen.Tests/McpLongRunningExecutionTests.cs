using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Text.Json;
using Examen.Agents.Providers;
using Examen.Core.Domain;
using Examen.Infrastructure.Git;
using Examen.Infrastructure.Persistence;
using Examen.Mcp;
using Examen.Mcp.Runs;
using Examen.Orchestrator.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Examen.Tests;

/// <summary>
/// ADR-018 Decision 1: examen_run_start / examen_run_status / examen_run_cancel, progress for examen_run, shared
/// single-flight, the active-run cap, bounded history, secret-safe errors and graceful shutdown. Runs are paused by a
/// gated fake chat client (TaskCompletionSource), never by sleeping.
/// </summary>
public sealed class McpLongRunningExecutionTests : IDisposable
{
    private const string LeakedSecret = "leaked-secret-value";

    private readonly string _tempRoot;
    private readonly string _stateDir;
    private readonly string _workspaceRoot;
    private readonly HitlWorkItemSeeder _seeder;

    public McpLongRunningExecutionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-adr018-mcp-{Guid.NewGuid():N}");
        _stateDir = Path.Combine(_tempRoot, "state");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        Directory.CreateDirectory(_stateDir);
        Directory.CreateDirectory(_workspaceRoot);
        _seeder = new HitlWorkItemSeeder(_stateDir);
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
        catch (IOException)
        {
            // Best-effort cleanup of temp test directories.
        }
    }

    [Fact]
    public void Options_DefaultsMatchAdr()
    {
        var options = new McpBackgroundRunOptions();
        Assert.Equal(4, options.MaxConcurrentRuns);
        Assert.Equal(50, options.MaxRetainedCompletedRuns);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ShutdownGracePeriod);
    }

    [Fact]
    public async Task RunStart_ReturnsImmediately_StatusReportsProgress_AndLongPollReturnsCompletedPayload()
    {
        await SeedImplementingAsync("WI-BG-1");
        var script = new GatedChatScript();
        await using var session = await RunToolsSession.StartAsync(script.CreateClient);

        var start = await session.CallJsonAsync("examen_run_start", RunArgs("WI-BG-1"));
        var runId = start.GetProperty("runId").GetString()!;
        Assert.Equal("running", start.GetProperty("status").GetString());
        Assert.Equal("WI-BG-1", start.GetProperty("workItemId").GetString());
        Assert.Equal("Implementing", start.GetProperty("initialState").GetString());
        Assert.True(start.TryGetProperty("startedAtUtc", out _));
        Assert.Equal(32, runId.Length);

        await script.Entered.WaitAsync();
        var running = await session.CallJsonAsync("examen_run_status", new() { ["runId"] = runId });
        Assert.Equal("running", running.GetProperty("status").GetString());
        var liveMessage = running.GetProperty("latestProgressMessage").GetString();
        Assert.False(string.IsNullOrWhiteSpace(liveMessage));
        Assert.DoesNotContain("Background run started", liveMessage);
        Assert.Equal(JsonValueKind.Null, ValueKindOrNull(running, "completedAtUtc"));
        Assert.Equal("Implementing", running.GetProperty("workItem").GetProperty("state").GetString());

        var longPoll = session.CallJsonAsync("examen_run_status", new() { ["runId"] = runId, ["waitSeconds"] = 30 });
        script.Release();
        var completed = await longPoll;

        Assert.Equal("completed", completed.GetProperty("status").GetString());
        Assert.True(completed.GetProperty("elapsedMs").GetInt64() >= 0);
        Assert.True(completed.TryGetProperty("completedAtUtc", out _));
        var workItem = completed.GetProperty("workItem");
        Assert.Equal("EscalatedToHuman", workItem.GetProperty("state").GetString());
        Assert.True(workItem.GetProperty("finOps").GetProperty("executionHistory").GetArrayLength() > 0);
        Assert.Equal(300, workItem.GetProperty("finOps").GetProperty("totalTokens").GetInt64());

        // Cancelling a finished run is an idempotent no-op that reports its final status.
        var cancelAfterCompletion = await session.CallJsonAsync("examen_run_cancel", new() { ["runId"] = runId, ["waitSeconds"] = 0 });
        Assert.Equal("completed", cancelAfterCompletion.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(WorkItemState.AwaitingSpecApproval)]
    [InlineData(WorkItemState.AwaitingAcceptance)]
    [InlineData(WorkItemState.EscalatedToHuman)]
    [InlineData(WorkItemState.Accepted)]
    public async Task RunStart_RejectsNonRunnableStates_WithoutMutatingState(WorkItemState state)
    {
        await SeedInStateAsync("WI-NR", state);
        var before = await File.ReadAllTextAsync(_seeder.WorkItemFile("WI-NR"));
        await using var session = await RunToolsSession.StartAsync(new GatedChatScript().CreateClient);

        var error = await session.CallErrorAsync("examen_run_start", RunArgs("WI-NR"));

        Assert.Contains("no autonomous step", error);
        Assert.Equal(before, await File.ReadAllTextAsync(_seeder.WorkItemFile("WI-NR")));
    }

    [Fact]
    public async Task RunStart_RejectsUnknownWorkItemAndInvalidInputs()
    {
        await SeedImplementingAsync("WI-IN");
        await using var session = await RunToolsSession.StartAsync(new GatedChatScript().CreateClient);

        Assert.Contains("not found", await session.CallErrorAsync("examen_run_start", RunArgs("WI-MISSING")));
        var badOptions = RunArgs("WI-IN");
        badOptions["options"] = new Dictionary<string, object?> { ["noWorktree"] = true, ["maxIterations"] = 0 };
        Assert.Contains("MaxIterations", await session.CallErrorAsync("examen_run_start", badOptions));
        var overlapping = RunArgs("WI-IN");
        overlapping["stateDir"] = Path.Combine(_workspaceRoot, "nested-state");
        await session.CallErrorAsync("examen_run_start", overlapping);
    }

    [Fact]
    public async Task SingleFlight_IsSharedBetweenBackgroundAndSynchronousRuns()
    {
        await SeedImplementingAsync("WI-SF-1");
        await SeedImplementingAsync("WI-SF-2");
        var script = new GatedChatScript();
        await using var session = await RunToolsSession.StartAsync(script.CreateClient);

        var start = await session.CallJsonAsync("examen_run_start", RunArgs("WI-SF-1"));
        await script.Entered.WaitAsync();
        var snapshotWhileRunning = await File.ReadAllTextAsync(_seeder.WorkItemFile("WI-SF-1"));

        Assert.Contains("already has an active run", await session.CallErrorAsync("examen_run_start", RunArgs("WI-SF-1")));
        Assert.Contains("already has an active run", await session.CallErrorAsync("examen_run", RunArgs("WI-SF-1")));
        Assert.Equal(snapshotWhileRunning, await File.ReadAllTextAsync(_seeder.WorkItemFile("WI-SF-1")));

        // A synchronous examen_run holds the slot too: a background start on the same work item is refused meanwhile.
        var syncRun = session.Client.CallToolAsync("examen_run", RunArgs("WI-SF-2")).AsTask();
        await script.Entered.WaitAsync();
        Assert.Contains("already has an active run", await session.CallErrorAsync("examen_run_start", RunArgs("WI-SF-2")));

        script.Release();
        var syncResult = await syncRun;
        Assert.NotEqual(true, syncResult.IsError);
        var finished = await session.CallJsonAsync("examen_run_status", new() { ["runId"] = start.GetProperty("runId").GetString(), ["waitSeconds"] = 30 });
        Assert.Equal("completed", finished.GetProperty("status").GetString());
    }

    [Fact]
    public async Task SingleFlight_RejectsIntermediateSymlinkAliasForSameState()
    {
        var alias = Path.Combine(_tempRoot, "alias");
        try
        {
            Directory.CreateSymbolicLink(alias, _tempRoot);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            return;
        }

        await SeedImplementingAsync("WI-SF-LINK");
        var script = new GatedChatScript();
        await using var session = await RunToolsSession.StartAsync(script.CreateClient);
        try
        {
            var start = await session.CallJsonAsync("examen_run_start", RunArgs("WI-SF-LINK"));
            await script.Entered.WaitAsync();
            var aliasedArgs = RunArgs("WI-SF-LINK");
            aliasedArgs["stateDir"] = Path.Combine(alias, "state");
            Assert.Contains("already has an active run", await session.CallErrorAsync("examen_run", aliasedArgs));
            script.Release();
            var finished = await session.CallJsonAsync("examen_run_status", new()
            {
                ["runId"] = start.GetProperty("runId").GetString(),
                ["waitSeconds"] = 30
            });
            Assert.Equal("completed", finished.GetProperty("status").GetString());
        }
        finally
        {
            script.Release();
        }
    }

    [Fact]
    public async Task SynchronousRun_EmitsProgressNotifications_WhenClientSendsProgressToken()
    {
        const string StartedMessage = "examen_run started for work item 'WI-PROG'";
        await SeedImplementingAsync("WI-PROG");
        var script = new GatedChatScript();
        await using var session = await RunToolsSession.StartAsync(script.CreateClient);
        var progress = new CollectingProgress();

        // The gated agent keeps the tools/call open, so the notification is delivered while the client still listens
        // on its progressToken (the client drops progress that arrives after the response).
        var callTask = session.Client.CallToolAsync("examen_run", RunArgs("WI-PROG"), progress).AsTask();
        await progress.WaitForMessageAsync(StartedMessage).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(callTask.IsCompleted);

        script.Release();
        var result = await callTask;

        Assert.NotEqual(true, result.IsError);
        Assert.Contains(progress.Messages, static message => message.Contains(StartedMessage, StringComparison.Ordinal));
        Assert.Equal("EscalatedToHuman", ParseText(result).GetProperty("state").GetString());
    }

    [Fact]
    public async Task RunStatus_ValidatesWaitSecondsAndRunId()
    {
        await SeedImplementingAsync("WI-VAL");
        await using var session = await RunToolsSession.StartAsync(static _ => new ThrowingChatClient(new InvalidOperationException("model offline")));
        var runId = (await session.CallJsonAsync("examen_run_start", RunArgs("WI-VAL"))).GetProperty("runId").GetString();

        Assert.Contains("waitSeconds", await session.CallErrorAsync("examen_run_status", new() { ["runId"] = runId, ["waitSeconds"] = -1 }));
        Assert.Contains("waitSeconds", await session.CallErrorAsync("examen_run_status", new() { ["runId"] = runId, ["waitSeconds"] = 31 }));
        Assert.Contains("waitSeconds", await session.CallErrorAsync("examen_run_cancel", new() { ["runId"] = runId, ["waitSeconds"] = -1 }));
        Assert.Contains("waitSeconds", await session.CallErrorAsync("examen_run_cancel", new() { ["runId"] = runId, ["waitSeconds"] = 16 }));
        Assert.Contains("Unknown runId", await session.CallErrorAsync("examen_run_status", new() { ["runId"] = "deadbeef" }));
        Assert.Contains("Unknown runId", await session.CallErrorAsync("examen_run_cancel", new() { ["runId"] = "deadbeef" }));

        var done = await session.CallJsonAsync("examen_run_status", new() { ["runId"] = runId, ["waitSeconds"] = 30 });
        Assert.Equal("completed", done.GetProperty("status").GetString());
        var cancelAtMax = await session.CallJsonAsync("examen_run_cancel", new() { ["runId"] = runId, ["waitSeconds"] = 15 });
        Assert.Equal("completed", cancelAtMax.GetProperty("status").GetString());
    }

    [Fact]
    public async Task RunStatus_ProviderConfigurationFailure_IsRedacted()
    {
        await SeedImplementingAsync("WI-CFG");
        var leaky = new HttpRequestException($"HTTP 401 (Unauthorized) api-key: {LeakedSecret}", inner: null, HttpStatusCode.Unauthorized);
        await using var session = await RunToolsSession.StartAsync(_ => new ThrowingChatClient(leaky));
        var runId = (await session.CallJsonAsync("examen_run_start", RunArgs("WI-CFG"))).GetProperty("runId").GetString();

        var (status, raw) = await session.CallJsonWithRawAsync("examen_run_status", new() { ["runId"] = runId, ["waitSeconds"] = 30 });

        Assert.Equal("failed", status.GetProperty("status").GetString());
        Assert.Equal("configuration", status.GetProperty("errorKind").GetString());
        Assert.Contains("role 'coding'", status.GetProperty("error").GetString());
        Assert.DoesNotContain(LeakedSecret, raw);
        Assert.DoesNotContain(" at Examen.", raw);
    }

    [Fact]
    public async Task RunStatus_UnexpectedFailure_ShowsOnlyGenericMessage()
    {
        await SeedImplementingAsync("WI-UNX");
        await using var session = await RunToolsSession.StartAsync(
            static _ => throw new InvalidOperationException($"socket died; api-key: {LeakedSecret}"));
        var runId = (await session.CallJsonAsync("examen_run_start", RunArgs("WI-UNX"))).GetProperty("runId").GetString();

        var (status, raw) = await session.CallJsonWithRawAsync("examen_run_status", new() { ["runId"] = runId, ["waitSeconds"] = 30 });

        Assert.Equal("failed", status.GetProperty("status").GetString());
        Assert.Equal("unexpected", status.GetProperty("errorKind").GetString());
        Assert.Equal(McpRunErrorSanitizer.UnexpectedErrorMessage, status.GetProperty("error").GetString());
        Assert.DoesNotContain(LeakedSecret, raw);
        Assert.DoesNotContain("socket died", raw);
        Assert.DoesNotContain(" at ", status.GetProperty("error").GetString());
    }

    [Fact]
    public async Task RunCancel_CancelsActiveRun_IsIdempotent_AndPersistsSpentTelemetry()
    {
        await SeedImplementingAsync("WI-CAN");
        var script = new GatedChatScript();
        await using var session = await RunToolsSession.StartAsync(script.CreateClient);
        var runId = (await session.CallJsonAsync("examen_run_start", RunArgs("WI-CAN"))).GetProperty("runId").GetString();
        await script.Entered.WaitAsync();

        var cancelled = await session.CallJsonAsync("examen_run_cancel", new() { ["runId"] = runId, ["waitSeconds"] = 15 });
        var again = await session.CallJsonAsync("examen_run_cancel", new() { ["runId"] = runId });

        Assert.Equal("cancelled", cancelled.GetProperty("status").GetString());
        Assert.Equal("cancelled", again.GetProperty("status").GetString());
        Assert.Equal("Implementing", cancelled.GetProperty("workItem").GetProperty("state").GetString());

        var persisted = await _seeder.LoadAsync("WI-CAN");
        Assert.Equal(WorkItemState.Implementing, persisted.State);
        Assert.Equal(0, persisted.FailedAttemptCount);
        var record = Assert.Single(persisted.ExecutionHistory);
        Assert.Equal(ExecutionStage.Implementing, record.Stage);
        Assert.Equal(AgentStopReason.Cancelled, record.StopReason);
        Assert.False(record.Succeeded);
        Assert.Equal(2, record.IterationsUsed);
        Assert.Equal(150, record.TokenUsage!.TotalTokens);
    }

    [Fact]
    public async Task Manager_EnforcesMaxConcurrentRuns_WithoutMutatingState()
    {
        await SeedImplementingAsync("WI-CAP-1");
        await SeedImplementingAsync("WI-CAP-2");
        await SeedImplementingAsync("WI-CAP-3");
        var script = new GatedChatScript();
        await using var manager = CreateManager(script.CreateClient, new McpBackgroundRunOptions { MaxConcurrentRuns = 2 });

        await manager.StartRunAsync(RunRequest("WI-CAP-1"));
        await manager.StartRunAsync(RunRequest("WI-CAP-2"));
        var before = await File.ReadAllTextAsync(_seeder.WorkItemFile("WI-CAP-3"));

        var refused = await Assert.ThrowsAsync<McpException>(() => manager.StartRunAsync(RunRequest("WI-CAP-3")));

        Assert.Contains("limit reached (2 active runs)", refused.Message);
        Assert.Equal(2, manager.ActiveRunCount);
        Assert.Equal(before, await File.ReadAllTextAsync(_seeder.WorkItemFile("WI-CAP-3")));
    }

    [Fact]
    public async Task Manager_StatusWait_ForwardsLiveProgress()
    {
        await SeedImplementingAsync("WI-FWD");
        var script = new GatedChatScript();
        await using var manager = CreateManager(script.CreateClient);
        var start = await manager.StartRunAsync(RunRequest("WI-FWD"));
        await script.Entered.WaitAsync();
        var forwarded = new CollectingStringProgress();

        var wait = manager.WaitAsync(start.RunId, TimeSpan.FromSeconds(30), forwarded);
        script.Release();
        var snapshot = await wait;

        Assert.Equal(McpBackgroundRunStatus.Completed, snapshot.Status);
        Assert.NotEmpty(forwarded.Messages);
    }

    [Fact]
    public async Task Manager_KeepsBoundedFifoHistory()
    {
        string[] ids = ["WI-H-1", "WI-H-2", "WI-H-3"];
        foreach (var id in ids)
        {
            await SeedImplementingAsync(id);
        }

        await using var manager = CreateManager(
            static _ => new ThrowingChatClient(new InvalidOperationException("model offline")),
            new McpBackgroundRunOptions { MaxRetainedCompletedRuns = 2 });
        var runIds = new List<string>();
        foreach (var id in ids)
        {
            var started = await manager.StartRunAsync(RunRequest(id));
            var finished = await manager.WaitAsync(started.RunId, TimeSpan.FromSeconds(30), progress: null);
            Assert.Equal(McpBackgroundRunStatus.Completed, finished.Status);
            runIds.Add(started.RunId);
        }

        Assert.Equal(2, manager.RetainedFinishedRunCount);
        Assert.Equal(0, manager.ActiveRunCount);
        Assert.Throws<McpException>(() => manager.GetSnapshot(runIds[0]));
        Assert.Equal(McpBackgroundRunStatus.Completed, manager.GetSnapshot(runIds[1]).Status);
        Assert.Equal(McpBackgroundRunStatus.Completed, manager.GetSnapshot(runIds[2]).Status);
        Assert.Equal(3, runIds.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manager_Shutdown_CancelsActiveRuns_AndLetsThemPersistTelemetry(bool viaDispose)
    {
        await SeedImplementingAsync("WI-STOP");
        var script = new GatedChatScript();
        var manager = CreateManager(script.CreateClient);
        var start = await manager.StartRunAsync(RunRequest("WI-STOP"));
        await script.Entered.WaitAsync();

        if (viaDispose)
        {
            await manager.DisposeAsync();
        }
        else
        {
            await manager.StopAsync(CancellationToken.None);
        }

        Assert.Equal(McpBackgroundRunStatus.Cancelled, manager.GetSnapshot(start.RunId).Status);
        var record = Assert.Single((await _seeder.LoadAsync("WI-STOP")).ExecutionHistory);
        Assert.Equal(AgentStopReason.Cancelled, record.StopReason);
        await Assert.ThrowsAsync<McpException>(() => manager.StartRunAsync(RunRequest("WI-STOP")));
        await manager.DisposeAsync();
    }

    [Fact]
    public void ProgressReporter_MapsToNumberedRedactedNotifications()
    {
        var target = new CollectingProgress();
        var reporter = new McpProgressReporter(target);

        reporter.Report("first");
        reporter.Report("  ");
        reporter.Report($"Authorization: Bearer {LeakedSecret}");
        new McpProgressReporter(null).Report("ignored without a progress token");

        Assert.Equal(2, target.Values.Count);
        Assert.Equal(1, target.Values[0].Progress);
        Assert.Equal(2, target.Values[1].Progress);
        Assert.DoesNotContain(LeakedSecret, target.Values[1].Message);
    }

    private static McpBackgroundRunManager CreateManager(Func<LlmProviderOptions, IChatClient> chatClientFactory, McpBackgroundRunOptions? options = null) =>
        new(new ExamenRunApplicationService(ProviderEnvironment, chatClientFactory, new GitWorktreeManager()), options);

    private RunWorkItemRequest RunRequest(string id) => new()
    {
        WorkspacePath = _workspaceRoot,
        StateDir = _stateDir,
        WorkItemId = id,
        NoWorktree = true,
        SkipReview = true
    };

    private Dictionary<string, object?> RunArgs(string id) => new()
    {
        ["workspacePath"] = _workspaceRoot,
        ["stateDir"] = _stateDir,
        ["workItemId"] = id,
        ["options"] = new Dictionary<string, object?> { ["noWorktree"] = true, ["skipReview"] = true }
    };

    // maxAttempts 1: one failed coding attempt escalates, so a finished run never reaches real build verification.
    private async Task SeedImplementingAsync(string id)
    {
        var item = WorkItemContext.Create(id, $"ADR-018 run {id}", maxAttempts: 1);
        item.SubmitForSpecApproval("docs/spec.md", "docs/adr.md");
        item.ApproveSpec();
        await _seeder.Store.SaveAsync(item);
    }

    private async Task SeedInStateAsync(string id, WorkItemState state)
    {
        switch (state)
        {
            case WorkItemState.AwaitingSpecApproval:
                await _seeder.SeedAwaitingSpecApprovalAsync(id);
                break;
            case WorkItemState.EscalatedToHuman:
                await _seeder.SeedEscalatedAsync(id);
                break;
            default:
                await _seeder.SeedAwaitingAcceptanceAsync(id);
                if (state == WorkItemState.Accepted)
                {
                    var item = await _seeder.LoadAsync(id);
                    item.Accept("seed");
                    await _seeder.Store.SaveAsync(item);
                }

                break;
        }
    }

    private static JsonValueKind ValueKindOrNull(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.ValueKind : JsonValueKind.Null;

    private static JsonElement ParseText(CallToolResult result)
    {
        using var document = JsonDocument.Parse(Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        return document.RootElement.Clone();
    }

    private static Func<string, string?> ProviderEnvironment
    {
        get
        {
            var env = new Dictionary<string, string?>
            {
                [AzureOpenAiOptions.EndpointEnvVar] = "https://example.openai.azure.com/",
                [AzureOpenAiOptions.DeploymentNameEnvVar] = "gpt-5-mini",
                [AzureOpenAiOptions.ApiKeyEnvVar] = LeakedSecret
            };
            return key => env.TryGetValue(key, out var value) ? value : null;
        }
    }

    private sealed class RunToolsSession : IAsyncDisposable
    {
        private readonly Pipe _clientToServer;
        private readonly Pipe _serverToClient;
        private readonly IHost _host;

        private RunToolsSession(Pipe clientToServer, Pipe serverToClient, IHost host, McpClient client)
        {
            _clientToServer = clientToServer;
            _serverToClient = serverToClient;
            _host = host;
            Client = client;
        }

        public McpClient Client { get; }

        public static async Task<RunToolsSession> StartAsync(Func<LlmProviderOptions, IChatClient> chatClientFactory)
        {
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var builder = Host.CreateEmptyApplicationBuilder(settings: null);
            builder.Logging.ClearProviders();
            ExamenMcpHostBuilder
                .AddExamenMcpServices(builder.Services, ProviderEnvironment, chatClientFactory)
                .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream());

            var host = builder.Build();
            await host.StartAsync();
            var transport = new StreamClientTransport(
                serverInput: clientToServer.Writer.AsStream(),
                serverOutput: serverToClient.Reader.AsStream());
            var client = await McpClient.CreateAsync(transport);
            return new RunToolsSession(clientToServer, serverToClient, host, client);
        }

        public async Task<JsonElement> CallJsonAsync(string tool, Dictionary<string, object?> args) =>
            (await CallJsonWithRawAsync(tool, args)).Json;

        public async Task<(JsonElement Json, string Raw)> CallJsonWithRawAsync(string tool, Dictionary<string, object?> args)
        {
            var result = await Client.CallToolAsync(tool, args);
            var text = Assert.IsType<TextContentBlock>(result.Content[0]).Text;
            Assert.True(result.IsError != true, $"'{tool}' failed: {text}");
            using var document = JsonDocument.Parse(text);
            return (document.RootElement.Clone(), text);
        }

        public async Task<string> CallErrorAsync(string tool, Dictionary<string, object?> args)
        {
            var result = await Client.CallToolAsync(tool, args);
            Assert.True(result.IsError, $"Expected '{tool}' to fail.");
            return Assert.IsType<TextContentBlock>(result.Content[0]).Text;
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

    // Every chat client created from one script shares its gate. Each client answers its first turn with a tool call
    // (spending 150 tokens), parks its second turn on the gate, and after release fails with a non-configuration
    // error, so the attempt ends Failed and the item (maxAttempts 1) escalates without running real verification.
    private sealed class GatedChatScript
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SemaphoreSlim Entered { get; } = new(0);

        public Func<LlmProviderOptions, IChatClient> CreateClient => _ => new GatedChatClient(this);

        public void Release() => _gate.TrySetResult();

        private sealed class GatedChatClient(GatedChatScript script) : IChatClient
        {
            private int _turn;

            public async Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                var turn = Interlocked.Increment(ref _turn);
                if (turn == 2)
                {
                    script.Entered.Release();
                    await script._gate.Task.WaitAsync(cancellationToken);
                }

                if (turn > 2)
                {
                    throw new InvalidOperationException("model offline");
                }

                return new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    [new FunctionCallContent($"call-{turn}", "list_files", new Dictionary<string, object?>())]))
                {
                    Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 50, TotalTokenCount = 150 }
                };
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
    }

    private sealed class ThrowingChatClient(Exception exception) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ChatResponse>(exception);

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

    private sealed class CollectingProgress : IProgress<ProgressNotificationValue>
    {
        private readonly Lock _gate = new();
        private readonly List<ProgressNotificationValue> _values = [];
        private readonly List<(string Fragment, TaskCompletionSource Signal)> _waiters = [];

        public IReadOnlyList<ProgressNotificationValue> Values
        {
            get
            {
                lock (_gate)
                {
                    return [.. _values];
                }
            }
        }

        public IEnumerable<string> Messages => Values.Select(static value => value.Message ?? string.Empty);

        // Completes once a report whose message contains the fragment has arrived (including one received earlier).
        public Task WaitForMessageAsync(string fragment)
        {
            lock (_gate)
            {
                if (_values.Any(value => Matches(value, fragment)))
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((fragment, signal));
                return signal.Task;
            }
        }

        public void Report(ProgressNotificationValue value)
        {
            TaskCompletionSource[] satisfied;
            lock (_gate)
            {
                _values.Add(value);
                satisfied = [.. _waiters.Where(waiter => Matches(value, waiter.Fragment)).Select(static waiter => waiter.Signal)];
                _waiters.RemoveAll(waiter => satisfied.Contains(waiter.Signal));
            }

            foreach (var signal in satisfied)
            {
                signal.TrySetResult();
            }
        }

        private static bool Matches(ProgressNotificationValue value, string fragment) =>
            value.Message?.Contains(fragment, StringComparison.Ordinal) == true;
    }

    private sealed class CollectingStringProgress : IProgress<string>
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages;

        public void Report(string value) => _messages.Enqueue(value);
    }
}
