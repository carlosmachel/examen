using System.Diagnostics;
using System.Globalization;
using System.Text;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Core.Security;
using Examen.Core.Telemetry;

namespace Examen.Orchestrator.Engine;

public sealed class WorkflowEngine
{
    private const string CodingRole = "coding";
    private const string ReviewRole = "review";
    private const string CancelledByCallerSummary = "Stage was cancelled by the caller before completing.";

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
        using var runActivity = ExamenTelemetry.ActivitySource.StartActivity("examen.run");
        runActivity?.SetTag(ExamenTelemetry.WorkItemId, workItemId);

        var context = await _store.LoadAsync(workItemId, cancellationToken)
            ?? throw new KeyNotFoundException($"Work item '{workItemId}' was not found in store.");

        runActivity?.SetTag(ExamenTelemetry.InitialState, context.State.ToString());
        var accumulatedModifiedFiles = SeedModifiedFilesFromHistory(context);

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
            runActivity?.SetTag(ExamenTelemetry.FinalState, context.State.ToString());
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
        using var activity = StartStageActivity("examen.implementing", context.Id, attemptNumber, role: CodingRole);

        var agentRequest = new AgentExecutionRequest(
            Context: context,
            AttemptNumber: attemptNumber,
            PreviousFailureSummary: context.LastFailureReason);

        var agentResult = await ExecuteCodingAgentAsync(agentRequest, cancellationToken);
        stopwatch.Stop();

        var codingMetadata = _telemetryMetadata?.Coding;
        var telemetryRecord = new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Implementing,
            AttemptNumber: attemptNumber,
            StartedAtUtc: startedAtUtc,
            DurationMs: stopwatch.ElapsedMilliseconds,
            Succeeded: agentResult.Succeeded && agentResult.StopReason != AgentStopReason.ConfigurationError,
            StopReason: agentResult.StopReason,
            Provider: codingMetadata?.Provider,
            Model: codingMetadata?.Model,
            IterationsUsed: agentResult.IterationsUsed,
            TokenUsage: agentResult.TokenUsage,
            EstimatedCostUsd: codingMetadata?.PricingRate?.CalculateUsd(agentResult.TokenUsage),
            Summary: SanitizeSummary(agentResult.StopReason, agentResult.Summary),
            ModifiedFiles: NormalizeModifiedFiles(agentResult.ModifiedFiles));

        if (cancellationToken.IsCancellationRequested)
        {
            throw await PersistCancelledStageAsync(context, activity, telemetryRecord, cancellationToken);
        }

        RecordStageTelemetry(context, activity, telemetryRecord);

        if (agentResult.StopReason == AgentStopReason.ConfigurationError)
        {
            throw await PersistProviderConfigurationErrorAsync(
                context,
                CodingRole,
                codingMetadata,
                FormatAgentStopFailureReason(agentResult),
                cancellationToken);
        }

        RecordModifiedFiles(agentResult.ModifiedFiles, accumulatedModifiedFiles);
        context.BeginVerification(actor: "orchestrator");

        if (!ShouldProceedToVerification(agentResult, accumulatedModifiedFiles))
        {
            context.RecordVerificationFailure(FormatAgentStopFailureReason(agentResult), actor: "orchestrator");
        }

        await _store.SaveAsync(context, cancellationToken);
    }

    // ADR-018: an agent that throws on caller cancellation has spent nothing the engine can measure, but the stage
    // still gets a Cancelled record so the ledger shows the interrupted attempt.
    private async Task<AgentExecutionResult> ExecuteCodingAgentAsync(
        AgentExecutionRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _codingAgent.ExecuteAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new AgentExecutionResult(
                Succeeded: false,
                StopReason: AgentStopReason.Cancelled,
                Summary: CancelledByCallerSummary,
                ModifiedFiles: [],
                IterationsUsed: 0);
        }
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
        using var activity = StartStageActivity("examen.verifying", context.Id, attemptNumber, role: "verifier");

        var verification = await VerifyOrNullWhenCancelledAsync(context, cancellationToken);
        stopwatch.Stop();

        if (verification is null || cancellationToken.IsCancellationRequested)
        {
            var cancelledRecord = new ExecutionTelemetryRecord(
                Stage: ExecutionStage.Verifying,
                AttemptNumber: attemptNumber,
                StartedAtUtc: startedAtUtc,
                DurationMs: stopwatch.ElapsedMilliseconds,
                Succeeded: false,
                StopReason: AgentStopReason.Cancelled,
                Summary: CancelledByCallerSummary);
            throw await PersistCancelledStageAsync(context, activity, cancelledRecord, cancellationToken);
        }

        var passed = verification.Passed && verification.Evidence is { IsSufficientForAcceptance: true };
        activity?.SetTag(ExamenTelemetry.VerificationPassed, passed);

        var summary = passed
            ? ApplyVerificationSuccess(context, verification.Evidence!, accumulatedModifiedFiles)
            : ApplyVerificationFailure(context, verification);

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

    private async Task<VerificationResult?> VerifyOrNullWhenCancelledAsync(
        WorkItemContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _buildVerifier.VerifyAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private string ApplyVerificationSuccess(
        WorkItemContext context,
        AcceptanceEvidence verifiedEvidence,
        HashSet<string> accumulatedModifiedFiles)
    {
        var evidence = EnrichDiffSummary(verifiedEvidence, accumulatedModifiedFiles);
        if (_reviewAgent is not null)
        {
            context.BeginReview(evidence, actor: "orchestrator");
        }
        else
        {
            context.RecordVerificationSuccess(evidence, actor: "orchestrator");
        }

        return evidence.DiffSummary;
    }

    private static string ApplyVerificationFailure(WorkItemContext context, VerificationResult verification)
    {
        var summary = verification.Passed
            ? "Verification reported success but returned incomplete acceptance evidence."
            : verification.FailureReason ?? "Deterministic verification failed.";

        context.RecordVerificationFailure(PrefixBudgetStop(context, summary), actor: "orchestrator");
        return summary;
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
        using var activity = StartStageActivity("examen.reviewing", context.Id, attemptNumber, role: ReviewRole);

        var orderedModified = accumulatedModifiedFiles.Count > 0
            ? accumulatedModifiedFiles.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase).ToArray()
            : null;

        var reviewRequest = new ReviewRequest(
            Context: context,
            AttemptNumber: attemptNumber,
            VerificationEvidence: context.Evidence,
            ModifiedFiles: orderedModified);

        var reviewResult = await ExecuteReviewAgentAsync(_reviewAgent, reviewRequest, cancellationToken);
        stopwatch.Stop();

        var reviewMetadata = _telemetryMetadata?.Review;
        var telemetryRecord = new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Reviewing,
            AttemptNumber: attemptNumber,
            StartedAtUtc: startedAtUtc,
            DurationMs: stopwatch.ElapsedMilliseconds,
            Succeeded: reviewResult.IsApproved && reviewResult.StopReason != AgentStopReason.ConfigurationError,
            StopReason: reviewResult.StopReason,
            Provider: reviewMetadata?.Provider,
            Model: reviewMetadata?.Model,
            IterationsUsed: reviewResult.IterationsUsed > 0 ? reviewResult.IterationsUsed : null,
            TokenUsage: reviewResult.TokenUsage,
            EstimatedCostUsd: reviewMetadata?.PricingRate?.CalculateUsd(reviewResult.TokenUsage),
            Summary: SanitizeSummary(reviewResult.StopReason, reviewResult.Summary));

        if (cancellationToken.IsCancellationRequested)
        {
            throw await PersistCancelledStageAsync(context, activity, telemetryRecord, cancellationToken);
        }

        activity?.SetTag(ExamenTelemetry.ReviewApproved, reviewResult.IsApproved);
        RecordStageTelemetry(context, activity, telemetryRecord);

        if (reviewResult.StopReason == AgentStopReason.ConfigurationError)
        {
            throw await PersistProviderConfigurationErrorAsync(
                context,
                ReviewRole,
                reviewMetadata,
                reviewResult.ErrorMessage ?? reviewResult.Summary,
                cancellationToken);
        }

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

    private static async Task<ReviewResult> ExecuteReviewAgentAsync(
        IReviewAgent reviewAgent,
        ReviewRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reviewAgent.ReviewAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ReviewResult(
                Succeeded: false,
                Summary: CancelledByCallerSummary,
                Findings: [],
                StopReason: AgentStopReason.Cancelled);
        }
    }

    // ADR-018: caller cancellation is not a verdict on the work item. The spent telemetry is recorded and persisted
    // (with CancellationToken.None, because the caller's token is already cancelled), the FSM is left exactly where
    // it was, and the run still ends with OperationCanceledException.
    private async Task<OperationCanceledException> PersistCancelledStageAsync(
        WorkItemContext context,
        Activity? activity,
        ExecutionTelemetryRecord record,
        CancellationToken cancellationToken)
    {
        var cancelledRecord = record with
        {
            Succeeded = false,
            StopReason = AgentStopReason.Cancelled
        };

        RecordStageTelemetry(context, activity, cancelledRecord);
        await _store.SaveAsync(context, CancellationToken.None);
        return new OperationCanceledException(
            $"Run of work item '{context.Id}' was cancelled during {record.Stage}; spent telemetry was persisted.",
            cancellationToken);
    }

    // ADR-018: files edited before a cancellation or process restart are still in the workspace, so a resumed run
    // must keep reviewing and reporting them.
    private static HashSet<string> SeedModifiedFilesFromHistory(WorkItemContext context)
    {
        var seeded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in context.ExecutionHistory.Where(static entry => entry.Stage == ExecutionStage.Implementing))
        {
            RecordModifiedFiles(record.ModifiedFiles, seeded);
        }

        return seeded;
    }

    private static string[]? NormalizeModifiedFiles(IReadOnlyList<string>? modifiedFiles)
    {
        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        RecordModifiedFiles(modifiedFiles, normalized);
        return normalized.Count == 0
            ? null
            : [.. normalized.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)];
    }

    // ADR-017: a broken provider environment is not a defect of the work item. The telemetry is persisted, but the
    // FSM is left untouched (no Verifying/Rejected transition, no attempt consumed, Evidence and LastFailureReason
    // kept) so a re-run after fixing credentials resumes exactly where this one stopped.
    private async Task<ProviderConfigurationException> PersistProviderConfigurationErrorAsync(
        WorkItemContext context,
        string role,
        StageExecutionMetadata? metadata,
        string cause,
        CancellationToken cancellationToken)
    {
        await _store.SaveAsync(context, cancellationToken);
        return new ProviderConfigurationException(
            role,
            metadata?.Provider,
            metadata?.Model,
            metadata?.Endpoint,
            cause);
    }

    private static string SanitizeSummary(AgentStopReason stopReason, string summary) =>
        stopReason == AgentStopReason.ConfigurationError
            ? ProviderDiagnosticsSanitizer.RedactSecrets(summary)
            : summary;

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
        var activity = ExamenTelemetry.ActivitySource.StartActivity(activityName);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag(ExamenTelemetry.WorkItemId, workItemId);
        activity.SetTag(ExamenTelemetry.Attempt, attemptNumber);
        activity.SetTag(ExamenTelemetry.Role, role);
        return activity;
    }

    private static void RecordStageTelemetry(
        WorkItemContext context,
        Activity? activity,
        ExecutionTelemetryRecord record)
    {
        context.RecordExecutionTelemetry(record);
        ExamenTelemetry.ApplyStageTags(activity, record);
        ExamenTelemetry.RecordStageMetrics(record);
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
