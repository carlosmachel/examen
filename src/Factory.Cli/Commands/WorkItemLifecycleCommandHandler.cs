using Factory.Core.Domain;
using Factory.Infrastructure.Git;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Security;

namespace Factory.Cli.Commands;

internal static class WorkItemLifecycleCommandHandler
{
    public static async Task<int> ExecuteInitAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            ["workspace", "state-dir", "id", "title", "spec", "adr", "target", "max-attempts", "actor"]);

        var workspace = command.GetRequiredOption("workspace");
        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var title = command.GetRequiredOption("title");
        var spec = command.GetRequiredOption("spec");
        var adr = command.GetRequiredOption("adr");
        var maxAttempts = command.GetOptionalPositiveInt("max-attempts") ?? WorkItemContext.DefaultMaxAttempts;
        var actor = command.GetOptionalOption("actor") ?? "human";

        var planes = CliCommandSupport.ValidatePlanesAndWorkspace(workspace, stateDir);
        var workspaceGuard = new SafePathGuard(planes.WorkspaceRoot);
        _ = workspaceGuard.ResolvePath(spec);
        _ = workspaceGuard.ResolvePath(adr);

        var targets = CliCommandSupport.ParseVerificationTargets(command.GetOptionValues("target"), workspaceGuard);
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);

        if (await store.ExistsAsync(id, cancellationToken).ConfigureAwait(false))
        {
            throw new DuplicateWorkItemException($"Work item '{id}' already exists in '{planes.WorkItemsDirectory}'.");
        }

        var item = WorkItemContext.Create(id, title, maxAttempts, targets);
        item.SubmitForSpecApproval(spec, adr, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Initialized work item '{item.Id}' in state '{item.State}' (HITL 1).").ConfigureAwait(false);
        await context.Stdout.WriteLineAsync($"  Workspace (Data Plane):  {planes.WorkspaceRoot}").ConfigureAwait(false);
        await context.Stdout.WriteLineAsync($"  State Dir (Control):     {planes.WorkItemsDirectory}").ConfigureAwait(false);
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

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.ApproveSpec(actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Approved spec for '{item.Id}'. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteStatusAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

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

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var statOnly = command.HasFlag("stat");

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        if (item.WorkspaceIsolation is null)
        {
            throw new WorkspaceIsolationException(
                $"Work item '{item.Id}' has no isolated Git worktree or branch to diff (was it run with '--no-worktree'?).");
        }

        var isolationManager = new GitWorktreeManager();
        var diffOutput = await isolationManager
            .GetDiffAsync(item.WorkspaceIsolation, statOnly, cancellationToken)
            .ConfigureAwait(false);

        await context.Stdout.WriteLineAsync(diffOutput).ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteAcceptAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "actor"], ["merge"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var actor = command.GetOptionalOption("actor") ?? "human";
        var mergeBranch = command.HasFlag("merge");

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        var (finalizedIsolation, mergedIntoSource) = await FinalizeAcceptedIsolationIfActiveAsync(
            item,
            mergeBranch,
            cancellationToken).ConfigureAwait(false);

        item.Accept(actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await WriteAcceptSummaryAsync(context.Stdout, item, finalizedIsolation, mergedIntoSource)
            .ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteRequestChangesAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "feedback", "actor"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var feedback = command.GetRequiredOption("feedback");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.RequestChanges(feedback, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Requested changes for '{item.Id}'. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteResumeAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "guidance", "actor"], ["return-to-spec"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var guidance = command.GetRequiredOption("guidance");
        var returnToSpec = command.HasFlag("return-to-spec");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.ResumeFromEscalation(guidance, returnToSpec, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Resumed '{item.Id}' from escalation. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteRejectAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "reason", "actor"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var reason = command.GetRequiredOption("reason");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        string? rolledBackBranch = null;
        if (IsRejectableState(item.State)
            && !string.IsNullOrWhiteSpace(reason)
            && item.WorkspaceIsolation is { IsActive: true } activeIsolation)
        {
            var isolationManager = new GitWorktreeManager();
            await isolationManager.RollbackRejectedAsync(
                activeIsolation,
                CollectSpecAndAdrPaths(item),
                cancellationToken).ConfigureAwait(false);
            rolledBackBranch = activeIsolation.BranchName;
            item.ClearWorkspaceIsolation();
        }

        item.Reject(reason, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Rejected work item '{item.Id}'. Final state: '{item.State}'.").ConfigureAwait(false);
        if (rolledBackBranch is not null)
        {
            await context.Stdout.WriteLineAsync(
                $"  Rolled back isolated worktree and deleted branch '{rolledBackBranch}'.")
                .ConfigureAwait(false);
        }

        return CliExitCodes.Success;
    }

    private static async Task<(WorkspaceIsolationInfo? FinalizedIsolation, bool MergedIntoSource)> FinalizeAcceptedIsolationIfActiveAsync(
        WorkItemContext item,
        bool mergeBranch,
        CancellationToken cancellationToken)
    {
        if (item.State != WorkItemState.AwaitingAcceptance
            || item.Evidence is not { IsSufficientForAcceptance: true }
            || item.WorkspaceIsolation is not { IsActive: true } activeIsolation)
        {
            return (null, false);
        }

        var isolationManager = new GitWorktreeManager();
        var finalizedIsolation = await isolationManager.FinalizeAcceptedAsync(
            activeIsolation,
            $"factory({item.Id}): {item.Title}",
            CollectSpecAndAdrPaths(item),
            cancellationToken).ConfigureAwait(false);

        var mergedIntoSource = false;
        if (mergeBranch)
        {
            await isolationManager.MergeAcceptedBranchAsync(finalizedIsolation, cancellationToken)
                .ConfigureAwait(false);
            mergedIntoSource = true;
        }

        item.MarkWorkspaceIsolationFinalized(finalizedIsolation.AcceptedCommitSha);
        return (finalizedIsolation, mergedIntoSource);
    }

    private static async Task WriteAcceptSummaryAsync(
        TextWriter stdout,
        WorkItemContext item,
        WorkspaceIsolationInfo? finalizedIsolation,
        bool mergedIntoSource)
    {
        await stdout.WriteLineAsync($"Accepted work item '{item.Id}'. Final state: '{item.State}'.").ConfigureAwait(false);
        if (finalizedIsolation is null)
        {
            return;
        }

        await stdout.WriteLineAsync(
            $"  Preserved Branch: {finalizedIsolation.BranchName} (Commit: {finalizedIsolation.AcceptedCommitSha ?? "(none)"})")
            .ConfigureAwait(false);

        var deliveryLine = mergedIntoSource
            ? $"  Merged into current branch in: {finalizedIsolation.SourceRepositoryRoot}"
            : $"  Next step:        git -C \"{finalizedIsolation.SourceRepositoryRoot}\" merge {finalizedIsolation.BranchName}";

        await stdout.WriteLineAsync(deliveryLine).ConfigureAwait(false);
    }

    private static string[] CollectSpecAndAdrPaths(WorkItemContext item) =>
        new[] { item.SpecPath, item.AdrPath }
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => path!)
            .ToArray();

    private static bool IsRejectableState(WorkItemState state) =>
        state is WorkItemState.AwaitingSpecApproval
            or WorkItemState.EscalatedToHuman
            or WorkItemState.AwaitingAcceptance;
}
