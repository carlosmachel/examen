using System.ComponentModel;
using System.Diagnostics;
using Factory.Core.Domain;

namespace Factory.Infrastructure.Git;

internal sealed record GitCommandResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut)
{
    public bool Succeeded => !TimedOut && ExitCode == 0;
}

internal sealed class GitProcessRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PostKillWaitGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PostKillOutputDrainGrace = TimeSpan.FromSeconds(2);

    private readonly TimeSpan _defaultTimeout;

    public GitProcessRunner(TimeSpan? defaultTimeout = null)
    {
        var effective = defaultTimeout ?? DefaultTimeout;
        if (effective <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultTimeout), "Git command timeout must be greater than zero.");
        }

        _defaultTimeout = effective;
    }

    public async Task<GitCommandResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(arguments);
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveTimeout = timeout ?? _defaultTimeout;
        using var process = StartGitProcess(workingDirectory, arguments);

        // Drain stdout/stderr asynchronously before WaitForExitAsync to prevent OS pipe deadlocks.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            return new GitCommandResult(process.ExitCode, stdoutTask.Result, stderrTask.Result, TimedOut: false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            await WaitBrieflyAfterKillAsync(process).ConfigureAwait(false);
            var (stdout, stderr) = await DrainOutputWithTimeoutAsync(stdoutTask, stderrTask).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("Git command execution was cancelled.", cancellationToken);
            }

            return new GitCommandResult(-1, stdout, stderr, TimedOut: true);
        }
    }

    private static Process StartGitProcess(string workingDirectory, IReadOnlyList<string> arguments)
    {
        var gitExecutablePath = ResolveGitExecutablePath();
        var startInfo = new ProcessStartInfo
        {
            FileName = gitExecutablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                throw new WorkspaceIsolationException("Failed to start 'git' process.");
            }

            return process;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            process.Dispose();
            throw new WorkspaceIsolationException(
                $"Failed to start 'git' executable. Ensure Git is installed and available on PATH, or pass '--no-worktree'. Details: {ex.Message}",
                ex);
        }
    }

    private static string ResolveGitExecutablePath()
    {
        var executableName = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var directory in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var candidate = Path.Combine(directory, executableName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        string[] fallbackCandidates = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe")]
            : ["/usr/bin/git", "/opt/homebrew/bin/git", "/usr/local/bin/git"];

        var fallback = fallbackCandidates.FirstOrDefault(File.Exists);
        if (fallback is not null)
        {
            return fallback;
        }

        throw new WorkspaceIsolationException(
            "Could not locate the 'git' executable on PATH. Ensure Git is installed, or pass '--no-worktree' to opt out of worktree isolation.");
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
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Best-effort process tree termination.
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
            // Best-effort wait after forced kill.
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
            using var graceCts = new CancellationTokenSource();
            var allOutputs = Task.WhenAll(stdoutTask, stderrTask);
            var graceDelay = Task.Delay(PostKillOutputDrainGrace, graceCts.Token);
            var completed = await Task.WhenAny(allOutputs, graceDelay).ConfigureAwait(false);
            await graceCts.CancelAsync().ConfigureAwait(false);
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
}
