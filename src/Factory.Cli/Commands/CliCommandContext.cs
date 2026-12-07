using Factory.Agents.Providers;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Security;
using Factory.Infrastructure.Verification;
using Microsoft.Extensions.AI;

namespace Factory.Cli.Commands;

internal sealed record CliCommandContext(
    TextWriter Stdout,
    TextWriter Stderr,
    TextReader? Stdin,
    Func<string, string?> GetEnvironmentVariable,
    Func<LlmProviderOptions, IChatClient> ChatClientFactory,
    TimeSpan ProgressInterval);

internal sealed class DuplicateWorkItemException : InvalidOperationException
{
    public DuplicateWorkItemException(string message)
        : base(message)
    {
    }
}

internal sealed class ArtifactAlreadyExistsException : InvalidOperationException
{
    public ArtifactAlreadyExistsException(string message)
        : base(message)
    {
    }
}

internal static class CliCommandSupport
{
    public static JsonFileWorkItemStore CreateStateOnlyStore(string stateDir)
    {
        var paths = ControlDataPlaneGuard.ResolveStateOnlyPaths(stateDir);
        return new JsonFileWorkItemStore(paths.WorkItemsDirectory);
    }

    public static async Task<WorkItemContext> LoadRequiredAsync(
        IWorkItemStore store,
        string workItemId,
        CancellationToken cancellationToken)
    {
        return await store.LoadAsync(workItemId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Work item '{workItemId}' was not found.");
    }

    public static ControlDataPlanePaths ValidatePlanesAndWorkspace(string workspace, string stateDir)
    {
        var planes = ControlDataPlaneGuard.ValidateAndResolve(workspace, stateDir);
        if (!Directory.Exists(planes.WorkspaceRoot))
        {
            throw new CliUsageException($"Workspace directory does not exist: '{planes.WorkspaceRoot}'.");
        }

        return planes;
    }

    public static IReadOnlyList<VerificationTarget> ParseVerificationTargets(
        IReadOnlyList<string> rawTargets,
        SafePathGuard workspaceGuard)
    {
        if (rawTargets.Count == 0)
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
        var parts = raw.Split(':', StringSplitOptions.None);
        if (parts.Length is < 2 or > 3
            || string.IsNullOrWhiteSpace(parts[0])
            || string.IsNullOrWhiteSpace(parts[1]))
        {
            throw new CliUsageException(
                $"Invalid --target format '{raw}'. Expected '<stack>:<relativeDir>' or '<stack>:<relativeDir>:<label>' (e.g. 'dotnet:.').");
        }

        var stack = parts[0].Trim();
        var relDir = parts[1].Trim();
        var label = parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2].Trim() : null;

        _ = workspaceGuard.ResolveDirectory(relDir);
        return new VerificationTarget(stack, relDir, Label: label);
    }
}
