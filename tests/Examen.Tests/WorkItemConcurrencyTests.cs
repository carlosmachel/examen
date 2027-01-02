using System.Globalization;
using Examen.Cli;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Persistence;
using Examen.Mcp;
using Examen.Orchestrator.Application;
using Examen.Infrastructure.Security;
using ModelContextProtocol;

namespace Examen.Tests;

/// <summary>
/// ADR-018 Decision 3: optimistic CAS in JsonFileWorkItemStore, the cross-process exclusive operation lock, the
/// checkpointed Git x FSM accept/reject persistence, HITL audited saves, and the CLI/MCP surface mapping.
/// </summary>
public sealed class WorkItemConcurrencyTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _stateDir;
    private readonly string _workspaceRoot;

    public WorkItemConcurrencyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"examen-adr018-cas-{Guid.NewGuid():N}");
        _stateDir = Path.Combine(_tempRoot, "state");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        Directory.CreateDirectory(_stateDir);
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "docs"));
        File.WriteAllText(Path.Combine(_workspaceRoot, "docs", "spec.md"), "# spec");
        File.WriteAllText(Path.Combine(_workspaceRoot, "docs", "adr.md"), "# adr");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private string WorkItemsDirectory => Path.Combine(_stateDir, "work-items");

    private string WorkItemFile(string id) => Path.Combine(WorkItemsDirectory, $"{id}.json");

    [Fact]
    public void WorkItemContext_VersionContract()
    {
        var created = WorkItemContext.Create("WI-V", "versions");
        Assert.Equal(0, created.Version);
        Assert.False(created.IsLoadedFromSnapshot);

        Assert.Throws<ArgumentOutOfRangeException>(() => created.MarkPersistedVersion(0));
        created.MarkPersistedVersion(1);
        Assert.Equal(1, created.Version);
        Assert.Throws<ArgumentOutOfRangeException>(() => created.MarkPersistedVersion(1));

        var loaded = WorkItemContext.FromSnapshot(created.ToSnapshot());
        Assert.Equal(1, loaded.Version);
        Assert.True(loaded.IsLoadedFromSnapshot);
    }

    [Fact]
    public async Task Cas_SecondStaleWriter_FailsWithoutTouchingDisk()
    {
        var store = new JsonFileWorkItemStore(WorkItemsDirectory);
        await store.SaveAsync(CreateAwaitingSpecApproval("WI-CAS"));
        var first = (await store.LoadAsync("WI-CAS"))!;
        var second = (await new JsonFileWorkItemStore(WorkItemsDirectory).LoadAsync("WI-CAS"))!;
        Assert.Equal(1, first.Version);
        Assert.Equal(1, second.Version);

        first.ApproveSpec("alice");
        await store.SaveAsync(first);
        Assert.Equal(2, first.Version);
        var diskAfterFirst = await File.ReadAllTextAsync(WorkItemFile("WI-CAS"));

        second.RequestSpecRevision("bob wants changes", "bob");
        var conflict = await Assert.ThrowsAsync<WorkItemConcurrencyException>(() => store.SaveAsync(second));

        Assert.Equal("WI-CAS", conflict.WorkItemId);
        Assert.Equal(1, conflict.ExpectedVersion);
        Assert.Equal(2, conflict.ActualVersion);
        Assert.False(conflict.IsActiveOperationLock);
        Assert.Equal(1, second.Version);
        Assert.Equal(diskAfterFirst, await File.ReadAllTextAsync(WorkItemFile("WI-CAS")));
        var reloaded = (await store.LoadAsync("WI-CAS"))!;
        Assert.Equal(2, reloaded.Version);
        Assert.Equal(WorkItemState.Implementing, reloaded.State);
    }

    [Fact]
    public async Task Cas_MultiSaveLoop_KeepsInstanceVersionInSync()
    {
        var store = new JsonFileWorkItemStore(WorkItemsDirectory);
        var item = CreateAwaitingSpecApproval("WI-LOOP");
        await store.SaveAsync(item);
        item.ApproveSpec();
        await store.SaveAsync(item);
        item.BeginVerification();
        await store.SaveAsync(item);

        Assert.Equal(3, item.Version);
        Assert.Equal(3, (await store.LoadAsync("WI-LOOP"))!.Version);
    }

    [Fact]
    public async Task Cas_LoadedItemWhoseFileVanished_IsRejected()
    {
        var store = new JsonFileWorkItemStore(WorkItemsDirectory);
        await store.SaveAsync(CreateAwaitingSpecApproval("WI-GONE"));
        var loaded = (await store.LoadAsync("WI-GONE"))!;
        File.Delete(WorkItemFile("WI-GONE"));

        var conflict = await Assert.ThrowsAsync<WorkItemConcurrencyException>(() => store.SaveAsync(loaded));

        Assert.Equal(1, conflict.ExpectedVersion);
        Assert.Equal(0, conflict.ActualVersion);
        Assert.False(File.Exists(WorkItemFile("WI-GONE")));
    }

    [Fact]
    public async Task LegacyFileWithoutVersion_LoadsAsZero_UpgradesOnSave_AndRejectsFreshOverwrite()
    {
        var store = new JsonFileWorkItemStore(WorkItemsDirectory);
        await store.SaveAsync(CreateAwaitingSpecApproval("WI-LEGACY"));
        StripVersionProperty(WorkItemFile("WI-LEGACY"));
        var legacyJson = await File.ReadAllTextAsync(WorkItemFile("WI-LEGACY"));
        Assert.DoesNotContain("\"version\"", legacyJson);

        var fresh = CreateAwaitingSpecApproval("WI-LEGACY");
        await Assert.ThrowsAsync<WorkItemConcurrencyException>(() => store.SaveAsync(fresh));
        Assert.Equal(legacyJson, await File.ReadAllTextAsync(WorkItemFile("WI-LEGACY")));

        var loaded = (await store.LoadAsync("WI-LEGACY"))!;
        Assert.Equal(0, loaded.Version);
        Assert.True(loaded.IsLoadedFromSnapshot);

        loaded.ApproveSpec();
        await store.SaveAsync(loaded);

        Assert.Equal(1, loaded.Version);
        Assert.Contains("\"version\": 1", await File.ReadAllTextAsync(WorkItemFile("WI-LEGACY")));
    }

    [Fact]
    public async Task Store_NeverDeletesLockFile_AndHonorsCancellationWhileAnotherWriterHoldsIt()
    {
        var store = new JsonFileWorkItemStore(WorkItemsDirectory);
        var item = CreateAwaitingSpecApproval("WI-SLOCK");
        await store.SaveAsync(item);
        var lockPath = Path.Combine(WorkItemsDirectory, ".locks", "WI-SLOCK.store.lock");
        Assert.True(File.Exists(lockPath));

        item.ApproveSpec();
        using var cts = new CancellationTokenSource();
        Task pendingSave;
        // Another process holding the store lock: the save must keep retrying until the caller cancels.
        await using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            pendingSave = store.SaveAsync(item, cts.Token);
            Assert.False(pendingSave.IsCompleted);
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingSave);
        }

        Assert.Equal(1, item.Version);
        Assert.Equal(WorkItemState.AwaitingSpecApproval, (await store.LoadAsync("WI-SLOCK"))!.State);

        await store.SaveAsync(item);
        Assert.Equal(2, item.Version);
        Assert.True(File.Exists(lockPath));
    }

    [Fact]
    public async Task ExclusiveLock_BlocksSecondHolder_IncludingOtherProcessHandles_AndReleasesOnDispose()
    {
        var exclusiveLock = new FileWorkItemExclusiveLock(WorkItemsDirectory);
        var lease = exclusiveLock.Acquire("WI-LOCK");

        var inProcess = Assert.Throws<WorkItemConcurrencyException>(() => new FileWorkItemExclusiveLock(WorkItemsDirectory).Acquire("WI-LOCK"));
        Assert.True(inProcess.IsActiveOperationLock);
        Assert.Equal("WI-LOCK", inProcess.WorkItemId);

        await using (exclusiveLock.Acquire("WI-OTHER"))
        {
            // Different work items never contend.
        }

        await lease.DisposeAsync();
        await lease.DisposeAsync();

        var lockPath = Path.Combine(WorkItemsDirectory, ".locks", "WI-LOCK.op.lock");
        Assert.True(File.Exists(lockPath));
        await using (exclusiveLock.Acquire("WI-LOCK"))
        {
            Assert.True(File.Exists(lockPath));
        }

        // An OS handle held elsewhere (another process) also blocks, and releasing it frees the lock.
        await using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var crossProcess = Assert.Throws<WorkItemConcurrencyException>(() => exclusiveLock.Acquire("WI-LOCK"));
            Assert.True(crossProcess.IsActiveOperationLock);
        }

        await using (exclusiveLock.Acquire("WI-LOCK"))
        {
            Assert.True(File.Exists(lockPath));
        }
    }

    [Fact]
    public async Task ExclusiveLock_PreventsOverlappingRunAcceptAndReject()
    {
        var seeder = new HitlWorkItemSeeder(_stateDir);
        await SeedImplementingAsync("WI-RUN");
        await seeder.SeedAwaitingAcceptanceAsync("WI-ACC", ActiveIsolation("WI-ACC"));
        var runBefore = await File.ReadAllTextAsync(WorkItemFile("WI-RUN"));
        var accBefore = await File.ReadAllTextAsync(WorkItemFile("WI-ACC"));
        var isolation = new RecordingIsolationManager();
        var lockFactory = new FileWorkItemExclusiveLock(WorkItemsDirectory);

        await using (lockFactory.Acquire("WI-RUN"))
        await using (lockFactory.Acquire("WI-ACC"))
        {
            var runService = new ExamenRunApplicationService(static _ => null, isolationManager: isolation);
            await Assert.ThrowsAsync<WorkItemConcurrencyException>(() => runService.RunAsync(new RunWorkItemRequest
            {
                WorkspacePath = _workspaceRoot,
                StateDir = _stateDir,
                WorkItemId = "WI-RUN",
                UseStub = true
            }));

            var service = new ExamenWorkItemApplicationService(isolation);
            await Assert.ThrowsAsync<WorkItemConcurrencyException>(() => service.AcceptAsync(_stateDir, "WI-ACC", mergeBranch: true, "carlos"));
            await Assert.ThrowsAsync<WorkItemConcurrencyException>(() => service.RejectAsync(_stateDir, "WI-ACC", "no", "carlos"));
            await Assert.ThrowsAsync<WorkItemConcurrencyException>(() => service.ReopenSpecAsync(_stateDir, "WI-ACC", "revise", false, "carlos"));
        }

        Assert.Empty(isolation.Calls);
        Assert.Equal(runBefore, await File.ReadAllTextAsync(WorkItemFile("WI-RUN")));
        Assert.Equal(accBefore, await File.ReadAllTextAsync(WorkItemFile("WI-ACC")));

        // Released: the same operation now goes through.
        var outcome = await new ExamenWorkItemApplicationService(isolation).AcceptAsync(_stateDir, "WI-ACC", mergeBranch: false, "carlos");
        Assert.Equal(WorkItemState.Accepted, outcome.WorkItem.State);
    }

    [Fact]
    public async Task InitAsync_ConcurrentCreation_MapsCasConflictToDuplicate_WithoutOverwriting()
    {
        // ExistsAsync always says "absent", so the second init reaches the CAS write exactly as the loser of a race would.
        var service = new ExamenWorkItemApplicationService(
            new RecordingIsolationManager(),
            static dir => new AlwaysAbsentStore(new JsonFileWorkItemStore(dir)));

        await service.InitAsync(InitRequest("WI-DUP", "First title"));
        var firstJson = await File.ReadAllTextAsync(WorkItemFile("WI-DUP"));

        var duplicate = await Assert.ThrowsAsync<DuplicateWorkItemException>(() => service.InitAsync(InitRequest("WI-DUP", "Second title")));

        Assert.Contains("WI-DUP", duplicate.Message);
        Assert.Equal(firstJson, await File.ReadAllTextAsync(WorkItemFile("WI-DUP")));
    }

    [Fact]
    public async Task InitAsync_ParallelCreation_ExactlyOneWins()
    {
        var service = new ExamenWorkItemApplicationService(new RecordingIsolationManager());

        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(index => CaptureAsync(
            () => service.InitAsync(InitRequest("WI-PAR", $"Title {index}")))));

        Assert.Equal(1, attempts.Count(static error => error is null));
        Assert.All(attempts.Where(static error => error is not null), static error => Assert.IsType<DuplicateWorkItemException>(error));
        Assert.Equal(1, (await new JsonFileWorkItemStore(WorkItemsDirectory).LoadAsync("WI-PAR"))!.Version);
    }

    [Fact]
    public async Task AcceptAsync_InvalidStateOrIncompleteEvidence_FailsBeforeAnyGitOperation()
    {
        await SeedImplementingAsync("WI-EARLY", ActiveIsolation("WI-EARLY"));
        var store = new JsonFileWorkItemStore(WorkItemsDirectory);
        var weak = WorkItemContext.FromSnapshot(CreateAwaitingSpecApproval("WI-WEAK").ToSnapshot() with
        {
            State = WorkItemState.AwaitingAcceptance,
            Evidence = new AcceptanceEvidence(true, false, "diff", "tests failed", DateTimeOffset.UnixEpoch),
            WorkspaceIsolation = ActiveIsolation("WI-WEAK")
        });
        await store.SaveAsync(weak);
        var isolation = new RecordingIsolationManager();
        var service = new ExamenWorkItemApplicationService(isolation);

        await Assert.ThrowsAsync<InvalidStateTransitionException>(() => service.AcceptAsync(_stateDir, "WI-EARLY", mergeBranch: true, "carlos"));
        await Assert.ThrowsAsync<InvalidStateTransitionException>(() => service.AcceptAsync(_stateDir, "WI-WEAK", mergeBranch: true, "carlos"));

        Assert.Empty(isolation.Calls);
        Assert.True((await store.LoadAsync("WI-EARLY"))!.WorkspaceIsolation!.IsActive);
        Assert.True((await store.LoadAsync("WI-WEAK"))!.WorkspaceIsolation!.IsActive);
    }

    [Fact]
    public async Task ReopenSpecAsync_InvalidStateOrBlankReason_FailsBeforeAnyGitOperation()
    {
        var awaitingSpec = CreateAwaitingSpecApproval("WI-REOPEN-INVALID");
        awaitingSpec.AttachWorkspaceIsolation(ActiveIsolation("WI-REOPEN-INVALID"));
        await new JsonFileWorkItemStore(WorkItemsDirectory).SaveAsync(awaitingSpec);
        await SeedImplementingAsync("WI-REOPEN-BLANK", ActiveIsolation("WI-REOPEN-BLANK"));
        var isolation = new RecordingIsolationManager();
        var service = new ExamenWorkItemApplicationService(isolation);

        await Assert.ThrowsAsync<InvalidStateTransitionException>(() =>
            service.ReopenSpecAsync(_stateDir, "WI-REOPEN-INVALID", "revise", discardWorktree: true, "carlos"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.ReopenSpecAsync(_stateDir, "WI-REOPEN-BLANK", "  ", discardWorktree: true, "carlos"));

        Assert.Empty(isolation.Calls);
        Assert.True((await new JsonFileWorkItemStore(WorkItemsDirectory).LoadAsync("WI-REOPEN-INVALID"))!.WorkspaceIsolation!.IsActive);
        Assert.True((await new JsonFileWorkItemStore(WorkItemsDirectory).LoadAsync("WI-REOPEN-BLANK"))!.WorkspaceIsolation!.IsActive);
    }

    [Fact]
    public async Task ReopenSpecAsync_PreservesActiveWorktreeByDefault_AndPersistsRevisedHITLState()
    {
        await SeedImplementingAsync("WI-REOPEN-PRESERVE", ActiveIsolation("WI-REOPEN-PRESERVE"));
        var service = new ExamenWorkItemApplicationService(new RecordingIsolationManager());

        var outcome = await service.ReopenSpecAsync(
            _stateDir,
            "WI-REOPEN-PRESERVE",
            "Clarify revised requirements",
            discardWorktree: false,
            "carlos");

        Assert.Equal(WorkItemState.AwaitingSpecApproval, outcome.WorkItem.State);
        Assert.Null(outcome.DiscardedBranch);
        Assert.True(outcome.WorkItem.WorkspaceIsolation!.IsActive);
        Assert.False(outcome.WorkItem.IsSpecApproved);
        Assert.Equal("Clarify revised requirements", outcome.WorkItem.LastFailureReason);
        var persisted = await new JsonFileWorkItemStore(WorkItemsDirectory).LoadAsync("WI-REOPEN-PRESERVE");
        Assert.Equal(WorkItemState.AwaitingSpecApproval, persisted!.State);
        Assert.True(persisted.WorkspaceIsolation!.IsActive);
    }

    [Fact]
    public async Task ReopenSpecAsync_DiscardRollsBackWithoutSourceCleanup_AndPersistsAfterCancellation()
    {
        await SeedImplementingAsync("WI-REOPEN-DISCARD", ActiveIsolation("WI-REOPEN-DISCARD"));
        using var cancellation = new CancellationTokenSource();
        var isolation = new RecordingIsolationManager { OnRollback = cancellation.Cancel };
        var service = new ExamenWorkItemApplicationService(isolation);

        var outcome = await service.ReopenSpecAsync(
            _stateDir,
            "WI-REOPEN-DISCARD",
            "Start with a clean worktree",
            discardWorktree: true,
            "carlos",
            cancellation.Token);

        Assert.Equal(WorkItemState.AwaitingSpecApproval, outcome.WorkItem.State);
        Assert.Equal("examen/WI-REOPEN-DISCARD", outcome.DiscardedBranch);
        Assert.Null(outcome.WorkItem.WorkspaceIsolation);
        Assert.Equal(["rollback"], isolation.Calls);
        Assert.Null(isolation.LastRollbackCleanupSourcePaths);
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "docs", "spec.md")));
        Assert.True(File.Exists(Path.Combine(_workspaceRoot, "docs", "adr.md")));

        var persisted = await new JsonFileWorkItemStore(WorkItemsDirectory).LoadAsync("WI-REOPEN-DISCARD");
        Assert.Equal(WorkItemState.AwaitingSpecApproval, persisted!.State);
        Assert.Null(persisted.WorkspaceIsolation);
    }

    [Fact]
    public async Task RejectAsync_FromAutonomousState_PerformsFullSourceArtifactRollback()
    {
        await SeedImplementingAsync("WI-REJECT-AUTO", ActiveIsolation("WI-REJECT-AUTO"));
        var isolation = new RecordingIsolationManager();

        var outcome = await new ExamenWorkItemApplicationService(isolation)
            .RejectAsync(_stateDir, "WI-REJECT-AUTO", "Stop this implementation", "carlos");

        Assert.Equal(WorkItemState.Rejected, outcome.WorkItem.State);
        Assert.Equal("examen/WI-REJECT-AUTO", outcome.RolledBackBranch);
        Assert.Equal(["rollback"], isolation.Calls);
        Assert.Equal(["docs/spec.md", "docs/adr.md"], isolation.LastRollbackCleanupSourcePaths);
    }

    [Fact]
    public async Task InitAsync_AllowsOmittedAdr_AndStillConfinesProvidedAdrPath()
    {
        var service = new ExamenWorkItemApplicationService(new RecordingIsolationManager());
        var request = InitRequest("WI-INIT-SPEC-ONLY", "Spec only", adrPath: null);
        var outcome = await service.InitAsync(request);

        Assert.Null(outcome.WorkItem.AdrPath);
        Assert.Equal(WorkItemState.AwaitingSpecApproval, outcome.WorkItem.State);

        var invalid = InitRequest("WI-INIT-ADR-TRAVERSAL", "Traversal", adrPath: "../outside.md");
        await Assert.ThrowsAsync<PathTraversalException>(() => service.InitAsync(invalid));
    }

    // Step 1 checkpoint: once the worktree is finalized, that fact is on disk even if the merge is then cancelled.
    [Fact]
    public async Task AcceptAsync_CancelledDuringMerge_KeepsFinalizeCheckpoint_AndRetryCompletes()
    {
        await new HitlWorkItemSeeder(_stateDir).SeedAwaitingAcceptanceAsync("WI-CKPT", ActiveIsolation("WI-CKPT"));
        using var cts = new CancellationTokenSource();
        var isolation = new RecordingIsolationManager { OnMerge = token => { cts.Cancel(); token.ThrowIfCancellationRequested(); } };
        var service = new ExamenWorkItemApplicationService(isolation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.AcceptAsync(_stateDir, "WI-CKPT", mergeBranch: true, "carlos", cts.Token));

        var checkpoint = (await new JsonFileWorkItemStore(WorkItemsDirectory).LoadAsync("WI-CKPT"))!;
        Assert.Equal(WorkItemState.AwaitingAcceptance, checkpoint.State);
        Assert.False(checkpoint.WorkspaceIsolation!.IsActive);
        Assert.Equal("accepted-sha", checkpoint.WorkspaceIsolation.AcceptedCommitSha);
        Assert.False(checkpoint.WorkspaceIsolation.MergedIntoSource);

        isolation.OnMerge = null;
        var outcome = await service.AcceptAsync(_stateDir, "WI-CKPT", mergeBranch: true, "carlos");

        Assert.Equal(WorkItemState.Accepted, outcome.WorkItem.State);
        Assert.True(outcome.MergedIntoSource);
        Assert.Equal(["finalize", "merge", "merge"], isolation.Calls);
        Assert.True((await new JsonFileWorkItemStore(WorkItemsDirectory).LoadAsync("WI-CKPT"))!.WorkspaceIsolation!.MergedIntoSource);
    }

    // Steps 1 and 3 persist with CancellationToken.None: a cancellation after the Git side effects never loses them.
    [Fact]
    public async Task AcceptAndReject_CancellationAfterGitSideEffects_StillPersistTerminalState()
    {
        var seeder = new HitlWorkItemSeeder(_stateDir);
        await seeder.SeedAwaitingAcceptanceAsync("WI-ACC-C", ActiveIsolation("WI-ACC-C"));
        await seeder.SeedAwaitingAcceptanceAsync("WI-REJ-C", ActiveIsolation("WI-REJ-C"));
        using var acceptCts = new CancellationTokenSource();
        using var rejectCts = new CancellationTokenSource();
        var isolation = new RecordingIsolationManager
        {
            OnFinalize = acceptCts.Cancel,
            OnRollback = rejectCts.Cancel
        };
        var service = new ExamenWorkItemApplicationService(isolation);

        var accepted = await service.AcceptAsync(_stateDir, "WI-ACC-C", mergeBranch: false, "carlos", acceptCts.Token);
        var rejected = await service.RejectAsync(_stateDir, "WI-REJ-C", "not needed", "carlos", rejectCts.Token);

        var store = new JsonFileWorkItemStore(WorkItemsDirectory);
        Assert.Equal(WorkItemState.Accepted, accepted.WorkItem.State);
        Assert.Equal(WorkItemState.Accepted, (await store.LoadAsync("WI-ACC-C"))!.State);
        Assert.Equal(WorkItemState.Rejected, rejected.WorkItem.State);
        var persistedReject = (await store.LoadAsync("WI-REJ-C"))!;
        Assert.Equal(WorkItemState.Rejected, persistedReject.State);
        Assert.Null(persistedReject.WorkspaceIsolation);
    }

    [Fact]
    public async Task HitlAuditedStore_VersionMismatchInBaseline_BlocksReload()
    {
        var seeder = new HitlWorkItemSeeder(_stateDir);
        var shown = await seeder.SeedAwaitingAcceptanceAsync("WI-HV");
        var baseline = WorkItemDecisionBaseline.Capture(shown);

        // Same state and transitions, but another writer persisted a new version (e.g. FinOps telemetry).
        var concurrent = await seeder.LoadAsync("WI-HV");
        concurrent.RecordExecutionTelemetry(new ExecutionTelemetryRecord(ExecutionStage.Verifying, 1, DateTimeOffset.UnixEpoch, 1, true));
        await seeder.Store.SaveAsync(concurrent);

        var audited = new HitlAuditedWorkItemStore(new JsonFileWorkItemStore(WorkItemsDirectory), baseline, "HITL via elicitation", "examen_accept");
        var blocked = await Assert.ThrowsAsync<McpException>(() => audited.LoadAsync("WI-HV"));
        Assert.Contains("changed after the confirmation form", blocked.Message);
    }

    [Fact]
    public async Task HitlAuditedStore_WriteBetweenReloadAndSave_IsRejectedByCas()
    {
        var seeder = new HitlWorkItemSeeder(_stateDir);
        var shown = await seeder.SeedAwaitingAcceptanceAsync("WI-HT");
        var audited = new HitlAuditedWorkItemStore(
            new JsonFileWorkItemStore(WorkItemsDirectory),
            WorkItemDecisionBaseline.Capture(shown),
            "HITL via elicitation",
            "examen_request_changes");

        var reloaded = (await audited.LoadAsync("WI-HT"))!;
        var concurrent = await seeder.LoadAsync("WI-HT");
        concurrent.Reject("rejected meanwhile", "mcp:other");
        await seeder.Store.SaveAsync(concurrent);

        reloaded.RequestChanges("please change", "mcp:carlos");
        await Assert.ThrowsAsync<WorkItemConcurrencyException>(() => audited.SaveAsync(reloaded));
        Assert.Equal(WorkItemState.Rejected, (await seeder.LoadAsync("WI-HT")).State);
    }

    [Fact]
    public async Task HitlAuditedStore_PreservesAnnotation_AcrossAcceptTwoStepSave()
    {
        var seeder = new HitlWorkItemSeeder(_stateDir);
        var shown = await seeder.SeedAwaitingAcceptanceAsync("WI-HA", ActiveIsolation("WI-HA"));
        var baseline = WorkItemDecisionBaseline.Capture(shown);
        var isolation = new RecordingIsolationManager();
        var service = new ExamenWorkItemApplicationService(
            isolation,
            dir => new HitlAuditedWorkItemStore(new JsonFileWorkItemStore(dir), baseline, "HITL via elicitation", "examen_accept"));

        var outcome = await service.AcceptAsync(_stateDir, "WI-HA", mergeBranch: true, "mcp:carlos");

        var persisted = await seeder.LoadAsync("WI-HA");
        Assert.Equal(WorkItemState.Accepted, persisted.State);
        Assert.Equal(shown.Version + 2, persisted.Version);
        Assert.Equal(persisted.Version, outcome.WorkItem.Version);
        Assert.EndsWith("[HITL via elicitation]", persisted.TransitionHistory[^1].Reason);
        Assert.Equal(1, persisted.TransitionHistory.Count(static t => t.Reason.Contains("[HITL via elicitation]", StringComparison.Ordinal)));
        Assert.True(persisted.WorkspaceIsolation!.MergedIntoSource);
        Assert.Equal(["finalize", "merge"], isolation.Calls);
    }

    [Fact]
    public async Task Cli_ConcurrencyConflict_ReturnsDomainStateError_WithConcurrencyTag()
    {
        await new HitlWorkItemSeeder(_stateDir).SeedAwaitingAcceptanceAsync("WI-CLI");
        var app = TestCliApp.Create(getEnvironmentVariable: static _ => null);
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);

        int exitCode;
        await using (new FileWorkItemExclusiveLock(WorkItemsDirectory).Acquire("WI-CLI"))
        {
            exitCode = await app.RunAsync(["accept", "--state-dir", _stateDir, "--id", "WI-CLI"], stdout, stderr);
        }

        Assert.Equal(CliExitCodes.DomainStateError, exitCode);
        Assert.Equal(5, exitCode);
        Assert.StartsWith("[CONCURRENCY ERROR]", stderr.ToString());
        Assert.Equal(WorkItemState.AwaitingAcceptance, (await new JsonFileWorkItemStore(WorkItemsDirectory).LoadAsync("WI-CLI"))!.State);
    }

    [Fact]
    public async Task McpHitlGuard_MapsWorkItemConcurrencyException_ToMcpException()
    {
        var exception = await Assert.ThrowsAsync<McpException>(() => McpHitlGuard.ExecuteSafelyAsync<string>(
            () => Task.FromException<string>(WorkItemConcurrencyException.VersionConflict("WI-X", 3, 4))));

        Assert.IsType<WorkItemConcurrencyException>(exception.InnerException);
        Assert.Contains("WI-X", exception.Message);
    }

    private static async Task<Exception?> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private InitWorkItemRequest InitRequest(string id, string title, string? adrPath = "docs/adr.md") => new()
    {
        WorkspacePath = _workspaceRoot,
        StateDir = _stateDir,
        WorkItemId = id,
        Title = title,
        SpecPath = "docs/spec.md",
        AdrPath = adrPath
    };

    private async Task SeedImplementingAsync(string id, WorkspaceIsolationInfo? isolation = null)
    {
        var item = CreateAwaitingSpecApproval(id);
        item.ApproveSpec();
        if (isolation is not null)
        {
            item.AttachWorkspaceIsolation(isolation);
        }

        await new JsonFileWorkItemStore(WorkItemsDirectory).SaveAsync(item);
    }

    private static WorkItemContext CreateAwaitingSpecApproval(string id)
    {
        var item = WorkItemContext.Create(id, $"ADR-018 item {id}");
        item.SubmitForSpecApproval("docs/spec.md", "docs/adr.md");
        return item;
    }

    private WorkspaceIsolationInfo ActiveIsolation(string id) =>
        new(_workspaceRoot, Path.Combine(_stateDir, "worktrees", id), $"examen/{id}", "base-sha", IsActive: true);

    private static void StripVersionProperty(string path)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(node.Remove("version"));
        File.WriteAllText(path, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class AlwaysAbsentStore(IWorkItemStore inner) : IWorkItemStore
    {
        public Task SaveAsync(WorkItemContext context, CancellationToken cancellationToken = default) => inner.SaveAsync(context, cancellationToken);

        public Task<WorkItemContext?> LoadAsync(string workItemId, CancellationToken cancellationToken = default) => inner.LoadAsync(workItemId, cancellationToken);

        public Task<bool> ExistsAsync(string workItemId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}

// Git-free isolation manager: records every side-effect call so tests can prove what ran (and what never ran).
internal sealed class RecordingIsolationManager : IWorkspaceIsolationManager
{
    private readonly List<string> _calls = [];

    public IReadOnlyList<string> Calls => _calls;

    public Action? OnFinalize { get; set; }

    public Action<CancellationToken>? OnMerge { get; set; }

    public Action? OnRollback { get; set; }
    public IReadOnlyList<string>? LastRollbackCleanupSourcePaths { get; private set; }

    public Task<WorkspaceIsolationInfo> PrepareAsync(string sourceWorkspaceRoot, string worktreesRoot, WorkItemContext context, CancellationToken cancellationToken = default)
    {
        _calls.Add("prepare");
        throw new InvalidOperationException("PrepareAsync is not expected in this test.");
    }

    public Task<IReadOnlyList<string>> FindModifiedProtectedPathsAsync(string workspaceRoot, ProtectedPathPolicy policy, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<string> GetDiffAsync(WorkspaceIsolationInfo isolation, bool statOnly = false, CancellationToken cancellationToken = default) =>
        Task.FromResult(string.Empty);

    public Task<WorkspaceIsolationInfo> FinalizeAcceptedAsync(WorkspaceIsolationInfo isolation, string commitMessage, IReadOnlyList<string>? cleanupUntrackedSourcePaths = null, CancellationToken cancellationToken = default)
    {
        _calls.Add("finalize");
        OnFinalize?.Invoke();
        return Task.FromResult(isolation with { IsActive = false, AcceptedCommitSha = "accepted-sha" });
    }

    public Task MergeAcceptedBranchAsync(WorkspaceIsolationInfo isolation, CancellationToken cancellationToken = default)
    {
        _calls.Add("merge");
        OnMerge?.Invoke(cancellationToken);
        return Task.CompletedTask;
    }

    public Task RollbackRejectedAsync(WorkspaceIsolationInfo isolation, IReadOnlyList<string>? cleanupUntrackedSourcePaths = null, CancellationToken cancellationToken = default)
    {
        _calls.Add("rollback");
        LastRollbackCleanupSourcePaths = cleanupUntrackedSourcePaths;
        OnRollback?.Invoke();
        return Task.CompletedTask;
    }
}
