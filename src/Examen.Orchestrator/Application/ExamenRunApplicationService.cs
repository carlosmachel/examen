using Examen.Agents.Native;
using Examen.Agents.Providers;
using Examen.Agents.Stubs;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Core.Security;
using Examen.Infrastructure.Git;
using Examen.Infrastructure.Persistence;
using Examen.Infrastructure.Security;
using Examen.Infrastructure.Verification;
using Examen.Orchestrator.Engine;
using Microsoft.Extensions.AI;

namespace Examen.Orchestrator.Application;

public sealed class ExamenRunApplicationService
{
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<LlmProviderOptions, IChatClient> _chatClientFactory;
    private readonly IWorkspaceIsolationManager _isolationManager;
    private readonly Func<string, IWorkItemExclusiveLock> _lockFactory;

    public ExamenRunApplicationService(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<LlmProviderOptions, IChatClient>? chatClientFactory = null,
        IWorkspaceIsolationManager? isolationManager = null,
        Func<string, IWorkItemExclusiveLock>? lockFactory = null)
    {
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _chatClientFactory = chatClientFactory ?? LlmChatClientRegistry.CreateDefault().Create;
        _isolationManager = isolationManager ?? new GitWorktreeManager();
        _lockFactory = lockFactory ?? (static workItemsDirectory => new FileWorkItemExclusiveLock(workItemsDirectory));
    }

    public async Task<WorkItemContext> RunAsync(
        RunWorkItemRequest request,
        Func<Func<IProgress<string>?, Task<WorkItemContext>>, Task<WorkItemContext>>? progressRunner = null,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(request);

        var planes = ControlDataPlaneGuard.ValidateAndResolveExistingWorkspace(request.WorkspacePath, request.StateDir);
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);
        await ExamenWorkItemApplicationService
            .EnsureExistsAsync(store, request.WorkItemId, cancellationToken)
            .ConfigureAwait(false);

        // ADR-018: held across worktree preparation and the whole autonomous loop, released when the run ends.
        await using var exclusiveLock = _lockFactory(planes.WorkItemsDirectory).Acquire(request.WorkItemId);
        var workItem = await ExamenWorkItemApplicationService
            .LoadRequiredAsync(store, request.WorkItemId, cancellationToken)
            .ConfigureAwait(false);

        if (!workItem.CanRunAutonomousStep)
        {
            return workItem;
        }

        var protectedPolicy = ProtectedPathPolicy.ForWorkItem(
            workItem,
            request.ProtectPaths,
            request.AllowProtectedPaths);

        var (executionWorkspaceRoot, verifier) = await PrepareExecutionEnvironmentAsync(
            new ExecutionSetupParameters
            {
                Planes = planes,
                Store = store,
                WorkItem = workItem,
                ProtectedPolicy = protectedPolicy,
                NoWorktree = request.NoWorktree,
                VerifyTimeoutSeconds = request.VerifyTimeoutSeconds
            },
            cancellationToken).ConfigureAwait(false);

        if (request.UseStub)
        {
            return await RunStubWorkflowAsync(store, verifier, request.WorkItemId, request.SkipReview, cancellationToken)
                .ConfigureAwait(false);
        }

        return await RunNativeWorkflowAsync(
            new NativeRunParameters
            {
                Store = store,
                Verifier = verifier,
                WorkspaceRoot = executionWorkspaceRoot,
                WorkItemId = request.WorkItemId,
                MaxIterations = request.MaxIterations,
                AgentTimeoutSeconds = request.AgentTimeoutSeconds,
                SkipReview = request.SkipReview,
                ProtectedPolicy = protectedPolicy
            },
            progressRunner,
            cancellationToken).ConfigureAwait(false);
    }

    // ADR-018: everything RunAsync would reject before its first side effect, so a background run is only spawned
    // for a request that can actually start. Returns the current persisted work item.
    public static async Task<WorkItemContext> PreflightAsync(
        RunWorkItemRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(request);

        var planes = ControlDataPlaneGuard.ValidateAndResolveExistingWorkspace(request.WorkspacePath, request.StateDir);
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);
        return await ExamenWorkItemApplicationService
            .LoadRequiredAsync(store, request.WorkItemId, cancellationToken)
            .ConfigureAwait(false);
    }

    private static void ValidateRequest(RunWorkItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateOptionalPositiveInt(request.MaxIterations, nameof(request.MaxIterations));
        ValidateOptionalPositiveInt(request.AgentTimeoutSeconds, nameof(request.AgentTimeoutSeconds));
        ValidateOptionalPositiveInt(request.VerifyTimeoutSeconds, nameof(request.VerifyTimeoutSeconds));
    }

    private async Task<(string ExecutionWorkspaceRoot, IBuildVerifier Verifier)> PrepareExecutionEnvironmentAsync(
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

        var isolation = await _isolationManager.PrepareAsync(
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
                _isolationManager,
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

    private async Task<WorkItemContext> RunNativeWorkflowAsync(
        NativeRunParameters parameters,
        Func<Func<IProgress<string>?, Task<WorkItemContext>>, Task<WorkItemContext>>? progressRunner,
        CancellationToken cancellationToken)
    {
        var codingOptions = LlmProviderOptions.FromEnvironment(ExamenAgentRole.Coding, _getEnvironmentVariable);
        var codingPricing = LlmPricingResolver.ResolveFromEnvironment(ExamenAgentRole.Coding, _getEnvironmentVariable);
        using var codingChatClient = _chatClientFactory(codingOptions);
        var (reviewChatClient, ownedReviewClient, reviewOptions) = ResolveReviewChatClient(
            parameters.SkipReview,
            codingOptions,
            codingChatClient);

        try
        {
            var reviewPricing = reviewOptions is not null
                ? LlmPricingResolver.ResolveFromEnvironment(ExamenAgentRole.Review, _getEnvironmentVariable)
                : null;
            var telemetryMetadata = new WorkflowTelemetryMetadata(
                Coding: CreateStageMetadata(codingOptions, codingPricing),
                Review: reviewOptions is not null
                    ? CreateStageMetadata(reviewOptions, reviewPricing)
                    : null);

            var agentTimeout = parameters.AgentTimeoutSeconds.HasValue
                ? TimeSpan.FromSeconds(parameters.AgentTimeoutSeconds.Value)
                : (TimeSpan?)null;

            var codingAgentOptions = new NativeCodingAgentOptions(
                maxIterationsPerRequest: parameters.MaxIterations ?? NativeCodingAgentOptions.DefaultMaxIterationsPerRequest,
                executionTimeout: agentTimeout)
            {
                ProtectedPaths = parameters.ProtectedPolicy
            };

            var reviewAgentOptions = new NativeReviewAgentOptions(
                maxIterationsPerRequest: parameters.MaxIterations ?? 8,
                executionTimeout: agentTimeout);

            var workspaceGuard = new SafePathGuard(parameters.WorkspaceRoot);

            Task<WorkItemContext> ExecuteWithProgress(IProgress<string>? progress)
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
            }

            return progressRunner is not null
                ? await progressRunner(ExecuteWithProgress).ConfigureAwait(false)
                : await ExecuteWithProgress(progress: null).ConfigureAwait(false);
        }
        finally
        {
            ownedReviewClient?.Dispose();
        }
    }

    private (IChatClient? ReviewClient, IChatClient? OwnedReviewClient, LlmProviderOptions? ReviewOptions) ResolveReviewChatClient(
        bool skipReview,
        LlmProviderOptions codingOptions,
        IChatClient codingChatClient)
    {
        if (skipReview)
        {
            return (null, null, null);
        }

        var reviewOptions = LlmProviderOptions.FromEnvironment(ExamenAgentRole.Review, _getEnvironmentVariable);
        if (HasSameClientConfiguration(codingOptions, reviewOptions))
        {
            return (codingChatClient, null, reviewOptions);
        }

        var separateClient = _chatClientFactory(reviewOptions);
        return (separateClient, separateClient, reviewOptions);
    }

    // ADR-017: only the sanitized endpoint reaches the engine, so diagnostics can never echo URL credentials.
    private static StageExecutionMetadata CreateStageMetadata(LlmProviderOptions options, LlmPricingRate? pricing) =>
        new(
            options.Provider,
            options.Model,
            pricing,
            ProviderDiagnosticsSanitizer.SanitizeEndpoint(options.Endpoint));

    private static bool HasSameClientConfiguration(LlmProviderOptions left, LlmProviderOptions right) =>
        string.Equals(left.Provider, right.Provider, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Model, right.Model, StringComparison.Ordinal)
        && string.Equals(left.Endpoint, right.Endpoint, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.ApiKey, right.ApiKey, StringComparison.Ordinal)
        && left.ApiMode == right.ApiMode;

    private static void ValidateOptionalPositiveInt(int? value, string name)
    {
        if (value.HasValue && value.Value < 1)
        {
            throw new ExamenInputValidationException($"'{name}' must be a positive integer (got '{value.Value}').");
        }
    }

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
        public required bool SkipReview { get; init; }
        public required ProtectedPathPolicy ProtectedPolicy { get; init; }
    }
}
