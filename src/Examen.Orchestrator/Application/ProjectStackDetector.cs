using Examen.Core.Ports;

namespace Examen.Orchestrator.Application;

internal static class ProjectStackDetector
{
    private static readonly string[] SupportedStacks = ["dotnet", "python", "go", "rust", "node"];
    private static readonly string[] DotNetExtensions = [".slnx", ".sln", ".csproj"];

    public static string DetectStack(IWorkspacePathGuard workspacePathGuard, string? explicitStack)
    {
        ArgumentNullException.ThrowIfNull(workspacePathGuard);

        if (!string.IsNullOrWhiteSpace(explicitStack))
        {
            var normalized = explicitStack.Trim().ToLowerInvariant();
            if (!SupportedStacks.Contains(normalized, StringComparer.Ordinal))
            {
                throw new ExamenInputValidationException(
                    $"Unsupported --stack value '{explicitStack}'. Expected one of: {string.Join(", ", SupportedStacks)}.");
            }

            return normalized;
        }

        if (HasTopLevelExtension(workspacePathGuard, DotNetExtensions))
        {
            return "dotnet";
        }

        if (HasAnyTopLevelFile(workspacePathGuard, "pyproject.toml", "requirements.txt"))
        {
            return "python";
        }

        if (HasAnyTopLevelFile(workspacePathGuard, "go.mod"))
        {
            return "go";
        }

        if (HasAnyTopLevelFile(workspacePathGuard, "Cargo.toml"))
        {
            return "rust";
        }

        if (HasAnyTopLevelFile(workspacePathGuard, "package.json"))
        {
            return "node";
        }

        return "unknown";
    }

    public static (bool Available, string? BinaryName) CheckToolchainAvailability(
        string stack,
        Func<string, string?> getEnvironmentVariable)
    {
        var candidates = GetToolchainCandidates(stack);
        if (candidates.Length == 0)
        {
            return (false, null);
        }

        var pathValue = getEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            return (false, null);
        }

        var directories = pathValue.Split(
            Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var match = candidates.FirstOrDefault(candidate => ExistsOnPath(directories, candidate));
        return match is not null ? (true, match) : (false, null);
    }

    public static string BuildVerificationNote(string stack) =>
        string.Equals(stack, "dotnet", StringComparison.Ordinal)
            ? "Built-in IVerificationAdapter ('dotnet') is active."
            : $"Detected stack '{stack}'. Note: 'dotnet' is currently the only built-in IVerificationAdapter (ADR-002).";

    private static bool HasTopLevelExtension(
        IWorkspacePathGuard workspacePathGuard,
        IReadOnlyList<string> extensions)
    {
        var workspaceRoot = workspacePathGuard.ResolveDirectory(workspacePathGuard.RootDirectory);
        foreach (var file in Directory.EnumerateFiles(workspaceRoot, "*", SearchOption.TopDirectoryOnly))
        {
            var relativePath = Path.GetRelativePath(workspaceRoot, file);
            var guardedPath = workspacePathGuard.ResolveWithinRoot(workspaceRoot, relativePath);
            var ext = Path.GetExtension(guardedPath);
            if (extensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAnyTopLevelFile(IWorkspacePathGuard workspacePathGuard, params string[] fileNames)
    {
        var workspaceRoot = workspacePathGuard.RootDirectory;
        return fileNames.Any(fileName =>
            File.Exists(workspacePathGuard.ResolveWithinRoot(workspaceRoot, fileName)));
    }

    private static string[] GetToolchainCandidates(string stack) =>
        stack switch
        {
            "dotnet" => ["dotnet"],
            "python" => ["python3", "python"],
            "go" => ["go"],
            "rust" => ["cargo"],
            "node" => ["node"],
            _ => []
        };

    private static bool ExistsOnPath(string[] directories, string baseBinaryName)
    {
        var fileName = OperatingSystem.IsWindows() ? $"{baseBinaryName}.exe" : baseBinaryName;
        return directories.Any(dir => File.Exists(Path.Combine(dir, fileName)));
    }
}
