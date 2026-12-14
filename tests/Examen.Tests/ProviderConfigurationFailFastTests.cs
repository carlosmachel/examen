using System.Globalization;
using System.Net;
using Examen.Agents.Providers;
using Examen.Agents.Stubs;
using Examen.Cli;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Git;
using Examen.Infrastructure.Persistence;
using Examen.Mcp;
using Examen.Mcp.Tools;
using Examen.Orchestrator.Application;
using Examen.Orchestrator.Engine;
using Examen.Orchestrator.Simulation;
using Microsoft.Extensions.AI;
using ModelContextProtocol;

namespace Examen.Tests;

/// <summary>
/// ADR-017 Decisions 1, 3, 4: a provider configuration error aborts the loop without consuming an attempt,
/// preserves FSM state and evidence, persists telemetry, and maps to the CLI/MCP configuration-error surfaces.
/// </summary>
public sealed class ProviderConfigurationFailFastTests : IDisposable
{
    private const string LeakedSecret = "leaked-secret-value";
    private const string PreviousFailure = "CS0103: previous verification failure";
    private const string SanitizedEndpoint = "https://example.openai.azure.com/";
    private static readonly string[] ModifiedFiles = ["src/Parser.cs"];

    private static readonly StageExecutionMetadata CodingMetadata = new("azure-openai", "gpt-5-mini", Endpoint: SanitizedEndpoint);
    private static readonly StageExecutionMetadata ReviewMetadata = new("openai", "gpt-5-review", Endpoint: "https://api.openai.com/v1");

    private readonly string _tempRoot;
    private readonly string _stateDir;
    private readonly string _workspaceRoot;

    public ProviderConfigurationFailFastTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-adr017-tests-{Guid.NewGuid():N}");
        _stateDir = Path.Combine(_tempRoot, "state");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        Directory.CreateDirectory(_stateDir);
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private string WorkItemsDirectory => Path.Combine(_stateDir, "work-items");

    // Decision 1, 3, 4 (regardless of Succeeded)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Implementing_ConfigurationError_FailsFast_PreservesState_PersistsTelemetry_AndThrows(bool succeeded)
    {
        var store = await CreateStoreWithPreviouslyFailedImplementingItemAsync("WI-1711");
        var before = (await store.LoadAsync("WI-1711"))!;
        var agent = new ScriptedCodingAgent([ConfigurationError(succeeded)]);
        var verifier = new CountingVerifier();
        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null, new WorkflowTelemetryMetadata(Coding: CodingMetadata));

        var exception = await Assert.ThrowsAsync<ProviderConfigurationException>(() => engine.RunAutonomousLoopAsync("WI-1711"));

        Assert.Equal(1, agent.CallCount);
        Assert.Equal(0, verifier.CallCount);
        Assert.Equal("coding", exception.Role);
        Assert.Equal("azure-openai", exception.Provider);
        Assert.Equal("gpt-5-mini", exception.Model);
        Assert.Equal(SanitizedEndpoint, exception.Endpoint);
        Assert.Contains("role 'coding'", exception.Message);
        Assert.Contains("provider='azure-openai'", exception.Message);
        Assert.Contains("model='gpt-5-mini'", exception.Message);
        Assert.Contains($"endpoint='{SanitizedEndpoint}'", exception.Message);
        Assert.Contains("AADSTS50020", exception.Message);

        var persisted = (await store.LoadAsync("WI-1711"))!;
        Assert.Equal(WorkItemState.Implementing, persisted.State);
        Assert.Equal(1, persisted.FailedAttemptCount);
        Assert.Equal(PreviousFailure, persisted.LastFailureReason);
        Assert.Equal(before.TransitionHistory.Count, persisted.TransitionHistory.Count);

        var record = persisted.ExecutionHistory[^1];
        Assert.Equal(ExecutionStage.Implementing, record.Stage);
        Assert.Equal(2, record.AttemptNumber);
        Assert.False(record.Succeeded);
        Assert.Equal(AgentStopReason.ConfigurationError, record.StopReason);
        Assert.Equal("azure-openai", record.Provider);
        Assert.Equal("gpt-5-mini", record.Model);
        Assert.NotNull(record.TokenUsage);
    }

    // Decision 3: once the provider is fixed, the same work item resumes from Implementing without lost attempts.
    [Fact]
    public async Task Implementing_ConfigurationError_ThenFixedAgent_SucceedsCleanly()
    {
        var store = await CreateStoreWithPreviouslyFailedImplementingItemAsync("WI-1712");
        var brokenEngine = new WorkflowEngine(store, new ScriptedCodingAgent([ConfigurationError(false)]), new CountingVerifier(), reviewAgent: null);
        await Assert.ThrowsAsync<ProviderConfigurationException>(() => brokenEngine.RunAutonomousLoopAsync("WI-1712"));

        var fixedAgent = new ScriptedCodingAgent([Completed()]);
        var verifier = new CountingVerifier();
        var fixedEngine = new WorkflowEngine(store, fixedAgent, verifier, new StubReviewAgent());

        var result = await fixedEngine.RunAutonomousLoopAsync("WI-1712");

        Assert.Equal(WorkItemState.AwaitingAcceptance, result.State);
        Assert.Equal(1, result.FailedAttemptCount);
        Assert.Equal(1, fixedAgent.CallCount);
        Assert.Equal(1, verifier.CallCount);
    }

    // Decision 3, 4 (regardless of IsApproved/Succeeded)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reviewing_ConfigurationError_FailsFast_PreservesEvidence_AndThrows(bool succeeded)
    {
        var store = await CreateStoreWithReviewingItemAsync("WI-1713");
        var before = (await store.LoadAsync("WI-1713"))!;
        var codingAgent = new ScriptedCodingAgent([]);
        var verifier = new CountingVerifier();
        var reviewAgent = new CountingReviewAgent([ReviewConfigurationError(succeeded)]);
        var engine = new WorkflowEngine(store, codingAgent, verifier, reviewAgent, new WorkflowTelemetryMetadata(Review: ReviewMetadata));

        var exception = await Assert.ThrowsAsync<ProviderConfigurationException>(() => engine.RunAutonomousLoopAsync("WI-1713"));

        Assert.Equal(1, reviewAgent.CallCount);
        Assert.Equal(0, codingAgent.CallCount);
        Assert.Equal(0, verifier.CallCount);
        Assert.Equal("review", exception.Role);
        Assert.Contains("role 'review'", exception.Message);
        Assert.Contains("provider='openai'", exception.Message);
        Assert.Contains("model='gpt-5-review'", exception.Message);
        Assert.Contains("endpoint='https://api.openai.com/v1'", exception.Message);

        var persisted = (await store.LoadAsync("WI-1713"))!;
        Assert.Equal(WorkItemState.Reviewing, persisted.State);
        Assert.Equal(before.FailedAttemptCount, persisted.FailedAttemptCount);
        Assert.Equal(before.LastFailureReason, persisted.LastFailureReason);
        Assert.Equal(before.Evidence, persisted.Evidence);
        Assert.Equal(before.TransitionHistory.Count, persisted.TransitionHistory.Count);

        var record = persisted.ExecutionHistory[^1];
        Assert.Equal(ExecutionStage.Reviewing, record.Stage);
        Assert.False(record.Succeeded);
        Assert.Equal(AgentStopReason.ConfigurationError, record.StopReason);
        Assert.Equal("openai", record.Provider);
        Assert.Equal("gpt-5-review", record.Model);
    }

    // Decision 3: a re-run resumes directly in Reviewing, without re-running coding or verification.
    [Fact]
    public async Task Reviewing_ConfigurationError_ThenFixedReviewer_ResumesInReviewing()
    {
        var store = await CreateStoreWithReviewingItemAsync("WI-1714");
        var brokenEngine = new WorkflowEngine(
            store,
            new ScriptedCodingAgent([]),
            new CountingVerifier(),
            new CountingReviewAgent([ReviewConfigurationError(false)]));
        await Assert.ThrowsAsync<ProviderConfigurationException>(() => brokenEngine.RunAutonomousLoopAsync("WI-1714"));

        var codingAgent = new ScriptedCodingAgent([]);
        var verifier = new CountingVerifier();
        var reviewer = new CountingReviewAgent([new ReviewResult(true, "Approved.", [])]);
        var result = await new WorkflowEngine(store, codingAgent, verifier, reviewer).RunAutonomousLoopAsync("WI-1714");

        Assert.Equal(WorkItemState.AwaitingAcceptance, result.State);
        Assert.Equal(0, codingAgent.CallCount);
        Assert.Equal(0, verifier.CallCount);
        Assert.Equal(1, reviewer.CallCount);
        Assert.Equal(0, result.FailedAttemptCount);
    }

    // Decision 3: no new WorkItemState; ConfigurationError is the only new stop reason.
    [Fact]
    public void WorkItemState_IsUnchanged_AndConfigurationErrorIsAppendedToAgentStopReason()
    {
        string[] expectedStates =
        [
            "Draft", "AwaitingSpecApproval", "Implementing", "Verifying", "Reviewing",
            "EscalatedToHuman", "AwaitingAcceptance", "Accepted", "Rejected"
        ];
        string[] expectedStopReasons =
        [
            "Completed", "MaxIterationsReached", "TimedOut", "Cancelled", "Failed", "ConfigurationError"
        ];

        Assert.Equal(expectedStates, Enum.GetNames<WorkItemState>());
        Assert.Equal(expectedStopReasons, Enum.GetNames<AgentStopReason>());
    }

    // Decision 1, 3, 4: end to end through the CLI composition root with a dirty endpoint and a leaking SDK message.
    [Fact]
    public async Task Cli_Run_ProviderAuthError_ReturnsConfigurationErrorExitCode_WithoutLeakingSecrets()
    {
        await SeedImplementingItemAsync("WI-1715");
        var app = TestCliApp.Create(
            getEnvironmentVariable: CreateLeakyEnvironment(),
            chatClientFactory: _ => new ThrowingChatClient(CreateLeakyAuthException()));

        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        var exitCode = await app.RunAsync(
            ["run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-1715", "--no-worktree"],
            stdout,
            stderr);

        Assert.Equal(CliExitCodes.ConfigurationError, exitCode);
        Assert.Equal(4, exitCode);
        var errorOutput = stderr.ToString();
        Assert.StartsWith("[CONFIGURATION ERROR]", errorOutput);
        Assert.Contains("role 'coding'", errorOutput);
        Assert.Contains("provider='azure-openai'", errorOutput);
        Assert.Contains("model='gpt-5-mini'", errorOutput);
        Assert.Contains($"endpoint='{SanitizedEndpoint}'", errorOutput);
        Assert.DoesNotContain(LeakedSecret, errorOutput);
        Assert.DoesNotContain(LeakedSecret, stdout.ToString());

        var persistedJson = await File.ReadAllTextAsync(Path.Combine(WorkItemsDirectory, "WI-1715.json"));
        Assert.DoesNotContain(LeakedSecret, persistedJson);

        var persisted = (await new JsonFileWorkItemStore(WorkItemsDirectory).LoadAsync("WI-1715"))!;
        Assert.Equal(WorkItemState.Implementing, persisted.State);
        Assert.Equal(0, persisted.FailedAttemptCount);
        var record = Assert.Single(persisted.ExecutionHistory);
        Assert.Equal(AgentStopReason.ConfigurationError, record.StopReason);
        Assert.DoesNotContain(LeakedSecret, record.Summary);
    }

    // Decision 4
    [Fact]
    public async Task McpHitlGuard_MapsProviderConfigurationException_ToMcpException()
    {
        var exception = await Assert.ThrowsAsync<McpException>(() => McpHitlGuard.ExecuteSafelyAsync<string>(
            () => Task.FromException<string>(new ProviderConfigurationException("review", "openai", "gpt-5", null, "HTTP 401"))));

        Assert.IsType<ProviderConfigurationException>(exception.InnerException);
        Assert.Contains("role 'review'", exception.Message);
    }

    // Decision 4
    [Fact]
    public async Task McpTools_RunAsync_ProviderAuthError_SurfacesAsMcpException_WithoutLeakingSecrets()
    {
        await SeedImplementingItemAsync("WI-1716");
        var tools = new ExamenMcpTools(
            new ExamenWorkItemApplicationService(),
            new ExamenRunApplicationService(CreateLeakyEnvironment(), _ => new ThrowingChatClient(CreateLeakyAuthException())),
            new ExamenSmokeTestService(),
            new ExamenMcpHitlOptions(ExamenMcpHitlMode.ConfirmationFlag),
            new GitWorktreeManager());

        var exception = await Assert.ThrowsAsync<McpException>(() =>
            tools.RunAsync(_workspaceRoot, _stateDir, "WI-1716", new ExamenRunToolOptions(NoWorktree: true)));

        Assert.IsType<ProviderConfigurationException>(exception.InnerException);
        Assert.Contains("role 'coding'", exception.Message);
        Assert.DoesNotContain(LeakedSecret, exception.Message);
    }

    private static Func<string, string?> CreateLeakyEnvironment()
    {
        var env = new Dictionary<string, string?>
        {
            [AzureOpenAiOptions.EndpointEnvVar] = $"https://ops:{LeakedSecret}@example.openai.azure.com/?sig={LeakedSecret}",
            [AzureOpenAiOptions.DeploymentNameEnvVar] = "gpt-5-mini",
            [AzureOpenAiOptions.ApiKeyEnvVar] = LeakedSecret
        };

        return key => env.TryGetValue(key, out var value) ? value : null;
    }

    private static HttpRequestException CreateLeakyAuthException() =>
        new(
            $"HTTP 401 (Unauthorized) api-key: {LeakedSecret}; Authorization: Bearer {LeakedSecret}",
            inner: null,
            HttpStatusCode.Unauthorized);

    private async Task SeedImplementingItemAsync(string id)
    {
        var item = WorkItemContext.Create(id, "ADR-017 surface mapping");
        item.SubmitForSpecApproval($"docs/specs/{id}.md", "docs/adr/017.md");
        item.ApproveSpec();
        await new JsonFileWorkItemStore(WorkItemsDirectory).SaveAsync(item);
    }

    private async Task<JsonFileWorkItemStore> CreateStoreWithPreviouslyFailedImplementingItemAsync(string id)
    {
        var store = new JsonFileWorkItemStore(WorkItemsDirectory);
        var item = WorkItemContext.Create(id, "ADR-017 fail fast", maxAttempts: 3);
        item.SubmitForSpecApproval($"docs/specs/{id}.md", "docs/adr/017.md");
        item.ApproveSpec();
        item.BeginVerification();
        item.RecordVerificationFailure(PreviousFailure);
        await store.SaveAsync(item);
        return store;
    }

    private async Task<JsonFileWorkItemStore> CreateStoreWithReviewingItemAsync(string id)
    {
        var store = new JsonFileWorkItemStore(WorkItemsDirectory);
        var item = WorkItemContext.Create(id, "ADR-017 review fail fast", maxAttempts: 3);
        item.SubmitForSpecApproval($"docs/specs/{id}.md", "docs/adr/017.md");
        item.ApproveSpec();
        item.BeginVerification();
        item.BeginReview(new AcceptanceEvidence(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: "Deterministic verification succeeded | Modified 1 file(s): src/Parser.cs",
            ExecutionOutput: "[build] SUCCEEDED; [test] SUCCEEDED",
            CollectedAtUtc: new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero)));
        await store.SaveAsync(item);
        return store;
    }

    private static AgentExecutionResult ConfigurationError(bool succeeded) =>
        new(
            Succeeded: succeeded,
            StopReason: AgentStopReason.ConfigurationError,
            Summary: $"Coding agent provider configuration error: HTTP 400 AADSTS50020 Bearer {LeakedSecret}",
            ModifiedFiles: ModifiedFiles,
            IterationsUsed: 1,
            TokenUsage: new AgentTokenUsage(0, 0, 0),
            ErrorMessage: $"Coding agent provider configuration error: HTTP 400 AADSTS50020 Bearer {LeakedSecret}");

    private static AgentExecutionResult Completed() =>
        new(
            Succeeded: true,
            StopReason: AgentStopReason.Completed,
            Summary: "Applied changes.",
            ModifiedFiles: ModifiedFiles,
            IterationsUsed: 3);

    private static ReviewResult ReviewConfigurationError(bool succeeded) =>
        new(
            Succeeded: succeeded,
            Summary: "Review agent provider configuration error: HTTP 401",
            Findings: [],
            StopReason: AgentStopReason.ConfigurationError,
            ErrorMessage: "Review agent provider configuration error: HTTP 401");

    private sealed class ScriptedCodingAgent(IEnumerable<AgentExecutionResult> scriptedResults) : ICodingAgent
    {
        private readonly Queue<AgentExecutionResult> _results = new(scriptedResults);

        public int CallCount { get; private set; }

        public Task<AgentExecutionResult> ExecuteAsync(AgentExecutionRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(_results.Dequeue());
        }
    }

    private sealed class CountingReviewAgent(IEnumerable<ReviewResult> scriptedResults) : IReviewAgent
    {
        private readonly Queue<ReviewResult> _results = new(scriptedResults);

        public int CallCount { get; private set; }

        public Task<ReviewResult> ReviewAsync(ReviewRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(_results.Dequeue());
        }
    }

    private sealed class CountingVerifier : IBuildVerifier
    {
        private readonly SimulatedBuildVerifier _inner = new([]);

        public int CallCount { get; private set; }

        public Task<VerificationResult> VerifyAsync(WorkItemContext context, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return _inner.VerifyAsync(context, cancellationToken);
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
}
