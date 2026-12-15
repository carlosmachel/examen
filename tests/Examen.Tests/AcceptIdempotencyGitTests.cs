using System.Diagnostics;
using Examen.Core.Domain;
using Examen.Infrastructure.Git;
using Examen.Infrastructure.Persistence;
using Examen.Orchestrator.Application;

namespace Examen.Tests;

/// <summary>
/// ADR-018 Decision 3 (idempotent Git x FSM accept) against a real temporary Git repository: accept validates before
/// any Git mutation and resumes cleanly after a crash between finalize, merge and the terminal save.
/// </summary>
public sealed class AcceptIdempotencyGitTests : IDisposable
{
    private const string FeatureFile = "feature.txt";

    private readonly string _tempRoot;
    private readonly string _repoRoot;
    private readonly string _stateDir;
    private readonly GitWorktreeManager _git = new();
    private readonly JsonFileWorkItemStore _store;

    public AcceptIdempotencyGitTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-adr018-git-{Guid.NewGuid():N}");
        _repoRoot = Path.Combine(_tempRoot, "repo");
        _stateDir = Path.Combine(_tempRoot, "state");
        Directory.CreateDirectory(_repoRoot);
        Directory.CreateDirectory(_stateDir);
        _store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));

        RunGit(_repoRoot, "init", "-b", "main");
        File.WriteAllText(Path.Combine(_repoRoot, "README.md"), "# sample");
        RunGit(_repoRoot, "add", "README.md");
        RunGit(_repoRoot, "-c", "user.name=Test", "-c", "user.email=test@local", "commit", "-m", "initial");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp test directories.
        }
    }

    [Fact]
    public async Task InvalidState_FailsBeforeAnyWorktreeMutation()
    {
        var item = await CreateItemWithWorktreeAsync("wi-early", awaitingAcceptance: false);
        var worktree = item.WorkspaceIsolation!.WorktreePath;
        var baseSha = Head(_repoRoot);

        await Assert.ThrowsAsync<InvalidStateTransitionException>(() =>
            new ExamenWorkItemApplicationService(_git).AcceptAsync(_stateDir, "wi-early", mergeBranch: true, "carlos"));

        Assert.True(Directory.Exists(worktree));
        Assert.Contains(FeatureFile, RunGit(worktree, "status", "--porcelain"));
        Assert.Equal(baseSha, RunGit(_repoRoot, "rev-parse", "refs/heads/examen/wi-early").Trim());
        Assert.Equal(baseSha, Head(_repoRoot));
        Assert.True((await _store.LoadAsync("wi-early"))!.WorkspaceIsolation!.IsActive);
    }

    [Fact]
    public async Task CrashAfterFinalize_RetryMergesAndAccepts()
    {
        var item = await CreateItemWithWorktreeAsync("wi-final", awaitingAcceptance: true);
        await SimulateFinalizeCheckpointAsync(item);
        Assert.False(Directory.Exists(item.WorkspaceIsolation!.WorktreePath));

        var outcome = await new ExamenWorkItemApplicationService(_git).AcceptAsync(_stateDir, "wi-final", mergeBranch: true, "carlos");

        Assert.Equal(WorkItemState.Accepted, outcome.WorkItem.State);
        Assert.True(outcome.MergedIntoSource);
        var persisted = (await _store.LoadAsync("wi-final"))!;
        Assert.Equal(WorkItemState.Accepted, persisted.State);
        Assert.True(persisted.WorkspaceIsolation!.MergedIntoSource);
        Assert.Equal("feature", RunGit(_repoRoot, "show", $"HEAD:{FeatureFile}").Trim());
    }

    [Fact]
    public async Task CrashAfterMerge_RetryDetectsAncestry_WithoutRemerging()
    {
        var item = await CreateItemWithWorktreeAsync("wi-merged", awaitingAcceptance: true);
        await SimulateFinalizeCheckpointAsync(item);
        await _git.MergeAcceptedBranchAsync(item.WorkspaceIsolation!);
        var headAfterMerge = Head(_repoRoot);
        var commitCount = RunGit(_repoRoot, "rev-list", "--count", "HEAD").Trim();
        Assert.Equal(WorkItemState.AwaitingAcceptance, (await _store.LoadAsync("wi-merged"))!.State);

        var outcome = await new ExamenWorkItemApplicationService(_git).AcceptAsync(_stateDir, "wi-merged", mergeBranch: true, "carlos");

        Assert.Equal(WorkItemState.Accepted, outcome.WorkItem.State);
        Assert.True(outcome.MergedIntoSource);
        Assert.Equal(headAfterMerge, Head(_repoRoot));
        Assert.Equal(commitCount, RunGit(_repoRoot, "rev-list", "--count", "HEAD").Trim());
        Assert.True((await _store.LoadAsync("wi-merged"))!.WorkspaceIsolation!.MergedIntoSource);
    }

    // The ancestry check uses the accepted commit: even with the branch gone, an already merged commit is a no-op
    // instead of a failing 'git merge <missing branch>'.
    [Fact]
    public async Task MergeAcceptedBranch_IsNoOpWhenAcceptedCommitIsAlreadyAncestor()
    {
        var item = await CreateItemWithWorktreeAsync("wi-noop", awaitingAcceptance: true);
        await SimulateFinalizeCheckpointAsync(item);
        await _git.MergeAcceptedBranchAsync(item.WorkspaceIsolation!);
        var headAfterMerge = Head(_repoRoot);
        RunGit(_repoRoot, "branch", "-D", "examen/wi-noop");

        await _git.MergeAcceptedBranchAsync(item.WorkspaceIsolation!);

        Assert.Equal(headAfterMerge, Head(_repoRoot));
    }

    private async Task<WorkItemContext> CreateItemWithWorktreeAsync(string id, bool awaitingAcceptance)
    {
        var item = WorkItemContext.Create(id, $"ADR-018 git item {id}");
        item.SubmitForSpecApproval("docs/spec.md", "docs/adr.md");
        item.ApproveSpec();
        if (awaitingAcceptance)
        {
            item.BeginVerification();
            item.RecordVerificationSuccess(new AcceptanceEvidence(true, true, "1 file changed", "build and tests passed", DateTimeOffset.UnixEpoch));
        }

        var isolation = await _git.PrepareAsync(_repoRoot, Path.Combine(_stateDir, "worktrees"), item);
        item.AttachWorkspaceIsolation(isolation);
        await File.WriteAllTextAsync(Path.Combine(isolation.WorktreePath, FeatureFile), "feature");
        await _store.SaveAsync(item);
        return item;
    }

    // What AcceptAsync Step 1 leaves on disk when the process dies right after its checkpoint save.
    private async Task SimulateFinalizeCheckpointAsync(WorkItemContext item)
    {
        var finalized = await _git.FinalizeAcceptedAsync(item.WorkspaceIsolation!, $"examen({item.Id}): {item.Title}");
        item.MarkWorkspaceIsolationFinalized(finalized.AcceptedCommitSha);
        await _store.SaveAsync(item);
    }

    private static string Head(string repo) => RunGit(repo, "rev-parse", "HEAD").Trim();

    private static string RunGit(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start git.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed (exit {process.ExitCode}): {stderr}");
        }

        return stdout;
    }
}
