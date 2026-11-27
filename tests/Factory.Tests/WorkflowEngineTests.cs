using Factory.Agents.Stubs;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Persistence;
using Factory.Orchestrator.Engine;
using Factory.Orchestrator.Simulation;

namespace Factory.Tests;

public sealed class WorkflowEngineTests : IDisposable
{
    private readonly string _tempRoot;

    public WorkflowEngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"software-factory-engine-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Engine_DoesNotRunAutonomousLoop_WhenWaitingAtHitl1()
    {
        var store = new JsonFileWorkItemStore(_tempRoot);
        var item = WorkItemContext.Create("WI-300", "Blocked at HITL 1");
        item.SubmitForSpecApproval("docs/specs/wi-300.md", "docs/adr/001.md");
        await store.SaveAsync(item);

        var engine = new WorkflowEngine(store, new StubCodingAgent(), new SimulatedBuildVerifier([]));

        var result = await engine.RunAutonomousLoopAsync("WI-300");

        Assert.Equal(WorkItemState.AwaitingSpecApproval, result.State);
        Assert.Equal(0, result.AttemptCount);
    }

    [Fact]
    public async Task Engine_RetriesAndPausesAtHitl2_WhenVerificationPasses()
    {
        var store = new JsonFileWorkItemStore(_tempRoot);
        var item = WorkItemContext.Create("WI-301", "Retry then pass");
        item.SubmitForSpecApproval("docs/specs/wi-301.md", "docs/adr/001.md");
        item.ApproveSpec();
        await store.SaveAsync(item);

        var verifier = new SimulatedBuildVerifier(
        [
            VerificationResult.Failure("First build failed"),
            VerificationResult.Failure("Second test failed")
        ]);

        var engine = new WorkflowEngine(store, new StubCodingAgent(), verifier);

        var paused = await engine.RunAutonomousLoopAsync("WI-301");

        Assert.Equal(WorkItemState.AwaitingAcceptance, paused.State);
        Assert.Equal(2, paused.AttemptCount);
        Assert.True(paused.Evidence?.IsSufficientForAcceptance);
    }

    [Fact]
    public async Task Engine_EscalatesAutomatically_WhenMaxAttemptsReached()
    {
        var store = new JsonFileWorkItemStore(_tempRoot);
        var item = WorkItemContext.Create("WI-302", "Exhaust retries", maxAttempts: 3);
        item.SubmitForSpecApproval("docs/specs/wi-302.md", "docs/adr/001.md");
        item.ApproveSpec();
        await store.SaveAsync(item);

        var verifier = new SimulatedBuildVerifier(
        [
            VerificationResult.Failure("Failure 1"),
            VerificationResult.Failure("Failure 2"),
            VerificationResult.Failure("Failure 3")
        ]);

        var engine = new WorkflowEngine(store, new StubCodingAgent(), verifier);

        var escalated = await engine.RunAutonomousLoopAsync("WI-302");

        Assert.Equal(WorkItemState.EscalatedToHuman, escalated.State);
        Assert.Equal(3, escalated.AttemptCount);
        Assert.Equal("Failure 3", escalated.LastFailureReason);
    }
}
