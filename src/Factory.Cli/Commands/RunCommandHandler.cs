using Factory.Agents.Native;
using Factory.Agents.Providers;
using Factory.Agents.Stubs;
using Factory.Core.Domain;
using Factory.Core.Ports;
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
            ["stub", "skip-review"]);

        var workspace = command.GetRequiredOption("workspace");
        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var useStub = command.HasFlag("stub");
        var skipReview = command.HasFlag("skip-review");
        var maxIterations = command.GetOptionalPositiveInt("max-iterations");
        var agentTimeoutSeconds = command.GetOptionalPositiveInt("timeout-seconds");
        var verifyTimeoutSeconds = command.GetOptionalPositiveInt("verify-timeout-seconds");

        var planes = CliCommandSupport.ValidatePlanesAndWorkspace(workspace, stateDir);
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);
        _ = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        var renderer = new CliConsoleRenderer(context.Stdout, context.Stderr);
        var verifier = CreateVerifier(planes, verifyTimeoutSeconds);

        var result = useStub
            ? await RunStubWorkflowAsync(store, verifier, id, skipReview, cancellationToken).ConfigureAwait(false)
            : await RunNativeWorkflowAsync(
                new NativeRunParameters
                {
                    Store = store,
                    Verifier = verifier,
                    WorkspaceRoot = planes.WorkspaceRoot,
                    WorkItemId = id,
                    MaxIterations = maxIterations,
                    AgentTimeoutSeconds = agentTimeoutSeconds,
                    IsInteractive = renderer.IsInteractive,
                    SkipReview = skipReview
                },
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
        bool skipReview,
        CancellationToken cancellationToken)
    {
        IReviewAgent? reviewAgent = skipReview ? null : new StubReviewAgent();
        var engine = new WorkflowEngine(store, new StubCodingAgent(), verifier, reviewAgent);
        return engine.RunAutonomousLoopAsync(workItemId, cancellationToken);
    }

    private static async Task<WorkItemContext> RunNativeWorkflowAsync(
        NativeRunParameters parameters,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        var codingOptions = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Coding, context.GetEnvironmentVariable);
        using var codingChatClient = context.ChatClientFactory(codingOptions);
        var (reviewChatClient, ownedReviewClient) = ResolveReviewChatClient(
            parameters.SkipReview,
            codingOptions,
            codingChatClient,
            context);

        try
        {
            var agentTimeout = parameters.AgentTimeoutSeconds.HasValue
                ? TimeSpan.FromSeconds(parameters.AgentTimeoutSeconds.Value)
                : (TimeSpan?)null;

            var codingAgentOptions = new NativeCodingAgentOptions(
                maxIterationsPerRequest: parameters.MaxIterations ?? 12,
                executionTimeout: agentTimeout);

            var reviewAgentOptions = new NativeReviewAgentOptions(
                maxIterationsPerRequest: parameters.MaxIterations ?? 8,
                executionTimeout: agentTimeout);

            var workspaceGuard = new SafePathGuard(parameters.WorkspaceRoot);

            return await CliProgressIndicator.RunAsync(
                context.Stderr,
                "Waiting for model...",
                context.ProgressInterval,
                parameters.IsInteractive,
                progress =>
                {
                    var codingAgent = new NativeLlmCodingAgent(codingChatClient, workspaceGuard, codingAgentOptions, progress);
                    IReviewAgent? reviewAgent = reviewChatClient is not null
                        ? new NativeReviewAgent(reviewChatClient, workspaceGuard, reviewAgentOptions, progress)
                        : null;
                    var engine = new WorkflowEngine(parameters.Store, codingAgent, parameters.Verifier, reviewAgent);
                    return engine.RunAutonomousLoopAsync(parameters.WorkItemId, cancellationToken);
                },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ownedReviewClient?.Dispose();
        }
    }

    private static (IChatClient? ReviewClient, IChatClient? OwnedReviewClient) ResolveReviewChatClient(
        bool skipReview,
        LlmProviderOptions codingOptions,
        IChatClient codingChatClient,
        CliCommandContext context)
    {
        if (skipReview)
        {
            return (null, null);
        }

        var reviewOptions = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Review, context.GetEnvironmentVariable);
        if (HasSameClientConfiguration(codingOptions, reviewOptions))
        {
            return (codingChatClient, null);
        }

        var separateClient = context.ChatClientFactory(reviewOptions);
        return (separateClient, separateClient);
    }

    private static bool HasSameClientConfiguration(LlmProviderOptions left, LlmProviderOptions right) =>
        string.Equals(left.Provider, right.Provider, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Model, right.Model, StringComparison.Ordinal)
        && string.Equals(left.Endpoint, right.Endpoint, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.ApiKey, right.ApiKey, StringComparison.Ordinal)
        && left.ApiMode == right.ApiMode;

    private sealed class NativeRunParameters
    {
        public required JsonFileWorkItemStore Store { get; init; }
        public required ProcessBuildVerifier Verifier { get; init; }
        public required string WorkspaceRoot { get; init; }
        public required string WorkItemId { get; init; }
        public required int? MaxIterations { get; init; }
        public required int? AgentTimeoutSeconds { get; init; }
        public required bool IsInteractive { get; init; }
        public required bool SkipReview { get; init; }
    }
}
