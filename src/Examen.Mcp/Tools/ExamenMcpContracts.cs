using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Examen.Core.Domain;
using Examen.Orchestrator.Application;

namespace Examen.Mcp.Tools;

public sealed record ExamenSpecArtifacts(
    [property: Description("Workspace-relative path to the Spec markdown file (for example, 'docs/specs/wi-001.md').")]
    string SpecPath,
    [property: Description("Optional workspace-relative path to a durable ADR markdown file (for example, 'docs/adr/wi-001.md').")]
    string? AdrPath = null);

public sealed record ExamenInitToolOptions(
    [property: Description("Optional verification targets in '<stack>:<relativeDir>[:<label>]' format (defaults to ['dotnet:.']).")]
    string[]? Targets = null,
    [property: Description("Optional maximum autonomous attempts before escalation (default: 3).")]
    int? MaxAttempts = null,
    [property: Description("Optional actor name recorded in the audit trail with 'mcp:' prefix (defaults to 'mcp:human').")]
    string? Actor = null);

public sealed record ExamenRunToolOptions(
    [property: Description("Use offline deterministic stub coding and review agents instead of calling a live LLM provider.")]
    bool UseStub = false,
    [property: Description("Skip the adversarial read-only IReviewAgent stage after build/test verification passes.")]
    bool SkipReview = false,
    [property: Description("Run directly against workspacePath instead of isolating execution in a Git worktree.")]
    bool NoWorktree = false,
    [property: Description("Disable both layers of ProtectedPathPolicy (not recommended except when intentionally editing governance files).")]
    bool AllowProtectedPaths = false,
    [property: Description("Additional workspace-relative glob patterns to protect from autonomous edits.")]
    string[]? ProtectPaths = null,
    [property: Description("Optional maximum LLM tool-calling turns per agent request.")]
    int? MaxIterations = null,
    [property: Description("Optional timeout in seconds for each agent turn.")]
    int? TimeoutSeconds = null,
    [property: Description("Optional timeout in seconds for deterministic build/test verification steps.")]
    int? VerifyTimeoutSeconds = null);

public sealed record ExamenSmokeTestToolOptions(
    [property: Description("Optional structured command-line arguments passed via ProcessStartInfo.ArgumentList (never shell-interpolated).")]
    string[]? Arguments = null,
    [property: Description("Optional worktree-relative subdirectory in which to run the command (defaults to '.').")]
    string? RelativeWorkingDirectory = null,
    [property: Description("Optional timeout in seconds (default: 30, maximum: 120).")]
    int? TimeoutSeconds = null);

internal static class ExamenMcpJson
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, SerializerOptions);

    public static object CreateStatusPayload(WorkItemContext item) =>
        new
        {
            workItemId = item.Id,
            title = item.Title,
            state = item.State,
            canRunAutonomousStep = item.CanRunAutonomousStep,
            isSpecApproved = item.IsSpecApproved,
            failedAttemptCount = item.FailedAttemptCount,
            maxAttempts = item.MaxAttempts,
            specPath = item.SpecPath,
            adrPath = item.AdrPath,
            lastFailureReason = item.LastFailureReason,
            verificationTargets = item.VerificationTargets.Select(static t => new
            {
                stack = t.Stack,
                workingDirectory = t.WorkingDirectory,
                label = t.DisplayLabel
            }),
            workspaceIsolation = item.WorkspaceIsolation is null
                ? null
                : new
                {
                    sourceRepositoryRoot = item.WorkspaceIsolation.SourceRepositoryRoot,
                    worktreePath = item.WorkspaceIsolation.WorktreePath,
                    branchName = item.WorkspaceIsolation.BranchName,
                    baseCommitSha = item.WorkspaceIsolation.BaseCommitSha,
                    isActive = item.WorkspaceIsolation.IsActive,
                    acceptedCommitSha = item.WorkspaceIsolation.AcceptedCommitSha,
                    mergedIntoSource = item.WorkspaceIsolation.MergedIntoSource
                },
            evidence = item.Evidence is null
                ? null
                : new
                {
                    buildSucceeded = item.Evidence.BuildSucceeded,
                    testsSucceeded = item.Evidence.TestsSucceeded,
                    isSufficientForAcceptance = item.Evidence.IsSufficientForAcceptance,
                    executionOutput = item.Evidence.ExecutionOutput,
                    verifiedTargets = item.Evidence.VerifiedTargets,
                    diffSummary = item.Evidence.DiffSummary,
                    reviewSummary = item.Evidence.ReviewSummary,
                    collectedAtUtc = item.Evidence.CollectedAtUtc,
                    steps = (item.Evidence.VerificationSteps ?? []).Select(static s => new
                    {
                        stepName = s.StepName,
                        command = s.CommandHeader,
                        succeeded = s.Succeeded,
                        exitCode = s.ExitCode,
                        timedOut = s.TimedOut,
                        durationMs = s.Duration.TotalMilliseconds,
                        summary = s.Summary,
                        logFilePath = s.LogFilePath,
                        logWriteError = s.LogWriteError
                    })
                },
            finOps = new
            {
                totalDurationMs = item.TotalDurationMs,
                totalInputTokens = item.TotalTokenUsage?.InputTokens,
                totalOutputTokens = item.TotalTokenUsage?.OutputTokens,
                totalTokens = item.TotalTokenUsage?.TotalTokens,
                totalEstimatedCostUsd = item.TotalEstimatedCostUsd,
                executionHistory = item.ExecutionHistory.Select(static e => new
                {
                    stage = e.Stage,
                    attemptNumber = e.AttemptNumber,
                    startedAtUtc = e.StartedAtUtc,
                    durationMs = e.DurationMs,
                    succeeded = e.Succeeded,
                    stopReason = e.StopReason,
                    provider = e.Provider,
                    model = e.Model,
                    iterationsUsed = e.IterationsUsed,
                    inputTokens = e.TokenUsage?.InputTokens,
                    outputTokens = e.TokenUsage?.OutputTokens,
                    totalTokens = e.TokenUsage?.TotalTokens,
                    estimatedCostUsd = e.EstimatedCostUsd,
                    summary = e.Summary,
                    modifiedFiles = e.ModifiedFiles
                })
            },
            transitions = item.TransitionHistory.Select(static h => new
            {
                from = h.From,
                to = h.To,
                actor = h.Actor,
                reason = h.Reason,
                occurredAtUtc = h.OccurredAtUtc
            })
        };

    public static object CreateInitPayload(InitWorkItemOutcome outcome, string actor) =>
        new
        {
            workItemId = outcome.WorkItem.Id,
            title = outcome.WorkItem.Title,
            state = outcome.WorkItem.State,
            actor,
            specPath = outcome.WorkItem.SpecPath,
            adrPath = outcome.WorkItem.AdrPath,
            workspaceRoot = outcome.Planes.WorkspaceRoot,
            stateRoot = outcome.Planes.StateRoot,
            workItemsDirectory = outcome.Planes.WorkItemsDirectory,
            targets = outcome.WorkItem.VerificationTargets.Select(static t => new
            {
                stack = t.Stack,
                workingDirectory = t.WorkingDirectory,
                label = t.DisplayLabel
            })
        };

    public static object CreateApproveSpecPayload(WorkItemContext item, HumanConfirmation confirmation) =>
        new
        {
            workItemId = item.Id,
            state = item.State,
            actor = confirmation.AuditedActor,
            hitlConfirmation = confirmation.Method,
            isSpecApproved = item.IsSpecApproved
        };

    public static object CreateDiffPayload(WorkItemDiffOutcome outcome, bool statOnly) =>
        new
        {
            workItemId = outcome.WorkItem.Id,
            state = outcome.WorkItem.State,
            branchName = outcome.WorkItem.WorkspaceIsolation?.BranchName,
            worktreePath = outcome.WorkItem.WorkspaceIsolation?.WorktreePath,
            isActive = outcome.WorkItem.WorkspaceIsolation?.IsActive,
            statOnly,
            diff = outcome.DiffOutput
        };

    public static object CreateAcceptPayload(AcceptWorkItemOutcome outcome, HumanConfirmation confirmation) =>
        new
        {
            workItemId = outcome.WorkItem.Id,
            state = outcome.WorkItem.State,
            actor = confirmation.AuditedActor,
            hitlConfirmation = confirmation.Method,
            mergedIntoSource = outcome.MergedIntoSource,
            branchName = outcome.FinalizedIsolation?.BranchName,
            acceptedCommitSha = outcome.FinalizedIsolation?.AcceptedCommitSha,
            sourceRepositoryRoot = outcome.FinalizedIsolation?.SourceRepositoryRoot
        };

    public static object CreateRequestChangesPayload(WorkItemContext item, HumanConfirmation confirmation) =>
        new
        {
            workItemId = item.Id,
            state = item.State,
            actor = confirmation.AuditedActor,
            hitlConfirmation = confirmation.Method,
            failedAttemptCount = item.FailedAttemptCount
        };

    public static object CreateResumePayload(WorkItemContext item, HumanConfirmation confirmation, bool returnToSpecApproval) =>
        new
        {
            workItemId = item.Id,
            state = item.State,
            actor = confirmation.AuditedActor,
            hitlConfirmation = confirmation.Method,
            returnToSpecApproval
        };

    public static object CreateRejectPayload(RejectWorkItemOutcome outcome, HumanConfirmation confirmation) =>
        new
        {
            workItemId = outcome.WorkItem.Id,
            state = outcome.WorkItem.State,
            actor = confirmation.AuditedActor,
            hitlConfirmation = confirmation.Method,
            rolledBackBranch = outcome.RolledBackBranch
        };

    public static object CreateReopenSpecPayload(
        ReopenSpecWorkItemOutcome outcome,
        HumanConfirmation confirmation) =>
        new
        {
            workItemId = outcome.WorkItem.Id,
            state = outcome.WorkItem.State,
            actor = confirmation.AuditedActor,
            hitlConfirmation = confirmation.Method,
            discardedBranch = outcome.DiscardedBranch,
            specPath = outcome.WorkItem.SpecPath,
            adrPath = outcome.WorkItem.AdrPath
        };

    public static object CreateSmokeTestPayload(SmokeTestOutcome outcome, HumanConfirmation confirmation) =>
        new
        {
            confirmedBy = confirmation.AuditedActor,
            hitlConfirmation = confirmation.Method,
            workItemId = outcome.WorkItemId,
            workItemState = outcome.WorkItemState,
            worktreePath = outcome.WorktreePath,
            workingDirectory = outcome.WorkingDirectory,
            command = outcome.Command,
            succeeded = outcome.Succeeded,
            exitCode = outcome.ExitCode,
            timedOut = outcome.TimedOut,
            durationMs = outcome.DurationMs,
            timeoutSeconds = outcome.TimeoutSeconds,
            output = outcome.Output,
            outputTruncated = outcome.OutputTruncated,
            logFilePath = outcome.LogFilePath,
            summary = outcome.Summary
        };
}
