using Examen.Core.Domain;

namespace Examen.Agents.Native;

public sealed record NativeCodingAgentOptions
{
    public const int DefaultMaxIterationsPerRequest = 25;
    public static readonly TimeSpan DefaultExecutionTimeout = TimeSpan.FromMinutes(5);

    public const string DefaultSystemInstructions =
        "You are a disciplined software engineering coding agent operating inside a strictly confined workspace. " +
        "Use only the provided file tools (list_files, read_file, write_file, edit_file, delete_file) to inspect and modify files. " +
        "Implement ALL requirements from the approved Spec, and ADR when present, completely, together with real automated tests that validate the actual behavior and edge cases. " +
        "NEVER leave stubs, placeholders, NotImplementedException, TODOs, or empty/trivial template tests. " +
        "NEVER downgrade TargetFramework or create, duplicate, or disable unsolicited .sln, .slnx, or .csproj files. " +
        "When you need to remove wrong, duplicate, or obsolete files inside the workspace (e.g., resolving duplicate project/solution conflicts like MSB1011), use delete_file safely. " +
        "Do not assume build or test outcomes; an external deterministic verifier runs after your pass. " +
        "Provide a concise final summary of the changes you made.";

    private string _systemInstructions = DefaultSystemInstructions;

    public NativeCodingAgentOptions(
        int maxIterationsPerRequest = DefaultMaxIterationsPerRequest,
        TimeSpan? executionTimeout = null,
        int maxListEntries = 200,
        int maxReadLines = 250,
        int maxReadBytes = 32 * 1024,
        int maxWriteBytes = 256 * 1024,
        int maxSummaryLength = 600)
    {
        if (maxIterationsPerRequest < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxIterationsPerRequest),
                "MaxIterationsPerRequest must be at least 1.");
        }

        var timeout = executionTimeout ?? DefaultExecutionTimeout;
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(executionTimeout),
                "ExecutionTimeout must be greater than zero.");
        }

        if (maxListEntries < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxListEntries),
                "MaxListEntries must be at least 1.");
        }

        if (maxReadLines < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxReadLines),
                "MaxReadLines must be at least 1.");
        }

        if (maxReadBytes < 256)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxReadBytes),
                "MaxReadBytes must be at least 256 bytes.");
        }

        if (maxWriteBytes < 256)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxWriteBytes),
                "MaxWriteBytes must be at least 256 bytes.");
        }

        if (maxSummaryLength < 64)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxSummaryLength),
                "MaxSummaryLength must be at least 64 characters.");
        }

        MaxIterationsPerRequest = maxIterationsPerRequest;
        ExecutionTimeout = timeout;
        MaxListEntries = maxListEntries;
        MaxReadLines = maxReadLines;
        MaxReadBytes = maxReadBytes;
        MaxWriteBytes = maxWriteBytes;
        MaxSummaryLength = maxSummaryLength;
    }

    public int MaxIterationsPerRequest { get; }
    public TimeSpan ExecutionTimeout { get; }
    public int MaxListEntries { get; }
    public int MaxReadLines { get; }
    public int MaxReadBytes { get; }
    public int MaxWriteBytes { get; }
    public int MaxSummaryLength { get; }

    public string SystemInstructions
    {
        get => _systemInstructions;
        init => _systemInstructions = string.IsNullOrWhiteSpace(value)
            ? DefaultSystemInstructions
            : value.Trim();
    }

    public ProtectedPathPolicy? ProtectedPaths { get; init; }
}
