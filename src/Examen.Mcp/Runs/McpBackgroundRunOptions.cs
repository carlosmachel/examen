namespace Examen.Mcp.Runs;

public sealed class McpBackgroundRunOptions
{
    public const int DefaultMaxConcurrentRuns = 4;
    public const int DefaultMaxRetainedCompletedRuns = 50;
    public static readonly TimeSpan DefaultShutdownGracePeriod = TimeSpan.FromSeconds(5);

    public int MaxConcurrentRuns { get; init; } = DefaultMaxConcurrentRuns;
    public int MaxRetainedCompletedRuns { get; init; } = DefaultMaxRetainedCompletedRuns;
    public TimeSpan ShutdownGracePeriod { get; init; } = DefaultShutdownGracePeriod;

    internal void Validate(string paramName)
    {
        if (MaxConcurrentRuns < 1)
        {
            throw new ArgumentOutOfRangeException(paramName, "MaxConcurrentRuns must be at least 1.");
        }

        if (MaxRetainedCompletedRuns < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, "MaxRetainedCompletedRuns must not be negative.");
        }

        if (ShutdownGracePeriod < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(paramName, "ShutdownGracePeriod must not be negative.");
        }
    }
}
