using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Security;

namespace Factory.Infrastructure.Verification;

public sealed class ProcessVerificationStepRunner : IVerificationStepRunner
{
    private static readonly TimeSpan PostKillWaitGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PostKillOutputDrainGrace = TimeSpan.FromSeconds(2);

    private readonly ProcessVerificationOptions _options;
    private readonly SafePathGuard _workspaceGuard;

    public ProcessVerificationStepRunner(ProcessVerificationOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _workspaceGuard = new SafePathGuard(_options.WorkspaceRoot);
    }

    public async Task<VerificationStepResult> RunStepAsync(
        VerificationStepRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Target);
        ArgumentNullException.ThrowIfNull(request.Step);

        cancellationToken.ThrowIfCancellationRequested();

        var stopwatch = Stopwatch.StartNew();
        var stepName = string.IsNullOrWhiteSpace(request.Step.Name) ? "step" : request.Step.Name.Trim();
        var executable = request.Step.Executable?.Trim() ?? string.Empty;
        var arguments = request.Step.Arguments ?? [];
        var commandHeader = BuildCommandHeader(executable, arguments);

        if (string.IsNullOrWhiteSpace(executable))
        {
            stopwatch.Stop();
            return CreateControlledFailure(
                stepName,
                commandHeader,
                stopwatch.Elapsed,
                "Verification step executable must not be empty.");
        }

        var effectiveTimeout = request.Timeout ?? request.Step.Timeout ?? _options.DefaultTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            stopwatch.Stop();
            return CreateControlledFailure(
                stepName,
                commandHeader,
                stopwatch.Elapsed,
                "Configured verification timeout must be greater than zero.");
        }

        string resolvedWorkingDirectory;
        try
        {
            resolvedWorkingDirectory = _workspaceGuard.ResolveDirectory(request.Target.WorkingDirectory);
        }
        catch (Exception ex) when (ex is PathTraversalException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            stopwatch.Stop();
            return CreateControlledFailure(
                stepName,
                commandHeader,
                stopwatch.Elapsed,
                $"Invalid WorkingDirectory '{request.Target.WorkingDirectory}': {ex.Message}");
        }

        if (!Directory.Exists(resolvedWorkingDirectory))
        {
            stopwatch.Stop();
            return CreateControlledFailure(
                stepName,
                commandHeader,
                stopwatch.Elapsed,
                $"WorkingDirectory does not exist: '{request.Target.WorkingDirectory}'.");
        }

        if (!string.IsNullOrWhiteSpace(request.Target.TargetPath))
        {
            try
            {
                _ = _workspaceGuard.ResolveWithinRoot(resolvedWorkingDirectory, request.Target.TargetPath);
            }
            catch (Exception ex) when (ex is PathTraversalException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                stopwatch.Stop();
                return CreateControlledFailure(
                    stepName,
                    commandHeader,
                    stopwatch.Elapsed,
                    $"Invalid TargetPath '{request.Target.TargetPath}': {ex.Message}");
            }
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = resolvedWorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                stopwatch.Stop();
                return CreateControlledFailure(
                    stepName,
                    commandHeader,
                    stopwatch.Elapsed,
                    $"Failed to start process '{executable}'.");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            stopwatch.Stop();
            return CreateControlledFailure(
                stepName,
                commandHeader,
                stopwatch.Elapsed,
                $"Failed to start process '{executable}': {ex.Message}");
        }

        // Start reading stdout/stderr asynchronously before WaitForExitAsync to prevent pipe buffer deadlocks.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var timedOut = false;
        int? exitCode = null;
        string stdout;
        string stderr;

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            exitCode = process.ExitCode;

            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            stdout = stdoutTask.Result;
            stderr = stderrTask.Result;
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            await WaitBrieflyAfterKillAsync(process).ConfigureAwait(false);

            (stdout, stderr) = await DrainOutputWithTimeoutAsync(stdoutTask, stderrTask).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    $"Verification step '{stepName}' was cancelled.",
                    cancellationToken);
            }

            timedOut = true;
        }

        stopwatch.Stop();
        var succeeded = !timedOut && exitCode == 0;

        var (logFilePath, logWriteError) = await TryWriteLogAsync(
            request.WorkItemId,
            stepName,
            commandHeader,
            resolvedWorkingDirectory,
            succeeded,
            exitCode,
            timedOut,
            stopwatch.Elapsed,
            stdout,
            stderr).ConfigureAwait(false);

        var summary = BuildSummary(
            stepName,
            commandHeader,
            succeeded,
            exitCode,
            timedOut,
            stopwatch.Elapsed,
            stdout,
            stderr,
            logFilePath,
            logWriteError);

        return new VerificationStepResult(
            StepName: stepName,
            CommandHeader: commandHeader,
            Succeeded: succeeded,
            ExitCode: exitCode,
            TimedOut: timedOut,
            Duration: stopwatch.Elapsed,
            Summary: summary,
            LogFilePath: logFilePath,
            LogWriteError: logWriteError);
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        catch (Win32Exception)
        {
            // Process already terminating or access denied after exit.
        }
        catch (NotSupportedException)
        {
            // Best-effort process tree kill.
        }
    }

    private static async Task WaitBrieflyAfterKillAsync(Process process)
    {
        try
        {
            using var graceCts = new CancellationTokenSource(PostKillWaitGrace);
            await process.WaitForExitAsync(graceCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort wait after killing process tree.
        }
    }

    private static async Task<(string Stdout, string Stderr)> DrainOutputWithTimeoutAsync(
        Task<string> stdoutTask,
        Task<string> stderrTask)
    {
        _ = stdoutTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        try
        {
            var allOutputs = Task.WhenAll(stdoutTask, stderrTask);
            var completed = await Task.WhenAny(allOutputs, Task.Delay(PostKillOutputDrainGrace)).ConfigureAwait(false);
            if (completed == allOutputs)
            {
                await allOutputs.ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore stream faults after forced kill.
        }

        var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
        var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
        return (stdout, stderr);
    }

    private async Task<(string? LogFilePath, string? LogWriteError)> TryWriteLogAsync(
        string workItemId,
        string stepName,
        string commandHeader,
        string workingDirectory,
        bool succeeded,
        int? exitCode,
        bool timedOut,
        TimeSpan duration,
        string stdout,
        string stderr)
    {
        try
        {
            var logGuard = new SafePathGuard(_options.LogDirectory);
            Directory.CreateDirectory(logGuard.RootDirectory);

            var safeWorkItem = SanitizeIdentifier(workItemId, "workitem");
            var safeStep = SanitizeIdentifier(stepName, "step");
            var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);
            var uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
            var logFilePath = logGuard.ResolveSafeFileName($"{safeWorkItem}-{safeStep}-{timestamp}-{uniqueSuffix}", ".log");

            var builder = new StringBuilder();
            builder.AppendLine($"WorkItemId: {workItemId}");
            builder.AppendLine($"Step: {stepName}");
            builder.AppendLine($"Command: {commandHeader}");
            builder.AppendLine($"WorkingDirectory: {workingDirectory}");
            builder.AppendLine($"Succeeded: {succeeded}");
            builder.AppendLine($"ExitCode: {(exitCode.HasValue ? exitCode.Value.ToString(CultureInfo.InvariantCulture) : "n/a")}");
            builder.AppendLine($"TimedOut: {timedOut}");
            builder.AppendLine($"DurationMs: {duration.TotalMilliseconds.ToString("0.00", CultureInfo.InvariantCulture)}");
            builder.AppendLine($"TimestampUtc: {DateTimeOffset.UtcNow:O}");
            builder.AppendLine();
            builder.AppendLine("=== STDOUT ===");
            builder.AppendLine(stdout);
            builder.AppendLine("=== STDERR ===");
            builder.AppendLine(stderr);

            await File.WriteAllTextAsync(logFilePath, builder.ToString(), Encoding.UTF8).ConfigureAwait(false);
            return (logFilePath, null);
        }
        catch (Exception ex)
        {
            return (null, $"Failed to write verification log: {ex.Message}");
        }
    }

    private VerificationStepResult CreateControlledFailure(
        string stepName,
        string commandHeader,
        TimeSpan duration,
        string reason)
    {
        var durationText = duration.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture);
        var summary = Truncate(
            $"[{stepName}] FAILED (exit=n/a, duration={durationText}s) | cmd: {commandHeader} | diagnostic: {reason}",
            _options.MaxSummaryLength);

        return new VerificationStepResult(
            StepName: stepName,
            CommandHeader: commandHeader,
            Succeeded: false,
            ExitCode: null,
            TimedOut: false,
            Duration: duration,
            Summary: summary,
            LogFilePath: null,
            LogWriteError: null);
    }

    private string BuildSummary(
        string stepName,
        string commandHeader,
        bool succeeded,
        int? exitCode,
        bool timedOut,
        TimeSpan duration,
        string stdout,
        string stderr,
        string? logFilePath,
        string? logWriteError)
    {
        var status = timedOut ? "TIMED_OUT" : succeeded ? "SUCCEEDED" : "FAILED";
        var exitText = exitCode.HasValue ? exitCode.Value.ToString(CultureInfo.InvariantCulture) : "n/a";
        var durationText = duration.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture);

        var header = $"[{stepName}] {status} (exit={exitText}, duration={durationText}s) | cmd: {commandHeader}";
        var logRef = !string.IsNullOrWhiteSpace(logFilePath)
            ? $" | log: {logFilePath}"
            : !string.IsNullOrWhiteSpace(logWriteError)
                ? $" | log_error: {Truncate(logWriteError, 120)}"
                : string.Empty;

        if (succeeded)
        {
            return header + logRef;
        }

        var diagnostic = timedOut
            ? "Process exceeded configured timeout and entire process tree was terminated."
            : ExtractConciseDiagnostic(stdout, stderr);

        if (string.IsNullOrWhiteSpace(diagnostic))
        {
            return header + logRef;
        }

        var availableForDiagnostic = Math.Max(64, _options.MaxSummaryLength - header.Length - " | diagnostic: ".Length);
        var boundedDiagnostic = Truncate(diagnostic, availableForDiagnostic);
        return $"{header} | diagnostic: {boundedDiagnostic}{logRef}";
    }

    private string ExtractConciseDiagnostic(string stdout, string stderr)
    {
        var selected = new List<string>(_options.MaxDiagnosticLines);

        CollectRelevantLines(stderr, selected, prioritizeKeywords: false);

        if (selected.Count < _options.MaxDiagnosticLines)
        {
            CollectRelevantLines(stdout, selected, prioritizeKeywords: true);
        }

        if (selected.Count == 0)
        {
            CollectTailLines(stdout, selected);
        }

        return string.Join(" ; ", selected);
    }

    private void CollectRelevantLines(string source, List<string> destination, bool prioritizeKeywords)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        using var reader = new StringReader(source);
        string? line;
        while ((line = reader.ReadLine()) is not null && destination.Count < _options.MaxDiagnosticLines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (prioritizeKeywords && !LooksLikeDiagnosticLine(trimmed))
            {
                continue;
            }

            destination.Add(Truncate(trimmed, 140));
        }
    }

    private void CollectTailLines(string source, List<string> destination)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        var nonEmptyLines = source
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var startIndex = Math.Max(0, nonEmptyLines.Length - _options.MaxDiagnosticLines);
        for (var i = startIndex; i < nonEmptyLines.Length && destination.Count < _options.MaxDiagnosticLines; i++)
        {
            destination.Add(Truncate(nonEmptyLines[i], 140));
        }
    }

    private static bool LooksLikeDiagnosticLine(string line) =>
        line.Contains("error", StringComparison.OrdinalIgnoreCase)
        || line.Contains("fail", StringComparison.OrdinalIgnoreCase)
        || line.Contains("exception", StringComparison.OrdinalIgnoreCase);

    private static string BuildCommandHeader(string executable, IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0)
        {
            return Truncate(executable, 200);
        }

        var formattedArgs = arguments.Select(arg =>
            arg.Any(char.IsWhiteSpace) ? $"\"{arg}\"" : arg);

        return Truncate($"{executable} {string.Join(' ', formattedArgs)}", 200);
    }

    private static string SanitizeIdentifier(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var buffer = new StringBuilder(Math.Min(value.Length, 48));
        foreach (var ch in value.Trim())
        {
            if (buffer.Length >= 48)
            {
                break;
            }

            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            {
                buffer.Append(ch);
            }
            else
            {
                buffer.Append('_');
            }
        }

        return buffer.Length > 0 ? buffer.ToString() : fallback;
    }

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
        {
            return text;
        }

        if (maxLength <= 3)
        {
            return text[..maxLength];
        }

        return string.Concat(text.AsSpan(0, maxLength - 3), "...");
    }
}
