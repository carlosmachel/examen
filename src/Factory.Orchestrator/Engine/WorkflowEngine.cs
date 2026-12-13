using System.Diagnostics;
using System.Globalization;
using System.Text;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Core.Telemetry;

namespace Factory.Orchestrator.Engine;

public sealed class WorkflowEngine
{
    private readonly IWorkItemStore _store;
    private readonly ICodingAgent _codingAgent;
    private readonly IBuildVerifier _buildVerifier;
    private readonly IReviewAgent? _reviewAgent;
    private readonly WorkflowTelemetryMetadata? _telemetryMetadata;

    public WorkflowEngine(
        IWorkItemStore store,
        ICodingAgent codingAgent,
        IBuildVerifier buildVerifier,
        IReviewAgent? reviewAgent,
        WorkflowTelemetryMetadata? telemetryMetadata = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _codingAgent = codingAgent ?? throw new ArgumentNullException(nameof(codingAgent));
        _buildVerifier = buildVerifier ?? throw new ArgumentNullException(nameof(buildVerifier));
        _reviewAgent = reviewAgent;
        _telemetryMetadata = telemetryMetadata;
    }

    public async Task<WorkItemContext> RunAutonomousLoopAsync(
        string workItemId,
        CancellationToken cancellationToken = default)
    {
        using var runActivity = FactoryTelemetry.ActivitySource.StartActivity("factory.run");
        runActivity?.SetTag(FactoryTelemetry.WorkItemId, workItemId);

        var context = await _store.LoadAsync(workItemId, cancellationToken)
            ?? throw new KeyNotFoundException($"Work item '{workItemId}' was not found in store.");

        runActivity?.SetTag(FactoryTelemetry.InitialState, context.State.ToString());
        var accumulatedModifiedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            while (context.CanRunAutonomousStep)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ExecuteCurrentStateStepAsync(context, accumulatedModifiedFiles, cancellationToken);
            }

            return context;
        }
        finally
        {
            runActivity?.SetTag(FactoryTelemetry.FinalState, context.State.ToString());
        }
    }

    private Task ExecuteCurrentStateStepAsync(
        WorkItemContext context,
        HashSet<string> accumulatedModifiedFiles,
        CancellationToken cancellationToken) =>
        context.State switch
        {
            WorkItemState.Implementing => ExecuteImplementingStepAsync(context, accumulatedModifiedFiles, cancellationToken),
            WorkItemState.Verifying => ExecuteVerifyingStepAsync(context, accumulatedModifiedFiles, cancellationToken),
            WorkItemState.Reviewing => ExecuteReviewingStepAsync(context, accumulatedModifiedFiles, cancellationToken),
            _ => Task.CompletedTask
        };

    private async Task ExecuteImplementingStepAsync(
        WorkItemContext context,
        HashSet<string> accumulatedModifiedFiles,
        CancellationToken cancellationToken)
    {
        var attemptNumber = context.FailedAttemptCount + 1;
        var startedAtUtc = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        using var activity = StartStageActivity("factory.implementing", context.Id, attemptNumber, role: "coding");

        var agentRequest = new AgentExecutionRequest(
            Context: context,
            AttemptNumber: attemptNumber,
            PreviousFailureSummary: context.LastFailureReason);

        var agentResult = await _codingAgent.ExecuteAsync(agentRequest, cancellationToken);
        stopwatch.Stop();
        cancellationToken.ThrowIfCancellationRequested();

        var codingMetadata = _telemetryMetadata?.Coding;
        var telemetryRecord = new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Implementing,
            AttemptNumber: attemptNumber,
            StartedAtUtc: startedAtUtc,
            DurationMs: stopwatch.ElapsedMilliseconds,
            Succeeded: agentResult.Succeeded,
            StopReason: agentResult.StopReason,
            Provider: codingMetadata?.Provider,
            Model: codingMetadata?.Model,
            IterationsUsed: agentResult.IterationsUsed,
            TokenUsage: agentResult.TokenUsage,
            EstimatedCostUsd: codingMetadata?.PricingRate?.CalculateUsd(agentResult.TokenUsage),
            Summary: agentResult.Summary);
        RecordStageTelemetry(context, activity, telemetryRecord);

        RecordModifiedFiles(agentResult.ModifiedFiles, accumulatedModifiedFiles);
        context.BeginVerification(actor: "orchestrator");

        if (!ShouldProceedToVerification(agentResult, accumulatedModifiedFiles))
        {
            context.RecordVerificationFailure(FormatAgentStopFailureReason(agentResult), actor: "orchestrator");
        }

        await _store.SaveAsync(context, cancellationToken);
    }

    // ADR-015: a budget stop (iteration cap or timeout) says nothing about whether the code is wrong, so the
    // deterministic gate decides. An empty accumulated set is never verified: an untouched scaffold could pass
    // on a template test and produce a false green.
    private static bool ShouldProceedToVerification(
        AgentExecutionResult agentResult,
        HashSet<string> accumulatedModifiedFiles) =>
        agentResult.Succeeded
        || (IsBudgetStop(agentResult.StopReason) && accumulatedModifiedFiles.Count > 0);

    private static bool IsBudgetStop(AgentStopReason? stopReason) =>
        stopReason is AgentStopReason.MaxIterationsReached or AgentStopReason.TimedOut;

    private static string FormatAgentStopFailureReason(AgentExecutionResult agentResult) =>
        !string.IsNullOrWhiteSpace(agentResult.ErrorMessage)
            ? agentResult.ErrorMessage
            : $"Coding agent stopped with '{agentResult.StopReason}': {agentResult.Summary}";

    private async Task ExecuteVerifyingStepAsync(
        WorkItemContext context,
        HashSet<string> accumulatedModifiedFiles,
        CancellationToken cancellationToken)
    {
        var attemptNumber = context.FailedAttemptCount + 1;
        var startedAtUtc = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        using var activity = StartStageActivity("factory.verifying", context.Id, attemptNumber, role: "verifier");

        var verification = await _buildVerifier.VerifyAsync(context, cancellationToken);
        stopwatch.Stop();

        var passed = verification.Passed && verification.Evidence is { IsSufficientForAcceptance: true };
        activity?.SetTag(FactoryTelemetry.VerificationPassed, passed);

        string summary;
        if (passed)
        {
            var evidence = EnrichDiffSummary(verification.Evidence!, accumulatedModifiedFiles);
            summary = evidence.DiffSummary;
            if (_reviewAgent is not null)
            {
                context.BeginReview(evidence, actor: "orchestrator");
            }
            else
            {
                context.RecordVerificationSuccess(evidence, actor: "orchestrator");
            }
        }
        else
        {
            summary = verification.Passed
                ? "Verification reported success but returned incomplete acceptance evidence."
                : verification.FailureReason ?? "Deterministic verification failed.";

            context.RecordVerificationFailure(PrefixBudgetStop(context, summary), actor: "orchestrator");
        }

        var telemetryRecord = new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Verifying,
            AttemptNumber: attemptNumber,
            StartedAtUtc: startedAtUtc,
            DurationMs: stopwatch.ElapsedMilliseconds,
            Succeeded: passed,
            Summary: summary);
        RecordStageTelemetry(context, activity, telemetryRecord);

        await _store.SaveAsync(context, cancellationToken);
    }

    private async Task ExecuteReviewingStepAsync(
        WorkItemContext context,
        HashSet<string> accumulatedModifiedFiles,
        CancellationToken cancellationToken)
    {
        if (_reviewAgent is null)
        {
            context.RecordReviewApproved("Review skipped.", actor: "orchestrator");
            await _store.SaveAsync(context, cancellationToken);
            return;
        }

        if (context.Evidence is null)
        {
            context.RecordReviewRejected(
                "Cannot execute semantic review without verified acceptance evidence.",
                actor: "orchestrator");
            await _store.SaveAsync(context, cancellationToken);
            return;
        }

        var attemptNumber = context.FailedAttemptCount + 1;
        var startedAtUtc = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        using var activity = StartStageActivity("factory.reviewing", context.Id, attemptNumber, role: "review");

        var orderedModified = accumulatedModifiedFiles.Count > 0
            ? accumulatedModifiedFiles.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase).ToArray()
            : null;

        var reviewRequest = new ReviewRequest(
            Context: context,
            AttemptNumber: attemptNumber,
            VerificationEvidence: context.Evidence,
            ModifiedFiles: orderedModified);

        var reviewResult = await _reviewAgent.ReviewAsync(reviewRequest, cancellationToken);
        stopwatch.Stop();
        cancellationToken.ThrowIfCancellationRequested();

        activity?.SetTag(FactoryTelemetry.ReviewApproved, reviewResult.IsApproved);

        var reviewMetadata = _telemetryMetadata?.Review;
        var telemetryRecord = new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Reviewing,
            AttemptNumber: attemptNumber,
            StartedAtUtc: startedAtUtc,
            DurationMs: stopwatch.ElapsedMilliseconds,
            Succeeded: reviewResult.IsApproved,
            StopReason: reviewResult.StopReason,
            Provider: reviewMetadata?.Provider,
            Model: reviewMetadata?.Model,
            IterationsUsed: reviewResult.IterationsUsed > 0 ? reviewResult.IterationsUsed : null,
            TokenUsage: reviewResult.TokenUsage,
            EstimatedCostUsd: reviewMetadata?.PricingRate?.CalculateUsd(reviewResult.TokenUsage),
            Summary: reviewResult.Summary);
        RecordStageTelemetry(context, activity, telemetryRecord);

        if (reviewResult.IsApproved)
        {
            var reviewSummary = FormatApprovedReviewSummary(reviewResult);
            context.RecordReviewApproved(reviewSummary, actor: "orchestrator");
        }
        else
        {
            var rejectionReason = FormatRejectionReason(reviewResult);
            context.RecordReviewRejected(rejectionReason, actor: "orchestrator");
        }

        await _store.SaveAsync(context, cancellationToken);
    }

    // ADR-015: the stop reason is read from the persisted Implementing record (not from engine state) so the
    // feedback stays correct when a run resumes from Verifying in a new process.
    private static string PrefixBudgetStop(WorkItemContext context, string verificationSummary)
    {
        var lastImplementing = context.ExecutionHistory.LastOrDefault(static entry => entry.Stage == ExecutionStage.Implementing);
        if (lastImplementing is not { Succeeded: false } || !IsBudgetStop(lastImplementing.StopReason))
        {
            return verificationSummary;
        }

        return $"Coding agent stopped with '{lastImplementing.StopReason}' before declaring completion, and verification failed: {verificationSummary}";
    }

    private static Activity? StartStageActivity(
        string activityName,
        string workItemId,
        int attemptNumber,
        string role)
    {
        var activity = FactoryTelemetry.ActivitySource.StartActivity(activityName);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag(FactoryTelemetry.WorkItemId, workItemId);
        activity.SetTag(FactoryTelemetry.Attempt, attemptNumber);
        activity.SetTag(FactoryTelemetry.Role, role);
        return activity;
    }

    private static void RecordStageTelemetry(
        WorkItemContext context,
        Activity? activity,
        ExecutionTelemetryRecord record)
    {
        context.RecordExecutionTelemetry(record);
        FactoryTelemetry.ApplyStageTags(activity, record);
        FactoryTelemetry.RecordStageMetrics(record);
    }

    private static string FormatApprovedReviewSummary(ReviewResult result)
    {
        var baseSummary = string.IsNullOrWhiteSpace(result.Summary)
            ? "Adversarial review approved changes with no blocking findings."
            : result.Summary.Trim();

        var warnings = result.Findings?
            .Where(static finding => finding.Severity == ReviewSeverity.Warning)
            .ToArray() ?? [];

        if (warnings.Length == 0)
        {
            return baseSummary;
        }

        var builder = new StringBuilder();
        builder.Append(baseSummary);
        builder.Append(CultureInfo.InvariantCulture, $" | Warnings ({warnings.Length}): ");
        builder.Append(string.Join("; ", warnings.Select(FormatFindingInline)));
        return builder.ToString();
    }

    private static string FormatRejectionReason(ReviewResult result)
    {
        var blocking = result.Findings?
            .Where(static finding => finding.Severity == ReviewSeverity.Blocking)
            .ToArray() ?? [];

        if (blocking.Length > 0)
        {
            var items = string.Join("; ", blocking.Select(FormatFindingInline));
            return $"Semantic review rejected ({blocking.Length} blocking finding(s)): {items}";
        }

        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            return $"Semantic review failed ({result.StopReason}): {result.ErrorMessage.Trim()}";
        }

        if (!string.IsNullOrWhiteSpace(result.Summary))
        {
            return $"Semantic review failed ({result.StopReason}): {result.Summary.Trim()}";
        }

        return $"Semantic review failed with stop reason '{result.StopReason}'.";
    }

    private static string FormatFindingInline(ReviewFinding finding)
    {
        var location = !string.IsNullOrWhiteSpace(finding.FilePath)
            ? $" ({finding.FilePath.Trim()})"
            : string.Empty;
        var title = string.IsNullOrWhiteSpace(finding.Title) ? "Finding" : finding.Title.Trim();
        var description = string.IsNullOrWhiteSpace(finding.Description) ? string.Empty : $": {finding.Description.Trim()}";
        return $"{title}{location}{description}";
    }

    private static void RecordModifiedFiles(
        IReadOnlyList<string>? modifiedFiles,
        HashSet<string> accumulatedModifiedFiles)
    {
        if (modifiedFiles is not { Count: > 0 })
        {
            return;
        }

        foreach (var modifiedFile in modifiedFiles.Where(static file => !string.IsNullOrWhiteSpace(file)))
        {
            accumulatedModifiedFiles.Add(modifiedFile.Trim());
        }
    }

    private static AcceptanceEvidence EnrichDiffSummary(
        AcceptanceEvidence evidence,
        HashSet<string> modifiedFiles)
    {
        if (modifiedFiles.Count == 0)
        {
            return evidence;
        }

        var ordered = modifiedFiles
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var modifiedNote = $"Modified {ordered.Length} file(s): {string.Join(", ", ordered)}";
        if (evidence.DiffSummary.Contains(modifiedNote, StringComparison.OrdinalIgnoreCase))
        {
            return evidence;
        }

        return evidence with
        {
            DiffSummary = $"{evidence.DiffSummary} | {modifiedNote}"
        };
    }
}
