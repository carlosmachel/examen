using System.Globalization;
using System.Text;
using Factory.Core.Domain;
using Factory.Infrastructure.Security;

namespace Factory.Infrastructure.Git;

internal static class GitWorktreeDiffHelper
{
    private const int MaxUntrackedFileDiffBytes = 64 * 1024;
    private const string EmptyDiffMessage = "No changes relative to base commit.";

    public static async Task<string> GetDiffAsync(
        GitProcessRunner git,
        WorkspaceIsolationInfo isolation,
        bool statOnly,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(isolation);

        if (isolation.IsActive && Directory.Exists(isolation.WorktreePath))
        {
            return await GetActiveWorktreeDiffAsync(git, isolation, statOnly, cancellationToken)
                .ConfigureAwait(false);
        }

        return await GetCommittedBranchDiffAsync(git, isolation, statOnly, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<string> GetActiveWorktreeDiffAsync(
        GitProcessRunner git,
        WorkspaceIsolationInfo isolation,
        bool statOnly,
        CancellationToken cancellationToken)
    {
        string[] diffArgs = statOnly
            ? ["diff", "--stat", isolation.BaseCommitSha]
            : ["diff", isolation.BaseCommitSha];

        var diffResult = await git.RunAsync(isolation.WorktreePath, diffArgs, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        EnsureSucceeded(diffResult, $"Failed to compute git diff in worktree '{isolation.WorktreePath}'.");

        var statusResult = await git.RunAsync(
            isolation.WorktreePath,
            ["-c", "core.quotepath=false", "status", "--porcelain", "--untracked-files=all"],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        EnsureSucceeded(statusResult, $"Failed to inspect untracked files in worktree '{isolation.WorktreePath}'.");

        var untrackedPaths = GitPorcelainParser.ParseUntrackedPaths(statusResult.Stdout);
        var builder = new StringBuilder();
        var trackedDiff = diffResult.Stdout.TrimEnd('\r', '\n');

        if (!string.IsNullOrWhiteSpace(trackedDiff))
        {
            builder.AppendLine(trackedDiff);
        }

        if (untrackedPaths.Count > 0)
        {
            await AppendUntrackedFilesAsync(builder, isolation.WorktreePath, untrackedPaths, statOnly, cancellationToken)
                .ConfigureAwait(false);
        }

        var output = builder.ToString().TrimEnd('\r', '\n');
        return string.IsNullOrWhiteSpace(output) ? EmptyDiffMessage : output;
    }

    private static async Task<string> GetCommittedBranchDiffAsync(
        GitProcessRunner git,
        WorkspaceIsolationInfo isolation,
        bool statOnly,
        CancellationToken cancellationToken)
    {
        var targetRef = string.IsNullOrWhiteSpace(isolation.AcceptedCommitSha)
            ? isolation.BranchName
            : isolation.AcceptedCommitSha;

        var range = $"{isolation.BaseCommitSha}..{targetRef}";
        string[] diffArgs = statOnly
            ? ["diff", "--stat", range]
            : ["diff", range];

        var diffResult = await git.RunAsync(isolation.SourceRepositoryRoot, diffArgs, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        EnsureSucceeded(diffResult, $"Failed to compute git diff for range '{range}'.");

        var output = diffResult.Stdout.TrimEnd('\r', '\n');
        return string.IsNullOrWhiteSpace(output) ? EmptyDiffMessage : output;
    }

    private static async Task AppendUntrackedFilesAsync(
        StringBuilder builder,
        string worktreePath,
        IReadOnlyList<string> untrackedPaths,
        bool statOnly,
        CancellationToken cancellationToken)
    {
        if (builder.Length > 0)
        {
            builder.AppendLine();
        }

        var guard = new SafePathGuard(worktreePath);
        if (statOnly)
        {
            builder.AppendLine("Untracked new files:");
            foreach (var relativePath in untrackedPaths)
            {
                var lineCount = await CountFileLinesAsync(guard, relativePath, cancellationToken).ConfigureAwait(false);
                builder.AppendLine(CultureInfo.InvariantCulture, $" {relativePath} | {lineCount} line(s)");
            }

            return;
        }

        foreach (var relativePath in untrackedPaths)
        {
            await AppendSingleUntrackedFileBlockAsync(builder, guard, relativePath, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task<int> CountFileLinesAsync(
        SafePathGuard guard,
        string relativePath,
        CancellationToken cancellationToken)
    {
        if (!TryResolveExistingFile(guard, relativePath, out var fullPath))
        {
            return 0;
        }

        var lines = 0;
        using var reader = new StreamReader(fullPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is not null)
        {
            lines++;
        }

        return lines;
    }

    private static async Task AppendSingleUntrackedFileBlockAsync(
        StringBuilder builder,
        SafePathGuard guard,
        string relativePath,
        CancellationToken cancellationToken)
    {
        builder.AppendLine(CultureInfo.InvariantCulture, $"=== New file (untracked): {relativePath} ===");
        if (!TryResolveExistingFile(guard, relativePath, out var fullPath))
        {
            builder.AppendLine("(file unavailable)");
            return;
        }

        var (content, truncated) = await ReadBoundedTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(content))
        {
            builder.AppendLine(content.TrimEnd('\r', '\n'));
        }

        if (truncated)
        {
            builder.AppendLine(
                CultureInfo.InvariantCulture,
                $"... [truncated at {MaxUntrackedFileDiffBytes} bytes]");
        }
    }

    private static async Task<(string Content, bool Truncated)> ReadBoundedTextAsync(
        string fullPath,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxUntrackedFileDiffBytes + 1];
        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);

        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var bytesRead = await stream
                .ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken)
                .ConfigureAwait(false);
            if (bytesRead == 0)
            {
                break;
            }

            totalRead += bytesRead;
        }

        var truncated = totalRead > MaxUntrackedFileDiffBytes;
        var lengthToDecode = truncated ? MaxUntrackedFileDiffBytes : totalRead;
        var text = Encoding.UTF8.GetString(buffer, 0, lengthToDecode);
        return (text, truncated);
    }

    private static bool TryResolveExistingFile(SafePathGuard guard, string relativePath, out string fullPath)
    {
        try
        {
            fullPath = guard.ResolvePath(relativePath);
            return File.Exists(fullPath);
        }
        catch (WorkspacePathViolationException)
        {
            fullPath = string.Empty;
            return false;
        }
    }

    private static void EnsureSucceeded(GitCommandResult result, string contextMessage)
    {
        if (result.Succeeded)
        {
            return;
        }

        string detail;
        if (result.TimedOut)
        {
            detail = "Git command timed out.";
        }
        else if (!string.IsNullOrWhiteSpace(result.Stderr))
        {
            detail = result.Stderr;
        }
        else
        {
            detail = result.Stdout;
        }

        throw new WorkspaceIsolationException($"{contextMessage} {detail.Trim()}");
    }
}
