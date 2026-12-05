using System.Diagnostics;
using Spectre.Console;

namespace Factory.Cli;

/// <summary>
/// Emits live progress updates exclusively to stderr while waiting for long-running LLM or workflow calls.
/// Uses Spectre.Console single-line spinner in real interactive terminals and clean plain-text PeriodicTimer lines otherwise.
/// </summary>
public sealed class CliProgressIndicator : IProgress<string>, IAsyncDisposable
{
    private readonly TextWriter _stderr;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _cts;
    private readonly Task _loopTask;
    private volatile string _currentStatus;

    private CliProgressIndicator(
        TextWriter stderr,
        string initialStatus,
        TimeSpan interval,
        CancellationToken parentToken)
    {
        _stderr = stderr;
        _currentStatus = initialStatus;
        _interval = interval;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        _loopTask = RunPlainLoopAsync();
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

    public static async Task<T> RunAsync<T>(
        TextWriter stderr,
        string initialStatus,
        TimeSpan interval,
        bool useRichTui,
        Func<IProgress<string>, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        ArgumentException.ThrowIfNullOrWhiteSpace(initialStatus);
        ArgumentNullException.ThrowIfNull(operation);

        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), "Progress interval must be greater than zero.");
        }

        if (!useRichTui)
        {
            await using var plainIndicator = Start(stderr, initialStatus, interval, cancellationToken);
            return await operation(plainIndicator).ConfigureAwait(false);
        }

        var stderrConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Detect,
            ColorSystem = ColorSystemSupport.Detect,
            Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(stderr)
        });

        var currentStatus = initialStatus.Trim();
        var stopwatch = Stopwatch.StartNew();
        T result = default!;

        await stderrConsole
            .Status()
            .AutoRefresh(true)
            .Spinner(Spinner.Known.Dots)
            .SpinnerStyle(Style.Parse("cyan"))
            .StartAsync(FormatSpinnerMarkup(currentStatus, 0), async ctx =>
            {
                var progress = new CallbackProgress(status =>
                {
                    if (!string.IsNullOrWhiteSpace(status))
                    {
                        Volatile.Write(ref currentStatus, status.Trim());
                        var elapsed = (int)stopwatch.Elapsed.TotalSeconds;
                        ctx.Status(FormatSpinnerMarkup(status.Trim(), elapsed));
                    }
                });

                using var tickCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var tickTask = Task.Run(async () =>
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                    try
                    {
                        while (await timer.WaitForNextTickAsync(tickCts.Token).ConfigureAwait(false))
                        {
                            var statusSnapshot = Volatile.Read(ref currentStatus);
                            var elapsed = Math.Max(1, (int)stopwatch.Elapsed.TotalSeconds);
                            ctx.Status(FormatSpinnerMarkup(statusSnapshot, elapsed));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Clean shutdown.
                    }
                }, CancellationToken.None);

                try
                {
                    result = await operation(progress).ConfigureAwait(false);
                }
                finally
                {
                    await tickCts.CancelAsync().ConfigureAwait(false);
                    try
                    {
                        await tickTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected on shutdown.
                    }
                }
            })
            .ConfigureAwait(false);

        return result;
    }

    public void UpdateStatus(string status)
    {
        if (!string.IsNullOrWhiteSpace(status))
        {
            _currentStatus = status.Trim();
        }
    }

    void IProgress<string>.Report(string value) => UpdateStatus(value);

    private async Task RunPlainLoopAsync()
    {
        var stopwatch = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(_interval);

        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                var elapsedSeconds = Math.Max(1, (int)Math.Round(stopwatch.Elapsed.TotalSeconds));
                var statusSnapshot = _currentStatus;
                await _stderr.WriteLineAsync($"[progress] {statusSnapshot} ({elapsedSeconds}s)").ConfigureAwait(false);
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

    private static string FormatSpinnerMarkup(string status, int elapsedSeconds)
    {
        var escaped = Markup.Escape(status);
        return elapsedSeconds > 0
            ? $"[cyan]{escaped}[/] [grey]({elapsedSeconds}s)[/]"
            : $"[cyan]{escaped}[/]";
    }

    private sealed class CallbackProgress(Action<string> callback) : IProgress<string>
    {
        public void Report(string value) => callback(value);
    }
}
