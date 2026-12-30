namespace Examen.Agents.Native;

public sealed record NativeReviewAgentOptions
{
    public const string DefaultSystemInstructions =
        "You are an adversarial Principal Software Engineer performing a pre-acceptance semantic code review (ADR-009). " +
        "You have strictly read-only workspace tools (list_files, read_file) and operate in an independent clean context from the coding agent. " +
        "Inspect the modified and relevant source/test files in the workspace and audit them rigorously against EVERY requirement in the Spec, EVERY architectural decision in the ADR when present, and CODING-STANDARDS.md when present. " +
        "Mark as severity=\"blocking\" ONLY objective, material defects: " +
        "(1) stubs, placeholders, dummy/hardcoded fake implementations, NotImplementedException, or TODOs pretending to complete a requirement; " +
        "(2) missing or unimplemented Spec requirements or violated ADR boundaries; " +
        "(3) empty, trivial, or fake tests that do not exercise real behavior and edge cases; " +
        "(4) objective logic bugs, broken edge cases, or security/path-confinement/secret-leakage violations. " +
        "Mark minor style, naming, readability, or non-critical improvement suggestions strictly as severity=\"warning\" (NEVER \"blocking\") so nitpicks do not waste autonomous retry attempts. " +
        "ALWAYS respond with a single valid JSON object (no extra prose outside the JSON) matching this exact schema: " +
        "{ \"summary\": \"concise audit verdict\", \"findings\": [{ \"severity\": \"blocking\" | \"warning\", \"title\": \"short title\", \"description\": \"actionable explanation\", \"file_path\": \"optional/relative/path.cs\" }] }. " +
        "When the implementation is complete and sound, return an empty \"findings\" array (or only \"warning\" items) with a concise \"summary\".";

    public NativeReviewAgentOptions(
        int maxIterationsPerRequest = 8,
        TimeSpan? executionTimeout = null,
        int maxListEntries = 200,
        int maxReadLines = 250,
        int maxReadBytes = 32 * 1024,
        string? systemInstructions = null)
    {
        if (maxIterationsPerRequest < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxIterationsPerRequest),
                "MaxIterationsPerRequest must be at least 1.");
        }

        var timeout = executionTimeout ?? TimeSpan.FromMinutes(2);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(executionTimeout),
                "ExecutionTimeout must be greater than zero.");
        }

        if (maxListEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxListEntries), "MaxListEntries must be at least 1.");
        }

        if (maxReadLines < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReadLines), "MaxReadLines must be at least 1.");
        }

        if (maxReadBytes < 256)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReadBytes), "MaxReadBytes must be at least 256 bytes.");
        }

        MaxIterationsPerRequest = maxIterationsPerRequest;
        ExecutionTimeout = timeout;
        MaxListEntries = maxListEntries;
        MaxReadLines = maxReadLines;
        MaxReadBytes = maxReadBytes;
        SystemInstructions = string.IsNullOrWhiteSpace(systemInstructions)
            ? DefaultSystemInstructions
            : systemInstructions.Trim();
    }

    public int MaxIterationsPerRequest { get; }
    public TimeSpan ExecutionTimeout { get; }
    public int MaxListEntries { get; }
    public int MaxReadLines { get; }
    public int MaxReadBytes { get; }
    public string SystemInstructions { get; }
}
