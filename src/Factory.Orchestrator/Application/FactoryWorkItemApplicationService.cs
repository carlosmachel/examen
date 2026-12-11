using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Git;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Security;

namespace Factory.Orchestrator.Application;

public sealed class FactoryWorkItemApplicationService
{
    private readonly IWorkspaceIsolationManager _isolationManager;
    private readonly Func<string, IWorkItemStore> _storeFactory;

    public FactoryWorkItemApplicationService(
        IWorkspaceIsolationManager? isolationManager = null,
        Func<string, IWorkItemStore>? storeFactory = null)
    {
        _isolationManager = isolationManager ?? new GitWorktreeManager();
        _storeFactory = storeFactory ?? (static workItemsDirectory => new JsonFileWorkItemStore(workItemsDirectory));
    }

    public async Task<InitWorkItemOutcome> InitAsync(
        InitWorkItemRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var planes = ControlDataPlaneGuard.ValidateAndResolveExistingWorkspace(request.WorkspacePath, request.StateDir);
        var workspaceGuard = new SafePathGuard(planes.WorkspaceRoot);
        _ = workspaceGuard.ResolvePath(request.SpecPath);
        _ = workspaceGuard.ResolvePath(request.AdrPath);

        var targets = ControlDataPlaneGuard.ParseVerificationTargets(request.RawTargets, workspaceGuard);
        var store = _storeFactory(planes.WorkItemsDirectory);

        if (await store.ExistsAsync(request.WorkItemId, cancellationToken).ConfigureAwait(false))
        {
            throw new DuplicateWorkItemException(
                $"Work item '{request.WorkItemId}' already exists in '{planes.WorkItemsDirectory}'.");
        }

        var item = WorkItemContext.Create(request.WorkItemId, request.Title, request.MaxAttempts, targets);
        item.SubmitForSpecApproval(request.SpecPath, request.AdrPath, request.Actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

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

    public async Task<AcceptWorkItemOutcome> AcceptAsync(
        string stateDir,
        string workItemId,
        bool mergeBranch,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var store = CreateStoreForStateDir(stateDir);
        var item = await LoadRequiredAsync(store, workItemId, cancellationToken).ConfigureAwait(false);

        var (finalizedIsolation, mergedIntoSource) = await FinalizeAcceptedIsolationIfActiveAsync(
            item,
            mergeBranch,
            cancellationToken).ConfigureAwait(false);

        item.Accept(actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        return new AcceptWorkItemOutcome(item, finalizedIsolation, mergedIntoSource);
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
        var store = CreateStoreForStateDir(stateDir);
        var item = await LoadRequiredAsync(store, workItemId, cancellationToken).ConfigureAwait(false);

        string? rolledBackBranch = null;
        if (IsRejectableState(item.State)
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
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        return new RejectWorkItemOutcome(item, rolledBackBranch);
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

    private async Task<(WorkspaceIsolationInfo? FinalizedIsolation, bool MergedIntoSource)> FinalizeAcceptedIsolationIfActiveAsync(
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

        var finalizedIsolation = await _isolationManager.FinalizeAcceptedAsync(
            activeIsolation,
            $"factory({item.Id}): {item.Title}",
            CollectSpecAndAdrPaths(item),
            cancellationToken).ConfigureAwait(false);

        var mergedIntoSource = false;
        if (mergeBranch)
        {
            await _isolationManager.MergeAcceptedBranchAsync(finalizedIsolation, cancellationToken)
                .ConfigureAwait(false);
            mergedIntoSource = true;
        }

        item.MarkWorkspaceIsolationFinalized(finalizedIsolation.AcceptedCommitSha);
        return (finalizedIsolation, mergedIntoSource);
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
