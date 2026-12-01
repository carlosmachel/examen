namespace Factory.Agents.Native;

public sealed record NativeCodingAgentOptions
{
    public const string DefaultSystemInstructions =
        "You are a focused coding agent operating inside a strictly confined workspace. " +
        "Use only the provided file tools (list_files, read_file, write_file, edit_file) to inspect and modify files. " +
        "Do not assume build or test outcomes; an external deterministic verifier runs after your pass. " +
        "Provide a concise final summary of the changes you made.";

    public NativeCodingAgentOptions(
        int maxIterationsPerRequest = 12,
        TimeSpan? executionTimeout = null,
        int maxListEntries = 200,
        int maxReadLines = 250,
        int maxReadBytes = 32 * 1024,
        int maxWriteBytes = 256 * 1024,
        int maxSummaryLength = 600,
        string? systemInstructions = null)
    {
        if (maxIterationsPerRequest < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxIterationsPerRequest),
                "MaxIterationsPerRequest must be at least 1.");
        }

        var timeout = executionTimeout ?? TimeSpan.FromMinutes(3);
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
        SystemInstructions = string.IsNullOrWhiteSpace(systemInstructions)
            ? DefaultSystemInstructions
            : systemInstructions.Trim();
    }

    public int MaxIterationsPerRequest { get; }
    public TimeSpan ExecutionTimeout { get; }
    public int MaxListEntries { get; }
    public int MaxReadLines { get; }
    public int MaxReadBytes { get; }
    public int MaxWriteBytes { get; }
    public int MaxSummaryLength { get; }
    public string SystemInstructions { get; }
}
