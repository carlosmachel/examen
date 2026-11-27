using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Security;

namespace Factory.Infrastructure.Persistence;

public sealed class JsonFileWorkItemStore : IWorkItemStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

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

    public async Task SaveAsync(WorkItemContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var targetPath = _pathGuard.ResolveSafeFileName(context.Id, ".json");
        var targetDirectory = Path.GetDirectoryName(targetPath)
            ?? throw new InvalidOperationException($"Could not determine parent directory for '{targetPath}'.");

        Directory.CreateDirectory(targetDirectory);

        var tempPath = Path.Combine(targetDirectory, $"{context.Id}.{Guid.NewGuid():N}.tmp");
        var snapshot = context.ToSnapshot();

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
                await JsonSerializer.SerializeAsync(stream, snapshot, SerializerOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of temp file.
                }
            }

            throw;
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
