using System.Security.Cryptography;
using Examen.Core.Domain;
using Examen.Orchestrator.Application;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;

namespace Examen.Mcp.Runs;

// ADR-018: owns every run of this MCP server process. Synchronous examen_run calls and background runs share one
// single-flight registry keyed by (canonical state dir, work item id); background runs are additionally capped, and
// finished ones are kept in a bounded FIFO history. Run handles live only as long as this process.
public sealed class McpBackgroundRunManager : IHostedService, IAsyncDisposable
{
    private static readonly StringComparer KeyComparer = OperatingSystem.IsLinux()
        ? StringComparer.Ordinal
        : StringComparer.OrdinalIgnoreCase;

    private readonly ExamenRunApplicationService _runService;
    private readonly McpBackgroundRunOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, McpBackgroundRun> _runsById = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeKeys = new(KeyComparer);
    private readonly Queue<McpBackgroundRun> _finishedRuns = new();
    private int _activeBackgroundRuns;
    private bool _stopping;
    private bool _disposed;

    public McpBackgroundRunManager(
        ExamenRunApplicationService runService,
        McpBackgroundRunOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _runService = runService ?? throw new ArgumentNullException(nameof(runService));
        _options = options ?? new McpBackgroundRunOptions();
        _options.Validate(nameof(options));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int ActiveRunCount
    {
        get
        {
            lock (_gate)
            {
                return _activeBackgroundRuns;
            }
        }
    }

    public int RetainedFinishedRunCount
    {
        get
        {
            lock (_gate)
            {
                return _finishedRuns.Count;
            }
        }
    }

    // A synchronous examen_run occupies the same single-flight slot as a background run for its whole duration.
    public IAsyncDisposable EnterSynchronousRun(string stateDir, string workItemId)
    {
        var key = CreateSingleFlightKey(stateDir, workItemId);
        lock (_gate)
        {
            EnsureNotStopping();
            EnsureSingleFlightAvailable(key, workItemId);
            _activeKeys.Add(key);
        }

        return new SynchronousSlot(this, key);
    }

    public async Task<McpBackgroundRunSnapshot> StartRunAsync(
        RunWorkItemRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var workItem = await ExamenRunApplicationService.PreflightAsync(request, cancellationToken).ConfigureAwait(false);
        if (!workItem.CanRunAutonomousStep)
        {
            throw new McpException(
                $"Work item '{workItem.Id}' is in state '{workItem.State}', which has no autonomous step to run. " +
                "Only Implementing, Verifying and Reviewing can be started; human checkpoints are decided with the HITL tools.");
        }

        var run = Register(request, workItem.State);
        _ = Task.Run(() => ExecuteAsync(run), CancellationToken.None);
        return run.ToSnapshot();
    }

    public McpBackgroundRunSnapshot GetSnapshot(string runId) => GetRequiredRun(runId).ToSnapshot();

    // Waits for the run to finish or for the wait budget to elapse, forwarding live progress meanwhile.
    public async Task<McpBackgroundRunSnapshot> WaitAsync(
        string runId,
        TimeSpan wait,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default)
    {
        var run = GetRequiredRun(runId);
        if (wait > TimeSpan.Zero && !run.IsFinished)
        {
            using var subscription = progress is null ? null : run.Subscribe(progress);
            await WaitForCompletionAsync(run.Completion, wait, cancellationToken).ConfigureAwait(false);
        }

        return run.ToSnapshot();
    }

    public async Task<McpBackgroundRunSnapshot> CancelAsync(
        string runId,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        var run = GetRequiredRun(runId);
        run.RequestCancellation();
        if (wait > TimeSpan.Zero)
        {
            await WaitForCompletionAsync(run.Completion, wait, cancellationToken).ConfigureAwait(false);
        }

        return run.ToSnapshot();
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => ShutdownAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync(CancellationToken.None).ConfigureAwait(false);

        McpBackgroundRun[] finished;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            finished = [.. _runsById.Values.Where(static run => run.IsFinished)];
        }

        foreach (var run in finished)
        {
            run.Dispose();
        }
    }

    // ADR-018: cancel every active run, then give them a bounded grace period to persist their FinOps telemetry and
    // stop their child processes before the host goes away.
    private async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        McpBackgroundRun[] active;
        lock (_gate)
        {
            _stopping = true;
            active = [.. _runsById.Values.Where(static run => !run.IsFinished)];
        }

        if (active.Length == 0)
        {
            return;
        }

        foreach (var run in active)
        {
            run.RequestCancellation();
        }

        try
        {
            await WaitForCompletionAsync(
                Task.WhenAll(active.Select(static run => run.Completion)),
                _options.ShutdownGracePeriod,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host forced shutdown before the grace period ended; the runs were already signalled to cancel.
        }
    }

    private McpBackgroundRun Register(RunWorkItemRequest request, WorkItemState initialState)
    {
        var key = CreateSingleFlightKey(request.StateDir, request.WorkItemId);
        lock (_gate)
        {
            EnsureNotStopping();
            EnsureSingleFlightAvailable(key, request.WorkItemId);
            if (_activeBackgroundRuns >= _options.MaxConcurrentRuns)
            {
                throw new McpException(
                    $"Background run limit reached ({_options.MaxConcurrentRuns} active runs). " +
                    "Wait for a run to finish (examen_run_status) or cancel one (examen_run_cancel) before starting another.");
            }

            var run = new McpBackgroundRun(CreateRunId(), key, request, initialState, _timeProvider);
            _runsById.Add(run.RunId, run);
            _activeKeys.Add(key);
            _activeBackgroundRuns++;
            return run;
        }
    }

    private async Task ExecuteAsync(McpBackgroundRun run)
    {
        var (status, result, errorKind, error) = await RunAndClassifyAsync(run).ConfigureAwait(false);

        // The slot is released before completion is signalled, so a caller that observed the finished status can
        // immediately start the next run of the same work item.
        McpBackgroundRun[] evicted;
        lock (_gate)
        {
            _activeKeys.Remove(run.SingleFlightKey);
            _activeBackgroundRuns--;
            _finishedRuns.Enqueue(run);
            evicted = EvictOverflowingHistory();
        }

        run.Finish(status, result, errorKind, error);
        foreach (var stale in evicted)
        {
            stale.Dispose();
        }
    }

    private async Task<(McpBackgroundRunStatus Status, WorkItemContext? Result, string? ErrorKind, string? Error)> RunAndClassifyAsync(
        McpBackgroundRun run)
    {
        try
        {
            var result = await _runService
                .RunAsync(run.Request, execute => execute(run), run.CancellationToken)
                .ConfigureAwait(false);
            return (McpBackgroundRunStatus.Completed, result, null, null);
        }
        catch (OperationCanceledException) when (run.CancellationToken.IsCancellationRequested)
        {
            return (McpBackgroundRunStatus.Cancelled, null, null, null);
        }
        catch (Exception ex)
        {
            var (kind, message) = McpRunErrorSanitizer.Describe(ex);
            return (McpBackgroundRunStatus.Failed, null, kind, message);
        }
    }

    private McpBackgroundRun[] EvictOverflowingHistory()
    {
        var evicted = new List<McpBackgroundRun>();
        while (_finishedRuns.Count > _options.MaxRetainedCompletedRuns)
        {
            var oldest = _finishedRuns.Dequeue();
            _runsById.Remove(oldest.RunId);
            evicted.Add(oldest);
        }

        return [.. evicted];
    }

    private McpBackgroundRun GetRequiredRun(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            throw new McpException("'runId' must not be empty.");
        }

        lock (_gate)
        {
            if (_runsById.TryGetValue(runId.Trim(), out var run))
            {
                return run;
            }
        }

        throw new McpException(
            $"Unknown runId '{runId}'. Run handles live only as long as this MCP server process and finished runs are " +
            "evicted after the retention limit; use examen_status for the durable work item state.");
    }

    private void EnsureNotStopping()
    {
        if (_stopping)
        {
            throw new McpException("The Examen MCP server is shutting down and does not accept new runs.");
        }
    }

    private void EnsureSingleFlightAvailable(string key, string workItemId)
    {
        if (_activeKeys.Contains(key))
        {
            throw new McpException(
                $"Work item '{workItemId}' already has an active run in this state directory. " +
                "Wait for it with examen_run_status or stop it with examen_run_cancel.");
        }
    }

    private void ReleaseSynchronousSlot(string key)
    {
        lock (_gate)
        {
            _activeKeys.Remove(key);
        }
    }

    private static string CreateSingleFlightKey(string stateDir, string workItemId)
    {
        if (string.IsNullOrWhiteSpace(workItemId))
        {
            throw new McpException("'workItemId' must not be empty.");
        }

        var canonicalStateRoot = ControlDataPlaneGuard.ResolveCanonicalStateRoot(stateDir);
        return $"{canonicalStateRoot}\n{workItemId.Trim()}";
    }

    // 128 random bits: a runId cannot be guessed to cancel or read someone else's run.
    private static string CreateRunId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private async Task WaitForCompletionAsync(Task completion, TimeSpan wait, CancellationToken cancellationToken)
    {
        try
        {
            await completion.WaitAsync(wait, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The wait budget elapsed; callers report the run's current status.
        }
    }

    private sealed class SynchronousSlot(McpBackgroundRunManager manager, string key) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                manager.ReleaseSynchronousSlot(key);
            }

            return ValueTask.CompletedTask;
        }
    }
}
