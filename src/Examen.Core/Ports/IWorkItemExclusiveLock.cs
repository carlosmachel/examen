namespace Examen.Core.Ports;

// ADR-018: one operation with side effects (run, accept, reject) per work item at a time, across processes.
// Acquire never waits: it throws WorkItemConcurrencyException when the lock is already held.
public interface IWorkItemExclusiveLock
{
    IAsyncDisposable Acquire(string workItemId);
}
