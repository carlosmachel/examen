using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Core.Security;
using Factory.Infrastructure.Security;

namespace Factory.Infrastructure.Verification;

public sealed class ProcessVerificationStepRunner : IVerificationStepRunner
{
    private static readonly TimeSpan PostKillWaitGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PostKillOutputDrainGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PostExitOutputDrainGrace = TimeSpan.FromSeconds(2);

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
        if (!TryResolveExecution(request, out var execution, out var validationError))
        {
            stopwatch.Stop();
            return CreateControlledFailure(
                execution.StepName,
                execution.CommandHeader,
                stopwatch.Elapsed,
                validationError!);
        }

        using var process = TryStartProcess(execution, out var startError);
        if (process is null)
        {
            stopwatch.Stop();
            return CreateControlledFailure(
                execution.StepName,
                execution.CommandHeader,
                stopwatch.Elapsed,
                startError!);
        }

        var (timedOut, exitCode, stdout, stderr) = await WaitForProcessCompletionAsync(
            process,
            execution,
            cancellationToken).ConfigureAwait(false);

        stopwatch.Stop();
        var succeeded = !timedOut && exitCode == 0;

        var outcome = new StepExecutionOutcome
        {
            WorkItemId = request.WorkItemId,
            StepName = execution.StepName,
            CommandHeader = execution.CommandHeader,
            WorkingDirectory = execution.WorkingDirectory,
            Succeeded = succeeded,
            ExitCode = exitCode,
            TimedOut = timedOut,
            Duration = stopwatch.Elapsed,
            Stdout = stdout,
            Stderr = stderr
        };

        var (logFilePath, logWriteError) = await TryWriteLogAsync(outcome).ConfigureAwait(false);
        var summary = BuildSummary(outcome, logFilePath, logWriteError);

        return new VerificationStepResult(
            StepName: outcome.StepName,
            CommandHeader: outcome.CommandHeader,
            Succeeded: outcome.Succeeded,
            ExitCode: outcome.ExitCode,
            TimedOut: outcome.TimedOut,
            Duration: outcome.Duration,
            Summary: summary,
            LogFilePath: logFilePath,
            LogWriteError: logWriteError);
    }

    private bool TryResolveExecution(
        VerificationStepRequest request,
        out ResolvedStepExecution execution,
        out string? failureReason)
    {
        var stepName = string.IsNullOrWhiteSpace(request.Step.Name) ? "step" : request.Step.Name.Trim();
        var executable = request.Step.Executable?.Trim() ?? string.Empty;
        var arguments = request.Step.Arguments ?? [];
        var commandHeader = BuildCommandHeader(executable, arguments);
        var effectiveTimeout = request.Timeout ?? request.Step.Timeout ?? _options.DefaultTimeout;

        execution = new ResolvedStepExecution(stepName, executable, arguments, commandHeader, string.Empty, effectiveTimeout);

        if (string.IsNullOrWhiteSpace(executable))
        {
            failureReason = "Verification step executable must not be empty.";
            return false;
        }

        if (effectiveTimeout <= TimeSpan.Zero)
        {
            failureReason = "Configured verification timeout must be greater than zero.";
            return false;
        }

        if (!TryResolveWorkingDirectory(request.Target.WorkingDirectory, out var resolvedWorkingDirectory, out failureReason))
        {
            return false;
        }

        if (!TryValidateTargetPath(resolvedWorkingDirectory, request.Target.TargetPath, out failureReason))
        {
            return false;
        }

        execution = execution with { WorkingDirectory = resolvedWorkingDirectory };
        failureReason = null;
        return true;
    }

    private bool TryResolveWorkingDirectory(string workingDirectory, out string resolvedWorkingDirectory, out string? failureReason)
    {
        try
        {
            resolvedWorkingDirectory = _workspaceGuard.ResolveDirectory(workingDirectory);
        }
        catch (Exception ex) when (ex is PathTraversalException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            resolvedWorkingDirectory = string.Empty;
            failureReason = $"Invalid WorkingDirectory '{workingDirectory}': {ex.Message}";
            return false;
        }

        if (!Directory.Exists(resolvedWorkingDirectory))
        {
            failureReason = $"WorkingDirectory does not exist: '{workingDirectory}'.";
            return false;
        }

        failureReason = null;
        return true;
    }

    private bool TryValidateTargetPath(string resolvedWorkingDirectory, string? targetPath, out string? failureReason)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            failureReason = null;
            return true;
        }

        try
        {
            _ = _workspaceGuard.ResolveWithinRoot(resolvedWorkingDirectory, targetPath);
            failureReason = null;
            return true;
        }
        catch (Exception ex) when (ex is PathTraversalException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            failureReason = $"Invalid TargetPath '{targetPath}': {ex.Message}";
            return false;
        }
    }

    // Child processes run LLM-written code (dotnet test, factory_smoke_test), so they must never
    // inherit provider API keys or other credentials from the Factory process environment.
    private static void RemoveSecretVariables(IDictionary<string, string?> environment)
    {
        var secretNames = environment.Keys.Where(SecretEnvironmentPolicy.IsSecret).ToArray();
        foreach (var name in secretNames)
        {
            environment.Remove(name);
        }
    }

    private static Process? TryStartProcess(ResolvedStepExecution execution, out string? failureReason)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = execution.Executable,
            WorkingDirectory = execution.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in execution.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        RemoveSecretVariables(startInfo.Environment);

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                failureReason = $"Failed to start process '{execution.Executable}'.";
                return null;
            }

            failureReason = null;
            return process;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            process.Dispose();
            failureReason = $"Failed to start process '{execution.Executable}': {ex.Message}";
            return null;
        }
    }

    private static async Task<(bool TimedOut, int? ExitCode, string Stdout, string Stderr)> WaitForProcessCompletionAsync(
        Process process,
        ResolvedStepExecution execution,
        CancellationToken cancellationToken)
    {
        // Start reading stdout/stderr asynchronously before WaitForExitAsync to prevent pipe buffer deadlocks.
        var stdoutCapture = OutputCapture.Start(process.StandardOutput);
        var stderrCapture = OutputCapture.Start(process.StandardError);

        using var timeoutCts = new CancellationTokenSource(execution.Timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            var exitCode = process.ExitCode;

            // A detached grandchild (e.g. a reused MSBuild node) can inherit the pipes and keep them open long
            // after the child exits, so EOF is awaited only for a bounded grace and the exit code stays authoritative.
            var (exitStdout, exitStderr) = await DrainOutputWithTimeoutAsync(
                stdoutCapture,
                stderrCapture,
                PostExitOutputDrainGrace).ConfigureAwait(false);
            return (false, exitCode, exitStdout, exitStderr);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            await WaitBrieflyAfterKillAsync(process).ConfigureAwait(false);

            var (stdout, stderr) = await DrainOutputWithTimeoutAsync(
                stdoutCapture,
                stderrCapture,
                PostKillOutputDrainGrace).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    $"Verification step '{execution.StepName}' was cancelled.",
                    cancellationToken);
            }

            return (true, null, stdout, stderr);
        }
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
        OutputCapture stdoutCapture,
        OutputCapture stderrCapture,
        TimeSpan grace)
    {
        using var graceCts = new CancellationTokenSource();
        var allOutputs = Task.WhenAll(stdoutCapture.Completion, stderrCapture.Completion);
        var graceDelay = Task.Delay(grace, graceCts.Token);

        await Task.WhenAny(allOutputs, graceDelay).ConfigureAwait(false);
        await graceCts.CancelAsync().ConfigureAwait(false);

        return (stdoutCapture.Snapshot(), stderrCapture.Snapshot());
    }

    private async Task<(string? LogFilePath, string? LogWriteError)> TryWriteLogAsync(StepExecutionOutcome outcome)
    {
        try
        {
            var logGuard = new SafePathGuard(_options.LogDirectory);
            Directory.CreateDirectory(logGuard.RootDirectory);

            var safeWorkItem = SanitizeIdentifier(outcome.WorkItemId, "workitem");
            var safeStep = SanitizeIdentifier(outcome.StepName, "step");
            var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);
            var uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
            var logFilePath = logGuard.ResolveSafeFileName($"{safeWorkItem}-{safeStep}-{timestamp}-{uniqueSuffix}", ".log");

            var exitCodeText = outcome.ExitCode.HasValue
                ? outcome.ExitCode.Value.ToString(CultureInfo.InvariantCulture)
                : "n/a";

            var builder = new StringBuilder();
            builder.AppendLine(CultureInfo.InvariantCulture, $"WorkItemId: {outcome.WorkItemId}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"Step: {outcome.StepName}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"Command: {outcome.CommandHeader}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"WorkingDirectory: {outcome.WorkingDirectory}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"Succeeded: {outcome.Succeeded}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"ExitCode: {exitCodeText}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"TimedOut: {outcome.TimedOut}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"DurationMs: {outcome.Duration.TotalMilliseconds.ToString("0.00", CultureInfo.InvariantCulture)}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"TimestampUtc: {DateTimeOffset.UtcNow:O}");
            builder.AppendLine();
            builder.AppendLine("=== STDOUT ===");
            builder.AppendLine(outcome.Stdout);
            builder.AppendLine("=== STDERR ===");
            builder.AppendLine(outcome.Stderr);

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

    private string BuildSummary(StepExecutionOutcome outcome, string? logFilePath, string? logWriteError)
    {
        var status = FormatStatus(outcome.TimedOut, outcome.Succeeded);
        var exitText = outcome.ExitCode.HasValue
            ? outcome.ExitCode.Value.ToString(CultureInfo.InvariantCulture)
            : "n/a";
        var durationText = outcome.Duration.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture);

        var header = $"[{outcome.StepName}] {status} (exit={exitText}, duration={durationText}s) | cmd: {outcome.CommandHeader}";
        var logRef = FormatLogReference(logFilePath, logWriteError);

        if (outcome.Succeeded)
        {
            return header + logRef;
        }

        var diagnostic = outcome.TimedOut
            ? "Process exceeded configured timeout and entire process tree was terminated."
            : ExtractConciseDiagnostic(outcome.Stdout, outcome.Stderr);

        if (string.IsNullOrWhiteSpace(diagnostic))
        {
            return header + logRef;
        }

        var availableForDiagnostic = Math.Max(64, _options.MaxSummaryLength - header.Length - " | diagnostic: ".Length);
        var boundedDiagnostic = Truncate(diagnostic, availableForDiagnostic);
        return $"{header} | diagnostic: {boundedDiagnostic}{logRef}";
    }

    private static string FormatStatus(bool timedOut, bool succeeded)
    {
        if (timedOut)
        {
            return "TIMED_OUT";
        }

        return succeeded ? "SUCCEEDED" : "FAILED";
    }

    private static string FormatLogReference(string? logFilePath, string? logWriteError)
    {
        if (!string.IsNullOrWhiteSpace(logFilePath))
        {
            return $" | log: {logFilePath}";
        }

        if (!string.IsNullOrWhiteSpace(logWriteError))
        {
            return $" | log_error: {Truncate(logWriteError, 120)}";
        }

        return string.Empty;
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

    // Reads a redirected stream incrementally so that output already emitted survives even when EOF never
    // arrives (pipe held by a detached grandchild) or the pipe is closed underneath it by process.Dispose().
    private sealed class OutputCapture
    {
        private const int ChunkSize = 4096;

        private readonly StringBuilder _buffer = new();
        private readonly Lock _gate = new();

        private OutputCapture()
        {
        }

        public Task Completion { get; private set; } = Task.CompletedTask;

        public static OutputCapture Start(StreamReader reader)
        {
            var capture = new OutputCapture();
            capture.Completion = capture.PumpAsync(reader);
            return capture;
        }

        public string Snapshot()
        {
            lock (_gate)
            {
                return _buffer.ToString();
            }
        }

        private async Task PumpAsync(StreamReader reader)
        {
            var chunk = new char[ChunkSize];
            try
            {
                int read;
                while ((read = await reader.ReadAsync(chunk.AsMemory(), CancellationToken.None).ConfigureAwait(false)) > 0)
                {
                    Append(chunk, read);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException)
            {
                // The pipe was closed by process.Dispose() while a detached grandchild still held it open.
            }
        }

        private void Append(char[] chunk, int count)
        {
            lock (_gate)
            {
                _buffer.Append(chunk, 0, count);
            }
        }
    }

    private sealed record ResolvedStepExecution(
        string StepName,
        string Executable,
        IReadOnlyList<string> Arguments,
        string CommandHeader,
        string WorkingDirectory,
        TimeSpan Timeout);

    private sealed class StepExecutionOutcome
    {
        public required string WorkItemId { get; init; }
        public required string StepName { get; init; }
        public required string CommandHeader { get; init; }
        public required string WorkingDirectory { get; init; }
        public required bool Succeeded { get; init; }
        public required int? ExitCode { get; init; }
        public required bool TimedOut { get; init; }
        public required TimeSpan Duration { get; init; }
        public required string Stdout { get; init; }
        public required string Stderr { get; init; }
    }
}
