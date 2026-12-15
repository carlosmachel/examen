using System.Text;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Security;

namespace Examen.Infrastructure.Git;

public sealed class GitWorktreeManager : IWorkspaceIsolationManager
{
    private const string FallbackGitUserName = "Examen";
    private const string FallbackGitUserEmail = "examen@local";

    private static readonly StringComparison PathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private readonly GitProcessRunner _git;

    public GitWorktreeManager(TimeSpan? commandTimeout = null)
    {
        _git = new GitProcessRunner(commandTimeout);
    }

    public async Task<WorkspaceIsolationInfo> PrepareAsync(
        string sourceWorkspaceRoot,
        string worktreesRoot,
        WorkItemContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceWorkspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreesRoot);
        ArgumentNullException.ThrowIfNull(context);

        var fullSourceWorkspace = Path.GetFullPath(sourceWorkspaceRoot);
        var fullWorktreesRoot = Path.GetFullPath(worktreesRoot);

        var sourceRepoRoot = await ResolveRepositoryRootAsync(fullSourceWorkspace, cancellationToken).ConfigureAwait(false);
        var baseCommitSha = await ResolveHeadCommitAsync(sourceRepoRoot, cancellationToken).ConfigureAwait(false);

        await EnsureSourceTreeCleanExceptSpecAndAdrAsync(
            fullSourceWorkspace,
            sourceRepoRoot,
            context,
            cancellationToken).ConfigureAwait(false);

        var reused = await TryReuseActiveWorktreeAsync(fullSourceWorkspace, context, cancellationToken).ConfigureAwait(false);
        if (reused is not null)
        {
            return reused;
        }

        return await CreateFreshWorktreeAsync(
            fullSourceWorkspace,
            sourceRepoRoot,
            fullWorktreesRoot,
            baseCommitSha,
            context,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> FindModifiedProtectedPathsAsync(
        string workspaceRoot,
        ProtectedPathPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(policy);

        if (policy.IsDisabled)
        {
            return [];
        }

        var changedPaths = await GetPorcelainPathsAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
        return changedPaths
            .Where(policy.IsProtected)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public Task<string> GetDiffAsync(
        WorkspaceIsolationInfo isolation,
        bool statOnly = false,
        CancellationToken cancellationToken = default) =>
        GitWorktreeDiffHelper.GetDiffAsync(_git, isolation, statOnly, cancellationToken);

    public async Task<WorkspaceIsolationInfo> FinalizeAcceptedAsync(
        WorkspaceIsolationInfo isolation,
        string commitMessage,
        IReadOnlyList<string>? cleanupUntrackedSourcePaths = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isolation);
        ArgumentException.ThrowIfNullOrWhiteSpace(commitMessage);

        string acceptedCommitSha;
        if (Directory.Exists(isolation.WorktreePath)
            && await IsValidGitWorktreeAsync(isolation.WorktreePath, cancellationToken).ConfigureAwait(false))
        {
            await CommitAllChangesIfDirtyAsync(isolation.WorktreePath, commitMessage.Trim(), cancellationToken)
                .ConfigureAwait(false);
            acceptedCommitSha = await ResolveHeadCommitAsync(isolation.WorktreePath, cancellationToken)
                .ConfigureAwait(false);
            await SourceSpecCleanupHelper.CleanupIdenticalUntrackedFilesAsync(
                _git,
                isolation,
                cleanupUntrackedSourcePaths,
                cancellationToken).ConfigureAwait(false);
            await RemoveWorktreeAsync(isolation.SourceRepositoryRoot, isolation.WorktreePath, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await RunBestEffortAsync(isolation.SourceRepositoryRoot, ["worktree", "prune"], cancellationToken)
                .ConfigureAwait(false);
            await SourceSpecCleanupHelper.CleanupIdenticalUntrackedFilesAsync(
                _git,
                isolation,
                cleanupUntrackedSourcePaths,
                cancellationToken).ConfigureAwait(false);
            acceptedCommitSha = await TryResolveRefCommitAsync(
                isolation.SourceRepositoryRoot,
                isolation.BranchName,
                cancellationToken).ConfigureAwait(false) ?? isolation.BaseCommitSha;
        }

        return isolation with
        {
            IsActive = false,
            AcceptedCommitSha = acceptedCommitSha
        };
    }

    public async Task MergeAcceptedBranchAsync(
        WorkspaceIsolationInfo isolation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isolation);

        if (!Directory.Exists(isolation.SourceRepositoryRoot))
        {
            throw new WorkspaceIsolationException(
                $"Source repository directory does not exist: '{isolation.SourceRepositoryRoot}'.");
        }

        if (await IsAlreadyMergedAsync(isolation, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var mergeResult = await _git.RunAsync(
            isolation.SourceRepositoryRoot,
            ["merge", "--no-edit", isolation.BranchName],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        EnsureGitSucceeded(
            mergeResult,
            $"Failed to merge branch '{isolation.BranchName}' into '{isolation.SourceRepositoryRoot}'.");
    }

    // ADR-018: a retried accept (crash after merge, before the terminal save) must be a no-op, never a second merge.
    // Exit code 0 means ancestor, 1 means not an ancestor; anything else is a real Git error.
    private async Task<bool> IsAlreadyMergedAsync(WorkspaceIsolationInfo isolation, CancellationToken cancellationToken)
    {
        var mergedRef = string.IsNullOrWhiteSpace(isolation.AcceptedCommitSha)
            ? isolation.BranchName
            : isolation.AcceptedCommitSha.Trim();

        var ancestry = await _git.RunAsync(
            isolation.SourceRepositoryRoot,
            ["merge-base", "--is-ancestor", mergedRef, "HEAD"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (ancestry.TimedOut || ancestry.ExitCode is not (0 or 1))
        {
            EnsureGitSucceeded(
                ancestry,
                $"Failed to check whether '{mergedRef}' is already merged into '{isolation.SourceRepositoryRoot}'.");
        }

        return ancestry.ExitCode == 0;
    }

    public async Task RollbackRejectedAsync(
        WorkspaceIsolationInfo isolation,
        IReadOnlyList<string>? cleanupUntrackedSourcePaths = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isolation);

        await SourceSpecCleanupHelper.CleanupIdenticalUntrackedFilesAsync(
            _git,
            isolation,
            cleanupUntrackedSourcePaths,
            cancellationToken).ConfigureAwait(false);

        if (Directory.Exists(isolation.WorktreePath))
        {
            await RemoveWorktreeAsync(isolation.SourceRepositoryRoot, isolation.WorktreePath, cancellationToken)
                .ConfigureAwait(false);
        }

        await RunBestEffortAsync(isolation.SourceRepositoryRoot, ["worktree", "prune"], cancellationToken)
            .ConfigureAwait(false);

        if (await BranchExistsAsync(isolation.SourceRepositoryRoot, isolation.BranchName, cancellationToken)
            .ConfigureAwait(false))
        {
            var deleteBranch = await _git.RunAsync(
                isolation.SourceRepositoryRoot,
                ["branch", "-D", isolation.BranchName],
                cancellationToken: cancellationToken).ConfigureAwait(false);

            EnsureGitSucceeded(deleteBranch, $"Failed to delete branch '{isolation.BranchName}' during rollback.");
        }
    }

    private async Task<WorkspaceIsolationInfo?> TryReuseActiveWorktreeAsync(
        string sourceWorkspaceRoot,
        WorkItemContext context,
        CancellationToken cancellationToken)
    {
        if (context.WorkspaceIsolation is not { IsActive: true } existing
            || !Directory.Exists(existing.WorktreePath))
        {
            return null;
        }

        if (!await IsValidGitWorktreeAsync(existing.WorktreePath, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await SyncSpecAndAdrAsync(sourceWorkspaceRoot, existing.WorktreePath, context, cancellationToken)
            .ConfigureAwait(false);
        return existing;
    }

    private async Task<WorkspaceIsolationInfo> CreateFreshWorktreeAsync(
        string sourceWorkspaceRoot,
        string sourceRepoRoot,
        string worktreesRoot,
        string baseCommitSha,
        WorkItemContext context,
        CancellationToken cancellationToken)
    {
        var sanitizedId = SanitizeWorkItemId(context.Id);
        var branchName = $"examen/{sanitizedId}";
        var worktreePath = Path.GetFullPath(Path.Combine(worktreesRoot, sanitizedId));

        // Collision check precedes every side effect so a refused run leaves the filesystem and git metadata untouched.
        if (await BranchExistsAsync(sourceRepoRoot, branchName, cancellationToken).ConfigureAwait(false))
        {
            throw new WorkspaceIsolationException(
                $"Git branch '{branchName}' already exists in '{sourceRepoRoot}'. " +
                $"Merge or delete '{branchName}' before running work item '{context.Id}', or pass '--no-worktree'.");
        }

        Directory.CreateDirectory(worktreesRoot);
        await RunBestEffortAsync(sourceRepoRoot, ["worktree", "prune"], cancellationToken).ConfigureAwait(false);

        RemoveOrphanedWorktreeDirectoryIfPresent(worktreesRoot, worktreePath);

        var addResult = await _git.RunAsync(
            sourceRepoRoot,
            ["worktree", "add", "-b", branchName, worktreePath, "HEAD"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        EnsureGitSucceeded(
            addResult,
            $"Failed to create isolated git worktree at '{worktreePath}' on branch '{branchName}'.");

        await SyncSpecAndAdrAsync(sourceWorkspaceRoot, worktreePath, context, cancellationToken)
            .ConfigureAwait(false);

        return new WorkspaceIsolationInfo(
            SourceRepositoryRoot: sourceRepoRoot,
            WorktreePath: worktreePath,
            BranchName: branchName,
            BaseCommitSha: baseCommitSha,
            IsActive: true,
            AcceptedCommitSha: null);
    }

    private static void RemoveOrphanedWorktreeDirectoryIfPresent(string worktreesRoot, string worktreePath)
    {
        if (!Directory.Exists(worktreePath))
        {
            return;
        }

        var guard = new SafePathGuard(worktreesRoot);
        var verified = guard.ResolveDirectory(worktreePath);
        Directory.Delete(verified, recursive: true);
    }

    private async Task<string> ResolveRepositoryRootAsync(string workspaceRoot, CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(
            workspaceRoot,
            ["rev-parse", "--show-toplevel"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Stdout))
        {
            throw new WorkspaceIsolationException(
                $"Workspace '{workspaceRoot}' is not a Git repository. " +
                "Initialize Git (with at least one commit) or pass '--no-worktree' to opt out of worktree isolation.");
        }

        return Path.GetFullPath(result.Stdout.Trim());
    }

    private async Task<string> ResolveHeadCommitAsync(string repoDirectory, CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(
            repoDirectory,
            ["rev-parse", "HEAD"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Stdout))
        {
            throw new WorkspaceIsolationException(
                $"Git repository '{repoDirectory}' has no commits (HEAD could not be resolved). " +
                "Create an initial commit before running with worktree isolation, or pass '--no-worktree'.");
        }

        return result.Stdout.Trim();
    }

    private async Task EnsureSourceTreeCleanExceptSpecAndAdrAsync(
        string sourceWorkspaceRoot,
        string sourceRepoRoot,
        WorkItemContext context,
        CancellationToken cancellationToken)
    {
        var changedPaths = await GetPorcelainPathsAsync(sourceRepoRoot, cancellationToken).ConfigureAwait(false);
        if (changedPaths.Count == 0)
        {
            return;
        }

        var allowed = BuildAllowedSourceDirtyPaths(sourceWorkspaceRoot, sourceRepoRoot, context);
        var unexpectedDirty = changedPaths
            .Where(path => !allowed.Contains(path))
            .ToArray();

        if (unexpectedDirty.Length > 0)
        {
            throw new WorkspaceIsolationException(
                $"Source workspace '{sourceWorkspaceRoot}' has uncommitted or untracked changes outside the work item Spec/ADR: " +
                $"{string.Join(", ", unexpectedDirty)}. Commit or stash these changes first, or pass '--no-worktree' to opt out of worktree isolation.");
        }
    }

    private static HashSet<string> BuildAllowedSourceDirtyPaths(
        string sourceWorkspaceRoot,
        string sourceRepoRoot,
        WorkItemContext context)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefix = ComputeRepoRelativeWorkspacePrefix(sourceWorkspaceRoot, sourceRepoRoot);

        AddAllowedPath(allowed, prefix, context.SpecPath);
        AddAllowedPath(allowed, prefix, context.AdrPath);
        return allowed;
    }

    private static void AddAllowedPath(HashSet<string> allowed, string prefix, string? relativePath)
    {
        var normalized = ProtectedPathPolicy.NormalizeRelativePath(relativePath ?? string.Empty);
        if (normalized.Length == 0)
        {
            return;
        }

        allowed.Add(normalized);
        if (prefix.Length > 0)
        {
            allowed.Add($"{prefix}/{normalized}");
        }
    }

    private static string ComputeRepoRelativeWorkspacePrefix(string sourceWorkspaceRoot, string sourceRepoRoot)
    {
        var canonicalWorkspace = ResolveCanonicalDirectory(sourceWorkspaceRoot);
        var canonicalRepo = ResolveCanonicalDirectory(sourceRepoRoot);

        if (string.Equals(canonicalWorkspace, canonicalRepo, PathComparison))
        {
            return string.Empty;
        }

        var relative = Path.GetRelativePath(canonicalRepo, canonicalWorkspace);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return string.Empty;
        }

        return ProtectedPathPolicy.NormalizeRelativePath(relative);
    }

    private static string ResolveCanonicalDirectory(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(full))
        {
            return full;
        }

        var linkTarget = Directory.ResolveLinkTarget(full, returnFinalTarget: true);
        return linkTarget is null
            ? full
            : Path.GetFullPath(linkTarget.FullName).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private async Task SyncSpecAndAdrAsync(
        string sourceWorkspaceRoot,
        string worktreePath,
        WorkItemContext context,
        CancellationToken cancellationToken)
    {
        var sourceGuard = new SafePathGuard(sourceWorkspaceRoot);
        var worktreeGuard = new SafePathGuard(worktreePath);
        var candidatePaths = new[] { context.SpecPath, context.AdrPath }
            .Select(static p => ProtectedPathPolicy.NormalizeRelativePath(p ?? string.Empty))
            .Where(static p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var copiedPaths = new List<string>(candidatePaths.Length);
        foreach (var relativePath in candidatePaths)
        {
            if (await CopyFileIfMissingOrDifferentAsync(sourceGuard, worktreeGuard, relativePath, cancellationToken)
                .ConfigureAwait(false))
            {
                copiedPaths.Add(relativePath);
            }
        }

        if (copiedPaths.Count == 0)
        {
            return;
        }

        var stageArgs = new List<string>(copiedPaths.Count + 2) { "add", "--" };
        stageArgs.AddRange(copiedPaths);

        var stageResult = await _git.RunAsync(worktreePath, stageArgs, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        EnsureGitSucceeded(stageResult, "Failed to stage synced Spec/ADR files inside isolated worktree.");

        var diffCached = await _git.RunAsync(
            worktreePath,
            ["diff", "--cached", "--quiet"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (diffCached.ExitCode != 0)
        {
            await CommitWithIdentityFallbackAsync(
                worktreePath,
                $"examen({context.Id}): sync approved spec and ADR",
                cancellationToken,
                copiedPaths).ConfigureAwait(false);
        }
    }

    private static async Task<bool> CopyFileIfMissingOrDifferentAsync(
        SafePathGuard sourceGuard,
        SafePathGuard worktreeGuard,
        string relativePath,
        CancellationToken cancellationToken)
    {
        var sourceFile = sourceGuard.ResolvePath(relativePath);
        if (!File.Exists(sourceFile))
        {
            return false;
        }

        var targetFile = worktreeGuard.ResolvePath(relativePath);
        var sourceBytes = await File.ReadAllBytesAsync(sourceFile, cancellationToken).ConfigureAwait(false);

        if (File.Exists(targetFile))
        {
            var targetBytes = await File.ReadAllBytesAsync(targetFile, cancellationToken).ConfigureAwait(false);
            if (sourceBytes.AsSpan().SequenceEqual(targetBytes))
            {
                return false;
            }
        }

        var parentDir = Path.GetDirectoryName(targetFile);
        if (!string.IsNullOrEmpty(parentDir))
        {
            _ = worktreeGuard.ResolveDirectory(parentDir);
            Directory.CreateDirectory(parentDir);
        }

        await File.WriteAllBytesAsync(targetFile, sourceBytes, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task CommitAllChangesIfDirtyAsync(
        string worktreePath,
        string commitMessage,
        CancellationToken cancellationToken)
    {
        var changed = await GetPorcelainPathsAsync(worktreePath, cancellationToken).ConfigureAwait(false);
        if (changed.Count == 0)
        {
            return;
        }

        var addResult = await _git.RunAsync(worktreePath, ["add", "-A"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        EnsureGitSucceeded(addResult, $"Failed to stage worktree changes in '{worktreePath}'.");

        var diffCached = await _git.RunAsync(
            worktreePath,
            ["diff", "--cached", "--quiet"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (diffCached.ExitCode != 0)
        {
            await CommitWithIdentityFallbackAsync(worktreePath, commitMessage, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task CommitWithIdentityFallbackAsync(
        string worktreePath,
        string commitMessage,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? pathSpecs = null)
    {
        var args = new List<string>(8);

        var hasUserName = await HasGitConfigValueAsync(worktreePath, "user.name", cancellationToken)
            .ConfigureAwait(false);
        if (!hasUserName)
        {
            args.Add("-c");
            args.Add($"user.name={FallbackGitUserName}");
        }

        var hasUserEmail = await HasGitConfigValueAsync(worktreePath, "user.email", cancellationToken)
            .ConfigureAwait(false);
        if (!hasUserEmail)
        {
            args.Add("-c");
            args.Add($"user.email={FallbackGitUserEmail}");
        }

        args.Add("commit");
        args.Add("-m");
        args.Add(commitMessage);

        if (pathSpecs is { Count: > 0 })
        {
            args.Add("--");
            args.AddRange(pathSpecs);
        }

        var commitResult = await _git.RunAsync(worktreePath, args, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        EnsureGitSucceeded(commitResult, $"Failed to commit changes in worktree '{worktreePath}'.");
    }

    private async Task<bool> HasGitConfigValueAsync(
        string workingDirectory,
        string key,
        CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(
            workingDirectory,
            ["config", "--get", key],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.Succeeded && !string.IsNullOrWhiteSpace(result.Stdout);
    }

    private async Task<IReadOnlyList<string>> GetPorcelainPathsAsync(
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(
            workingDirectory,
            ["-c", "core.quotepath=false", "status", "--porcelain", "--untracked-files=all"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        EnsureGitSucceeded(result, $"Failed to inspect git status in '{workingDirectory}'.");
        return GitPorcelainParser.ParsePaths(result.Stdout);
    }

    private async Task<bool> IsValidGitWorktreeAsync(string worktreePath, CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(
            worktreePath,
            ["rev-parse", "--is-inside-work-tree"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.Succeeded
            && string.Equals(result.Stdout.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> BranchExistsAsync(
        string repoRoot,
        string branchName,
        CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(
            repoRoot,
            ["show-ref", "--verify", "--quiet", $"refs/heads/{branchName}"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.Succeeded;
    }

    private async Task<string?> TryResolveRefCommitAsync(
        string repoRoot,
        string refName,
        CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(
            repoRoot,
            ["rev-parse", "--verify", refName],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.Succeeded && !string.IsNullOrWhiteSpace(result.Stdout)
            ? result.Stdout.Trim()
            : null;
    }

    private async Task RemoveWorktreeAsync(
        string sourceRepoRoot,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        var removeResult = await _git.RunAsync(
            sourceRepoRoot,
            ["worktree", "remove", "--force", worktreePath],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        EnsureGitSucceeded(removeResult, $"Failed to remove git worktree '{worktreePath}'.");
        await RunBestEffortAsync(sourceRepoRoot, ["worktree", "prune"], cancellationToken).ConfigureAwait(false);
    }

    private async Task RunBestEffortAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(workingDirectory))
        {
            return;
        }

        _ = await _git.RunAsync(workingDirectory, arguments, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private static void EnsureGitSucceeded(GitCommandResult result, string contextMessage)
    {
        if (result.Succeeded)
        {
            return;
        }

        var detail = result.TimedOut
            ? "Git command timed out."
            : FirstNonEmpty(result.Stderr, result.Stdout, $"exit code {result.ExitCode}");

        throw new WorkspaceIsolationException($"{contextMessage} {detail.Trim()}");
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    internal static string SanitizeWorkItemId(string id)
    {
        var builder = new StringBuilder(id.Length);
        foreach (var ch in id.Trim())
        {
            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'
                ? char.ToLowerInvariant(ch)
                : '-');
        }

        var sanitized = builder.ToString().Trim('-');
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            throw new WorkspaceIsolationException($"Work item ID '{id}' cannot be sanitized into a valid worktree/branch identifier.");
        }

        return sanitized;
    }
}
