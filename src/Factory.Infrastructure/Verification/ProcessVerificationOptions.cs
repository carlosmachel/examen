namespace Factory.Infrastructure.Verification;

public sealed record ProcessVerificationOptions
{
    public ProcessVerificationOptions(
        string workspaceRoot,
        string? logDirectory = null,
        TimeSpan? defaultTimeout = null,
        int maxSummaryLength = 512,
        int maxDiagnosticLines = 4)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new ArgumentException("Workspace root must not be empty.", nameof(workspaceRoot));
        }

        var timeout = defaultTimeout ?? TimeSpan.FromMinutes(5);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultTimeout), "Default timeout must be positive.");
        }

        if (maxSummaryLength < 128)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSummaryLength), "MaxSummaryLength must be at least 128 characters.");
        }

        if (maxDiagnosticLines < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDiagnosticLines), "MaxDiagnosticLines must be at least 1.");
        }

        WorkspaceRoot = workspaceRoot;
        LogDirectory = string.IsNullOrWhiteSpace(logDirectory)
            ? Path.Combine(Path.GetFullPath(workspaceRoot), ".factory", "verification-logs")
            : logDirectory;
        DefaultTimeout = timeout;
        MaxSummaryLength = maxSummaryLength;
        MaxDiagnosticLines = maxDiagnosticLines;
    }

    public string WorkspaceRoot { get; }
    public string LogDirectory { get; }
    public TimeSpan DefaultTimeout { get; }
    public int MaxSummaryLength { get; }
    public int MaxDiagnosticLines { get; }
}
