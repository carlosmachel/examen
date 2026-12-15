using System.Collections.Concurrent;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Security;

namespace Examen.Infrastructure.Persistence;

// ADR-018: per-work-item operation lock shared by CLI and MCP processes. The in-process key guard covers
// platforms where a second handle opened by the same process would not conflict; the OS handle covers other
// processes and is reclaimed by the kernel on crash, so a dead holder never leaves a stale lock behind.
public sealed class FileWorkItemExclusiveLock : IWorkItemExclusiveLock
{
    private const string LockKind = "op";
    private static readonly ConcurrentDictionary<string, byte> ActiveKeys = new(WorkItemLockFiles.PathComparer);

    private readonly SafePathGuard _guard;

    public FileWorkItemExclusiveLock(string rootDirectory)
    {
        _guard = new SafePathGuard(rootDirectory);
    }

    public IAsyncDisposable Acquire(string workItemId)
    {
        var lockPath = WorkItemLockFiles.ResolveLockPath(_guard, workItemId, LockKind);
        if (!ActiveKeys.TryAdd(lockPath, 0))
        {
            throw WorkItemConcurrencyException.OperationInProgress(workItemId);
        }

        var handle = OpenOrReleaseKey(lockPath);
        if (handle is null)
        {
            ActiveKeys.TryRemove(lockPath, out _);
            throw WorkItemConcurrencyException.OperationInProgress(workItemId);
        }

        return new Lease(lockPath, handle);
    }

    private static FileStream? OpenOrReleaseKey(string lockPath)
    {
        try
        {
            return WorkItemLockFiles.TryOpenExclusive(lockPath);
        }
        catch
        {
            ActiveKeys.TryRemove(lockPath, out _);
            throw;
        }
    }

    private sealed class Lease(string lockPath, FileStream handle) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await handle.DisposeAsync().ConfigureAwait(false);
            ActiveKeys.TryRemove(lockPath, out _);
        }
    }
}
