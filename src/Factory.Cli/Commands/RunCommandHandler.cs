using Factory.Agents.Native;
using Factory.Agents.Providers;
using Factory.Agents.Stubs;
using Factory.Core.Domain;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Security;
using Factory.Infrastructure.Verification;
using Factory.Orchestrator.Engine;
using Microsoft.Extensions.AI;

namespace Factory.Cli.Commands;

internal static class RunCommandHandler
{
    public static async Task<int> ExecuteRunAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            ["workspace", "state-dir", "id", "max-iterations", "timeout-seconds", "verify-timeout-seconds"],
            ["stub"]);

        var workspace = command.GetRequiredOption("workspace");
        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var useStub = command.HasFlag("stub");
        var maxIterations = command.GetOptionalPositiveInt("max-iterations");
        var agentTimeoutSeconds = command.GetOptionalPositiveInt("timeout-seconds");
        var verifyTimeoutSeconds = command.GetOptionalPositiveInt("verify-timeout-seconds");

        var planes = CliCommandSupport.ValidatePlanesAndWorkspace(workspace, stateDir);
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);
        _ = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        var renderer = new CliConsoleRenderer(context.Stdout, context.Stderr);
        var verifier = CreateVerifier(planes, verifyTimeoutSeconds);

        var result = useStub
            ? await RunStubWorkflowAsync(store, verifier, id, cancellationToken).ConfigureAwait(false)
            : await RunNativeWorkflowAsync(
                new NativeRunParameters(store, verifier, planes.WorkspaceRoot, id, maxIterations, agentTimeoutSeconds, renderer.IsInteractive),
                context,
                cancellationToken).ConfigureAwait(false);

        await renderer.WriteRunSummaryAsync(result, useStub).ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    private static ProcessBuildVerifier CreateVerifier(ControlDataPlanePaths planes, int? verifyTimeoutSeconds)
    {
        var verificationOptions = new ProcessVerificationOptions(
            workspaceRoot: planes.WorkspaceRoot,
            logDirectory: planes.LogsDirectory,
            defaultTimeout: verifyTimeoutSeconds.HasValue
                ? TimeSpan.FromSeconds(verifyTimeoutSeconds.Value)
                : null);

        return new ProcessBuildVerifier(
            verificationOptions,
            defaultTarget: new VerificationTarget(DotNetVerificationAdapter.StackId, "."));
    }

    private static Task<WorkItemContext> RunStubWorkflowAsync(
        JsonFileWorkItemStore store,
        ProcessBuildVerifier verifier,
        string workItemId,
        CancellationToken cancellationToken)
    {
        var engine = new WorkflowEngine(store, new StubCodingAgent(), verifier);
        return engine.RunAutonomousLoopAsync(workItemId, cancellationToken);
    }

    private static async Task<WorkItemContext> RunNativeWorkflowAsync(
        NativeRunParameters parameters,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        var llmOptions = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Coding, context.GetEnvironmentVariable);
        using var ownedChatClient = context.ChatClientFactory(llmOptions);

        var agentOptions = new NativeCodingAgentOptions(
            maxIterationsPerRequest: parameters.MaxIterations ?? 12,
            executionTimeout: parameters.AgentTimeoutSeconds.HasValue
                ? TimeSpan.FromSeconds(parameters.AgentTimeoutSeconds.Value)
                : null);

        var workspaceGuard = new SafePathGuard(parameters.WorkspaceRoot);

        return await CliProgressIndicator.RunAsync(
            context.Stderr,
            "Waiting for model...",
            context.ProgressInterval,
            parameters.IsInteractive,
            progress =>
            {
                var codingAgent = new NativeLlmCodingAgent(ownedChatClient, workspaceGuard, agentOptions, progress);
                var engine = new WorkflowEngine(parameters.Store, codingAgent, parameters.Verifier);
                return engine.RunAutonomousLoopAsync(parameters.WorkItemId, cancellationToken);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record NativeRunParameters(
        JsonFileWorkItemStore Store,
        ProcessBuildVerifier Verifier,
        string WorkspaceRoot,
        string WorkItemId,
        int? MaxIterations,
        int? AgentTimeoutSeconds,
        bool IsInteractive);
}
