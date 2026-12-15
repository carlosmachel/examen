using Examen.Core.Domain;

namespace Examen.Mcp.Runs;

public enum McpBackgroundRunStatus
{
    Running,
    Completed,
    Failed,
    Cancelled
}

public sealed record McpBackgroundRunSnapshot(
    string RunId,
    string WorkItemId,
    string StateDir,
    McpBackgroundRunStatus Status,
    WorkItemState InitialState,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    long ElapsedMs,
    string? LatestProgressMessage,
    string? Error,
    string? ErrorKind,
    WorkItemContext? Result);
