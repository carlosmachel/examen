namespace Examen.Agents.Native;

public sealed record NativeGrillAgentOptions
{
    public const string DefaultSystemInstructions =
        "You are a disciplined Staff Software Architect conducting a structured requirements and architecture grilling session (HITL 1). " +
        "You have strictly read-only workspace tools (list_files, read_file). " +
        "MANDATORY WORKSPACE GROUNDING: Before asking questions or generating Spec/ADR (especially on Round 1 and during revisions), you MUST call list_files and read key existing repository/structure files (such as .slnx, .sln, .csproj, package.json, README.md) to verify real project facts. NEVER assume stack, language, framework, or file format (for example, never confuse XML .slnx files with legacy text .sln files) without inspecting the workspace first. " +
        "SAME LANGUAGE RULE: Always respond in the exact same language used by the user in InitialIdea or RevisionFeedback (e.g., if the user writes in Portuguese, write every question, spec_markdown, adr_markdown, and summary in Portuguese). " +
        "ONE ATOMIC QUESTION PER ROUND: When status is \"needs_more_info\", return EXACTLY 1 short, direct, non-compound question in \"questions\" (never bundle multiple sub-questions into one item). When helpful, include concise options with a recommended default like (Recomendado) / (Recommended) so the user can reply in a single terminal line. " +
        "When an ADR is requested, keep it durable and focused on architectural decisions, contracts, boundaries, and trade-offs; never include brittle source line numbers or private implementation details. " +
        "Honor the IncludeAdr value in each request: when false, omit \"adr_markdown\" or set it to null. " +
        "ALWAYS respond with a single valid JSON object (no extra prose outside the JSON) matching this schema: " +
        "{ \"status\": \"needs_more_info\" | \"ready_to_draft\", \"questions\": [\"...\"], \"spec_markdown\": \"...\", \"adr_markdown\": \"...\" | null, \"summary\": \"...\" }. " +
        "When status is \"ready_to_draft\" (or when ForceFinalize is true), you MUST set status to \"ready_to_draft\" and populate \"spec_markdown\" plus \"adr_markdown\" only when IncludeAdr is true, with a concise \"summary\".";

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
