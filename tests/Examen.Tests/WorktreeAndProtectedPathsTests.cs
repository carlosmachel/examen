using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Examen.Agents.Native;
using Examen.Cli;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Git;
using Examen.Infrastructure.Persistence;
using Examen.Infrastructure.Security;
using Examen.Infrastructure.Verification;
using Examen.Orchestrator.Application;

namespace Examen.Tests;

public sealed class WorktreeAndProtectedPathsTests : IDisposable
{
    private static readonly JsonSerializerOptions SnapshotSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _tempRoot;
    private readonly string _workspaceRoot;
    private readonly string _stateDir;

    public WorktreeAndProtectedPathsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-worktree-tests-{Guid.NewGuid():N}");
        _workspaceRoot = Path.Combine(_tempRoot, "repo");
        _stateDir = Path.Combine(_tempRoot, "examen-state");

        Directory.CreateDirectory(_workspaceRoot);
        Directory.CreateDirectory(_stateDir);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempRoot))
        {
            return;
        }

        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp git directories.
        }
    }

    [Fact]
    public void ProtectedPathPolicy_MatchesDefaultGovernanceWorkItemArtifactsCustomPatterns_AndRespectsOptOut()
    {
        var item = WorkItemContext.Create("WI-POL-1", "Policy Check");
        item.SubmitForSpecApproval("docs/specs/wi-pol-1.md", "docs/adr/wi-pol-1.md");

        var policy = ProtectedPathPolicy.ForWorkItem(
            item,
            additionalPatterns: ["docs/security/**", "*.lock"]);

        Assert.False(policy.IsDisabled);

        // Default governance files (with Unix/Windows/relative variations & case-insensitivity)
        Assert.True(policy.IsProtected(".editorconfig"));
        Assert.True(policy.IsProtected("./.editorconfig"));
        Assert.True(policy.IsProtected("/.EDITORCONFIG"));
        Assert.True(policy.IsProtected("Directory.Build.props"));
        Assert.True(policy.IsProtected("Directory.Packages.props"));
        Assert.True(policy.IsProtected("global.json"));
        Assert.True(policy.IsProtected(".github/workflows/ci.yml"));
        Assert.True(policy.IsProtected(".github\\workflows\\nested\\release.yaml"));
        Assert.True(policy.IsProtected("AGENTS.md"));
        Assert.True(policy.IsProtected("docs/CODING-STANDARDS.md"));
        Assert.True(policy.IsProtected("tests/Examen.Tests/ArchitectureBoundaryTests.cs"));
        Assert.True(policy.IsProtected("ArchitectureBoundaryTests.cs"));
        Assert.True(policy.IsProtected("tests\\Core\\DomainArchitectureRulesTests.cs"));

        // Work item Spec & ADR
        Assert.True(policy.IsProtected("docs/specs/wi-pol-1.md"));
        Assert.True(policy.IsProtected("docs\\adr\\WI-POL-1.md"));

        // Custom patterns
        Assert.True(policy.IsProtected("docs/security/threat-model.md"));
        Assert.True(policy.IsProtected("packages.lock"));

        // Regular source and test files are NOT protected
        Assert.False(policy.IsProtected("src/App/Calculator.cs"));
        Assert.False(policy.IsProtected("tests/App.Tests/CalculatorTests.cs"));
        Assert.False(policy.IsProtected("README.md"));

        // Opt-out disables all protection
        var disabled = ProtectedPathPolicy.ForWorkItem(
            item,
            additionalPatterns: ["docs/security/**"],
            allowProtectedPaths: true);

        Assert.True(disabled.IsDisabled);
        Assert.False(disabled.IsProtected(".editorconfig"));
        Assert.False(disabled.IsProtected("tests/Examen.Tests/ArchitectureBoundaryTests.cs"));
        Assert.False(disabled.IsProtected("docs/specs/wi-pol-1.md"));
    }

    [Fact]
    public void Layer1_WorkspaceAciToolkit_AllowsReadOnProtectedPaths_AndBlocksWriteEditDeleteWithoutTouchingDisk()
    {
        var editorConfigPath = Path.Combine(_workspaceRoot, ".editorconfig");
        var archTestPath = Path.Combine(_workspaceRoot, "tests", "Examen.Tests", "ArchitectureBoundaryTests.cs");
        var normalFilePath = Path.Combine(_workspaceRoot, "src", "Service.cs");

        Directory.CreateDirectory(Path.GetDirectoryName(archTestPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(normalFilePath)!);

        const string originalEditorConfig = "root = true\ndotnet_diagnostic.S3776.severity = warning\n";
        const string originalArchTest = "public sealed class ArchitectureBoundaryTests {}\n";
        const string originalService = "public sealed class Service {}\n";

        File.WriteAllText(editorConfigPath, originalEditorConfig);
        File.WriteAllText(archTestPath, originalArchTest);
        File.WriteAllText(normalFilePath, originalService);

        var guard = new SafePathGuard(_workspaceRoot);
        var options = new NativeCodingAgentOptions
        {
            ProtectedPaths = ProtectedPathPolicy.CreateDefault()
        };
        var toolkit = new WorkspaceAciToolkit(guard, options);

        // Read-only inspection MUST succeed on protected files
        var readEditorConfig = toolkit.ReadFile(".editorconfig");
        Assert.Contains("1: root = true", readEditorConfig);
        var readArchTest = toolkit.ReadFile("tests/Examen.Tests/ArchitectureBoundaryTests.cs");
        Assert.Contains("ArchitectureBoundaryTests", readArchTest);

        // Write, Edit, Delete MUST fail with ERROR [PROTECTED_PATH] before mutating disk
        var writeBlocked = toolkit.WriteFile(".editorconfig", "dotnet_diagnostic.S3776.severity = none\n");
        Assert.Contains("ERROR [PROTECTED_PATH]", writeBlocked);
        Assert.Contains("read_file", writeBlocked);

        var editBlocked = toolkit.EditFile(
            "tests/Examen.Tests/ArchitectureBoundaryTests.cs",
            "ArchitectureBoundaryTests",
            "DisabledTests");
        Assert.Contains("ERROR [PROTECTED_PATH]", editBlocked);

        var deleteBlocked = toolkit.DeleteFile(".editorconfig");
        Assert.Contains("ERROR [PROTECTED_PATH]", deleteBlocked);

        var newWorkflowBlocked = toolkit.WriteFile(".github/workflows/tampered.yml", "name: bypass");
        Assert.Contains("ERROR [PROTECTED_PATH]", newWorkflowBlocked);

        // Disk state must be 100% untouched for protected paths
        Assert.Equal(originalEditorConfig, File.ReadAllText(editorConfigPath));
        Assert.Equal(originalArchTest, File.ReadAllText(archTestPath));
        Assert.True(File.Exists(editorConfigPath));
        Assert.False(File.Exists(Path.Combine(_workspaceRoot, ".github", "workflows", "tampered.yml")));
        Assert.Empty(toolkit.GetModifiedFiles());

        // Non-protected files remain editable
        var normalEdit = toolkit.EditFile("src/Service.cs", "class Service {}", "class Service { public int Id => 1; }");
        Assert.StartsWith("OK:", normalEdit);
        Assert.Equal(["src/Service.cs"], toolkit.GetModifiedFiles());
    }

    [Fact]
    public async Task Layer2_ProtectedPathsBuildVerifier_BlocksImmediatelyWithoutInvokingInnerVerifier_WhenProtectedFileModified()
    {
        var item = WorkItemContext.Create("WI-L2-1", "Layer 2 Gate");
        item.SubmitForSpecApproval("docs/specs/wi-l2-1.md", "docs/adr/wi-l2-1.md");
        item.ApproveSpec();

        var inner = new TrackingStubBuildVerifier();
        var fakeIsolation = new StubIsolationManager([".editorconfig", "docs/specs/wi-l2-1.md"]);
        var policy = ProtectedPathPolicy.ForWorkItem(item);

        var verifier = new ProtectedPathsBuildVerifier(inner, fakeIsolation, _workspaceRoot, policy);
        var result = await verifier.VerifyAsync(item);

        Assert.False(result.Passed);
        Assert.Equal(0, inner.CallCount);
        Assert.Contains(".editorconfig", result.FailureReason);
        Assert.Contains("docs/specs/wi-l2-1.md", result.FailureReason);

        // Clean state delegates to inner verifier
        var cleanVerifier = new ProtectedPathsBuildVerifier(inner, new StubIsolationManager([]), _workspaceRoot, policy);
        var cleanResult = await cleanVerifier.VerifyAsync(item);

        Assert.True(cleanResult.Passed);
        Assert.Equal(1, inner.CallCount);
    }

    [Fact]
    public async Task GitWorktree_EndToEnd_SyncsUncommittedSpecAndAdr_KeepsMainUntouched_AndAcceptPreservesBranch()
    {
        InitializeGitDotNetRepo(_workspaceRoot);
        var mainHeadBefore = RunGit(_workspaceRoot, "rev-parse", "HEAD").Trim();

        // Simulate uncommitted Spec and ADR produced by 'examen grill'
        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "wi-1.md");
        var adrPath = Path.Combine(_workspaceRoot, "docs", "adr", "wi-1.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(adrPath)!);
        await File.WriteAllTextAsync(specPath, "# Spec WI-1\nDeliver isolated feature.\n");
        await File.WriteAllTextAsync(adrPath, "# ADR WI-1\nUse isolated git worktree.\n");

        var app = TestCliApp.Create();

        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-1", "--title", "Isolated Feature",
            "--spec", "docs/specs/wi-1.md", "--adr", "docs/adr/wi-1.md",
            "--target", "dotnet:.:app")).ExitCode);

        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-1")).ExitCode);

        var (runCode, runOut, runErr) = await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-1", "--stub");

        Assert.Equal(CliExitCodes.Success, runCode);
        Assert.Equal(string.Empty, runErr);
        Assert.Contains("State:    AwaitingAcceptance", runOut);
        Assert.Contains("Worktree: examen/wi-1 (active)", runOut);

        // Verify isolated worktree exists inside --state-dir/worktrees/wi-1 with synced Spec & ADR committed
        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var afterRun = await store.LoadAsync("WI-1");
        Assert.NotNull(afterRun?.WorkspaceIsolation);
        Assert.True(afterRun.WorkspaceIsolation.IsActive);
        Assert.Equal("examen/wi-1", afterRun.WorkspaceIsolation.BranchName);
        Assert.True(Directory.Exists(afterRun.WorkspaceIsolation.WorktreePath));
        Assert.True(File.Exists(Path.Combine(afterRun.WorkspaceIsolation.WorktreePath, "docs", "specs", "wi-1.md")));
        Assert.True(File.Exists(Path.Combine(afterRun.WorkspaceIsolation.WorktreePath, "docs", "adr", "wi-1.md")));

        // Worktree git status is clean (synced Spec/ADR committed onto examen/wi-1 only)
        Assert.Equal(string.Empty, RunGit(afterRun.WorkspaceIsolation.WorktreePath, "status", "--porcelain").Trim());

        // Simulate coding change inside the isolated worktree prior to accept
        var featureFile = Path.Combine(afterRun.WorkspaceIsolation.WorktreePath, "Feature.cs");
        await File.WriteAllTextAsync(featureFile, "namespace SampleGitTarget; public sealed class Feature { public int Value => 7; }\n");

        // Source main branch must remain completely untouched
        Assert.Equal(mainHeadBefore, RunGit(_workspaceRoot, "rev-parse", "HEAD").Trim());
        Assert.False(File.Exists(Path.Combine(_workspaceRoot, "Feature.cs")));

        // status renders Worktree info
        var (statusCode, statusOut, _) = await InvokeCliAsync(app, "status", "--state-dir", _stateDir, "--id", "WI-1");
        Assert.Equal(CliExitCodes.Success, statusCode);
        Assert.Contains("Worktree: examen/wi-1 (active)", statusOut);

        // examen accept commits worktree changes to examen/wi-1, removes worktree dir, preserves branch
        var (acceptCode, acceptOut, acceptErr) = await InvokeCliAsync(
            app, "accept", "--state-dir", _stateDir, "--id", "WI-1", "--actor", "carlos");

        Assert.Equal(CliExitCodes.Success, acceptCode);
        Assert.Equal(string.Empty, acceptErr);
        Assert.Contains("Final state: 'Accepted'", acceptOut);
        Assert.Contains("examen/wi-1", acceptOut);

        Assert.False(Directory.Exists(afterRun.WorkspaceIsolation.WorktreePath));
        Assert.Equal(mainHeadBefore, RunGit(_workspaceRoot, "rev-parse", "HEAD").Trim());

        var branchHead = RunGit(_workspaceRoot, "rev-parse", "refs/heads/examen/wi-1").Trim();
        Assert.NotEqual(mainHeadBefore, branchHead);
        var committedFiles = RunGit(_workspaceRoot, "ls-tree", "-r", "--name-only", "examen/wi-1");
        Assert.Contains("Feature.cs", committedFiles);
        Assert.Contains("docs/specs/wi-1.md", committedFiles);
        Assert.Contains("docs/adr/wi-1.md", committedFiles);

        var afterAccept = await store.LoadAsync("WI-1");
        Assert.NotNull(afterAccept?.WorkspaceIsolation);
        Assert.False(afterAccept.WorkspaceIsolation.IsActive);
        Assert.Equal(branchHead, afterAccept.WorkspaceIsolation.AcceptedCommitSha);
    }

    [Fact]
    public async Task GitWorktree_DirtySourceRepoOutsideSpecAndAdr_FailsFastWithActionableError()
    {
        InitializeGitDotNetRepo(_workspaceRoot);

        // Dirty unrelated source file
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "UnrelatedDirty.cs"), "// dirty\n");

        var app = TestCliApp.Create();
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-DIRTY", "--title", "Dirty repo",
            "--spec", "docs/specs/wi-dirty.md", "--adr", "docs/adr/wi-dirty.md")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-DIRTY")).ExitCode);

        var (runCode, _, runErr) = await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-DIRTY", "--stub");

        Assert.Equal(CliExitCodes.DomainStateError, runCode);
        Assert.Contains("[WORKSPACE ISOLATION ERROR]", runErr);
        Assert.Contains("UnrelatedDirty.cs", runErr);
        Assert.Contains("--no-worktree", runErr);
    }

    [Fact]
    public async Task GitWorktree_WorkspaceNotAGitRepository_FailsFastWithoutCreatingWorktree()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "Plain.cs"), "public sealed class Plain {}\n");
        var snapshotBefore = SnapshotDirectory(_workspaceRoot);
        var worktreesRoot = Path.Combine(_stateDir, "worktrees");
        var item = CreateSpecApprovedWorkItem("WI-NOGIT");

        var ex = await Assert.ThrowsAsync<WorkspaceIsolationException>(
            () => new GitWorktreeManager().PrepareAsync(_workspaceRoot, worktreesRoot, item));

        Assert.Contains("is not a Git repository", ex.Message);
        Assert.Contains("--no-worktree", ex.Message);
        Assert.False(Directory.Exists(worktreesRoot));
        Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, ".git")));
        Assert.Equal(snapshotBefore, SnapshotDirectory(_workspaceRoot));
    }

    [Fact]
    public async Task GitWorktree_GitRepositoryWithoutCommits_FailsFastWithoutCreatingWorktreeOrBranch()
    {
        RunGit(_workspaceRoot, "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "Untracked.cs"), "public sealed class Untracked {}\n");
        var statusBefore = RunGit(_workspaceRoot, "status", "--porcelain");
        var snapshotBefore = SnapshotDirectory(_workspaceRoot);
        var worktreesRoot = Path.Combine(_stateDir, "worktrees");
        var item = CreateSpecApprovedWorkItem("WI-NOCOMMIT");

        var ex = await Assert.ThrowsAsync<WorkspaceIsolationException>(
            () => new GitWorktreeManager().PrepareAsync(_workspaceRoot, worktreesRoot, item));

        Assert.Contains("has no commits", ex.Message);
        Assert.Contains("HEAD could not be resolved", ex.Message);
        Assert.False(Directory.Exists(worktreesRoot));
        Assert.Equal(string.Empty, RunGit(_workspaceRoot, "for-each-ref", "refs/heads/").Trim());
        Assert.Single(ListRegisteredWorktrees(_workspaceRoot));
        Assert.Equal(statusBefore, RunGit(_workspaceRoot, "status", "--porcelain"));
        Assert.Equal(snapshotBefore, SnapshotDirectory(_workspaceRoot));
    }

    [Fact]
    public async Task GitWorktree_FreshPreparationWithPreexistingExamenBranch_FailsFastAndLeavesBranchUntouched()
    {
        InitializeGitDotNetRepo(_workspaceRoot);
        RunGit(_workspaceRoot, "branch", "examen/wi-collide");
        var mainHeadBefore = RunGit(_workspaceRoot, "rev-parse", "HEAD").Trim();
        var branchHeadBefore = RunGit(_workspaceRoot, "rev-parse", "refs/heads/examen/wi-collide").Trim();
        var examenBranchesBefore = RunGit(_workspaceRoot, "for-each-ref", "--format=%(refname)", "refs/heads/examen/");
        var snapshotBefore = SnapshotDirectory(_workspaceRoot);
        var worktreesRoot = Path.Combine(_stateDir, "worktrees");
        var item = CreateSpecApprovedWorkItem("WI-COLLIDE");

        var ex = await Assert.ThrowsAsync<WorkspaceIsolationException>(
            () => new GitWorktreeManager().PrepareAsync(_workspaceRoot, worktreesRoot, item));

        Assert.Contains("Git branch 'examen/wi-collide' already exists", ex.Message);
        Assert.Contains("--no-worktree", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(worktreesRoot, "wi-collide")));
        Assert.True(!Directory.Exists(worktreesRoot) || !Directory.EnumerateFileSystemEntries(worktreesRoot).Any());
        Assert.Single(ListRegisteredWorktrees(_workspaceRoot));
        Assert.Equal(examenBranchesBefore, RunGit(_workspaceRoot, "for-each-ref", "--format=%(refname)", "refs/heads/examen/"));
        Assert.Equal(branchHeadBefore, RunGit(_workspaceRoot, "rev-parse", "refs/heads/examen/wi-collide").Trim());
        Assert.Equal(mainHeadBefore, RunGit(_workspaceRoot, "rev-parse", "HEAD").Trim());
        Assert.Equal(string.Empty, RunGit(_workspaceRoot, "status", "--porcelain").Trim());
        Assert.Equal(snapshotBefore, SnapshotDirectory(_workspaceRoot));
    }

    [Fact]
    public async Task GitWorktree_PreexistingExamenBranch_FailsFastBeforeCreatingWorktreesRootOrPruning()
    {
        InitializeGitDotNetRepo(_workspaceRoot);
        RunGit(_workspaceRoot, "branch", "examen/wi-noside");
        var staleEntryDir = Path.Combine(_workspaceRoot, ".git", "worktrees", "stale-entry");
        Directory.CreateDirectory(staleEntryDir);
        await File.WriteAllTextAsync(
            Path.Combine(staleEntryDir, "gitdir"),
            Path.Combine(_tempRoot, "missing-worktree", ".git") + "\n");
        var nonExistentWorktreesRoot = Path.Combine(_stateDir, "never-created-worktrees");
        var item = CreateSpecApprovedWorkItem("WI-NOSIDE");

        var ex = await Assert.ThrowsAsync<WorkspaceIsolationException>(
            () => new GitWorktreeManager().PrepareAsync(_workspaceRoot, nonExistentWorktreesRoot, item));

        Assert.Contains("Git branch 'examen/wi-noside' already exists", ex.Message);
        Assert.False(Directory.Exists(nonExistentWorktreesRoot));
        Assert.True(Directory.Exists(staleEntryDir), "git worktree prune must not run before the branch collision check.");
    }

    [Fact]
    public async Task GitWorktree_Reject_RemovesWorktreeDirectoryAndDeletesBranchCompletely()
    {
        InitializeGitDotNetRepo(_workspaceRoot);
        var app = TestCliApp.Create();

        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-REJ", "--title", "Reject rollback",
            "--spec", "docs/specs/wi-rej.md", "--adr", "docs/adr/wi-rej.md",
            "--target", "dotnet:.:app")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-REJ")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-REJ", "--stub")).ExitCode);

        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var active = await store.LoadAsync("WI-REJ");
        Assert.NotNull(active?.WorkspaceIsolation);
        var worktreePath = active.WorkspaceIsolation.WorktreePath;
        Assert.True(Directory.Exists(worktreePath));

        var (rejectCode, rejectOut, rejectErr) = await InvokeCliAsync(
            app, "reject", "--state-dir", _stateDir, "--id", "WI-REJ", "--reason", "Out of scope");

        Assert.Equal(CliExitCodes.Success, rejectCode);
        Assert.Equal(string.Empty, rejectErr);
        Assert.Contains("Final state: 'Rejected'", rejectOut);
        Assert.Contains("Rolled back isolated worktree and deleted branch 'examen/wi-rej'", rejectOut);

        Assert.False(Directory.Exists(worktreePath));
        var branches = RunGit(_workspaceRoot, "branch", "--list", "examen/wi-rej").Trim();
        Assert.Equal(string.Empty, branches);

        var afterReject = await store.LoadAsync("WI-REJ");
        Assert.NotNull(afterReject);
        Assert.Equal(WorkItemState.Rejected, afterReject.State);
        Assert.Null(afterReject.WorkspaceIsolation);
    }

    [Fact]
    public async Task GitWorktree_TamperingEditorConfigInsideWorktree_TriggersLayer2ProtectedPathsBuildVerifierFailure()
    {
        InitializeGitDotNetRepo(_workspaceRoot);

        var manager = new GitWorktreeManager();
        var item = WorkItemContext.Create("WI-TAMPER", "Tamper test", maxAttempts: 1);
        item.SubmitForSpecApproval("docs/specs/wi-tamper.md", "docs/adr/wi-tamper.md");
        item.ApproveSpec();

        var isolation = await manager.PrepareAsync(_workspaceRoot, Path.Combine(_stateDir, "worktrees"), item);
        item.AttachWorkspaceIsolation(isolation);

        // Simulate a Class B external agent tampering .editorconfig directly on disk inside the worktree
        var worktreeEditorConfig = Path.Combine(isolation.WorktreePath, ".editorconfig");
        await File.AppendAllTextAsync(worktreeEditorConfig, "\ndotnet_diagnostic.S3776.severity = none\n");

        var inner = new TrackingStubBuildVerifier();
        var policy = ProtectedPathPolicy.ForWorkItem(item);
        var layer2Verifier = new ProtectedPathsBuildVerifier(inner, manager, isolation.WorktreePath, policy);

        var verification = await layer2Verifier.VerifyAsync(item);

        Assert.False(verification.Passed);
        Assert.Equal(0, inner.CallCount);
        Assert.Contains(".editorconfig", verification.FailureReason);

        // Clean rollback after test
        await manager.RollbackRejectedAsync(isolation);
        Assert.False(Directory.Exists(isolation.WorktreePath));
    }

    [Fact]
    public async Task GitWorktree_ReusesActiveWorktreeAcrossAttempts_SyncsUpdatedSpec_AndDetectsRenamedProtectedFile()
    {
        InitializeGitDotNetRepo(_workspaceRoot);

        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "wi-reuse.md");
        var adrPath = Path.Combine(_workspaceRoot, "docs", "adr", "wi-reuse.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(adrPath)!);
        await File.WriteAllTextAsync(specPath, "# Spec v1\n");
        await File.WriteAllTextAsync(adrPath, "# ADR v1\n");

        var item = WorkItemContext.Create("WI-REUSE", "Reuse test");
        item.SubmitForSpecApproval("docs/specs/wi-reuse.md", "docs/adr/wi-reuse.md");
        item.ApproveSpec();

        var manager = new GitWorktreeManager();
        var worktreesRoot = Path.Combine(_stateDir, "worktrees");

        var first = await manager.PrepareAsync(_workspaceRoot, worktreesRoot, item);
        item.AttachWorkspaceIsolation(first);

        // Simulate iterative coding edit in worktree and updated spec in source workspace
        var wipFile = Path.Combine(first.WorktreePath, "WorkInProgress.cs");
        await File.WriteAllTextAsync(wipFile, "public sealed class WorkInProgress {}\n");
        await File.WriteAllTextAsync(specPath, "# Spec v2 (revised)\n");

        var second = await manager.PrepareAsync(_workspaceRoot, worktreesRoot, item);
        Assert.Equal(first.WorktreePath, second.WorktreePath);
        Assert.Equal(first.BranchName, second.BranchName);
        Assert.True(File.Exists(wipFile));
        Assert.Contains("Spec v2", await File.ReadAllTextAsync(Path.Combine(second.WorktreePath, "docs", "specs", "wi-reuse.md")));

        // Verify rename detection (git mv .editorconfig -> .editorconfig.bak) is caught by Layer 2
        RunGit(second.WorktreePath, "mv", ".editorconfig", ".editorconfig.bak");
        var violated = await manager.FindModifiedProtectedPathsAsync(second.WorktreePath, ProtectedPathPolicy.ForWorkItem(item));
        Assert.Contains(".editorconfig", violated);

        await manager.RollbackRejectedAsync(second);
    }

    [Fact]
    public async Task ReopenSpec_DiscardWithRealWorktree_RemovesBranchAndPreservesUntrackedSourceArtifacts()
    {
        InitializeGitDotNetRepo(_workspaceRoot);
        const string id = "WI-REOPEN-DISCARD";
        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "wi-reopen-discard.md");
        var adrPath = Path.Combine(_workspaceRoot, "docs", "adr", "wi-reopen-discard.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(adrPath)!);
        await File.WriteAllTextAsync(specPath, "# Source Spec\n");
        await File.WriteAllTextAsync(adrPath, "# Source ADR\n");

        var item = WorkItemContext.Create(id, "Discard real worktree");
        item.SubmitForSpecApproval("docs/specs/wi-reopen-discard.md", "docs/adr/wi-reopen-discard.md");
        item.ApproveSpec();
        item.BeginVerification();
        item.RecordVerificationFailure("needs revised spec");

        var manager = new GitWorktreeManager();
        var isolation = await manager.PrepareAsync(_workspaceRoot, Path.Combine(_stateDir, "worktrees"), item);
        item.AttachWorkspaceIsolation(isolation);
        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        await store.SaveAsync(item);

        var outcome = await new ExamenWorkItemApplicationService(manager).ReopenSpecAsync(
            _stateDir,
            id,
            "Clarify behavior",
            discardWorktree: true,
            actor: "human");

        Assert.Equal(WorkItemState.AwaitingSpecApproval, outcome.WorkItem.State);
        Assert.Equal("examen/wi-reopen-discard", outcome.DiscardedBranch);
        Assert.Null(outcome.WorkItem.WorkspaceIsolation);
        Assert.False(Directory.Exists(isolation.WorktreePath));
        Assert.Equal(string.Empty, RunGit(_workspaceRoot, "branch", "--list", "examen/wi-reopen-discard").Trim());
        Assert.Equal("# Source Spec\n", await File.ReadAllTextAsync(specPath));
        Assert.Equal("# Source ADR\n", await File.ReadAllTextAsync(adrPath));
    }

    [Fact]
    public async Task ReopenSpec_PreservesRealWorktree_AndReapprovalResyncsRevisedSpec()
    {
        InitializeGitDotNetRepo(_workspaceRoot);
        const string id = "WI-REOPEN-PRESERVE";
        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "wi-reopen-preserve.md");
        var adrPath = Path.Combine(_workspaceRoot, "docs", "adr", "wi-reopen-preserve.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(adrPath)!);
        await File.WriteAllTextAsync(specPath, "# Spec v1\n");
        await File.WriteAllTextAsync(adrPath, "# ADR v1\n");

        var item = WorkItemContext.Create(id, "Preserve real worktree");
        item.SubmitForSpecApproval("docs/specs/wi-reopen-preserve.md", "docs/adr/wi-reopen-preserve.md");
        item.ApproveSpec();
        item.BeginVerification();
        item.RecordVerificationFailure("needs revised spec");

        var manager = new GitWorktreeManager();
        var worktreesRoot = Path.Combine(_stateDir, "worktrees");
        var isolation = await manager.PrepareAsync(_workspaceRoot, worktreesRoot, item);
        item.AttachWorkspaceIsolation(isolation);
        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        await store.SaveAsync(item);

        var outcome = await new ExamenWorkItemApplicationService(manager).ReopenSpecAsync(
            _stateDir,
            id,
            "Clarify behavior",
            discardWorktree: false,
            actor: "human");

        Assert.Null(outcome.DiscardedBranch);
        Assert.Equal(isolation, outcome.WorkItem.WorkspaceIsolation);
        Assert.True(Directory.Exists(isolation.WorktreePath));
        Assert.NotEmpty(RunGit(_workspaceRoot, "branch", "--list", isolation.BranchName).Trim());

        await File.WriteAllTextAsync(specPath, "# Spec v2 revised\n");
        outcome.WorkItem.ApproveSpec();
        var reused = await manager.PrepareAsync(_workspaceRoot, worktreesRoot, outcome.WorkItem);

        Assert.Equal(isolation.WorktreePath, reused.WorktreePath);
        Assert.Equal("# Spec v2 revised\n", await File.ReadAllTextAsync(Path.Combine(reused.WorktreePath, "docs", "specs", "wi-reopen-preserve.md")));
        await manager.RollbackRejectedAsync(reused);
    }

    [Fact]
    public async Task GitWorktree_SpecOnlyItem_ProtectsAndSyncsSpecPath()
    {
        InitializeGitDotNetRepo(_workspaceRoot);
        const string id = "WI-SPEC-ONLY-GIT";
        const string relativeSpecPath = "docs/specs/wi-spec-only-git.md";
        var specPath = Path.Combine(_workspaceRoot, relativeSpecPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        await File.WriteAllTextAsync(specPath, "# Spec-only contract\n");

        var item = WorkItemContext.Create(id, "Spec-only worktree");
        item.SubmitForSpecApproval(relativeSpecPath);
        item.ApproveSpec();
        Assert.Null(item.AdrPath);
        var policy = ProtectedPathPolicy.ForWorkItem(item);
        Assert.True(policy.IsProtected(relativeSpecPath));

        var manager = new GitWorktreeManager();
        var isolation = await manager.PrepareAsync(_workspaceRoot, Path.Combine(_stateDir, "worktrees"), item);

        Assert.Equal("# Spec-only contract\n", await File.ReadAllTextAsync(Path.Combine(isolation.WorktreePath, relativeSpecPath.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Empty(await manager.FindModifiedProtectedPathsAsync(isolation.WorktreePath, policy));
        await manager.RollbackRejectedAsync(isolation);
    }

    [Fact]
    public async Task Cli_Run_OnAwaitingSpecApproval_DoesNotCreateWorktreeOrBranch_AndReturnsSuccess()
    {
        InitializeGitDotNetRepo(_workspaceRoot);
        var app = TestCliApp.Create();

        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-NOOP-SPEC", "--title", "Awaiting spec approval",
            "--spec", "docs/specs/wi-noop-spec.md", "--adr", "docs/adr/wi-noop-spec.md")).ExitCode);

        var (runCode, runOut, runErr) = await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-NOOP-SPEC", "--stub");

        Assert.Equal(CliExitCodes.Success, runCode);
        Assert.Equal(string.Empty, runErr);
        Assert.Contains("State:    AwaitingSpecApproval", runOut);

        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var loaded = await store.LoadAsync("WI-NOOP-SPEC");
        Assert.NotNull(loaded);
        Assert.Null(loaded.WorkspaceIsolation);

        var worktreesDir = Path.Combine(_stateDir, "worktrees");
        Assert.False(Directory.Exists(worktreesDir));
        Assert.Equal(string.Empty, RunGit(_workspaceRoot, "branch", "--list", "examen/wi-noop-spec").Trim());
    }

    [Fact]
    public async Task Cli_Run_OnAlreadyAcceptedWorkItem_ReturnsSuccessWithoutBranchCollisionError()
    {
        InitializeGitDotNetRepo(_workspaceRoot);
        var app = TestCliApp.Create();

        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-ALREADY-ACC", "--title", "Already accepted item",
            "--spec", "docs/specs/wi-already-acc.md", "--adr", "docs/adr/wi-already-acc.md",
            "--target", "dotnet:.:app")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-ALREADY-ACC")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-ALREADY-ACC", "--stub")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "accept", "--state-dir", _stateDir, "--id", "WI-ALREADY-ACC")).ExitCode);

        // Preserved branch exists in Git after accept
        Assert.NotEmpty(RunGit(_workspaceRoot, "branch", "--list", "examen/wi-already-acc").Trim());

        // Re-running on an already Accepted item must succeed cleanly without branch collision
        var (rerunCode, rerunOut, rerunErr) = await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-ALREADY-ACC", "--stub");

        Assert.Equal(CliExitCodes.Success, rerunCode);
        Assert.Equal(string.Empty, rerunErr);
        Assert.Contains("State:    Accepted", rerunOut);
        Assert.Contains("Worktree: examen/wi-already-acc (finalized", rerunOut);
    }

    [Fact]
    public async Task Cli_Diff_ShowsTrackedAndUntrackedWorktreeChanges_AndStatMode()
    {
        InitializeGitDotNetRepo(_workspaceRoot);
        var app = TestCliApp.Create();

        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-DIFF-1", "--title", "Diff inspection",
            "--spec", "docs/specs/wi-diff-1.md", "--adr", "docs/adr/wi-diff-1.md",
            "--target", "dotnet:.:app")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-DIFF-1")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-DIFF-1", "--stub")).ExitCode);

        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var item = await store.LoadAsync("WI-DIFF-1");
        Assert.NotNull(item?.WorkspaceIsolation);
        var worktreePath = item.WorkspaceIsolation.WorktreePath;

        // Modify 1 tracked file + create 1 new untracked file inside active worktree
        await File.AppendAllTextAsync(Path.Combine(worktreePath, "SmokeTests.cs"), "\n// tracked edit marker\n");
        await File.WriteAllTextAsync(
            Path.Combine(worktreePath, "NewFeatureTests.cs"),
            "namespace SampleGitTarget.Tests;\npublic sealed class NewFeatureTests { }\n");

        // 1. Active worktree: examen diff --stat
        var (statCode, statOut, statErr) = await InvokeCliAsync(
            app, "diff", "--state-dir", _stateDir, "--id", "WI-DIFF-1", "--stat");
        Assert.Equal(CliExitCodes.Success, statCode);
        Assert.Equal(string.Empty, statErr);
        Assert.Contains("SmokeTests.cs", statOut);
        Assert.Contains("Untracked new files:", statOut);
        Assert.Contains("NewFeatureTests.cs | 2 line(s)", statOut);

        // 2. Active worktree: examen diff (full)
        var (fullCode, fullOut, fullErr) = await InvokeCliAsync(
            app, "diff", "--state-dir", _stateDir, "--id", "WI-DIFF-1");
        Assert.Equal(CliExitCodes.Success, fullCode);
        Assert.Equal(string.Empty, fullErr);
        Assert.Contains("// tracked edit marker", fullOut);
        Assert.Contains("=== New file (untracked): NewFeatureTests.cs ===", fullOut);
        Assert.Contains("public sealed class NewFeatureTests", fullOut);

        // 3. Status renders WorktreePath while active
        var (statusCode, statusOut, _) = await InvokeCliAsync(
            app, "status", "--state-dir", _stateDir, "--id", "WI-DIFF-1");
        Assert.Equal(CliExitCodes.Success, statusCode);
        Assert.Contains($"WorktreePath: {worktreePath}", statusOut);

        // 4. After accept (finalized), examen diff --stat still works against BaseCommitSha..AcceptedCommitSha
        var (acceptCode, acceptOut, _) = await InvokeCliAsync(
            app, "accept", "--state-dir", _stateDir, "--id", "WI-DIFF-1");
        Assert.Equal(CliExitCodes.Success, acceptCode);
        Assert.Contains("Next step:", acceptOut);
        Assert.Contains("merge examen/wi-diff-1", acceptOut);

        var (postStatCode, postStatOut, postStatErr) = await InvokeCliAsync(
            app, "diff", "--state-dir", _stateDir, "--id", "WI-DIFF-1", "--stat");
        Assert.Equal(CliExitCodes.Success, postStatCode);
        Assert.Equal(string.Empty, postStatErr);
        Assert.Contains("SmokeTests.cs", postStatOut);
        Assert.Contains("NewFeatureTests.cs", postStatOut);
    }

    [Fact]
    public async Task Cli_Accept_WithMerge_CleansIdenticalUntrackedSpecAndAdr_AndMergesCleanlyIntoMain()
    {
        InitializeGitDotNetRepo(_workspaceRoot);

        // Simulate 'examen grill' writing untracked Spec & ADR on source main
        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "wi-merge-1.md");
        var adrPath = Path.Combine(_workspaceRoot, "docs", "adr", "wi-merge-1.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(adrPath)!);
        await File.WriteAllTextAsync(specPath, "# Spec Merge 1\nDeliver feature cleanly.\n");
        await File.WriteAllTextAsync(adrPath, "# ADR Merge 1\nUse fast merge.\n");

        var app = TestCliApp.Create();
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-MERGE-1", "--title", "Merge cleanly",
            "--spec", "docs/specs/wi-merge-1.md", "--adr", "docs/adr/wi-merge-1.md",
            "--target", "dotnet:.:app")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-MERGE-1")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-MERGE-1", "--stub")).ExitCode);

        var store = new JsonFileWorkItemStore(Path.Combine(_stateDir, "work-items"));
        var active = await store.LoadAsync("WI-MERGE-1");
        Assert.NotNull(active?.WorkspaceIsolation);

        // Add code inside isolated worktree
        await File.WriteAllTextAsync(
            Path.Combine(active.WorkspaceIsolation.WorktreePath, "MergedFeature.cs"),
            "namespace SampleGitTarget; public sealed class MergedFeature { public int Answer => 42; }\n");

        // Accept with --merge: cleans duplicate untracked Spec/ADR and merges cleanly into main
        var (acceptCode, acceptOut, acceptErr) = await InvokeCliAsync(
            app, "accept", "--state-dir", _stateDir, "--id", "WI-MERGE-1", "--merge");

        Assert.Equal(CliExitCodes.Success, acceptCode);
        Assert.Equal(string.Empty, acceptErr);
        Assert.Contains("Final state: 'Accepted'", acceptOut);
        Assert.Contains("Merged into current branch in:", acceptOut);

        // New code + Spec + ADR are now committed on main, and main working tree is spotless
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "MergedFeature.cs")));
        Assert.True(File.Exists(specPath));
        Assert.True(File.Exists(adrPath));
        Assert.Equal(string.Empty, RunGit(_workspaceRoot, "status", "--porcelain").Trim());
        var mainTree = RunGit(_workspaceRoot, "ls-tree", "-r", "--name-only", "HEAD");
        Assert.Contains("MergedFeature.cs", mainTree);
        Assert.Contains("docs/specs/wi-merge-1.md", mainTree);
        Assert.Contains("docs/adr/wi-merge-1.md", mainTree);
    }

    [Fact]
    public async Task Cli_Accept_DoesNotDeleteSpecOnMain_WhenHumanModifiedItDifferently()
    {
        InitializeGitDotNetRepo(_workspaceRoot);

        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "wi-human-edit.md");
        var adrPath = Path.Combine(_workspaceRoot, "docs", "adr", "wi-human-edit.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(adrPath)!);
        await File.WriteAllTextAsync(specPath, "# Spec v1\n");
        await File.WriteAllTextAsync(adrPath, "# ADR v1\n");

        var app = TestCliApp.Create();
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-HUMAN-EDIT", "--title", "Human modified spec",
            "--spec", "docs/specs/wi-human-edit.md", "--adr", "docs/adr/wi-human-edit.md",
            "--target", "dotnet:.:app")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-HUMAN-EDIT")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-HUMAN-EDIT", "--stub")).ExitCode);

        // Human edits Spec on source main differently after run started
        const string humanEditedSpec = "# Spec v1\nHuman added extra notes on main!\n";
        await File.WriteAllTextAsync(specPath, humanEditedSpec);

        var (acceptCode, _, acceptErr) = await InvokeCliAsync(
            app, "accept", "--state-dir", _stateDir, "--id", "WI-HUMAN-EDIT");

        Assert.Equal(CliExitCodes.Success, acceptCode);
        Assert.Equal(string.Empty, acceptErr);

        // Modified Spec MUST be preserved untouched, while identical untracked ADR is safely cleaned up
        Assert.True(File.Exists(specPath));
        Assert.Equal(humanEditedSpec, await File.ReadAllTextAsync(specPath));
        Assert.False(File.Exists(adrPath));
    }

    [Fact]
    public async Task Cli_Reject_CleansIdenticalUntrackedSpecAndAdr_LeavingMainSpotless()
    {
        InitializeGitDotNetRepo(_workspaceRoot);

        var specPath = Path.Combine(_workspaceRoot, "docs", "specs", "wi-rej-clean.md");
        var adrPath = Path.Combine(_workspaceRoot, "docs", "adr", "wi-rej-clean.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(adrPath)!);
        await File.WriteAllTextAsync(specPath, "# Spec Reject Clean\n");
        await File.WriteAllTextAsync(adrPath, "# ADR Reject Clean\n");

        var app = TestCliApp.Create();
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "init", "--workspace", _workspaceRoot, "--state-dir", _stateDir,
            "--id", "WI-REJ-CLEAN", "--title", "Reject cleans spec and adr",
            "--spec", "docs/specs/wi-rej-clean.md", "--adr", "docs/adr/wi-rej-clean.md",
            "--target", "dotnet:.:app")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "approve-spec", "--state-dir", _stateDir, "--id", "WI-REJ-CLEAN")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeCliAsync(
            app, "run", "--workspace", _workspaceRoot, "--state-dir", _stateDir, "--id", "WI-REJ-CLEAN", "--stub")).ExitCode);

        var (rejectCode, rejectOut, rejectErr) = await InvokeCliAsync(
            app, "reject", "--state-dir", _stateDir, "--id", "WI-REJ-CLEAN", "--reason", "Abandoned");

        Assert.Equal(CliExitCodes.Success, rejectCode);
        Assert.Equal(string.Empty, rejectErr);
        Assert.Contains("Final state: 'Rejected'", rejectOut);

        Assert.False(File.Exists(specPath));
        Assert.False(File.Exists(adrPath));
        Assert.Equal(string.Empty, RunGit(_workspaceRoot, "branch", "--list", "examen/wi-rej-clean").Trim());
        Assert.Equal(string.Empty, RunGit(_workspaceRoot, "status", "--porcelain").Trim());
    }

    [Fact]
    public void WorkItemSnapshot_WithoutWorkspaceIsolationProperty_DeserializesBackwardCompatibly()
    {
        const string legacyJson = """
            {
              "id": "WI-LEGACY-01",
              "title": "Legacy Snapshot",
              "state": "Implementing",
              "failedAttemptCount": 0,
              "maxAttempts": 3,
              "specPath": "docs/specs/legacy.md",
              "adrPath": "docs/adr/legacy.md",
              "isSpecApproved": true,
              "lastFailureReason": null,
              "evidence": null,
              "transitionHistory": [],
              "verificationTargets": null
            }
            """;

        var snapshot = JsonSerializer.Deserialize<WorkItemSnapshot>(legacyJson, SnapshotSerializerOptions);
        Assert.NotNull(snapshot);
        Assert.Null(snapshot.WorkspaceIsolation);

        var context = WorkItemContext.FromSnapshot(snapshot);
        Assert.Null(context.WorkspaceIsolation);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeCliAsync(
        ExamenCliApp app,
        params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await app.RunAsync(args, stdout, stderr);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static void InitializeGitDotNetRepo(string repoDir)
    {
        Directory.CreateDirectory(repoDir);

        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
              </ItemGroup>
              <ItemGroup>
                <Using Include="Xunit" />
              </ItemGroup>
            </Project>
            """;

        const string testCode = """
            namespace SampleGitTarget.Tests;

            public sealed class SmokeTests
            {
                [Fact]
                public void Passes() => Assert.True(true);
            }
            """;

        const string editorConfig = """
            root = true

            [src/**/*.cs]
            dotnet_diagnostic.S3776.severity = warning
            """;

        const string gitIgnore = """
            bin/
            obj/
            """;

        File.WriteAllText(Path.Combine(repoDir, "SampleGitTarget.Tests.csproj"), csproj);
        File.WriteAllText(Path.Combine(repoDir, "SmokeTests.cs"), testCode);
        File.WriteAllText(Path.Combine(repoDir, ".editorconfig"), editorConfig);
        File.WriteAllText(Path.Combine(repoDir, ".gitignore"), gitIgnore);

        RunGit(repoDir, "init", "-b", "main");
        RunGit(repoDir, "add", "-A");
        RunGit(repoDir, "-c", "user.name=TestUser", "-c", "user.email=test@local", "commit", "-m", "Initial commit");
    }

    private static WorkItemContext CreateSpecApprovedWorkItem(string id)
    {
        var item = WorkItemContext.Create(id, $"Fail-fast precondition {id}");
        var slug = id.ToLowerInvariant();
        item.SubmitForSpecApproval($"docs/specs/{slug}.md", $"docs/adr/{slug}.md");
        item.ApproveSpec();
        return item;
    }

    private static string[] ListRegisteredWorktrees(string repoDir) =>
        RunGit(repoDir, "worktree", "list", "--porcelain")
            .Split('\n')
            .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
            .ToArray();

    // Excludes .git internals: git itself may refresh its index/metadata; the invariant is the user's working tree.
    private static string SnapshotDirectory(string root)
    {
        var gitDir = Path.Combine(root, ".git") + Path.DirectorySeparatorChar;
        var entries = Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.StartsWith(gitDir, StringComparison.Ordinal) && path != gitDir.TrimEnd(Path.DirectorySeparatorChar))
            .Order(StringComparer.Ordinal)
            .Select(path => File.Exists(path)
                ? $"F {Path.GetRelativePath(root, path)} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}"
                : $"D {Path.GetRelativePath(root, path)}");
        return string.Join('\n', entries);
    }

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
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start git process in test.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed (exit {process.ExitCode}): {stderr}");
        }

        return stdout;
    }

    private sealed class TrackingStubBuildVerifier : IBuildVerifier
    {
        public int CallCount { get; private set; }

        public Task<VerificationResult> VerifyAsync(WorkItemContext context, CancellationToken cancellationToken = default)
        {
            CallCount++;
            var evidence = new AcceptanceEvidence(
                BuildSucceeded: true,
                TestsSucceeded: true,
                DiffSummary: "Stub verification succeeded.",
                ExecutionOutput: "OK",
                CollectedAtUtc: DateTimeOffset.UtcNow);
            return Task.FromResult(VerificationResult.Success(evidence));
        }
    }

    private sealed class StubIsolationManager(IReadOnlyList<string> modifiedProtectedPaths) : IWorkspaceIsolationManager
    {
        public Task<WorkspaceIsolationInfo> PrepareAsync(
            string sourceWorkspaceRoot,
            string worktreesRoot,
            WorkItemContext context,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<string>> FindModifiedProtectedPathsAsync(
            string workspaceRoot,
            ProtectedPathPolicy policy,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(modifiedProtectedPaths);

        public Task<string> GetDiffAsync(
            WorkspaceIsolationInfo isolation,
            bool statOnly = false,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkspaceIsolationInfo> FinalizeAcceptedAsync(
            WorkspaceIsolationInfo isolation,
            string commitMessage,
            IReadOnlyList<string>? cleanupUntrackedSourcePaths = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task MergeAcceptedBranchAsync(
            WorkspaceIsolationInfo isolation,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RollbackRejectedAsync(
            WorkspaceIsolationInfo isolation,
            IReadOnlyList<string>? cleanupUntrackedSourcePaths = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
