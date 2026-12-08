using Factory.Core.Domain;
using Factory.Infrastructure.Security;

namespace Factory.Infrastructure.Git;

internal static class SourceSpecCleanupHelper
{
    public static async Task CleanupIdenticalUntrackedFilesAsync(
        GitProcessRunner git,
        WorkspaceIsolationInfo isolation,
        IReadOnlyList<string>? relativePaths,
        CancellationToken cancellationToken)
    {
        if (relativePaths is not { Count: > 0 } || !Directory.Exists(isolation.SourceRepositoryRoot))
        {
            return;
        }

        var sourceGuard = new SafePathGuard(isolation.SourceRepositoryRoot);
        var normalizedPaths = relativePaths
            .Select(static path => ProtectedPathPolicy.NormalizeRelativePath(path ?? string.Empty))
            .Where(static path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var normalizedPath in normalizedPaths)
        {
            await TryDeleteIfIdenticalUntrackedAsync(
                git,
                isolation,
                sourceGuard,
                normalizedPath,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task TryDeleteIfIdenticalUntrackedAsync(
        GitProcessRunner git,
        WorkspaceIsolationInfo isolation,
        SafePathGuard sourceGuard,
        string normalizedPath,
        CancellationToken cancellationToken)
    {
        if (!TryResolveExistingFile(sourceGuard, normalizedPath, out var sourceFile))
        {
            return;
        }

        if (!await IsUntrackedInSourceRepoAsync(git, isolation.SourceRepositoryRoot, normalizedPath, cancellationToken)
            .ConfigureAwait(false))
        {
            return;
        }

        if (!await IsByteIdenticalToIsolatedCopyAsync(git, isolation, sourceFile, normalizedPath, cancellationToken)
            .ConfigureAwait(false))
        {
            return;
        }

        File.Delete(sourceFile);
    }

    private static bool TryResolveExistingFile(SafePathGuard guard, string normalizedPath, out string resolvedPath)
    {
        try
        {
            resolvedPath = guard.ResolvePath(normalizedPath);
            return File.Exists(resolvedPath);
        }
        catch (WorkspacePathViolationException)
        {
            resolvedPath = string.Empty;
            return false;
        }
    }

    private static async Task<bool> IsUntrackedInSourceRepoAsync(
        GitProcessRunner git,
        string sourceRepoRoot,
        string normalizedPath,
        CancellationToken cancellationToken)
    {
        var status = await git.RunAsync(
            sourceRepoRoot,
            ["-c", "core.quotepath=false", "status", "--porcelain", "--untracked-files=all", "--", normalizedPath],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!status.Succeeded)
        {
            return false;
        }

        var allPaths = GitPorcelainParser.ParsePaths(status.Stdout);
        var untrackedPaths = GitPorcelainParser.ParseUntrackedPaths(status.Stdout);

        return allPaths.Count == 1
            && untrackedPaths.Count == 1
            && string.Equals(untrackedPaths[0], normalizedPath, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> IsByteIdenticalToIsolatedCopyAsync(
        GitProcessRunner git,
        WorkspaceIsolationInfo isolation,
        string sourceFile,
        string normalizedPath,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(isolation.WorktreePath))
        {
            return await IsByteIdenticalToWorktreeFileAsync(
                isolation.WorktreePath,
                sourceFile,
                normalizedPath,
                cancellationToken).ConfigureAwait(false);
        }

        return await IsByteIdenticalToBranchBlobAsync(
            git,
            isolation,
            sourceFile,
            normalizedPath,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> IsByteIdenticalToWorktreeFileAsync(
        string worktreePath,
        string sourceFile,
        string normalizedPath,
        CancellationToken cancellationToken)
    {
        var worktreeGuard = new SafePathGuard(worktreePath);
        if (!TryResolveExistingFile(worktreeGuard, normalizedPath, out var worktreeFile))
        {
            return false;
        }

        var sourceBytes = await File.ReadAllBytesAsync(sourceFile, cancellationToken).ConfigureAwait(false);
        var worktreeBytes = await File.ReadAllBytesAsync(worktreeFile, cancellationToken).ConfigureAwait(false);
        return sourceBytes.AsSpan().SequenceEqual(worktreeBytes);
    }

    private static async Task<bool> IsByteIdenticalToBranchBlobAsync(
        GitProcessRunner git,
        WorkspaceIsolationInfo isolation,
        string sourceFile,
        string normalizedPath,
        CancellationToken cancellationToken)
    {
        var branchBlob = await git.RunAsync(
            isolation.SourceRepositoryRoot,
            ["rev-parse", "--verify", $"{isolation.BranchName}:{normalizedPath}"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!branchBlob.Succeeded || string.IsNullOrWhiteSpace(branchBlob.Stdout))
        {
            return false;
        }

        var sourceBlob = await git.RunAsync(
            isolation.SourceRepositoryRoot,
            ["hash-object", "--", sourceFile],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return sourceBlob.Succeeded
            && string.Equals(branchBlob.Stdout.Trim(), sourceBlob.Stdout.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
