using System.Text.Json;
using System.Text.Json.Serialization;
using Examen.Core.Domain;
using Examen.Orchestrator.Application;

namespace Examen.Cli.Commands;

internal static class CliJsonOutput
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static Task WriteStatusJsonAsync(TextWriter stdout, WorkItemContext item)
    {
        var payload = new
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

        return stdout.WriteLineAsync(JsonSerializer.Serialize(payload, SerializerOptions));
    }

    public static Task WriteDiffJsonAsync(TextWriter stdout, WorkItemDiffOutcome outcome, bool statOnly)
    {
        var payload = new
        {
            workItemId = outcome.WorkItem.Id,
            state = outcome.WorkItem.State,
            branchName = outcome.WorkItem.WorkspaceIsolation?.BranchName,
            worktreePath = outcome.WorkItem.WorkspaceIsolation?.WorktreePath,
            isActive = outcome.WorkItem.WorkspaceIsolation?.IsActive,
            statOnly,
            diff = outcome.DiffOutput
        };

        return stdout.WriteLineAsync(JsonSerializer.Serialize(payload, SerializerOptions));
    }

    public static Task WriteSetupJsonAsync(TextWriter stdout, ProjectSetupOutcome outcome)
    {
        var payload = new
        {
            workspaceRoot = outcome.WorkspaceRoot,
            defaultStateDir = outcome.DefaultStateDir,
            mode = outcome.Mode,
            gitInitializedBySetup = outcome.GitInitializedBySetup,
            initialCommitCreatedBySetup = outcome.InitialCommitCreatedBySetup,
            detectedStack = outcome.DetectedStack,
            stackToolchainAvailable = outcome.StackToolchainAvailable,
            toolchainBinary = outcome.ToolchainBinary,
            verificationNote = outcome.VerificationNote,
            createdFiles = outcome.CreatedFiles,
            updatedFiles = outcome.UpdatedFiles,
            skippedFiles = outcome.SkippedFiles,
            mcpIssues = outcome.McpIssues,
            llmPreflight = new
            {
                provider = outcome.LlmPreflight.Provider,
                model = outcome.LlmPreflight.Model,
                auth = outcome.LlmPreflight.Auth,
                ready = outcome.LlmPreflight.Ready,
                summary = outcome.LlmPreflight.Summary
            }
        };

        return stdout.WriteLineAsync(JsonSerializer.Serialize(payload, SerializerOptions));
    }
}
