using Factory.Agents.Stubs;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Persistence;
using Factory.Orchestrator.Engine;
using Factory.Orchestrator.Simulation;

var stateDir = Path.Combine(Directory.GetCurrentDirectory(), ".factory", "work-items");
var store = new JsonFileWorkItemStore(stateDir);
var agent = new StubCodingAgent();

Console.WriteLine("=== SoftwareFactory Deterministic FSM Walkthrough (ADR-001) ===");
Console.WriteLine($"State directory: {store.RootDirectory}");
Console.WriteLine();

// Scenario 1: HITL 1 -> 1 retry -> HITL 2 acceptance with evidence
await RunHappyPathWithRetryAsync(store, agent);

Console.WriteLine();

// Scenario 2: HITL 1 -> 3 failures -> Auto escalation -> Human resume -> HITL 2 acceptance
await RunEscalationAndResumeAsync(store, agent);

static async Task RunHappyPathWithRetryAsync(JsonFileWorkItemStore store, ICodingAgent agent)
{
    Console.WriteLine("--- Scenario 1: HITL 1 -> Autonomous Retry -> HITL 2 Acceptance ---");

    var item = WorkItemContext.Create("WI-001", "Repo2Mermaid CLI bootstrap");
    item.SubmitForSpecApproval("docs/specs/repo2mermaid.md", "docs/adr/001-base-flow-and-architecture.md");
    await store.SaveAsync(item);
    Console.WriteLine($"[HITL 1] Saved '{item.Id}' in state: {item.State}");

    // Simulate process reload after human approves Spec/ADR
    var loadedForApproval = (await store.LoadAsync(item.Id))!;
    loadedForApproval.ApproveSpec(actor: "carlos");
    await store.SaveAsync(loadedForApproval);

    var verifier = new SimulatedBuildVerifier(
    [
        VerificationResult.Failure("dotnet test failed: 1 assertion failed on .slnx parser.")
    ]);

    var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);
    var paused = await engine.RunAutonomousLoopAsync(item.Id);
    Console.WriteLine($"[Loop Paused] State: {paused.State}, Failed attempts: {paused.FailedAttemptCount}/{paused.MaxAttempts}, Evidence OK: {paused.Evidence?.IsSufficientForAcceptance}");

    // Simulate process reload for HITL 2 final acceptance
    var loadedForAcceptance = (await store.LoadAsync(item.Id))!;
    loadedForAcceptance.Accept(actor: "carlos");
    await store.SaveAsync(loadedForAcceptance);

    PrintHistory(loadedForAcceptance);
}

static async Task RunEscalationAndResumeAsync(JsonFileWorkItemStore store, ICodingAgent agent)
{
    Console.WriteLine("--- Scenario 2: MaxAttempts = 3 Ceiling -> Auto Escalation -> Human Resume ---");

    var item = WorkItemContext.Create("WI-002", "Handle cyclic project references");
    item.SubmitForSpecApproval("docs/specs/repo2mermaid.md", "docs/adr/001-base-flow-and-architecture.md");
    item.ApproveSpec(actor: "carlos");
    await store.SaveAsync(item);

    var verifier = new SimulatedBuildVerifier(
    [
        VerificationResult.Failure("Attempt 1 failed: cycle detection stack overflow."),
        VerificationResult.Failure("Attempt 2 failed: missing visited node set."),
        VerificationResult.Failure("Attempt 3 failed: output graph order unstable.")
    ]);

    var engine = new WorkflowEngine(store, agent, verifier, reviewAgent: null);
    var escalated = await engine.RunAutonomousLoopAsync(item.Id);
    Console.WriteLine($"[Auto Ceiling Reached] State: {escalated.State}, Failed attempts: {escalated.FailedAttemptCount}/{escalated.MaxAttempts}");

    // Reload from disk after human inspects failure and provides guidance
    var resumed = (await store.LoadAsync(item.Id))!;
    resumed.ResumeFromEscalation("Sort nodes deterministically by project name before rendering.", actor: "carlos");
    await store.SaveAsync(resumed);

    var readyForAcceptance = await engine.RunAutonomousLoopAsync(item.Id);
    Console.WriteLine($"[After Resume] State: {readyForAcceptance.State}, Evidence OK: {readyForAcceptance.Evidence?.IsSufficientForAcceptance}");

    readyForAcceptance.Accept(actor: "carlos");
    await store.SaveAsync(readyForAcceptance);

    PrintHistory(readyForAcceptance);
}

static void PrintHistory(WorkItemContext context)
{
    Console.WriteLine($"Final State for {context.Id}: {context.State} ({context.TransitionHistory.Count} transitions)");
    foreach (var t in context.TransitionHistory)
    {
        Console.WriteLine($"  {t.From} -> {t.To} [{t.Actor}] : {t.Reason}");
    }
}
