using Factory.Core.Domain;

namespace Factory.Core.Ports;

public interface IWorkspaceIsolationManager
{
    Task<WorkspaceIsolationInfo> PrepareAsync(
        string sourceWorkspaceRoot,
        string worktreesRoot,
        WorkItemContext context,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> FindModifiedProtectedPathsAsync(
        string workspaceRoot,
        ProtectedPathPolicy policy,
        CancellationToken cancellationToken = default);

    Task<string> GetDiffAsync(
        WorkspaceIsolationInfo isolation,
        bool statOnly = false,
        CancellationToken cancellationToken = default);

    Task<WorkspaceIsolationInfo> FinalizeAcceptedAsync(
        WorkspaceIsolationInfo isolation,
        string commitMessage,
        IReadOnlyList<string>? cleanupUntrackedSourcePaths = null,
        CancellationToken cancellationToken = default);

    Task MergeAcceptedBranchAsync(
        WorkspaceIsolationInfo isolation,
        CancellationToken cancellationToken = default);

    Task RollbackRejectedAsync(
        WorkspaceIsolationInfo isolation,
        IReadOnlyList<string>? cleanupUntrackedSourcePaths = null,
        CancellationToken cancellationToken = default);
}
