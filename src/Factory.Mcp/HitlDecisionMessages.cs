using System.Globalization;
using System.Text;
using System.Text.Json;
using Factory.Core.Domain;
using Factory.Orchestrator.Application;
using ModelContextProtocol;

namespace Factory.Mcp;

internal sealed record SmokeTestPlan(string Executable, string[]? Arguments, string? RelativeWorkingDirectory, int? TimeoutSeconds);

// Builds the text the human reads before approving. It must state exactly what will happen, so each builder
// first refuses work items whose state cannot take the transition: a human is never asked to approve an action
// the FSM would reject anyway.
internal static class HitlDecisionMessages
{
    public static string ApproveSpec(WorkItemContext item)
    {
        RequireState(item, "factory_approve_spec", WorkItemState.AwaitingSpecApproval);
        return Compose(
            "factory_approve_spec",
            item,
            WorkItemState.Implementing,
            $"marks Spec '{item.SpecPath}' and ADR '{item.AdrPath}' as approved (HITL 1) and unlocks the autonomous implementation loop (factory_run).");
    }

    public static string Accept(WorkItemContext item, bool merge)
    {
        RequireState(item, "factory_accept", WorkItemState.AwaitingAcceptance);
        return Compose("factory_accept", item, WorkItemState.Accepted, DescribeAcceptSideEffect(item.WorkspaceIsolation, merge));
    }

    private static string DescribeAcceptSideEffect(WorkspaceIsolationInfo? isolation, bool merge)
    {
        if (isolation is not { IsActive: true })
        {
            return "no active isolated worktree; only the FSM state changes (nothing is committed or merged).";
        }

        return merge
            ? $"commits the worktree changes to branch '{isolation.BranchName}' and MERGES that branch into the current branch of '{isolation.SourceRepositoryRoot}'."
            : $"commits the worktree changes to branch '{isolation.BranchName}' and keeps it unmerged (merge: false).";
    }

    public static string RequestChanges(WorkItemContext item, string feedback)
    {
        RequireState(item, "factory_request_changes", WorkItemState.AwaitingAcceptance);
        return Compose(
            "factory_request_changes",
            item,
            WorkItemState.Implementing,
            $"RESETS the failed-attempt counter ({item.FailedAttemptCount} -> 0), discards the current evidence and sends this feedback to the next attempt: \"{feedback}\".");
    }

    public static string Resume(WorkItemContext item, string guidance, bool returnToSpecApproval)
    {
        RequireState(item, "factory_resume", WorkItemState.EscalatedToHuman);
        var target = returnToSpecApproval ? WorkItemState.AwaitingSpecApproval : WorkItemState.Implementing;
        var specNote = returnToSpecApproval ? " and revokes the spec approval (back to HITL 1)" : string.Empty;
        return Compose(
            "factory_resume",
            item,
            target,
            $"RESETS the failed-attempt counter ({item.FailedAttemptCount} -> 0){specNote}, with this guidance: \"{guidance}\".");
    }

    public static string Reject(WorkItemContext item, string reason)
    {
        RequireState(
            item,
            "factory_reject",
            WorkItemState.AwaitingSpecApproval,
            WorkItemState.EscalatedToHuman,
            WorkItemState.AwaitingAcceptance);
        var sideEffect = item.WorkspaceIsolation is { IsActive: true } isolation
            ? $"terminal rejection; DELETES worktree '{isolation.WorktreePath}' and branch '{isolation.BranchName}' (zero-residue cleanup). Reason: \"{reason}\"."
            : $"terminal rejection; no active worktree or branch to delete. Reason: \"{reason}\".";
        return Compose("factory_reject", item, WorkItemState.Rejected, sideEffect);
    }

    public static string SmokeTest(WorkItemContext item, SmokeTestPlan plan)
    {
        RequireState(item, "factory_smoke_test", WorkItemState.AwaitingAcceptance, WorkItemState.EscalatedToHuman);
        if (item.WorkspaceIsolation is not { IsActive: true } isolation)
        {
            throw new McpException(
                $"'factory_smoke_test' requires an active isolated worktree for work item '{item.Id}'. No confirmation was requested.");
        }

        var relative = string.IsNullOrWhiteSpace(plan.RelativeWorkingDirectory) ? "." : plan.RelativeWorkingDirectory.Trim();
        var workingDirectory = Path.GetFullPath(Path.Combine(isolation.WorktreePath, relative));
        var timeout = plan.TimeoutSeconds ?? FactorySmokeTestService.DefaultTimeoutSeconds;

        return new StringBuilder()
            .AppendLine("SoftwareFactory HITL confirmation: factory_smoke_test runs a process on this machine.")
            .AppendLine(CultureInfo.InvariantCulture, $"Work item: {item.Id} \"{item.Title}\" (state {item.State})")
            .AppendLine(CultureInfo.InvariantCulture, $"Executable: {plan.Executable}")
            .AppendLine(CultureInfo.InvariantCulture, $"Arguments: {JsonSerializer.Serialize(plan.Arguments ?? [])}")
            .AppendLine(CultureInfo.InvariantCulture, $"Working directory: {workingDirectory}")
            .AppendLine(CultureInfo.InvariantCulture, $"Timeout: {timeout} seconds")
            .Append("The command runs code written by the autonomous agent. Approve only if you reviewed it.")
            .ToString();
    }

    private static string Compose(string toolName, WorkItemContext item, WorkItemState target, string sideEffect) =>
        new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"SoftwareFactory HITL confirmation: {toolName}")
            .AppendLine(CultureInfo.InvariantCulture, $"Work item: {item.Id} \"{item.Title}\"")
            .AppendLine(CultureInfo.InvariantCulture, $"Transition: {item.State} -> {target}")
            .AppendLine(CultureInfo.InvariantCulture, $"Side effect: {sideEffect}")
            .Append("Approve only if you reviewed this exact action.")
            .ToString();

    private static void RequireState(WorkItemContext item, string toolName, params WorkItemState[] allowed)
    {
        if (allowed.Contains(item.State))
        {
            return;
        }

        throw new McpException(
            $"'{toolName}' is not valid for work item '{item.Id}' in state '{item.State}' (allowed: {string.Join(", ", allowed)}). No confirmation was requested.");
    }
}
