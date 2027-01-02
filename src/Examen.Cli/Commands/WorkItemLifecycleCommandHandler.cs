using Examen.Core.Domain;
using Examen.Orchestrator.Application;

namespace Examen.Cli.Commands;

internal static class WorkItemLifecycleCommandHandler
{
    private static readonly ExamenWorkItemApplicationService AppService = new();

    public static async Task<int> ExecuteInitAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            ["workspace", "state-dir", "id", "title", "spec", "adr", "target", "max-attempts", "actor"]);

        var planes = CliCommandSupport.ResolvePlanes(command, context);
        var request = new InitWorkItemRequest
        {
            WorkspacePath = planes.WorkspaceRoot,
            StateDir = planes.StateRoot,
            WorkItemId = command.GetRequiredOption("id"),
            Title = command.GetRequiredOption("title"),
            SpecPath = command.GetRequiredOption("spec"),
            AdrPath = command.GetOptionalOption("adr"),
            RawTargets = command.GetOptionValues("target"),
            MaxAttempts = command.GetOptionalPositiveInt("max-attempts") ?? WorkItemContext.DefaultMaxAttempts,
            Actor = command.GetOptionalOption("actor") ?? "human"
        };

        var outcome = await AppService.InitAsync(request, cancellationToken).ConfigureAwait(false);
        var item = outcome.WorkItem;

        await context.Stdout.WriteLineAsync($"Initialized work item '{item.Id}' in state '{item.State}' (HITL 1).").ConfigureAwait(false);
        await context.Stdout.WriteLineAsync($"  Workspace (Data Plane):  {outcome.Planes.WorkspaceRoot}").ConfigureAwait(false);
        await context.Stdout.WriteLineAsync($"  State Dir (Control):     {outcome.Planes.WorkItemsDirectory}").ConfigureAwait(false);
        await context.Stdout.WriteLineAsync($"  Targets:                 {string.Join(", ", item.VerificationTargets.Select(t => $"{t.DisplayLabel} ({t.Stack}:{t.WorkingDirectory})"))}")
            .ConfigureAwait(false);

        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteApproveSpecAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["workspace", "state-dir", "id", "actor"]);

        var item = await AppService.ApproveSpecAsync(
            CliCommandSupport.ResolveStateDir(command, context),
            command.GetRequiredOption("id"),
            command.GetOptionalOption("actor") ?? "human",
            cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Approved spec for '{item.Id}'. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteStatusAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["workspace", "state-dir", "id"], ["json"]);

        var item = await AppService.GetStatusAsync(
            CliCommandSupport.ResolveStateDir(command, context),
            command.GetRequiredOption("id"),
            cancellationToken).ConfigureAwait(false);

        if (command.HasFlag("json"))
        {
            await CliJsonOutput.WriteStatusJsonAsync(context.Stdout, item).ConfigureAwait(false);
            return CliExitCodes.Success;
        }

        var renderer = new CliConsoleRenderer(context.Stdout, context.Stderr);
        await renderer.WriteStatusAsync(item).ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteDiffAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["workspace", "state-dir", "id"], ["stat", "json"]);

        var statOnly = command.HasFlag("stat");
        var outcome = await AppService.GetDiffAsync(
            CliCommandSupport.ResolveStateDir(command, context),
            command.GetRequiredOption("id"),
            statOnly,
            cancellationToken).ConfigureAwait(false);

        if (command.HasFlag("json"))
        {
            await CliJsonOutput.WriteDiffJsonAsync(context.Stdout, outcome, statOnly).ConfigureAwait(false);
            return CliExitCodes.Success;
        }

        await context.Stdout.WriteLineAsync(outcome.DiffOutput).ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteAcceptAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["workspace", "state-dir", "id", "actor"], ["merge"]);

        var outcome = await AppService.AcceptAsync(
            CliCommandSupport.ResolveStateDir(command, context),
            command.GetRequiredOption("id"),
            command.HasFlag("merge"),
            command.GetOptionalOption("actor") ?? "human",
            cancellationToken).ConfigureAwait(false);

        await WriteAcceptSummaryAsync(context.Stdout, outcome).ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteRequestChangesAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["workspace", "state-dir", "id", "feedback", "actor"]);

        var item = await AppService.RequestChangesAsync(
            CliCommandSupport.ResolveStateDir(command, context),
            command.GetRequiredOption("id"),
            command.GetRequiredOption("feedback"),
            command.GetOptionalOption("actor") ?? "human",
            cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Requested changes for '{item.Id}'. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteResumeAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["workspace", "state-dir", "id", "guidance", "actor"], ["return-to-spec"]);

        var item = await AppService.ResumeAsync(
            CliCommandSupport.ResolveStateDir(command, context),
            command.GetRequiredOption("id"),
            command.GetRequiredOption("guidance"),
            command.HasFlag("return-to-spec"),
            command.GetOptionalOption("actor") ?? "human",
            cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Resumed '{item.Id}' from escalation. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteRejectAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["workspace", "state-dir", "id", "reason", "actor"]);

        var outcome = await AppService.RejectAsync(
            CliCommandSupport.ResolveStateDir(command, context),
            command.GetRequiredOption("id"),
            command.GetRequiredOption("reason"),
            command.GetOptionalOption("actor") ?? "human",
            cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Rejected work item '{outcome.WorkItem.Id}'. Final state: '{outcome.WorkItem.State}'.").ConfigureAwait(false);
        if (outcome.RolledBackBranch is not null)
        {
            await context.Stdout.WriteLineAsync(
                $"  Rolled back isolated worktree and deleted branch '{outcome.RolledBackBranch}'.")
                .ConfigureAwait(false);
        }

        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteReopenSpecAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            ["workspace", "state-dir", "id", "reason", "actor"],
            ["discard-worktree"]);

        var outcome = await AppService.ReopenSpecAsync(
            CliCommandSupport.ResolveStateDir(command, context),
            command.GetRequiredOption("id"),
            command.GetRequiredOption("reason"),
            command.HasFlag("discard-worktree"),
            command.GetOptionalOption("actor") ?? "human",
            cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync(
            $"Reopened spec for '{outcome.WorkItem.Id}'. New state: '{outcome.WorkItem.State}'.").ConfigureAwait(false);
        if (outcome.DiscardedBranch is not null)
        {
            await context.Stdout.WriteLineAsync(
                $"  Discarded isolated worktree and deleted branch '{outcome.DiscardedBranch}'. Source Spec/ADR files were preserved.")
                .ConfigureAwait(false);
        }
        else if (outcome.WorkItem.WorkspaceIsolation is { IsActive: true })
        {
            await context.Stdout.WriteLineAsync("  Preserved the active isolated worktree and branch.").ConfigureAwait(false);
        }

        return CliExitCodes.Success;
    }

    private static async Task WriteAcceptSummaryAsync(
        TextWriter stdout,
        AcceptWorkItemOutcome outcome)
    {
        await stdout.WriteLineAsync($"Accepted work item '{outcome.WorkItem.Id}'. Final state: '{outcome.WorkItem.State}'.").ConfigureAwait(false);
        if (outcome.FinalizedIsolation is null)
        {
            return;
        }

        await stdout.WriteLineAsync(
            $"  Preserved Branch: {outcome.FinalizedIsolation.BranchName} (Commit: {outcome.FinalizedIsolation.AcceptedCommitSha ?? "(none)"})")
            .ConfigureAwait(false);

        var deliveryLine = outcome.MergedIntoSource
            ? $"  Merged into current branch in: {outcome.FinalizedIsolation.SourceRepositoryRoot}"
            : $"  Next step:        git -C \"{outcome.FinalizedIsolation.SourceRepositoryRoot}\" merge {outcome.FinalizedIsolation.BranchName}";

        await stdout.WriteLineAsync(deliveryLine).ConfigureAwait(false);
    }
}
