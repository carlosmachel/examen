using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Orchestrator.Engine;

public sealed class WorkflowEngine
{
    private readonly IWorkItemStore _store;
    private readonly ICodingAgent _codingAgent;
    private readonly IBuildVerifier _buildVerifier;

    public WorkflowEngine(
        IWorkItemStore store,
        ICodingAgent codingAgent,
        IBuildVerifier buildVerifier)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _codingAgent = codingAgent ?? throw new ArgumentNullException(nameof(codingAgent));
        _buildVerifier = buildVerifier ?? throw new ArgumentNullException(nameof(buildVerifier));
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
            context.RecordVerificationSuccess(evidence, actor: "orchestrator");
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
