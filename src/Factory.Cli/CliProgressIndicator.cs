using System.Diagnostics;

namespace Factory.Cli;

/// <summary>
/// Emits periodic progress heartbeats exclusively to stderr while waiting for long-running LLM or workflow calls.
/// </summary>
public sealed class CliProgressIndicator : IAsyncDisposable
{
    private readonly TextWriter _stderr;
    private readonly string _operationLabel;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _cts;
    private readonly Task _loopTask;

    private CliProgressIndicator(
        TextWriter stderr,
        string operationLabel,
        TimeSpan interval,
        CancellationToken parentToken)
    {
        _stderr = stderr;
        _operationLabel = operationLabel;
        _interval = interval;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        _loopTask = RunAsync();
    }

    public static CliProgressIndicator Start(
        TextWriter stderr,
        string operationLabel,
        TimeSpan interval,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationLabel);

        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), "Progress interval must be greater than zero.");
        }

        return new CliProgressIndicator(stderr, operationLabel.Trim(), interval, cancellationToken);
    }

    private async Task RunAsync()
    {
        var stopwatch = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(_interval);

        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                var elapsedSeconds = Math.Max(1, (int)Math.Round(stopwatch.Elapsed.TotalSeconds));
                await _stderr.WriteLineAsync($"[progress] {_operationLabel} ({elapsedSeconds}s)").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown when the awaited operation completes or is cancelled.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loopTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during disposal.
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
