using System.Globalization;
using System.Text;
using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Orchestrator.Engine;

public sealed class WorkflowEngine
{
    private readonly IWorkItemStore _store;
    private readonly ICodingAgent _codingAgent;
    private readonly IBuildVerifier _buildVerifier;
    private readonly IReviewAgent? _reviewAgent;

    public WorkflowEngine(
        IWorkItemStore store,
        ICodingAgent codingAgent,
        IBuildVerifier buildVerifier,
        IReviewAgent? reviewAgent)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _codingAgent = codingAgent ?? throw new ArgumentNullException(nameof(codingAgent));
        _buildVerifier = buildVerifier ?? throw new ArgumentNullException(nameof(buildVerifier));
        _reviewAgent = reviewAgent;
    }

    public async Task<WorkItemContext> RunAutonomousLoopAsync(
        string workItemId,
        CancellationToken cancellationToken = default)
    {
        var context = await _store.LoadAsync(workItemId, cancellationToken)
            ?? throw new KeyNotFoundException($"Work item '{workItemId}' was not found in store.");

        var accumulatedModifiedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (context.CanRunAutonomousStep)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (context.State == WorkItemState.Implementing)
            {
                await ExecuteImplementingStepAsync(context, accumulatedModifiedFiles, cancellationToken);
                continue;
            }

            if (context.State == WorkItemState.Verifying)
            {
                await ExecuteVerifyingStepAsync(context, accumulatedModifiedFiles, cancellationToken);
                continue;
            }

            if (context.State == WorkItemState.Reviewing)
            {
                await ExecuteReviewingStepAsync(context, accumulatedModifiedFiles, cancellationToken);
            }
        }

        return context;
    }

    private async Task ExecuteImplementingStepAsync(
        WorkItemContext context,
        HashSet<string> accumulatedModifiedFiles,
        CancellationToken cancellationToken)
    {
        var agentRequest = new AgentExecutionRequest(
            Context: context,
            AttemptNumber: context.AttemptCount + 1,
            PreviousFailureSummary: context.LastFailureReason);

        var agentResult = await _codingAgent.ExecuteAsync(agentRequest, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        RecordModifiedFiles(agentResult.ModifiedFiles, accumulatedModifiedFiles);
        context.BeginVerification(actor: "orchestrator");

        if (!agentResult.Succeeded)
        {
            var reason = !string.IsNullOrWhiteSpace(agentResult.ErrorMessage)
                ? agentResult.ErrorMessage
                : $"Coding agent stopped with '{agentResult.StopReason}': {agentResult.Summary}";

            context.RecordVerificationFailure(reason, actor: "orchestrator");
        }

        await _store.SaveAsync(context, cancellationToken);
    }

    private async Task ExecuteVerifyingStepAsync(
        WorkItemContext context,
        HashSet<string> accumulatedModifiedFiles,
        CancellationToken cancellationToken)
    {
        var verification = await _buildVerifier.VerifyAsync(context, cancellationToken);

        if (verification.Passed && verification.Evidence is { IsSufficientForAcceptance: true })
        {
            var evidence = EnrichDiffSummary(verification.Evidence, accumulatedModifiedFiles);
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
            var reason = verification.Passed
                ? "Verification reported success but returned incomplete acceptance evidence."
                : verification.FailureReason ?? "Deterministic verification failed.";

            context.RecordVerificationFailure(reason, actor: "orchestrator");
        }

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

        var orderedModified = accumulatedModifiedFiles.Count > 0
            ? accumulatedModifiedFiles.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase).ToArray()
            : null;

        var reviewRequest = new ReviewRequest(
            Context: context,
            AttemptNumber: context.AttemptCount + 1,
            VerificationEvidence: context.Evidence,
            ModifiedFiles: orderedModified);

        var reviewResult = await _reviewAgent.ReviewAsync(reviewRequest, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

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
