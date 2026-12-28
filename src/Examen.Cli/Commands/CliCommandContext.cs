using Examen.Agents.Providers;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Infrastructure.Persistence;
using Examen.Infrastructure.Security;
using Examen.Orchestrator.Application;
using Microsoft.Extensions.AI;

namespace Examen.Cli.Commands;

internal sealed record CliCommandContext(
    TextWriter Stdout,
    TextWriter Stderr,
    TextReader? Stdin,
    Func<string, string?> GetEnvironmentVariable,
    Func<LlmProviderOptions, IChatClient> ChatClientFactory,
    TimeSpan ProgressInterval,
    Func<string> GetCurrentDirectory);

internal sealed class ArtifactAlreadyExistsException : InvalidOperationException
{
    public ArtifactAlreadyExistsException(string message)
        : base(message)
    {
    }
}

internal static class CliCommandSupport
{
    public static JsonFileWorkItemStore CreateStateOnlyStore(string stateDir) =>
        ExamenWorkItemApplicationService.CreateStateOnlyStore(stateDir);

    public static Task<WorkItemContext> LoadRequiredAsync(
        IWorkItemStore store,
        string workItemId,
        CancellationToken cancellationToken) =>
        ExamenWorkItemApplicationService.LoadRequiredAsync(store, workItemId, cancellationToken);

    public static ControlDataPlanePaths ValidatePlanesAndWorkspace(string workspace, string stateDir) =>
        ControlDataPlaneGuard.ValidateAndResolveExistingWorkspace(workspace, stateDir);

    public static ControlDataPlanePaths ResolvePlanes(ParsedCommand command, CliCommandContext context) =>
        WorkspaceDefaultsResolver.ResolveExistingWorkspacePlanes(
            command.GetOptionalOption("workspace"),
            command.GetOptionalOption("state-dir"),
            context.GetCurrentDirectory(),
            context.GetEnvironmentVariable);

    public static string ResolveStateDir(ParsedCommand command, CliCommandContext context) =>
        WorkspaceDefaultsResolver.ResolveStateDir(
            command.GetOptionalOption("state-dir"),
            command.GetOptionalOption("workspace"),
            context.GetCurrentDirectory(),
            context.GetEnvironmentVariable);

    public static IReadOnlyList<VerificationTarget> ParseVerificationTargets(
        IReadOnlyList<string> rawTargets,
        SafePathGuard workspaceGuard) =>
        ControlDataPlaneGuard.ParseVerificationTargets(rawTargets, workspaceGuard);
}
