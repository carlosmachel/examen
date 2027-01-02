using System.Security.Cryptography;
using System.Text;

namespace Examen.Orchestrator.Application;

public static class WorkspaceDefaultsResolver
{
    public const string WorkspaceEnvVar = "EXAMEN_WORKSPACE";
    public const string StateDirEnvVar = "EXAMEN_STATE_DIR";

    private const int MaxRepoSlugLength = 48;
    private const string DefaultStateDirCollisionHint =
        "The default state directory is derived from the user home/profile directory; an agent sandbox may redirect HOME inside the workspace. Pass '--state-dir <dir>' or set EXAMEN_STATE_DIR to a directory outside the workspace.";

    private static readonly StringComparison PathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    public static string GetDefaultStateBaseDirectory() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "examen")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".examen");

    public static string? TryFindGitRepositoryRoot(string startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }

        var current = Path.GetFullPath(startDirectory.Trim())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.IsNullOrEmpty(current))
        {
            current = Path.GetPathRoot(startDirectory) ?? startDirectory;
        }

        while (!string.IsNullOrEmpty(current))
        {
            var gitMarker = Path.Combine(current, ".git");
            if (Directory.Exists(gitMarker) || File.Exists(gitMarker))
            {
                return current;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, PathComparison))
            {
                break;
            }

            current = parent;
        }

        return null;
    }

    public static string ComputeDefaultStateDir(string workspacePath, string? defaultStateBaseOverride = null)
    {
        var canonicalWorkspace = ControlDataPlaneGuard.ResolveCanonicalPath(workspacePath);
        var repoName = SanitizeRepoName(Path.GetFileName(canonicalWorkspace));
        var hashPrefix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalWorkspace)))[..12];
        var stateBase = string.IsNullOrWhiteSpace(defaultStateBaseOverride)
            ? GetDefaultStateBaseDirectory()
            : Path.GetFullPath(defaultStateBaseOverride.Trim());

        return Path.Combine(stateBase, "states", $"{repoName}-{hashPrefix}");
    }

    public static string ResolveWorkspacePath(
        string? explicitWorkspace,
        string workingDirectory,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        var env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var candidate = FirstNonWhiteSpace(explicitWorkspace, env(WorkspaceEnvVar));
        if (candidate is not null)
        {
            return candidate;
        }

        var discoveredRoot = TryFindGitRepositoryRoot(workingDirectory);
        if (discoveredRoot is not null)
        {
            return discoveredRoot;
        }

        throw new ExamenInputValidationException(
            $"Could not locate a Git repository from '{workingDirectory}'. Pass '--workspace <dir>', set {WorkspaceEnvVar}, or run 'examen setup' first.");
    }

    public static ControlDataPlanePaths ResolvePlanes(
        string? explicitWorkspace,
        string? explicitStateDir,
        string workingDirectory,
        Func<string, string?>? getEnvironmentVariable = null,
        string? defaultStateBaseOverride = null)
    {
        var env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var workspace = ResolveWorkspacePath(explicitWorkspace, workingDirectory, env);
        var configuredStateDir = FirstNonWhiteSpace(explicitStateDir, env(StateDirEnvVar));
        if (configuredStateDir is null)
        {
            var defaultStateDir = ComputeDefaultStateDir(workspace, defaultStateBaseOverride);
            return ValidateDefaultStatePlanes(workspace, defaultStateDir, requireExistingWorkspace: false);
        }

        return ControlDataPlaneGuard.ValidateAndResolve(workspace, configuredStateDir);
    }

    public static ControlDataPlanePaths ResolveExistingWorkspacePlanes(
        string? explicitWorkspace,
        string? explicitStateDir,
        string workingDirectory,
        Func<string, string?>? getEnvironmentVariable = null,
        string? defaultStateBaseOverride = null)
    {
        var env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var workspace = ResolveWorkspacePath(explicitWorkspace, workingDirectory, env);
        var configuredStateDir = FirstNonWhiteSpace(explicitStateDir, env(StateDirEnvVar));
        if (configuredStateDir is null)
        {
            var defaultStateDir = ComputeDefaultStateDir(workspace, defaultStateBaseOverride);
            return ValidateDefaultStatePlanes(workspace, defaultStateDir, requireExistingWorkspace: true);
        }

        return ControlDataPlaneGuard.ValidateAndResolveExistingWorkspace(workspace, configuredStateDir);
    }

    public static string ResolveStateDir(
        string? explicitStateDir,
        string? explicitWorkspace,
        string workingDirectory,
        Func<string, string?>? getEnvironmentVariable = null,
        string? defaultStateBaseOverride = null)
    {
        var env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var configuredStateDir = FirstNonWhiteSpace(explicitStateDir, env(StateDirEnvVar));
        if (configuredStateDir is not null)
        {
            var configuredWorkspace = FirstNonWhiteSpace(explicitWorkspace, env(WorkspaceEnvVar));
            return configuredWorkspace is not null
                ? ControlDataPlaneGuard.ValidateAndResolve(configuredWorkspace, configuredStateDir).StateRoot
                : ControlDataPlaneGuard.ResolveStateOnlyPaths(configuredStateDir).StateRoot;
        }

        string workspace;
        try
        {
            workspace = ResolveWorkspacePath(explicitWorkspace, workingDirectory, env);
        }
        catch (ExamenInputValidationException ex)
        {
            throw new ExamenInputValidationException(
                $"Could not resolve '--state-dir': {ex.Message} You can also pass '--state-dir <dir>' or set {StateDirEnvVar}.",
                ex);
        }

        var defaultStateDir = ComputeDefaultStateDir(workspace, defaultStateBaseOverride);
        return ValidateDefaultStatePlanes(workspace, defaultStateDir, requireExistingWorkspace: false).StateRoot;
    }

    private static ControlDataPlanePaths ValidateDefaultStatePlanes(
        string workspace,
        string defaultStateDir,
        bool requireExistingWorkspace)
    {
        try
        {
            return requireExistingWorkspace
                ? ControlDataPlaneGuard.ValidateAndResolveExistingWorkspace(workspace, defaultStateDir)
                : ControlDataPlaneGuard.ValidateAndResolve(workspace, defaultStateDir);
        }
        catch (ControlDataPlaneViolationException ex)
        {
            throw new ControlDataPlaneViolationException($"{ex.Message} {DefaultStateDirCollisionHint}");
        }
    }

    private static string? FirstNonWhiteSpace(params string?[] candidates) =>
        candidates.FirstOrDefault(static candidate => !string.IsNullOrWhiteSpace(candidate))?.Trim();

    private static string SanitizeRepoName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "workspace";
        }

        var builder = new StringBuilder(rawName.Length);
        foreach (var ch in rawName.Trim())
        {
            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'
                ? char.ToLowerInvariant(ch)
                : '-');
        }

        var collapsed = builder.ToString().Trim('-');
        if (string.IsNullOrWhiteSpace(collapsed))
        {
            return "workspace";
        }

        return collapsed.Length > MaxRepoSlugLength
            ? collapsed[..MaxRepoSlugLength].TrimEnd('-')
            : collapsed;
    }
}
