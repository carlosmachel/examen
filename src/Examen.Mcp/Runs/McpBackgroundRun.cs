using Examen.Core.Domain;
using Examen.Core.Security;
using Examen.Orchestrator.Application;

namespace Examen.Mcp.Runs;

// One background execution of ExamenRunApplicationService.RunAsync. It is also the IProgress<string> handed to the
// run, so every stage/iteration message becomes the latest progress message and reaches live status waiters.
internal sealed class McpBackgroundRun : IProgress<string>, IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeProvider _timeProvider;
    private readonly long _startedTimestamp;
    private readonly List<IProgress<string>> _listeners = [];
    private McpBackgroundRunStatus _status = McpBackgroundRunStatus.Running;
    private DateTimeOffset? _completedAtUtc;
    private long? _elapsedMs;
    private string? _latestProgressMessage;
    private string? _error;
    private string? _errorKind;
    private WorkItemContext? _result;

    public McpBackgroundRun(
        string runId,
        string singleFlightKey,
        RunWorkItemRequest request,
        WorkItemState initialState,
        TimeProvider timeProvider)
    {
        RunId = runId;
        SingleFlightKey = singleFlightKey;
        Request = request;
        InitialState = initialState;
        _timeProvider = timeProvider;
        StartedAtUtc = timeProvider.GetUtcNow();
        _startedTimestamp = timeProvider.GetTimestamp();
        _latestProgressMessage = $"Background run started for work item '{request.WorkItemId}' in state '{initialState}'.";
    }

    public string RunId { get; }
    public string SingleFlightKey { get; }
    public RunWorkItemRequest Request { get; }
    public WorkItemState InitialState { get; }
    public DateTimeOffset StartedAtUtc { get; }
    public CancellationToken CancellationToken => _cancellation.Token;
    public Task Completion => _completion.Task;
    public bool IsFinished => _completion.Task.IsCompleted;

    public void Report(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        IProgress<string>[] listeners;
        lock (_gate)
        {
            _latestProgressMessage = ProviderDiagnosticsSanitizer.RedactSecrets(value.Trim());
            listeners = [.. _listeners];
        }

        foreach (var listener in listeners)
        {
            listener.Report(value);
        }
    }

    public IDisposable Subscribe(IProgress<string> listener)
    {
        lock (_gate)
        {
            _listeners.Add(listener);
        }

        return new Subscription(this, listener);
    }

    // Idempotent: cancelling a finished or already-cancelling run changes nothing.
    public void RequestCancellation()
    {
        if (IsFinished)
        {
            return;
        }

        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Evicted concurrently: the run has already finished.
        }
    }

    public void Finish(McpBackgroundRunStatus status, WorkItemContext? result, string? errorKind, string? error)
    {
        lock (_gate)
        {
            _status = status;
            _result = result;
            _errorKind = errorKind;
            _error = error;
            _completedAtUtc = _timeProvider.GetUtcNow();
            _elapsedMs = (long)_timeProvider.GetElapsedTime(_startedTimestamp).TotalMilliseconds;
            _latestProgressMessage = DescribeFinish(status);
        }

        _completion.TrySetResult();
    }

    public McpBackgroundRunSnapshot ToSnapshot()
    {
        lock (_gate)
        {
            return new McpBackgroundRunSnapshot(
                RunId,
                Request.WorkItemId,
                Request.StateDir,
                _status,
                InitialState,
                StartedAtUtc,
                _completedAtUtc,
                _elapsedMs ?? (long)_timeProvider.GetElapsedTime(_startedTimestamp).TotalMilliseconds,
                _latestProgressMessage,
                _error,
                _errorKind,
                _result);
        }
    }

    public void Dispose() => _cancellation.Dispose();

    private string DescribeFinish(McpBackgroundRunStatus status) => status switch
    {
        McpBackgroundRunStatus.Completed => $"Background run completed for work item '{Request.WorkItemId}'.",
        McpBackgroundRunStatus.Cancelled => $"Background run cancelled for work item '{Request.WorkItemId}'; spent telemetry was persisted.",
        _ => $"Background run failed for work item '{Request.WorkItemId}'."
    };

    private void Unsubscribe(IProgress<string> listener)
    {
        lock (_gate)
        {
            _listeners.Remove(listener);
        }
    }

    private sealed class Subscription(McpBackgroundRun run, IProgress<string> listener) : IDisposable
    {
        public void Dispose() => run.Unsubscribe(listener);
    }
}
