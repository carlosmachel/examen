using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Git;
using Examen.Infrastructure.Persistence;
using Examen.Infrastructure.Security;

namespace Examen.Orchestrator.Application;

public sealed class ExamenWorkItemApplicationService
{
    private readonly IWorkspaceIsolationManager _isolationManager;
    private readonly Func<string, IWorkItemStore> _storeFactory;
    private readonly Func<string, IWorkItemExclusiveLock> _lockFactory;

    public ExamenWorkItemApplicationService(
        IWorkspaceIsolationManager? isolationManager = null,
        Func<string, IWorkItemStore>? storeFactory = null,
        Func<string, IWorkItemExclusiveLock>? lockFactory = null)
    {
        _isolationManager = isolationManager ?? new GitWorktreeManager();
        _storeFactory = storeFactory ?? (static workItemsDirectory => new JsonFileWorkItemStore(workItemsDirectory));
        _lockFactory = lockFactory ?? (static workItemsDirectory => new FileWorkItemExclusiveLock(workItemsDirectory));
    }

    public async Task<InitWorkItemOutcome> InitAsync(
        InitWorkItemRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var planes = ControlDataPlaneGuard.ValidateAndResolveExistingWorkspace(request.WorkspacePath, request.StateDir);
        var workspaceGuard = new SafePathGuard(planes.WorkspaceRoot);
        _ = workspaceGuard.ResolvePath(request.SpecPath);
        if (!string.IsNullOrWhiteSpace(request.AdrPath))
        {
            _ = workspaceGuard.ResolvePath(request.AdrPath);
        }

        var targets = ControlDataPlaneGuard.ParseVerificationTargets(request.RawTargets, workspaceGuard);
        var store = _storeFactory(planes.WorkItemsDirectory);

        if (await store.ExistsAsync(request.WorkItemId, cancellationToken).ConfigureAwait(false))
        {
            throw new DuplicateWorkItemException(
                $"Work item '{request.WorkItemId}' already exists in '{planes.WorkItemsDirectory}'.");
        }

        var item = WorkItemContext.Create(request.WorkItemId, request.Title, request.MaxAttempts, targets);
        item.SubmitForSpecApproval(request.SpecPath, request.AdrPath, request.Actor);
        try
        {
            await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkItemConcurrencyException ex)
        {
            // ADR-018: a concurrent init won the race between ExistsAsync and the CAS write.
            throw new DuplicateWorkItemException(
                $"Work item '{request.WorkItemId}' already exists in '{planes.WorkItemsDirectory}' (created concurrently). {ex.Message}");
        }

        return new InitWorkItemOutcome(item, planes);
    }

    public async Task<WorkItemContext> ApproveSpecAsync(
        string stateDir,
        string workItemId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var store = CreateStoreForStateDir(stateDir);
        var item = await LoadRequiredAsync(store, workItemId, cancellationToken).ConfigureAwait(false);

        item.ApproveSpec(actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);
        return item;
    }

    public async Task<WorkItemContext> GetStatusAsync(
        string stateDir,
        string workItemId,
        CancellationToken cancellationToken = default)
    {
        var store = CreateStoreForStateDir(stateDir);
        return await LoadRequiredAsync(store, workItemId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkItemDiffOutcome> GetDiffAsync(
        string stateDir,
        string workItemId,
        bool statOnly,
        CancellationToken cancellationToken = default)
    {
        var store = CreateStoreForStateDir(stateDir);
        var item = await LoadRequiredAsync(store, workItemId, cancellationToken).ConfigureAwait(false);

        if (item.WorkspaceIsolation is null)
        {
            throw new WorkspaceIsolationException(
                $"Work item '{item.Id}' has no isolated Git worktree or branch to diff (was it run with '--no-worktree'?).");
        }

        var diffOutput = await _isolationManager
            .GetDiffAsync(item.WorkspaceIsolation, statOnly, cancellationToken)
            .ConfigureAwait(false);

        return new WorkItemDiffOutcome(item, diffOutput);
    }

    // ADR-018: resumable Git x FSM accept. Every step is checkpointed so a crash or cancellation between the Git
    // side effects and the terminal save is repaired by simply running accept again.
    public async Task<AcceptWorkItemOutcome> AcceptAsync(
        string stateDir,
        string workItemId,
        bool mergeBranch,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var paths = ControlDataPlaneGuard.ResolveStateOnlyPaths(stateDir);
        var store = _storeFactory(paths.WorkItemsDirectory);
        await EnsureExistsAsync(store, workItemId, cancellationToken).ConfigureAwait(false);

        await using var exclusiveLock = _lockFactory(paths.WorkItemsDirectory).Acquire(workItemId);
        var item = await LoadRequiredAsync(store, workItemId, cancellationToken).ConfigureAwait(false);
        item.EnsureCanAccept();

        await FinalizeActiveIsolationAsync(store, item, cancellationToken).ConfigureAwait(false);
        if (mergeBranch)
        {
            await MergeFinalizedIsolationAsync(item, cancellationToken).ConfigureAwait(false);
        }

        item.Accept(actor);
        await store.SaveAsync(item, CancellationToken.None).ConfigureAwait(false);

        var isolation = item.WorkspaceIsolation;
        return new AcceptWorkItemOutcome(item, isolation, mergeBranch && isolation is { MergedIntoSource: true });
    }

    public async Task<WorkItemContext> RequestChangesAsync(
        string stateDir,
        string workItemId,
        string feedback,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var store = CreateStoreForStateDir(stateDir);
        var item = await LoadRequiredAsync(store, workItemId, cancellationToken).ConfigureAwait(false);

        item.RequestChanges(feedback, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);
        return item;
    }

    public async Task<WorkItemContext> ResumeAsync(
        string stateDir,
        string workItemId,
        string guidance,
        bool returnToSpecApproval,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var store = CreateStoreForStateDir(stateDir);
        var item = await LoadRequiredAsync(store, workItemId, cancellationToken).ConfigureAwait(false);

        item.ResumeFromEscalation(guidance, returnToSpecApproval, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);
        return item;
    }

    public async Task<RejectWorkItemOutcome> RejectAsync(
        string stateDir,
        string workItemId,
        string reason,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var paths = ControlDataPlaneGuard.ResolveStateOnlyPaths(stateDir);
        var store = _storeFactory(paths.WorkItemsDirectory);
        await EnsureExistsAsync(store, workItemId, cancellationToken).ConfigureAwait(false);

        await using var exclusiveLock = _lockFactory(paths.WorkItemsDirectory).Acquire(workItemId);
        var item = await LoadRequiredAsync(store, workItemId, cancellationToken).ConfigureAwait(false);

        string? rolledBackBranch = null;
        if (item.CanReject
            && !string.IsNullOrWhiteSpace(reason)
            && item.WorkspaceIsolation is { IsActive: true } activeIsolation)
        {
            await _isolationManager.RollbackRejectedAsync(
                activeIsolation,
                CollectSpecAndAdrPaths(item),
                cancellationToken).ConfigureAwait(false);
            rolledBackBranch = activeIsolation.BranchName;
            item.ClearWorkspaceIsolation();
        }

        item.Reject(reason, actor);
        // Once the rollback ran, the worktree and branch are gone: the matching state must be written even if the
        // caller cancels now, or the persisted item would point at deleted Git artifacts.
        await store.SaveAsync(item, CancellationToken.None).ConfigureAwait(false);

        return new RejectWorkItemOutcome(item, rolledBackBranch);
    }

    public async Task<ReopenSpecWorkItemOutcome> ReopenSpecAsync(
        string stateDir,
        string workItemId,
        string reason,
        bool discardWorktree,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var paths = ControlDataPlaneGuard.ResolveStateOnlyPaths(stateDir);
        var store = _storeFactory(paths.WorkItemsDirectory);
        await EnsureExistsAsync(store, workItemId, cancellationToken).ConfigureAwait(false);

        await using var exclusiveLock = _lockFactory(paths.WorkItemsDirectory).Acquire(workItemId);
        var item = await LoadRequiredAsync(store, workItemId, cancellationToken).ConfigureAwait(false);
        if (!item.CanReopenSpec)
        {
            throw new InvalidStateTransitionException(
                item.State,
                $"Cannot reopen spec from state '{item.State}'.",
                WorkItemState.AwaitingSpecApproval);
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Value must not be empty.", nameof(reason));
        }

        string? discardedBranch = null;
        var rolledBack = false;
        if (discardWorktree && item.WorkspaceIsolation is { IsActive: true } activeIsolation)
        {
            await _isolationManager.RollbackRejectedAsync(
                activeIsolation,
                cleanupUntrackedSourcePaths: null,
                cancellationToken).ConfigureAwait(false);
            discardedBranch = activeIsolation.BranchName;
            item.ClearWorkspaceIsolation();
            rolledBack = true;
        }

        item.ReopenSpec(reason, actor);
        await store.SaveAsync(item, rolledBack ? CancellationToken.None : cancellationToken).ConfigureAwait(false);

        return new ReopenSpecWorkItemOutcome(item, discardedBranch);
    }

    private IWorkItemStore CreateStoreForStateDir(string stateDir)
    {
        var paths = ControlDataPlaneGuard.ResolveStateOnlyPaths(stateDir);
        return _storeFactory(paths.WorkItemsDirectory);
    }

    public static JsonFileWorkItemStore CreateStateOnlyStore(string stateDir)
    {
        var paths = ControlDataPlaneGuard.ResolveStateOnlyPaths(stateDir);
        return new JsonFileWorkItemStore(paths.WorkItemsDirectory);
    }

    public static async Task<WorkItemContext> LoadRequiredAsync(
        IWorkItemStore store,
        string workItemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        return await store.LoadAsync(workItemId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Work item '{workItemId}' was not found.");
    }

    public static async Task EnsureExistsAsync(
        IWorkItemStore store,
        string workItemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (!await store.ExistsAsync(workItemId, cancellationToken).ConfigureAwait(false))
        {
            throw new KeyNotFoundException($"Work item '{workItemId}' was not found.");
        }
    }

    // Step 1: commit and remove the worktree, then checkpoint, so a retry never tries to finalize twice.
    private async Task FinalizeActiveIsolationAsync(
        IWorkItemStore store,
        WorkItemContext item,
        CancellationToken cancellationToken)
    {
        if (item.WorkspaceIsolation is not { IsActive: true } activeIsolation)
        {
            return;
        }

        var finalizedIsolation = await _isolationManager.FinalizeAcceptedAsync(
            activeIsolation,
            $"examen({item.Id}): {item.Title}",
            CollectSpecAndAdrPaths(item),
            cancellationToken).ConfigureAwait(false);

        item.MarkWorkspaceIsolationFinalized(finalizedIsolation.AcceptedCommitSha);
        await store.SaveAsync(item, CancellationToken.None).ConfigureAwait(false);
    }

    // Step 2: the merge itself is idempotent (ancestry check), so a crash before the terminal save is harmless.
    private async Task MergeFinalizedIsolationAsync(WorkItemContext item, CancellationToken cancellationToken)
    {
        if (item.WorkspaceIsolation is not { IsActive: false, MergedIntoSource: false } finalized)
        {
            return;
        }

        await _isolationManager.MergeAcceptedBranchAsync(finalized, cancellationToken).ConfigureAwait(false);
        item.MarkWorkspaceIsolationMerged();
    }

    private static string[] CollectSpecAndAdrPaths(WorkItemContext item) =>
        new[] { item.SpecPath, item.AdrPath }
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => path!)
            .ToArray();

}
