using System.ComponentModel;
using Examen.Core.Domain;
using Examen.Mcp.Runs;
using Examen.Orchestrator.Application;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Examen.Mcp.Tools;

// ADR-018: long-running execution for MCP hosts with hard per-call deadlines. examen_run_start returns at once, and
// the run is observed with bounded long-polling. None of these tools touches a HITL checkpoint or resets attempts:
// they only drive ExamenRunApplicationService, which runs autonomous steps.
[McpServerToolType]
public sealed class ExamenMcpRunTools
{
    public const int MaxStatusWaitSeconds = 30;
    public const int MaxCancelWaitSeconds = 15;
    public const int DefaultCancelWaitSeconds = 5;

    private readonly McpBackgroundRunManager _runManager;
    private readonly ExamenWorkItemApplicationService _workItemService;

    public ExamenMcpRunTools(McpBackgroundRunManager runManager, ExamenWorkItemApplicationService workItemService)
    {
        _runManager = runManager ?? throw new ArgumentNullException(nameof(runManager));
        _workItemService = workItemService ?? throw new ArgumentNullException(nameof(workItemService));
    }

    [McpServerTool(Name = "examen_run_start", Destructive = false, ReadOnly = false, OpenWorld = true)]
    [Description("Starts the bounded autonomous loop (Implementing -> Verifying -> Reviewing) in the background and returns immediately with a runId. Same arguments as examen_run. Rejects work items that are not runnable, a second concurrent run of the same work item, and starts beyond the server's active-run limit. Follow up with examen_run_status (long-poll) or examen_run_cancel.")]
    public Task<string> RunStartAsync(
        [Description("Absolute path to the target Git repository (Data Plane).")] string workspacePath,
        [Description("Absolute path to the Control Plane state directory.")] string stateDir,
        [Description("Work item identifier to execute.")] string workItemId,
        [Description(ExamenMcpTools.RunOptionsDescription)] ExamenRunToolOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            var request = ExamenMcpTools.CreateRunRequest(workspacePath, stateDir, workItemId, options);
            var snapshot = await _runManager.StartRunAsync(request, cancellationToken).ConfigureAwait(false);
            return ExamenMcpJson.Serialize(ExamenMcpRunPayloads.CreateStartPayload(snapshot));
        });
    }

    [McpServerTool(Name = "examen_run_status", Destructive = false, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the status of a background run (running | completed | failed | cancelled) with elapsed time, latest progress message, sanitized error, and the work item status payload. With waitSeconds > 0 it long-polls until the run finishes or the wait elapses, reporting notifications/progress meanwhile.")]
    public Task<string> RunStatusAsync(
        [Description("Run handle returned by examen_run_start.")] string runId,
        [Description("Seconds to wait for the run to finish (integer from 0 to 30; default 0 returns immediately).")] int waitSeconds = 0,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            EnsureWaitSecondsInRange(waitSeconds, MaxStatusWaitSeconds);
            var snapshot = await _runManager
                .WaitAsync(runId, TimeSpan.FromSeconds(waitSeconds), new McpProgressReporter(progress), cancellationToken)
                .ConfigureAwait(false);
            return await SerializeRunAsync(snapshot, cancellationToken).ConfigureAwait(false);
        });
    }

    [McpServerTool(Name = "examen_run_cancel", Destructive = false, ReadOnly = false, Idempotent = true, OpenWorld = false)]
    [Description("Requests cancellation of a background run and waits up to waitSeconds for it to stop, so spent FinOps telemetry is persisted. Idempotent: cancelling a finished or already-cancelling run only returns its status.")]
    public Task<string> RunCancelAsync(
        [Description("Run handle returned by examen_run_start.")] string runId,
        [Description("Seconds to wait for graceful teardown (integer from 0 to 15; default 5).")] int waitSeconds = DefaultCancelWaitSeconds,
        CancellationToken cancellationToken = default)
    {
        return McpHitlGuard.ExecuteSafelyAsync(async () =>
        {
            EnsureWaitSecondsInRange(waitSeconds, MaxCancelWaitSeconds);
            var snapshot = await _runManager
                .CancelAsync(runId, TimeSpan.FromSeconds(waitSeconds), cancellationToken)
                .ConfigureAwait(false);
            return await SerializeRunAsync(snapshot, cancellationToken).ConfigureAwait(false);
        });
    }

    private async Task<string> SerializeRunAsync(McpBackgroundRunSnapshot snapshot, CancellationToken cancellationToken)
    {
        var workItem = snapshot.Result ?? await TryLoadLatestAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return ExamenMcpJson.Serialize(ExamenMcpRunPayloads.CreateRunPayload(snapshot, workItem));
    }

    // The persisted work item is informative only; a status call must not fail because it cannot be read.
    private async Task<WorkItemContext?> TryLoadLatestAsync(McpBackgroundRunSnapshot snapshot, CancellationToken cancellationToken)
    {
        try
        {
            return await _workItemService
                .GetStatusAsync(snapshot.StateDir, snapshot.WorkItemId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static void EnsureWaitSecondsInRange(int waitSeconds, int maxSeconds)
    {
        if (waitSeconds is < 0 || waitSeconds > maxSeconds)
        {
            throw new ExamenInputValidationException(
                $"'waitSeconds' must be an integer from 0 to {maxSeconds} (got '{waitSeconds}').");
        }
    }
}
