namespace Examen.Core.Domain;

// ADR-018: raised when a save would overwrite a newer persisted version (optimistic CAS) or when another
// operation already holds the work item's exclusive lock. Nothing is written in either case.
public sealed class WorkItemConcurrencyException : InvalidOperationException
{
    public WorkItemConcurrencyException(
        string workItemId,
        long? expectedVersion,
        long? actualVersion,
        bool isActiveOperationLock,
        string message)
        : base(message)
    {
        WorkItemId = workItemId;
        ExpectedVersion = expectedVersion;
        ActualVersion = actualVersion;
        IsActiveOperationLock = isActiveOperationLock;
    }

    public string WorkItemId { get; }
    public long? ExpectedVersion { get; }
    public long? ActualVersion { get; }
    public bool IsActiveOperationLock { get; }

    public static WorkItemConcurrencyException VersionConflict(string workItemId, long expectedVersion, long actualVersion) =>
        new(
            workItemId,
            expectedVersion,
            actualVersion,
            isActiveOperationLock: false,
            $"Work item '{workItemId}' was modified concurrently (expected version {expectedVersion}, found {actualVersion}). " +
            "Nothing was overwritten; reload the work item and retry.");

    public static WorkItemConcurrencyException OperationInProgress(string workItemId) =>
        new(
            workItemId,
            expectedVersion: null,
            actualVersion: null,
            isActiveOperationLock: true,
            $"Work item '{workItemId}' is locked by another active operation (run, accept or reject). Retry after it finishes.");

    public static WorkItemConcurrencyException StoreLockUnavailable(string workItemId) =>
        new(
            workItemId,
            expectedVersion: null,
            actualVersion: null,
            isActiveOperationLock: true,
            $"Work item '{workItemId}' could not be saved: another writer kept its store lock busy. Nothing was written; retry.");
}
