using System.Globalization;
using Factory.Agents.Stubs;
using Factory.Cli;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Persistence;
using Factory.Orchestrator.Engine;
using Factory.Orchestrator.Simulation;
using Spectre.Console;

namespace Factory.Tests;

/// <summary>
/// ADR-015: budget stops (MaxIterationsReached, TimedOut) are verified by the deterministic gate.
/// </summary>
public sealed class VerifyOnBudgetExhaustionTests : IDisposable
{
    private const string VerificationFailureSummary = "CS0103: The name 'Foo' does not exist in the current context";
    private static readonly string[] ModifiedFiles = ["src/Parser.cs"];

    private readonly string _stateDir;

    public VerifyOnBudgetExhaustionTests()
    {
        _stateDir = Path.Combine(Path.GetTempPath(), $"software-factory-adr015-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_stateDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_stateDir))
        {
            Directory.Delete(_stateDir, recursive: true);
        }
    }

    // Decision 1, 2, 7
    [Theory]
    [InlineData(AgentStopReason.MaxIterationsReached)]
    [InlineData(AgentStopReason.TimedOut)]
    public async Task BudgetStop_WithModifiedFiles_IsVerified_AndReachesAwaitingAcceptance_WhenReviewSkipped(AgentStopReason stopReason)
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1501");
        var agent = new ScriptedCodingAgent([BudgetStop(stopReason, ModifiedFiles)]);
        var verifier = new CountingVerifier([]);
        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1501");

        Assert.Equal(1, verifier.CallCount);
        Assert.Equal(WorkItemState.AwaitingAcceptance, result.State);
        Assert.Equal(0, result.FailedAttemptCount);
        Assert.Equal(
            [WorkItemState.Verifying, WorkItemState.AwaitingAcceptance],
            TransitionsAfterApproval(result));
    }

    // Decision 1, 2, 7
    [Theory]
    [InlineData(AgentStopReason.MaxIterationsReached)]
    [InlineData(AgentStopReason.TimedOut)]
    public async Task BudgetStop_WithModifiedFiles_IsVerified_AndGoesThroughReviewing(AgentStopReason stopReason)
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1502");
        var agent = new ScriptedCodingAgent([BudgetStop(stopReason, ModifiedFiles)]);
        var verifier = new CountingVerifier([]);
        var engine = new WorkflowEngine(store, agent, verifier, new StubReviewAgent());

        var result = await engine.RunAutonomousLoopAsync("WI-1502");

        Assert.Equal(1, verifier.CallCount);
        Assert.Equal(WorkItemState.AwaitingAcceptance, result.State);
        Assert.Equal(0, result.FailedAttemptCount);
        Assert.Equal(
            [WorkItemState.Verifying, WorkItemState.Reviewing, WorkItemState.AwaitingAcceptance],
            TransitionsAfterApproval(result));
    }

    // Decision 2, 3
    [Theory]
    [InlineData(AgentStopReason.MaxIterationsReached)]
    [InlineData(AgentStopReason.TimedOut)]
    public async Task BudgetStop_FailingVerification_CountsOneFailure_AndFeedbackNamesStopAndVerificationSummary(AgentStopReason stopReason)
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1503");
        var agent = new ScriptedCodingAgent([BudgetStop(stopReason, ModifiedFiles), Completed(ModifiedFiles)]);
        var verifier = new CountingVerifier([VerificationResult.Failure(VerificationFailureSummary)]);
        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1503");

        Assert.Equal(2, verifier.CallCount);
        Assert.Equal(1, result.FailedAttemptCount);
        Assert.Equal(WorkItemState.AwaitingAcceptance, result.State);

        var feedback = agent.ReceivedRequests[1].PreviousFailureSummary;
        Assert.NotNull(feedback);
        Assert.Contains(stopReason.ToString(), feedback);
        Assert.Contains(VerificationFailureSummary, feedback);
    }

    // Decision 3
    [Fact]
    public async Task BudgetStop_FailingVerification_SetsLastFailureReasonWithBothFacts()
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1504", maxAttempts: 1);
        var agent = new ScriptedCodingAgent([BudgetStop(AgentStopReason.MaxIterationsReached, ModifiedFiles)]);
        var verifier = new CountingVerifier([VerificationResult.Failure(VerificationFailureSummary)]);
        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1504");

        Assert.Equal(WorkItemState.EscalatedToHuman, result.State);
        Assert.Equal(1, result.FailedAttemptCount);
        Assert.Contains("MaxIterationsReached", result.LastFailureReason);
        Assert.Contains(VerificationFailureSummary, result.LastFailureReason);
    }

    // Decision 3: the stop reason comes from the persisted history, so a run resumed at Verifying keeps it.
    [Fact]
    public async Task BudgetStop_ResumedAtVerifying_StillNamesStopReasonInFeedback()
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1505", maxAttempts: 1);
        var item = (await store.LoadAsync("WI-1505"))!;
        item.RecordExecutionTelemetry(new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Implementing,
            AttemptNumber: 1,
            StartedAtUtc: DateTimeOffset.UtcNow,
            DurationMs: 10,
            Succeeded: false,
            StopReason: AgentStopReason.TimedOut));
        item.BeginVerification();
        await store.SaveAsync(item);

        var agent = new ScriptedCodingAgent([]);
        var verifier = new CountingVerifier([VerificationResult.Failure(VerificationFailureSummary)]);
        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1505");

        Assert.Equal(1, verifier.CallCount);
        Assert.Contains("TimedOut", result.LastFailureReason);
        Assert.Contains(VerificationFailureSummary, result.LastFailureReason);
    }

    // Decision 3: a Completed attempt that fails verification keeps today's feedback (no stop-reason prefix).
    [Fact]
    public async Task CompletedAttempt_FailingVerification_KeepsPlainVerificationSummary()
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1506", maxAttempts: 1);
        var agent = new ScriptedCodingAgent([Completed(ModifiedFiles)]);
        var verifier = new CountingVerifier([VerificationResult.Failure(VerificationFailureSummary)]);
        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1506");

        Assert.Equal(VerificationFailureSummary, result.LastFailureReason);
    }

    // Decision 4
    [Theory]
    [InlineData(AgentStopReason.MaxIterationsReached)]
    [InlineData(AgentStopReason.TimedOut)]
    public async Task BudgetStop_WithNoAccumulatedModifiedFiles_IsNotVerified_AndFailureIsRecordedAsBefore(AgentStopReason stopReason)
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1507", maxAttempts: 1);
        var agent = new ScriptedCodingAgent([BudgetStop(stopReason, [])]);
        var verifier = new CountingVerifier([]);
        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1507");

        Assert.Equal(0, verifier.CallCount);
        Assert.Equal(WorkItemState.EscalatedToHuman, result.State);
        Assert.Equal(1, result.FailedAttemptCount);
        Assert.Equal($"Coding agent stopped with '{stopReason}': Ran out of budget.", result.LastFailureReason);
    }

    // Decision 4: files written by an earlier attempt of the same run count as accumulated work.
    [Fact]
    public async Task BudgetStop_WithFilesOnlyFromEarlierAttempt_IsVerified()
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1508");
        var agent = new ScriptedCodingAgent(
        [
            BudgetStop(AgentStopReason.MaxIterationsReached, ModifiedFiles),
            BudgetStop(AgentStopReason.MaxIterationsReached, [])
        ]);
        var verifier = new CountingVerifier([VerificationResult.Failure(VerificationFailureSummary)]);
        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1508");

        Assert.Equal(2, verifier.CallCount);
        Assert.Equal(WorkItemState.AwaitingAcceptance, result.State);
        Assert.Equal(1, result.FailedAttemptCount);
    }

    // Decision 5
    [Theory]
    [InlineData(AgentStopReason.Cancelled)]
    [InlineData(AgentStopReason.Failed)]
    public async Task CancelledOrFailedStop_IsNotVerified_EvenWithModifiedFiles(AgentStopReason stopReason)
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1509", maxAttempts: 1);
        var agent = new ScriptedCodingAgent([BudgetStop(stopReason, ModifiedFiles)]);
        var verifier = new CountingVerifier([]);
        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1509");

        Assert.Equal(0, verifier.CallCount);
        Assert.Equal(WorkItemState.EscalatedToHuman, result.State);
        Assert.Equal(1, result.FailedAttemptCount);
        Assert.Equal($"Coding agent stopped with '{stopReason}': Ran out of budget.", result.LastFailureReason);
    }

    // Decision 5: ErrorMessage still takes precedence, as before.
    [Fact]
    public async Task FailedStop_WithErrorMessage_RecordsErrorMessageWithoutVerifying()
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1510", maxAttempts: 1);
        var agent = new ScriptedCodingAgent(
        [
            BudgetStop(AgentStopReason.Failed, ModifiedFiles) with { ErrorMessage = "Provider returned HTTP 500." }
        ]);
        var verifier = new CountingVerifier([]);
        var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1510");

        Assert.Equal(0, verifier.CallCount);
        Assert.Equal("Provider returned HTTP 500.", result.LastFailureReason);
    }

    // Decision 6
    [Fact]
    public async Task BudgetStop_VerifiedAndPassed_KeepsRealStopReasonInHistory_AndStatusShowsIt()
    {
        var store = await CreateStoreWithImplementingItemAsync("WI-1511");
        var agent = new ScriptedCodingAgent([BudgetStop(AgentStopReason.MaxIterationsReached, ModifiedFiles)]);
        var engine = new WorkflowEngine(store, agent, new CountingVerifier([]), reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1511");

        Assert.Equal(WorkItemState.AwaitingAcceptance, result.State);
        var implementing = Assert.Single(result.ExecutionHistory, static entry => entry.Stage == ExecutionStage.Implementing);
        Assert.False(implementing.Succeeded);
        Assert.Equal(AgentStopReason.MaxIterationsReached, implementing.StopReason);

        var app = TestCliApp.Create();
        using var statusOut = new StringWriter(CultureInfo.InvariantCulture);
        using var statusErr = new StringWriter(CultureInfo.InvariantCulture);
        var exitCode = await app.RunAsync(["status", "--state-dir", _stateDir, "--id", "WI-1511"], statusOut, statusErr);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("Attempts:  #1 Implementing=MaxIterationsReached", statusOut.ToString());

        using var ansiWriter = new StringWriter(CultureInfo.InvariantCulture);
        var ansiConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(ansiWriter)
        });
        await new CliConsoleRenderer(ansiWriter, statusErr, ansiConsole).WriteStatusAsync(result);

        Assert.Contains("#1 Implementing=MaxIterationsReached", ansiWriter.ToString());
    }

    private async Task<JsonFileWorkItemStore> CreateStoreWithImplementingItemAsync(string id, int maxAttempts = 3)
    {
        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var item = WorkItemContext.Create(id, "ADR-015 budget stop", maxAttempts);
        item.SubmitForSpecApproval($"docs/specs/{id}.md", "docs/adr/015.md");
        item.ApproveSpec();
        await store.SaveAsync(item);
        return store;
    }

    private static WorkItemState[] TransitionsAfterApproval(WorkItemContext context) =>
        context.TransitionHistory
            .SkipWhile(static transition => transition.To != WorkItemState.Implementing)
            .Skip(1)
            .Select(static transition => transition.To)
            .ToArray();

    private static AgentExecutionResult BudgetStop(AgentStopReason stopReason, IReadOnlyList<string> modifiedFiles) =>
        new(
            Succeeded: false,
            StopReason: stopReason,
            Summary: "Ran out of budget.",
            ModifiedFiles: modifiedFiles,
            IterationsUsed: 12);

    private static AgentExecutionResult Completed(IReadOnlyList<string> modifiedFiles) =>
        new(
            Succeeded: true,
            StopReason: AgentStopReason.Completed,
            Summary: "Applied changes.",
            ModifiedFiles: modifiedFiles,
            IterationsUsed: 3);

    private sealed class ScriptedCodingAgent(IEnumerable<AgentExecutionResult> scriptedResults) : ICodingAgent
    {
        private readonly Queue<AgentExecutionResult> _results = new(scriptedResults);

        public List<AgentExecutionRequest> ReceivedRequests { get; } = [];

        public Task<AgentExecutionResult> ExecuteAsync(
            AgentExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            ReceivedRequests.Add(request);
            return Task.FromResult(_results.Dequeue());
        }
    }

    private sealed class CountingVerifier(IEnumerable<VerificationResult> scriptedResults) : IBuildVerifier
    {
        private readonly SimulatedBuildVerifier _inner = new(scriptedResults);

        public int CallCount { get; private set; }

        public Task<VerificationResult> VerifyAsync(WorkItemContext context, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return _inner.VerifyAsync(context, cancellationToken);
        }
    }
}
