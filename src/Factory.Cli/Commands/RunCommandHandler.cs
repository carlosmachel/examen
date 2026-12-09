using Factory.Agents.Native;
using Factory.Agents.Providers;
using Factory.Agents.Stubs;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Git;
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
            [
                "workspace", "state-dir", "id", "max-iterations",
                "timeout-seconds", "verify-timeout-seconds", "protect-path"
            ],
            ["stub", "skip-review", "no-worktree", "allow-protected-paths"]);

        var workspace = command.GetRequiredOption("workspace");
        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var useStub = command.HasFlag("stub");
        var skipReview = command.HasFlag("skip-review");
        var noWorktree = command.HasFlag("no-worktree");
        var allowProtectedPaths = command.HasFlag("allow-protected-paths");
        var maxIterations = command.GetOptionalPositiveInt("max-iterations");
        var agentTimeoutSeconds = command.GetOptionalPositiveInt("timeout-seconds");
        var verifyTimeoutSeconds = command.GetOptionalPositiveInt("verify-timeout-seconds");

        var planes = CliCommandSupport.ValidatePlanesAndWorkspace(workspace, stateDir);
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);
        var workItem = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);
        var renderer = new CliConsoleRenderer(context.Stdout, context.Stderr);

        if (!workItem.CanRunAutonomousStep)
        {
            await renderer.WriteRunSummaryAsync(workItem, useStub).ConfigureAwait(false);
            return CliExitCodes.Success;
        }

        var protectedPolicy = ProtectedPathPolicy.ForWorkItem(
            workItem,
            command.GetOptionValues("protect-path"),
            allowProtectedPaths);

        var (executionWorkspaceRoot, verifier) = await PrepareExecutionEnvironmentAsync(
            new ExecutionSetupParameters
            {
                Planes = planes,
                Store = store,
                WorkItem = workItem,
                ProtectedPolicy = protectedPolicy,
                NoWorktree = noWorktree,
                VerifyTimeoutSeconds = verifyTimeoutSeconds
            },
            cancellationToken).ConfigureAwait(false);

        var result = useStub
            ? await RunStubWorkflowAsync(store, verifier, id, skipReview, cancellationToken).ConfigureAwait(false)
            : await RunNativeWorkflowAsync(
                new NativeRunParameters
                {
                    Store = store,
                    Verifier = verifier,
                    WorkspaceRoot = executionWorkspaceRoot,
                    WorkItemId = id,
                    MaxIterations = maxIterations,
                    AgentTimeoutSeconds = agentTimeoutSeconds,
                    IsInteractive = renderer.IsInteractive,
                    SkipReview = skipReview,
                    ProtectedPolicy = protectedPolicy
                },
                context,
                cancellationToken).ConfigureAwait(false);

        await renderer.WriteRunSummaryAsync(result, useStub).ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    private static async Task<(string ExecutionWorkspaceRoot, IBuildVerifier Verifier)> PrepareExecutionEnvironmentAsync(
        ExecutionSetupParameters setup,
        CancellationToken cancellationToken)
    {
        if (setup.NoWorktree)
        {
            var directVerifier = CreateProcessVerifier(
                setup.Planes.WorkspaceRoot,
                setup.Planes.LogsDirectory,
                setup.VerifyTimeoutSeconds);
            return (setup.Planes.WorkspaceRoot, directVerifier);
        }

        var isolationManager = new GitWorktreeManager();
        var isolation = await isolationManager.PrepareAsync(
            setup.Planes.WorkspaceRoot,
            setup.Planes.WorktreesDirectory,
            setup.WorkItem,
            cancellationToken).ConfigureAwait(false);

        setup.WorkItem.AttachWorkspaceIsolation(isolation);
        await setup.Store.SaveAsync(setup.WorkItem, cancellationToken).ConfigureAwait(false);

        IBuildVerifier verifier = CreateProcessVerifier(
            isolation.WorktreePath,
            setup.Planes.LogsDirectory,
            setup.VerifyTimeoutSeconds);

        if (!setup.ProtectedPolicy.IsDisabled)
        {
            verifier = new ProtectedPathsBuildVerifier(
                verifier,
                isolationManager,
                isolation.WorktreePath,
                setup.ProtectedPolicy);
        }

        return (isolation.WorktreePath, verifier);
    }

    private static ProcessBuildVerifier CreateProcessVerifier(
        string workspaceRoot,
        string logsDirectory,
        int? verifyTimeoutSeconds)
    {
        var verificationOptions = new ProcessVerificationOptions(
            workspaceRoot: workspaceRoot,
            logDirectory: logsDirectory,
            defaultTimeout: verifyTimeoutSeconds.HasValue
                ? TimeSpan.FromSeconds(verifyTimeoutSeconds.Value)
                : null);

        return new ProcessBuildVerifier(
            verificationOptions,
            defaultTarget: new VerificationTarget(DotNetVerificationAdapter.StackId, "."));
    }

    private static Task<WorkItemContext> RunStubWorkflowAsync(
        JsonFileWorkItemStore store,
        IBuildVerifier verifier,
        string workItemId,
        bool skipReview,
        CancellationToken cancellationToken)
    {
        IReviewAgent? reviewAgent = skipReview ? null : new StubReviewAgent();
        var telemetryMetadata = new WorkflowTelemetryMetadata(
            Coding: new StageExecutionMetadata("stub", "stub"),
            Review: skipReview ? null : new StageExecutionMetadata("stub", "stub"));
        var engine = new WorkflowEngine(store, new StubCodingAgent(), verifier, reviewAgent, telemetryMetadata);
        return engine.RunAutonomousLoopAsync(workItemId, cancellationToken);
    }

    private static async Task<WorkItemContext> RunNativeWorkflowAsync(
        NativeRunParameters parameters,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        var codingOptions = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Coding, context.GetEnvironmentVariable);
        var codingPricing = LlmPricingResolver.ResolveFromEnvironment(FactoryAgentRole.Coding, context.GetEnvironmentVariable);
        using var codingChatClient = context.ChatClientFactory(codingOptions);
        var (reviewChatClient, ownedReviewClient, reviewOptions) = ResolveReviewChatClient(
            parameters.SkipReview,
            codingOptions,
            codingChatClient,
            context);

        try
        {
            var reviewPricing = reviewOptions is not null
                ? LlmPricingResolver.ResolveFromEnvironment(FactoryAgentRole.Review, context.GetEnvironmentVariable)
                : null;
            var telemetryMetadata = new WorkflowTelemetryMetadata(
                Coding: new StageExecutionMetadata(codingOptions.Provider, codingOptions.Model, codingPricing),
                Review: reviewOptions is not null
                    ? new StageExecutionMetadata(reviewOptions.Provider, reviewOptions.Model, reviewPricing)
                    : null);

            var agentTimeout = parameters.AgentTimeoutSeconds.HasValue
                ? TimeSpan.FromSeconds(parameters.AgentTimeoutSeconds.Value)
                : (TimeSpan?)null;

            var codingAgentOptions = new NativeCodingAgentOptions(
                maxIterationsPerRequest: parameters.MaxIterations ?? 12,
                executionTimeout: agentTimeout)
            {
                ProtectedPaths = parameters.ProtectedPolicy
            };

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
                    var engine = new WorkflowEngine(
                        parameters.Store,
                        codingAgent,
                        parameters.Verifier,
                        reviewAgent,
                        telemetryMetadata);
                    return engine.RunAutonomousLoopAsync(parameters.WorkItemId, cancellationToken);
                },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ownedReviewClient?.Dispose();
        }
    }

    private static (IChatClient? ReviewClient, IChatClient? OwnedReviewClient, LlmProviderOptions? ReviewOptions) ResolveReviewChatClient(
        bool skipReview,
        LlmProviderOptions codingOptions,
        IChatClient codingChatClient,
        CliCommandContext context)
    {
        if (skipReview)
        {
            return (null, null, null);
        }

        var reviewOptions = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Review, context.GetEnvironmentVariable);
        if (HasSameClientConfiguration(codingOptions, reviewOptions))
        {
            return (codingChatClient, null, reviewOptions);
        }

        var separateClient = context.ChatClientFactory(reviewOptions);
        return (separateClient, separateClient, reviewOptions);
    }

    private static bool HasSameClientConfiguration(LlmProviderOptions left, LlmProviderOptions right) =>
        string.Equals(left.Provider, right.Provider, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Model, right.Model, StringComparison.Ordinal)
        && string.Equals(left.Endpoint, right.Endpoint, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.ApiKey, right.ApiKey, StringComparison.Ordinal)
        && left.ApiMode == right.ApiMode;

    private sealed class ExecutionSetupParameters
    {
        public required ControlDataPlanePaths Planes { get; init; }
        public required JsonFileWorkItemStore Store { get; init; }
        public required WorkItemContext WorkItem { get; init; }
        public required ProtectedPathPolicy ProtectedPolicy { get; init; }
        public required bool NoWorktree { get; init; }
        public required int? VerifyTimeoutSeconds { get; init; }
    }

    private sealed class NativeRunParameters
    {
        public required JsonFileWorkItemStore Store { get; init; }
        public required IBuildVerifier Verifier { get; init; }
        public required string WorkspaceRoot { get; init; }
        public required string WorkItemId { get; init; }
        public required int? MaxIterations { get; init; }
        public required int? AgentTimeoutSeconds { get; init; }
        public required bool IsInteractive { get; init; }
        public required bool SkipReview { get; init; }
        public required ProtectedPathPolicy ProtectedPolicy { get; init; }
    }
}
