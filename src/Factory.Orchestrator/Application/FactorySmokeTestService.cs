using System.Text;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Security;
using Factory.Infrastructure.Verification;

namespace Factory.Orchestrator.Application;

public sealed class FactorySmokeTestService
{
    public const string AllowedCommandsEnvVar = "FACTORY_MCP_ALLOWED_SMOKE_COMMANDS";
    public const string DefaultAllowedCommand = "dotnet";
    public const int DefaultTimeoutSeconds = 30;
    public const int MaxTimeoutSeconds = 120;
    public const int MaxReturnedOutputBytes = 8 * 1024;

    private static readonly char[] EnvListSeparators = [',', ';'];

    private readonly Func<string, string?> _getEnvironmentVariable;

    public FactorySmokeTestService(Func<string, string?>? getEnvironmentVariable = null)
    {
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    }

    public async Task<SmokeTestOutcome> ExecuteAsync(
        SmokeTestRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var statePaths = ControlDataPlaneGuard.ResolveStateOnlyPaths(request.StateDir);
        var store = new JsonFileWorkItemStore(statePaths.WorkItemsDirectory);
        var item = await FactoryWorkItemApplicationService
            .LoadRequiredAsync(store, request.WorkItemId, cancellationToken)
            .ConfigureAwait(false);

        EnsureAllowedState(item);
        var activeWorktreePath = EnsureActiveWorktree(item);

        var executable = ValidateAndAuthorizeExecutable(request.Executable);
        var timeoutSeconds = ValidateTimeoutSeconds(request.TimeoutSeconds);
        var relativeWorkingDir = string.IsNullOrWhiteSpace(request.RelativeWorkingDirectory)
            ? "."
            : request.RelativeWorkingDirectory.Trim();

        var worktreeGuard = new SafePathGuard(activeWorktreePath);
        var resolvedWorkingDir = ResolveConfinedWorkingDirectory(worktreeGuard, relativeWorkingDir);
        var arguments = ValidateArguments(request.Arguments);

        var runnerOptions = new ProcessVerificationOptions(
            workspaceRoot: activeWorktreePath,
            logDirectory: statePaths.LogsDirectory,
            defaultTimeout: TimeSpan.FromSeconds(timeoutSeconds));
        var runner = new ProcessVerificationStepRunner(runnerOptions);

        var stepRequest = new VerificationStepRequest(
            WorkItemId: item.Id,
            Target: new VerificationTarget("smoke", relativeWorkingDir, Label: "smoke-test"),
            Step: new VerificationStep("smoke-test", executable, arguments, TimeSpan.FromSeconds(timeoutSeconds)),
            Timeout: TimeSpan.FromSeconds(timeoutSeconds));

        var result = await runner.RunStepAsync(stepRequest, cancellationToken).ConfigureAwait(false);
        var (output, truncated) = await ReadAndTruncateOutputAsync(result, cancellationToken).ConfigureAwait(false);

        return new SmokeTestOutcome(
            WorkItemId: item.Id,
            WorkItemState: item.State,
            WorktreePath: activeWorktreePath,
            WorkingDirectory: resolvedWorkingDir,
            Command: result.CommandHeader,
            Succeeded: result.Succeeded,
            ExitCode: result.ExitCode,
            TimedOut: result.TimedOut,
            DurationMs: result.Duration.TotalMilliseconds,
            TimeoutSeconds: timeoutSeconds,
            Output: output,
            OutputTruncated: truncated,
            LogFilePath: result.LogFilePath,
            Summary: result.Summary);
    }

    internal static (string Output, bool Truncated) TruncateUtf8Safely(string rawOutput, int maxBytes, string? logFilePath)
    {
        if (string.IsNullOrEmpty(rawOutput))
        {
            return (string.Empty, false);
        }

        var bytes = Encoding.UTF8.GetBytes(rawOutput);
        if (bytes.Length <= maxBytes)
        {
            return (rawOutput, false);
        }

        var suffix = string.IsNullOrWhiteSpace(logFilePath)
            ? "\n... [output truncated at 8 KB]"
            : $"\n... [output truncated at 8 KB; full log persisted at '{logFilePath}']";
        var suffixBytes = Encoding.UTF8.GetByteCount(suffix);
        var contentBudget = Math.Max(0, maxBytes - suffixBytes);

        var prefixLength = FindSafeUtf8PrefixLength(bytes, contentBudget);
        var prefix = Encoding.UTF8.GetString(bytes, 0, prefixLength);
        return (prefix + suffix, true);
    }

    private static int FindSafeUtf8PrefixLength(byte[] bytes, int maxLength)
    {
        if (maxLength <= 0)
        {
            return 0;
        }

        var length = Math.Min(maxLength, bytes.Length);
        // Back up past any UTF-8 continuation bytes (10xxxxxx) so we never split a multi-byte code point.
        while (length > 0 && length < bytes.Length && (bytes[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return length;
    }

    private static void EnsureAllowedState(WorkItemContext item)
    {
        if (item.State is WorkItemState.AwaitingAcceptance or WorkItemState.EscalatedToHuman)
        {
            return;
        }

        throw new SmokeTestPolicyViolationException(
            $"Smoke test is only permitted in 'AwaitingAcceptance' or 'EscalatedToHuman' state (current state for '{item.Id}': '{item.State}').");
    }

    private static string EnsureActiveWorktree(WorkItemContext item)
    {
        if (item.WorkspaceIsolation is not { IsActive: true } isolation
            || string.IsNullOrWhiteSpace(isolation.WorktreePath)
            || !Directory.Exists(isolation.WorktreePath))
        {
            throw new WorkspaceIsolationException(
                $"Work item '{item.Id}' does not have an active isolated Git worktree on disk. Smoke tests cannot run against the primary workspace.");
        }

        return Path.GetFullPath(isolation.WorktreePath);
    }

    private string ValidateAndAuthorizeExecutable(string executable)
    {
        var trimmed = ValidateBaseExecutableName(executable, "executable");
        var allowlist = ResolveAllowedExecutables();

        if (!allowlist.Contains(trimmed))
        {
            var permitted = string.Join(", ", allowlist.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase));
            throw new SmokeTestPolicyViolationException(
                $"Executable '{trimmed}' is not in the smoke test allowlist. Allowed commands: [{permitted}]. " +
                $"Set '{AllowedCommandsEnvVar}' to explicitly permit additional base command names.");
        }

        return trimmed;
    }

    private HashSet<string> ResolveAllowedExecutables()
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DefaultAllowedCommand };
        var rawEnv = _getEnvironmentVariable(AllowedCommandsEnvVar);
        if (string.IsNullOrWhiteSpace(rawEnv))
        {
            return allowed;
        }

        var entries = rawEnv.Split(EnvListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            var validated = ValidateBaseExecutableName(entry, AllowedCommandsEnvVar);
            allowed.Add(validated);
        }

        return allowed;
    }

    private static string ValidateBaseExecutableName(string rawName, string sourceName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            throw new SmokeTestPolicyViolationException($"'{sourceName}' must not be empty.");
        }

        var trimmed = rawName.Trim();
        if (trimmed.Contains('\0')
            || trimmed.Contains('/')
            || trimmed.Contains('\\')
            || trimmed.Contains(':')
            || trimmed.Contains("..", StringComparison.Ordinal)
            || !string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal))
        {
            throw new SmokeTestPolicyViolationException(
                $"Invalid executable name '{trimmed}' in '{sourceName}'. Only bare executable base names without path separators or drive prefixes are allowed.");
        }

        return trimmed;
    }

    private static int ValidateTimeoutSeconds(int? timeoutSeconds)
    {
        var effective = timeoutSeconds ?? DefaultTimeoutSeconds;
        if (effective is < 1 or > MaxTimeoutSeconds)
        {
            throw new FactoryInputValidationException(
                $"Smoke test timeoutSeconds must be between 1 and {MaxTimeoutSeconds} (got '{effective}').");
        }

        return effective;
    }

    private static string ResolveConfinedWorkingDirectory(SafePathGuard worktreeGuard, string relativeWorkingDir)
    {
        var resolved = worktreeGuard.ResolveDirectory(relativeWorkingDir);
        if (!Directory.Exists(resolved))
        {
            throw new FactoryInputValidationException(
                $"Relative working directory '{relativeWorkingDir}' does not exist inside the isolated worktree.");
        }

        return resolved;
    }

    private static string[] ValidateArguments(IReadOnlyList<string>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return [];
        }

        var validated = new string[arguments.Count];
        for (var i = 0; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            if (arg is null || arg.Contains('\0'))
            {
                throw new FactoryInputValidationException("Smoke test arguments must not be null or contain null characters.");
            }

            validated[i] = arg;
        }

        return validated;
    }

    private static async Task<(string Output, bool Truncated)> ReadAndTruncateOutputAsync(
        VerificationStepResult result,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(result.LogFilePath) || !File.Exists(result.LogFilePath))
        {
            return TruncateUtf8Safely(result.Summary, MaxReturnedOutputBytes, result.LogFilePath);
        }

        var fullLog = await File.ReadAllTextAsync(result.LogFilePath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var stdoutMarkerIndex = fullLog.IndexOf("=== STDOUT ===", StringComparison.Ordinal);
        var rawOutput = stdoutMarkerIndex >= 0 ? fullLog[stdoutMarkerIndex..].TrimEnd() : fullLog.TrimEnd();

        return TruncateUtf8Safely(rawOutput, MaxReturnedOutputBytes, result.LogFilePath);
    }
}
