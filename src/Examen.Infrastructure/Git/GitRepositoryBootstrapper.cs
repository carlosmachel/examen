using Examen.Core.Domain;

namespace Examen.Infrastructure.Git;

public sealed record GitBootstrapState(bool HasGitMarker, bool HasHeadCommit);

public sealed class GitRepositoryBootstrapper
{
    private const string FallbackGitUserName = "Examen";
    private const string FallbackGitUserEmail = "examen@local";

    private readonly GitProcessRunner _git;

    public GitRepositoryBootstrapper(TimeSpan? commandTimeout = null)
    {
        _git = new GitProcessRunner(commandTimeout);
    }

    public async Task<GitBootstrapState> InspectAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        var fullRoot = Path.GetFullPath(workspaceRoot);
        var gitMarker = Path.Combine(fullRoot, ".git");
        var hasGitMarker = Directory.Exists(gitMarker) || File.Exists(gitMarker);
        var hasHeadCommit = hasGitMarker && await HasHeadCommitAsync(fullRoot, cancellationToken).ConfigureAwait(false);

        return new GitBootstrapState(hasGitMarker, hasHeadCommit);
    }

    public async Task InitializeRepositoryAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var fullRoot = Path.GetFullPath(workspaceRoot);

        var initMainResult = await _git.RunAsync(fullRoot, ["init", "-b", "main"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (initMainResult.Succeeded)
        {
            return;
        }

        var fallbackResult = await _git.RunAsync(fullRoot, ["init"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (fallbackResult.Succeeded)
        {
            return;
        }

        var detail = string.IsNullOrWhiteSpace(fallbackResult.Stderr)
            ? fallbackResult.Stdout
            : fallbackResult.Stderr;
        throw new WorkspaceIsolationException($"Failed to initialize Git repository in '{fullRoot}': {detail.Trim()}");
    }

    public async Task<bool> HasHeadCommitAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var fullRoot = Path.GetFullPath(workspaceRoot);

        var result = await _git.RunAsync(
            fullRoot,
            ["rev-parse", "--verify", "HEAD"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.Succeeded;
    }

    public async Task<bool> StageAndCommitBootstrapFilesAsync(
        string workspaceRoot,
        IReadOnlyList<string> relativeFiles,
        string commitMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(relativeFiles);
        ArgumentException.ThrowIfNullOrWhiteSpace(commitMessage);

        if (relativeFiles.Count == 0)
        {
            return false;
        }

        var fullRoot = Path.GetFullPath(workspaceRoot);
        var addArgs = new List<string>(2 + relativeFiles.Count) { "add", "--" };
        addArgs.AddRange(relativeFiles);

        var addResult = await _git.RunAsync(fullRoot, addArgs, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!addResult.Succeeded)
        {
            throw new WorkspaceIsolationException(
                $"Failed to stage Examen bootstrap files in '{fullRoot}': {addResult.Stderr.Trim()}");
        }

        var diffCached = await _git.RunAsync(
            fullRoot,
            ["diff", "--cached", "--quiet"],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (diffCached.ExitCode == 0)
        {
            return false;
        }

        var commitArgs = await BuildCommitArgsAsync(
            fullRoot,
            relativeFiles,
            commitMessage,
            cancellationToken).ConfigureAwait(false);
        var commitResult = await _git.RunAsync(fullRoot, commitArgs, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!commitResult.Succeeded)
        {
            var detail = string.IsNullOrWhiteSpace(commitResult.Stderr)
                ? commitResult.Stdout
                : commitResult.Stderr;
            throw new WorkspaceIsolationException(
                $"Failed to create Examen bootstrap commit in '{fullRoot}': {detail.Trim()}");
        }

        return true;
    }

    private async Task<List<string>> BuildCommitArgsAsync(
        string workspaceRoot,
        IReadOnlyList<string> relativeFiles,
        string commitMessage,
        CancellationToken cancellationToken)
    {
        var args = new List<string>(8);

        if (!await HasGitConfigValueAsync(workspaceRoot, "user.name", cancellationToken).ConfigureAwait(false))
        {
            args.Add("-c");
            args.Add($"user.name={FallbackGitUserName}");
        }

        if (!await HasGitConfigValueAsync(workspaceRoot, "user.email", cancellationToken).ConfigureAwait(false))
        {
            args.Add("-c");
            args.Add($"user.email={FallbackGitUserEmail}");
        }

        args.Add("commit");
        args.Add("--only");
        args.Add("-m");
        args.Add(commitMessage);
        args.Add("--");
        args.AddRange(relativeFiles);
        return args;
    }

    private async Task<bool> HasGitConfigValueAsync(
        string workspaceRoot,
        string key,
        CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(
            workspaceRoot,
            ["config", "--get", key],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.Succeeded && !string.IsNullOrWhiteSpace(result.Stdout);
    }
}
