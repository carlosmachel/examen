using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Persistence;
using Examen.Orchestrator.Engine;
using Examen.Orchestrator.Simulation;

namespace Examen.Tests;

/// <summary>
/// ADR-018 Decision 2: caller cancellation inside Implementing, Verifying or Reviewing records and persists the
/// spent telemetry (with CancellationToken.None), leaves the FSM untouched and still throws; ModifiedFiles survive
/// cancellations and process restarts through the persisted ExecutionHistory.
/// </summary>
public sealed class CancellationSafeFinOpsTests : IDisposable
{
    private const string PreviousFailure = "CS0103: previous verification failure";
    private static readonly LlmPricingRate Pricing = new(inputCostPer1MTokens: 2m, outputCostPer1MTokens: 8m);
    private static readonly StageExecutionMetadata Metadata = new("openai", "gpt-5-mini", Pricing);
    private static readonly AgentTokenUsage SpentTokens = new(1_000, 500, 1_500);

    private readonly string _tempRoot;
    private readonly JsonFileWorkItemStore _store;

    public CancellationSafeFinOpsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-adr018-finops-{Guid.NewGuid():N}");
        _store = new JsonFileWorkItemStore(Path.Combine(_tempRoot, "work-items"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Implementing_CallerCancellation_PersistsTelemetry_KeepsFsm_AndThrows(bool agentThrows)
    {
        await SeedImplementingAfterOneFailureAsync("WI-1801");
        var before = (await _store.LoadAsync("WI-1801"))!;
        using var cts = new CancellationTokenSource();
        var agent = new CancellingCodingAgent(cts, agentThrows, ["src/B.cs", " src/a.cs ", "src/B.cs"]);
        var verifier = new CountingVerifier();
        var engine = new WorkflowEngine(_store, agent, verifier, reviewAgent: null, new WorkflowTelemetryMetadata(Coding: Metadata));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAutonomousLoopAsync("WI-1801", cts.Token));

        Assert.Equal(0, verifier.CallCount);
        var persisted = (await new JsonFileWorkItemStore(Path.Combine(_tempRoot, "work-items")).LoadAsync("WI-1801"))!;
        Assert.Equal(WorkItemState.Implementing, persisted.State);
        Assert.Equal(1, persisted.FailedAttemptCount);
        Assert.Equal(PreviousFailure, persisted.LastFailureReason);
        Assert.Null(persisted.Evidence);
        Assert.Equal(before.TransitionHistory.Count, persisted.TransitionHistory.Count);
        Assert.Equal(before.Version + 1, persisted.Version);

        var record = persisted.ExecutionHistory[^1];
        Assert.Equal(ExecutionStage.Implementing, record.Stage);
        Assert.Equal(2, record.AttemptNumber);
        Assert.False(record.Succeeded);
        Assert.Equal(AgentStopReason.Cancelled, record.StopReason);
        Assert.True(record.DurationMs >= 0);
        Assert.Equal("openai", record.Provider);
        if (agentThrows)
        {
            Assert.Null(record.TokenUsage);
            Assert.Null(record.ModifiedFiles);
        }
        else
        {
            Assert.Equal(4, record.IterationsUsed);
            Assert.Equal(SpentTokens, record.TokenUsage);
            Assert.Equal(Pricing.CalculateUsd(SpentTokens), record.EstimatedCostUsd);
            Assert.True(record.EstimatedCostUsd > 0m);
            Assert.Equal(["src/a.cs", "src/B.cs"], record.ModifiedFiles);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reviewing_CallerCancellation_PersistsTelemetry_KeepsEvidenceAndState_AndThrows(bool agentThrows)
    {
        await SeedReviewingAsync("WI-1802");
        var before = (await _store.LoadAsync("WI-1802"))!;
        using var cts = new CancellationTokenSource();
        var reviewer = new CancellingReviewAgent(cts, agentThrows);
        var engine = new WorkflowEngine(
            _store,
            new CancellingCodingAgent(cts, throws: false, []),
            new CountingVerifier(),
            reviewer,
            new WorkflowTelemetryMetadata(Review: Metadata));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAutonomousLoopAsync("WI-1802", cts.Token));

        var persisted = (await _store.LoadAsync("WI-1802"))!;
        Assert.Equal(WorkItemState.Reviewing, persisted.State);
        Assert.Equal(before.FailedAttemptCount, persisted.FailedAttemptCount);
        Assert.Equal(before.Evidence, persisted.Evidence);
        Assert.Equal(before.TransitionHistory.Count, persisted.TransitionHistory.Count);

        var record = persisted.ExecutionHistory[^1];
        Assert.Equal(ExecutionStage.Reviewing, record.Stage);
        Assert.False(record.Succeeded);
        Assert.Equal(AgentStopReason.Cancelled, record.StopReason);
        if (!agentThrows)
        {
            Assert.Equal(SpentTokens, record.TokenUsage);
            Assert.Equal(Pricing.CalculateUsd(SpentTokens), record.EstimatedCostUsd);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verifying_CallerCancellation_PersistsTelemetry_KeepsState_AndThrows(bool verifierThrows)
    {
        await SeedVerifyingAsync("WI-1803");
        var before = (await _store.LoadAsync("WI-1803"))!;
        using var cts = new CancellationTokenSource();
        var engine = new WorkflowEngine(
            _store,
            new CancellingCodingAgent(cts, throws: false, []),
            new CancellingVerifier(cts, verifierThrows),
            reviewAgent: null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAutonomousLoopAsync("WI-1803", cts.Token));

        var persisted = (await _store.LoadAsync("WI-1803"))!;
        Assert.Equal(WorkItemState.Verifying, persisted.State);
        Assert.Equal(before.FailedAttemptCount, persisted.FailedAttemptCount);
        Assert.Null(persisted.Evidence);
        Assert.Equal(before.TransitionHistory.Count, persisted.TransitionHistory.Count);

        var record = Assert.Single(persisted.ExecutionHistory);
        Assert.Equal(ExecutionStage.Verifying, record.Stage);
        Assert.False(record.Succeeded);
        Assert.Equal(AgentStopReason.Cancelled, record.StopReason);
    }

    // ADR-015 stays as is: a Cancelled stop the caller did not ask for is an ordinary failed attempt.
    [Fact]
    public async Task Implementing_AgentCancelledWithoutCallerCancellation_KeepsAdr015Behavior()
    {
        await SeedImplementingAfterOneFailureAsync("WI-1804");
        var agent = new ScriptedCodingAgent(new AgentExecutionResult(
            Succeeded: false,
            StopReason: AgentStopReason.Cancelled,
            Summary: "Inner operation cancelled.",
            ModifiedFiles: [],
            IterationsUsed: 1));
        var engine = new WorkflowEngine(_store, agent, new CountingVerifier(), reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1804");

        // Each Cancelled stop consumes an attempt (no OperationCanceledException), so the loop runs to escalation.
        Assert.Equal(WorkItemState.EscalatedToHuman, result.State);
        Assert.Equal(3, result.FailedAttemptCount);
        Assert.All(
            result.ExecutionHistory.Where(static r => r.Stage == ExecutionStage.Implementing),
            static r => Assert.Equal(AgentStopReason.Cancelled, r.StopReason));
    }

    [Fact]
    public async Task Implementing_NormalRecord_CarriesNormalizedModifiedFiles()
    {
        await SeedImplementingAfterOneFailureAsync("WI-1805");
        var agent = new ScriptedCodingAgent(Completed(["src/z.cs", "src/A.cs", "", "src/a.cs"]));
        var engine = new WorkflowEngine(_store, agent, new CountingVerifier(), reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-1805");

        Assert.Equal(WorkItemState.AwaitingAcceptance, result.State);
        var implementing = result.ExecutionHistory.Single(static r => r.Stage == ExecutionStage.Implementing);
        Assert.Equal(["src/A.cs", "src/z.cs"], implementing.ModifiedFiles);
    }

    // A resumed run (new engine, as in a new process) still reviews and reports the files edited before cancelling.
    [Fact]
    public async Task ResumedRun_SeedsModifiedFilesFromPersistedHistory()
    {
        await SeedImplementingAfterOneFailureAsync("WI-1806");
        using (var cts = new CancellationTokenSource())
        {
            var cancelledEngine = new WorkflowEngine(
                _store,
                new CancellingCodingAgent(cts, throws: false, ["src/Before.cs"]),
                new CountingVerifier(),
                reviewAgent: null);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledEngine.RunAutonomousLoopAsync("WI-1806", cts.Token));
        }

        var reviewer = new RecordingApprovingReviewAgent();
        var resumedEngine = new WorkflowEngine(
            new JsonFileWorkItemStore(Path.Combine(_tempRoot, "work-items")),
            new ScriptedCodingAgent(Completed(["src/After.cs"])),
            new CountingVerifier(),
            reviewer);

        var result = await resumedEngine.RunAutonomousLoopAsync("WI-1806");

        Assert.Equal(WorkItemState.AwaitingAcceptance, result.State);
        Assert.Equal(["src/After.cs", "src/Before.cs"], reviewer.LastModifiedFiles);
        Assert.Contains("src/Before.cs", result.Evidence!.DiffSummary);
        Assert.Contains("src/After.cs", result.Evidence.DiffSummary);
    }

    private async Task SeedImplementingAfterOneFailureAsync(string id)
    {
        var item = WorkItemContext.Create(id, "ADR-018 cancellation", maxAttempts: 3);
        item.SubmitForSpecApproval($"docs/specs/{id}.md", "docs/adr/018.md");
        item.ApproveSpec();
        item.BeginVerification();
        item.RecordVerificationFailure(PreviousFailure);
        await _store.SaveAsync(item);
    }

    private async Task SeedVerifyingAsync(string id)
    {
        var item = WorkItemContext.Create(id, "ADR-018 cancellation", maxAttempts: 3);
        item.SubmitForSpecApproval($"docs/specs/{id}.md", "docs/adr/018.md");
        item.ApproveSpec();
        item.BeginVerification();
        await _store.SaveAsync(item);
    }

    private async Task SeedReviewingAsync(string id)
    {
        var item = WorkItemContext.Create(id, "ADR-018 cancellation", maxAttempts: 3);
        item.SubmitForSpecApproval($"docs/specs/{id}.md", "docs/adr/018.md");
        item.ApproveSpec();
        item.BeginVerification();
        item.BeginReview(new AcceptanceEvidence(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: "Deterministic verification succeeded",
            ExecutionOutput: "[build] SUCCEEDED; [test] SUCCEEDED",
            CollectedAtUtc: new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)));
        await _store.SaveAsync(item);
    }

    private static AgentExecutionResult Completed(IReadOnlyList<string> modifiedFiles) =>
        new(Succeeded: true, StopReason: AgentStopReason.Completed, Summary: "Applied changes.", ModifiedFiles: modifiedFiles, IterationsUsed: 2);

    // Simulates the caller cancelling mid-stage: the agent observes it and either returns Cancelled with what it spent
    // (NativeLlmCodingAgent's behavior) or throws.
    private sealed class CancellingCodingAgent(CancellationTokenSource cts, bool throws, IReadOnlyList<string> modifiedFiles) : ICodingAgent
    {
        public async Task<AgentExecutionResult> ExecuteAsync(AgentExecutionRequest request, CancellationToken cancellationToken = default)
        {
            await cts.CancelAsync();
            if (throws)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return new AgentExecutionResult(
                Succeeded: false,
                StopReason: AgentStopReason.Cancelled,
                Summary: "Coding agent execution was cancelled by caller.",
                ModifiedFiles: modifiedFiles,
                IterationsUsed: 4,
                TokenUsage: SpentTokens);
        }
    }

    private sealed class CancellingReviewAgent(CancellationTokenSource cts, bool throws) : IReviewAgent
    {
        public async Task<ReviewResult> ReviewAsync(ReviewRequest request, CancellationToken cancellationToken = default)
        {
            await cts.CancelAsync();
            if (throws)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return new ReviewResult(
                Succeeded: false,
                Summary: "Review agent execution was cancelled by caller.",
                Findings: [],
                StopReason: AgentStopReason.Cancelled,
                TokenUsage: SpentTokens,
                IterationsUsed: 2);
        }
    }

    private sealed class CancellingVerifier(CancellationTokenSource cts, bool throws) : IBuildVerifier
    {
        public async Task<VerificationResult> VerifyAsync(WorkItemContext context, CancellationToken cancellationToken = default)
        {
            await cts.CancelAsync();
            if (throws)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return VerificationResult.Failure("Verification process was killed by cancellation.");
        }
    }

    private sealed class ScriptedCodingAgent(AgentExecutionResult result) : ICodingAgent
    {
        public Task<AgentExecutionResult> ExecuteAsync(AgentExecutionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class RecordingApprovingReviewAgent : IReviewAgent
    {
        public IReadOnlyList<string>? LastModifiedFiles { get; private set; }

        public Task<ReviewResult> ReviewAsync(ReviewRequest request, CancellationToken cancellationToken = default)
        {
            LastModifiedFiles = request.ModifiedFiles;
            return Task.FromResult(new ReviewResult(Succeeded: true, Summary: "Approved.", Findings: []));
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
}
