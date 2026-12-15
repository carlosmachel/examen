namespace Examen.Core.Domain;

public sealed record WorkspaceIsolationInfo(
    string SourceRepositoryRoot,
    string WorktreePath,
    string BranchName,
    string BaseCommitSha,
    bool IsActive,
    string? AcceptedCommitSha = null,
    bool MergedIntoSource = false);
