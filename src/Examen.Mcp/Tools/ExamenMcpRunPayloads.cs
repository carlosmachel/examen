using Examen.Core.Domain;
using Examen.Mcp.Runs;

namespace Examen.Mcp.Tools;

internal static class ExamenMcpRunPayloads
{
    public static object CreateStartPayload(McpBackgroundRunSnapshot snapshot) =>
        new
        {
            runId = snapshot.RunId,
            workItemId = snapshot.WorkItemId,
            status = FormatStatus(snapshot.Status),
            initialState = snapshot.InitialState,
            startedAtUtc = snapshot.StartedAtUtc
        };

    public static object CreateRunPayload(McpBackgroundRunSnapshot snapshot, WorkItemContext? workItem) =>
        new
        {
            runId = snapshot.RunId,
            workItemId = snapshot.WorkItemId,
            status = FormatStatus(snapshot.Status),
            initialState = snapshot.InitialState,
            startedAtUtc = snapshot.StartedAtUtc,
            completedAtUtc = snapshot.CompletedAtUtc,
            elapsedMs = snapshot.ElapsedMs,
            latestProgressMessage = snapshot.LatestProgressMessage,
            errorKind = snapshot.ErrorKind,
            error = snapshot.Error,
            workItem = workItem is null ? null : ExamenMcpJson.CreateStatusPayload(workItem)
        };

    public static string FormatStatus(McpBackgroundRunStatus status) => status switch
    {
        McpBackgroundRunStatus.Running => "running",
        McpBackgroundRunStatus.Completed => "completed",
        McpBackgroundRunStatus.Failed => "failed",
        _ => "cancelled"
    };
}
