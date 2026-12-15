using System.Text.Json;
using System.Text.Json.Serialization;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Security;

namespace Examen.Infrastructure.Persistence;

public sealed class JsonFileWorkItemStore : IWorkItemStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private const string StoreLockKind = "store";
    private const int StoreLockMaxAttempts = 200;
    private static readonly TimeSpan StoreLockRetryDelay = TimeSpan.FromMilliseconds(25);

    private readonly SafePathGuard _pathGuard;

    public JsonFileWorkItemStore(string rootDirectory)
        : this(new SafePathGuard(rootDirectory))
    {
    }

    public JsonFileWorkItemStore(SafePathGuard pathGuard)
    {
        _pathGuard = pathGuard ?? throw new ArgumentNullException(nameof(pathGuard));
    }

    public string RootDirectory => _pathGuard.RootDirectory;

    // ADR-018: optimistic CAS. The check-write-move critical section is serialized per work item, in process by a
    // semaphore and across processes by an exclusive lock file, so the version read from disk cannot change before
    // the new file replaces it.
    public async Task SaveAsync(WorkItemContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var targetPath = _pathGuard.ResolveSafeFileName(context.Id, ".json");
        var targetDirectory = Path.GetDirectoryName(targetPath)
            ?? throw new InvalidOperationException($"Could not determine parent directory for '{targetPath}'.");

        Directory.CreateDirectory(targetDirectory);

        var semaphore = InProcessKeyedSemaphores.For(targetPath);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var storeLock = await AcquireStoreLockAsync(context.Id, cancellationToken).ConfigureAwait(false);
            var diskVersion = await ReadDiskVersionAsync(targetPath, cancellationToken).ConfigureAwait(false);
            var nextVersion = ResolveNextVersion(context, diskVersion);

            await WriteAtomicallyAsync(
                targetDirectory,
                targetPath,
                context.ToSnapshot() with { Version = nextVersion },
                cancellationToken).ConfigureAwait(false);

            context.MarkPersistedVersion(nextVersion);
        }
        finally
        {
            semaphore.Release();
        }
    }

    // diskVersion is null when no file exists yet; 0 marks a legacy pre-ADR-018 file without a version.
    private static long ResolveNextVersion(WorkItemContext context, long? diskVersion)
    {
        var accepted = diskVersion switch
        {
            null => context.Version == 0,
            0 => context.Version == 0 && context.IsLoadedFromSnapshot,
            _ => context.Version == diskVersion
        };

        if (!accepted)
        {
            throw WorkItemConcurrencyException.VersionConflict(context.Id, context.Version, diskVersion ?? 0);
        }

        return (diskVersion ?? 0) + 1;
    }

    private async Task<FileStream> AcquireStoreLockAsync(string workItemId, CancellationToken cancellationToken)
    {
        var lockPath = WorkItemLockFiles.ResolveLockPath(_pathGuard, workItemId, StoreLockKind);
        for (var attempt = 0; attempt < StoreLockMaxAttempts; attempt++)
        {
            if (WorkItemLockFiles.TryOpenExclusive(lockPath) is { } handle)
            {
                return handle;
            }

            await Task.Delay(StoreLockRetryDelay, cancellationToken).ConfigureAwait(false);
        }

        throw WorkItemConcurrencyException.StoreLockUnavailable(workItemId);
    }

    private static async Task<long?> ReadDiskVersionAsync(string targetPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(targetPath))
        {
            return null;
        }

        await using var stream = new FileStream(
            targetPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return document.RootElement.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number
            ? version.GetInt64()
            : 0;
    }

    private static async Task WriteAtomicallyAsync(
        string targetDirectory,
        string targetPath,
        WorkItemSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(targetDirectory, $"{snapshot.Id}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, SerializerOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            DeleteBestEffort(tempPath);
            throw;
        }
    }

    private static void DeleteBestEffort(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp file.
        }
    }

    public async Task<WorkItemContext?> LoadAsync(string workItemId, CancellationToken cancellationToken = default)
    {
        var targetPath = _pathGuard.ResolveSafeFileName(workItemId, ".json");
        if (!File.Exists(targetPath))
        {
            return null;
        }

        await using var stream = new FileStream(
            targetPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);

        var snapshot = await JsonSerializer.DeserializeAsync<WorkItemSnapshot>(
            stream,
            SerializerOptions,
            cancellationToken);

        if (snapshot is null)
        {
            throw new InvalidDataException($"State file '{targetPath}' deserialized to null.");
        }

        return WorkItemContext.FromSnapshot(snapshot);
    }

    public Task<bool> ExistsAsync(string workItemId, CancellationToken cancellationToken = default)
    {
        var targetPath = _pathGuard.ResolveSafeFileName(workItemId, ".json");
        return Task.FromResult(File.Exists(targetPath));
    }
}
