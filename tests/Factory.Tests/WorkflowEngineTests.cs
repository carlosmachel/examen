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

        var engine = new WorkflowEngine(store, new StubCodingAgent(), new SimulatedBuildVerifier([]), reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-300");

        Assert.Equal(WorkItemState.AwaitingSpecApproval, result.State);
        Assert.Equal(0, result.FailedAttemptCount);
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

        var engine = new WorkflowEngine(store, new StubCodingAgent(), verifier, reviewAgent: null);

        var paused = await engine.RunAutonomousLoopAsync("WI-301");

        Assert.Equal(WorkItemState.AwaitingAcceptance, paused.State);
        Assert.Equal(2, paused.FailedAttemptCount);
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

        var engine = new WorkflowEngine(store, new StubCodingAgent(), verifier, reviewAgent: null);

        var escalated = await engine.RunAutonomousLoopAsync("WI-302");

        Assert.Equal(WorkItemState.EscalatedToHuman, escalated.State);
        Assert.Equal(3, escalated.FailedAttemptCount);
        Assert.Equal("Failure 3", escalated.LastFailureReason);
    }

    [Fact]
    public async Task Engine_DeliversHumanGuidanceToCodingAgent_AfterResumeFromEscalation()
    {
        var store = new JsonFileWorkItemStore(_tempRoot);
        var item = WorkItemContext.Create("WI-303", "Resume guidance delivery", maxAttempts: 1);
        item.SubmitForSpecApproval("docs/specs/wi-303.md", "docs/adr/007.md");
        item.ApproveSpec();
        await store.SaveAsync(item);

        var recordingAgent = new RecordingCodingAgent(["src/Parser.cs"]);

        // First loop escalates after 1 failure
        var failingEngine = new WorkflowEngine(
            store,
            recordingAgent,
            new SimulatedBuildVerifier([VerificationResult.Failure("MSB1011: multiple project files")]),
            reviewAgent: null);

        var escalated = await failingEngine.RunAutonomousLoopAsync("WI-303");
        Assert.Equal(WorkItemState.EscalatedToHuman, escalated.State);

        // Human provides guidance and resumes
        const string humanGuidance = "Delete obsolete duplicate .csproj and target Repo2Mermaid.slnx.";
        escalated.ResumeFromEscalation(humanGuidance, returnToSpecApproval: false, actor: "carlos");
        await store.SaveAsync(escalated);

        var resumedEngine = new WorkflowEngine(store, recordingAgent, new SimulatedBuildVerifier([]), reviewAgent: null);
        var completed = await resumedEngine.RunAutonomousLoopAsync("WI-303");

        Assert.Equal(WorkItemState.AwaitingAcceptance, completed.State);
        Assert.Equal(2, recordingAgent.ReceivedRequests.Count);
        Assert.Equal(humanGuidance, recordingAgent.ReceivedRequests[1].PreviousFailureSummary);
    }

    [Fact]
    public async Task Engine_EnrichesAcceptanceEvidenceDiffSummary_WithCodingAgentModifiedFiles()
    {
        var store = new JsonFileWorkItemStore(_tempRoot);
        var item = WorkItemContext.Create("WI-304", "Enrich diff summary");
        item.SubmitForSpecApproval("docs/specs/wi-304.md", "docs/adr/007.md");
        item.ApproveSpec();
        await store.SaveAsync(item);

        var agent = new RecordingCodingAgent(["tests/ParserTests.cs", "src/Parser.cs"]);
        var engine = new WorkflowEngine(store, agent, new SimulatedBuildVerifier([]), reviewAgent: null);

        var result = await engine.RunAutonomousLoopAsync("WI-304");

        Assert.Equal(WorkItemState.AwaitingAcceptance, result.State);
        Assert.NotNull(result.Evidence);
        Assert.Contains("Modified 2 file(s): src/Parser.cs, tests/ParserTests.cs", result.Evidence.DiffSummary);
    }

    private sealed class RecordingCodingAgent(IReadOnlyList<string> modifiedFiles) : ICodingAgent
    {
        public List<AgentExecutionRequest> ReceivedRequests { get; } = [];

        public Task<AgentExecutionResult> ExecuteAsync(
            AgentExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            ReceivedRequests.Add(request);
            return Task.FromResult(new AgentExecutionResult(
                Succeeded: true,
                StopReason: AgentStopReason.Completed,
                Summary: "Applied changes.",
                ModifiedFiles: modifiedFiles,
                IterationsUsed: 1));
        }
    }
}
