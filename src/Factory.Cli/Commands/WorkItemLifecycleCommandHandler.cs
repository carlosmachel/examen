using Factory.Core.Domain;
using Factory.Orchestrator.Application;

namespace Factory.Cli.Commands;

internal static class WorkItemLifecycleCommandHandler
{
    private static readonly FactoryWorkItemApplicationService AppService = new();

    public static async Task<int> ExecuteInitAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            ["workspace", "state-dir", "id", "title", "spec", "adr", "target", "max-attempts", "actor"]);

        var request = new InitWorkItemRequest
        {
            WorkspacePath = command.GetRequiredOption("workspace"),
            StateDir = command.GetRequiredOption("state-dir"),
            WorkItemId = command.GetRequiredOption("id"),
            Title = command.GetRequiredOption("title"),
            SpecPath = command.GetRequiredOption("spec"),
            AdrPath = command.GetRequiredOption("adr"),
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
        command.EnsureOnlyAllowed(["state-dir", "id", "actor"]);

        var item = await AppService.ApproveSpecAsync(
            command.GetRequiredOption("state-dir"),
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
        command.EnsureOnlyAllowed(["state-dir", "id"]);

        var item = await AppService.GetStatusAsync(
            command.GetRequiredOption("state-dir"),
            command.GetRequiredOption("id"),
            cancellationToken).ConfigureAwait(false);

        var renderer = new CliConsoleRenderer(context.Stdout, context.Stderr);
        await renderer.WriteStatusAsync(item).ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteDiffAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id"], ["stat"]);

        var outcome = await AppService.GetDiffAsync(
            command.GetRequiredOption("state-dir"),
            command.GetRequiredOption("id"),
            command.HasFlag("stat"),
            cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync(outcome.DiffOutput).ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteAcceptAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "actor"], ["merge"]);

        var outcome = await AppService.AcceptAsync(
            command.GetRequiredOption("state-dir"),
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
        command.EnsureOnlyAllowed(["state-dir", "id", "feedback", "actor"]);

        var item = await AppService.RequestChangesAsync(
            command.GetRequiredOption("state-dir"),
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
        command.EnsureOnlyAllowed(["state-dir", "id", "guidance", "actor"], ["return-to-spec"]);

        var item = await AppService.ResumeAsync(
            command.GetRequiredOption("state-dir"),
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
        command.EnsureOnlyAllowed(["state-dir", "id", "reason", "actor"]);

        var outcome = await AppService.RejectAsync(
            command.GetRequiredOption("state-dir"),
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
