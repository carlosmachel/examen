using Examen.Core.Domain;
using Examen.Infrastructure.Security;
using Examen.Infrastructure.Verification;

namespace Examen.Orchestrator.Application;

public sealed record ControlDataPlanePaths(
    string WorkspaceRoot,
    string StateRoot,
    string WorkItemsDirectory,
    string LogsDirectory,
    string WorktreesDirectory);

public sealed record ControlPlaneOnlyPaths(
    string StateRoot,
    string WorkItemsDirectory,
    string LogsDirectory);

public sealed class ControlDataPlaneViolationException : InvalidOperationException
{
    public ControlDataPlaneViolationException(string message)
        : base(message)
    {
    }
}

public sealed class DuplicateWorkItemException : InvalidOperationException
{
    public DuplicateWorkItemException(string message)
        : base(message)
    {
    }
}

public sealed class ExamenInputValidationException : InvalidOperationException
{
    public ExamenInputValidationException(string message)
        : base(message)
    {
    }
}

public static class ControlDataPlaneGuard
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    public static ControlPlaneOnlyPaths ResolveStateOnlyPaths(string stateDirPath)
    {
        var normalizedState = NormalizeNonEmptyPath(stateDirPath, "--state-dir");
        return new ControlPlaneOnlyPaths(
            StateRoot: normalizedState,
            WorkItemsDirectory: Path.Combine(normalizedState, "work-items"),
            LogsDirectory: Path.Combine(normalizedState, "logs"));
    }

    // ADR-018: the identity of a state directory for single-flight run tracking (symlinks resolved), so two
    // spellings of the same Control Plane can never host overlapping runs of one work item.
    public static string ResolveCanonicalStateRoot(string stateDirPath) =>
        ResolveCanonicalPath(NormalizeNonEmptyPath(stateDirPath, "--state-dir"));

    public static ControlDataPlanePaths ValidateAndResolve(string workspacePath, string stateDirPath)
    {
        var normalizedWorkspace = NormalizeNonEmptyPath(workspacePath, "--workspace");
        var normalizedState = NormalizeNonEmptyPath(stateDirPath, "--state-dir");

        EnsureNoOverlap(normalizedWorkspace, normalizedState);

        var canonicalWorkspace = ResolveCanonicalPath(normalizedWorkspace);
        var canonicalState = ResolveCanonicalPath(normalizedState);

        EnsureNoOverlap(canonicalWorkspace, canonicalState);

        return new ControlDataPlanePaths(
            WorkspaceRoot: normalizedWorkspace,
            StateRoot: normalizedState,
            WorkItemsDirectory: Path.Combine(normalizedState, "work-items"),
            LogsDirectory: Path.Combine(normalizedState, "logs"),
            WorktreesDirectory: Path.Combine(normalizedState, "worktrees"));
    }

    public static ControlDataPlanePaths ValidateAndResolveExistingWorkspace(string workspacePath, string stateDirPath)
    {
        var planes = ValidateAndResolve(workspacePath, stateDirPath);
        if (!Directory.Exists(planes.WorkspaceRoot))
        {
            throw new ExamenInputValidationException($"Workspace directory does not exist: '{planes.WorkspaceRoot}'.");
        }

        return planes;
    }

    public static IReadOnlyList<VerificationTarget> ParseVerificationTargets(
        IReadOnlyList<string>? rawTargets,
        SafePathGuard workspaceGuard)
    {
        ArgumentNullException.ThrowIfNull(workspaceGuard);

        if (rawTargets is null || rawTargets.Count == 0)
        {
            return [new VerificationTarget(DotNetVerificationAdapter.StackId, ".")];
        }

        var targets = new List<VerificationTarget>(rawTargets.Count);
        foreach (var raw in rawTargets)
        {
            targets.Add(ParseSingleTarget(raw, workspaceGuard));
        }

        return targets;
    }

    private static VerificationTarget ParseSingleTarget(string raw, SafePathGuard workspaceGuard)
    {
        var parts = (raw ?? string.Empty).Split(':', StringSplitOptions.None);
        if (parts.Length is < 2 or > 3
            || string.IsNullOrWhiteSpace(parts[0])
            || string.IsNullOrWhiteSpace(parts[1]))
        {
            throw new ExamenInputValidationException(
                $"Invalid --target format '{raw}'. Expected '<stack>:<relativeDir>' or '<stack>:<relativeDir>:<label>' (e.g. 'dotnet:.').");
        }

        var stack = parts[0].Trim();
        var relDir = parts[1].Trim();
        var label = parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2].Trim() : null;

        _ = workspaceGuard.ResolveDirectory(relDir);
        return new VerificationTarget(stack, relDir, Label: label);
    }

    private static string NormalizeNonEmptyPath(string path, string optionName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ControlDataPlaneViolationException($"'{optionName}' must not be empty.");
        }

        if (path.Contains('\0'))
        {
            throw new ControlDataPlaneViolationException($"'{optionName}' contains invalid null characters.");
        }

        return NormalizePath(path.Trim());
    }

    private static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, PathComparison))
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static void EnsureNoOverlap(string workspace, string stateDir)
    {
        if (string.Equals(workspace, stateDir, PathComparison))
        {
            throw new ControlDataPlaneViolationException(
                $"Control Plane (--state-dir '{stateDir}') must not be the same directory as Data Plane (--workspace '{workspace}').");
        }

        if (IsSubPathOf(stateDir, workspace))
        {
            throw new ControlDataPlaneViolationException(
                $"Control Plane (--state-dir '{stateDir}') must not be inside Data Plane (--workspace '{workspace}'). Choose a state directory outside the target repository.");
        }

        if (IsSubPathOf(workspace, stateDir))
        {
            throw new ControlDataPlaneViolationException(
                $"Data Plane (--workspace '{workspace}') must not be inside Control Plane (--state-dir '{stateDir}'). Keep workspace and state directories physically disjoint.");
        }
    }

    private static bool IsSubPathOf(string candidateChild, string candidateParent)
    {
        var parentWithSeparator = candidateParent.EndsWith(Path.DirectorySeparatorChar)
            ? candidateParent
            : candidateParent + Path.DirectorySeparatorChar;

        return candidateChild.StartsWith(parentWithSeparator, PathComparison);
    }

    private static string ResolveCanonicalPath(string normalizedPath)
    {
        var pendingSegments = new Stack<string>();
        var current = normalizedPath;

        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
        {
            var name = Path.GetFileName(current);
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, PathComparison))
            {
                break;
            }

            if (!string.IsNullOrEmpty(name))
            {
                pendingSegments.Push(name);
            }

            current = parent;
        }

        if (Directory.Exists(current))
        {
            var linkTarget = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
            if (linkTarget is not null)
            {
                current = Path.GetFullPath(linkTarget.FullName);
            }
        }

        while (pendingSegments.Count > 0)
        {
            current = Path.Combine(current, pendingSegments.Pop());
        }

        return NormalizePath(current);
    }
}
