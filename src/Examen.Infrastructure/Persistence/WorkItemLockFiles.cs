using System.Collections.Concurrent;
using Examen.Infrastructure.Security;

namespace Examen.Infrastructure.Persistence;

// ADR-018: lock files live in '<rootDirectory>/.locks/<safeId>.<kind>.lock'. They are never unlinked on release:
// deleting a lock file another process is about to open would let two processes hold "the" lock on different inodes.
internal static class WorkItemLockFiles
{
    public const string LocksDirectoryName = ".locks";

    public static readonly StringComparer PathComparer = OperatingSystem.IsLinux()
        ? StringComparer.Ordinal
        : StringComparer.OrdinalIgnoreCase;

    public static string ResolveLockPath(SafePathGuard guard, string workItemId, string kind)
    {
        var validated = guard.ResolveSafeFileName(workItemId, $".{kind}.lock");
        return Path.Combine(guard.RootDirectory, LocksDirectoryName, Path.GetFileName(validated));
    }

    // Opens the lock file with FileShare.None, which the OS turns into an exclusive lock (flock on Unix) that the
    // kernel releases automatically if the process dies. Returns null when another handle already holds it.
    public static FileStream? TryOpenExclusive(string lockPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }
}

internal static class InProcessKeyedSemaphores
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Semaphores = new(WorkItemLockFiles.PathComparer);

    public static SemaphoreSlim For(string key) => Semaphores.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
}
