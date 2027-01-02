using System.Globalization;
using System.Text;
using System.Text.Json;
using Examen.Core.Domain;
using Examen.Orchestrator.Application;
using ModelContextProtocol;

namespace Examen.Mcp;

internal sealed record SmokeTestPlan(string Executable, string[]? Arguments, string? RelativeWorkingDirectory, int? TimeoutSeconds);

// Builds the text the human reads before approving. It must state exactly what will happen, so each builder
// first refuses work items whose state cannot take the transition: a human is never asked to approve an action
// the FSM would reject anyway.
internal static class HitlDecisionMessages
{
    public static string ApproveSpec(WorkItemContext item)
    {
        RequireState(item, "examen_approve_spec", WorkItemState.AwaitingSpecApproval);
        return Compose(
            "examen_approve_spec",
            item,
            WorkItemState.Implementing,
            item.AdrPath is null
                ? $"marks Spec '{item.SpecPath}' as approved (HITL 1) and unlocks the autonomous implementation loop (examen_run); no ADR is required."
                : $"marks Spec '{item.SpecPath}' and ADR '{item.AdrPath}' as approved (HITL 1) and unlocks the autonomous implementation loop (examen_run).");
    }

    public static string Accept(WorkItemContext item, bool merge)
    {
        RequireState(item, "examen_accept", WorkItemState.AwaitingAcceptance);
        return Compose("examen_accept", item, WorkItemState.Accepted, DescribeAcceptSideEffect(item.WorkspaceIsolation, merge));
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
        RequireState(item, "examen_request_changes", WorkItemState.AwaitingAcceptance);
        return Compose(
            "examen_request_changes",
            item,
            WorkItemState.Implementing,
            $"RESETS the failed-attempt counter ({item.FailedAttemptCount} -> 0), discards the current evidence and sends this feedback to the next attempt: \"{feedback}\".");
    }

    public static string Resume(WorkItemContext item, string guidance, bool returnToSpecApproval)
    {
        RequireState(item, "examen_resume", WorkItemState.EscalatedToHuman);
        var target = returnToSpecApproval ? WorkItemState.AwaitingSpecApproval : WorkItemState.Implementing;
        var specNote = returnToSpecApproval ? " and revokes the spec approval (back to HITL 1)" : string.Empty;
        return Compose(
            "examen_resume",
            item,
            target,
            $"RESETS the failed-attempt counter ({item.FailedAttemptCount} -> 0){specNote}, with this guidance: \"{guidance}\".");
    }

    public static string Reject(WorkItemContext item, string reason)
    {
        RequireCanReject(item);
        var sideEffect = item.WorkspaceIsolation is { IsActive: true } isolation
            ? $"terminal rejection; DELETES worktree '{isolation.WorktreePath}' and branch '{isolation.BranchName}' (zero-residue cleanup). Reason: \"{reason}\"."
            : $"terminal rejection; no active worktree or branch to delete. Reason: \"{reason}\".";
        return Compose("examen_reject", item, WorkItemState.Rejected, sideEffect);
    }

    public static string ReopenSpec(WorkItemContext item, string reason, bool discardWorktree)
    {
        if (!item.CanReopenSpec)
        {
            throw new McpException(
                $"'examen_reopen_spec' is not valid for work item '{item.Id}' in state '{item.State}'. No confirmation was requested.");
        }

        var worktreeEffect = DescribeReopenWorktreeEffect(item.WorkspaceIsolation, discardWorktree);
        return Compose(
            "examen_reopen_spec",
            item,
            WorkItemState.AwaitingSpecApproval,
            $"RESETS the failed-attempt counter ({item.FailedAttemptCount} -> 0), revokes Spec approval, clears prior evidence, and records the reason \"{reason}\"; {worktreeEffect}. Source Spec '{item.SpecPath}' and Source ADR '{item.AdrPath ?? "(none)"}' files are kept.");
    }

    private static string DescribeReopenWorktreeEffect(WorkspaceIsolationInfo? isolation, bool discardWorktree)
    {
        if (isolation is not { IsActive: true })
        {
            return "there is no active worktree to preserve or delete";
        }

        return discardWorktree
            ? $"DELETES active worktree '{isolation.WorktreePath}' and branch '{isolation.BranchName}'"
            : $"preserves active worktree '{isolation.WorktreePath}' and branch '{isolation.BranchName}'";
    }

    public static string SmokeTest(WorkItemContext item, SmokeTestPlan plan)
    {
        RequireState(item, "examen_smoke_test", WorkItemState.AwaitingAcceptance, WorkItemState.EscalatedToHuman);
        if (item.WorkspaceIsolation is not { IsActive: true } isolation)
        {
            throw new McpException(
                $"'examen_smoke_test' requires an active isolated worktree for work item '{item.Id}'. No confirmation was requested.");
        }

        var relative = string.IsNullOrWhiteSpace(plan.RelativeWorkingDirectory) ? "." : plan.RelativeWorkingDirectory.Trim();
        var workingDirectory = Path.GetFullPath(Path.Combine(isolation.WorktreePath, relative));
        var timeout = plan.TimeoutSeconds ?? ExamenSmokeTestService.DefaultTimeoutSeconds;

        return new StringBuilder()
            .AppendLine("Examen HITL confirmation: examen_smoke_test runs a process on this machine.")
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
            .AppendLine(CultureInfo.InvariantCulture, $"Examen HITL confirmation: {toolName}")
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

    private static void RequireCanReject(WorkItemContext item)
    {
        if (item.CanReject)
        {
            return;
        }

        throw new McpException(
            $"'examen_reject' is not valid for work item '{item.Id}' in state '{item.State}'. No confirmation was requested.");
    }
}
