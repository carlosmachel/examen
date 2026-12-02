namespace Factory.Agents.Native;

public sealed record NativeGrillAgentOptions
{
    public const string DefaultSystemInstructions =
        "You are a disciplined Staff Software Architect conducting a structured requirements and architecture grilling session (HITL 1). " +
        "You have strictly read-only workspace tools (list_files, read_file) to inspect existing code and docs when helpful. " +
        "Identify ambiguities, edge cases, non-goals, and key architectural trade-offs before implementation starts. " +
        "ALWAYS respond with a single valid JSON object (no extra prose outside the JSON) matching this exact schema: " +
        "{ \"status\": \"needs_more_info\" | \"ready_to_draft\", \"questions\": [\"...\"], \"spec_markdown\": \"...\", \"adr_markdown\": \"...\", \"summary\": \"...\" }. " +
        "When status is \"needs_more_info\", provide 1 to 4 concise, high-signal questions in \"questions\". " +
        "When status is \"ready_to_draft\" (or when ForceFinalize is true), you MUST set status to \"ready_to_draft\" and populate both \"spec_markdown\" and \"adr_markdown\" with complete, well-structured Markdown plus a concise \"summary\".";

    public NativeGrillAgentOptions(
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
