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

        while (context.CanRunAutonomousStep)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (context.State == WorkItemState.Implementing)
            {
                var agentRequest = new AgentExecutionRequest(
                    Context: context,
                    AttemptNumber: context.AttemptCount + 1,
                    PreviousFailureSummary: context.LastFailureReason);

                var agentResult = await _codingAgent.ExecuteAsync(agentRequest, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                context.BeginVerification(actor: "orchestrator");

                if (!agentResult.Succeeded)
                {
                    var reason = !string.IsNullOrWhiteSpace(agentResult.ErrorMessage)
                        ? agentResult.ErrorMessage
                        : $"Coding agent stopped with '{agentResult.StopReason}': {agentResult.Summary}";

                    context.RecordVerificationFailure(reason, actor: "orchestrator");
                }

                await _store.SaveAsync(context, cancellationToken);
                continue;
            }

            if (context.State == WorkItemState.Verifying)
            {
                var verification = await _buildVerifier.VerifyAsync(context, cancellationToken);

                if (verification.Passed && verification.Evidence is { IsSufficientForAcceptance: true })
                {
                    context.RecordVerificationSuccess(verification.Evidence, actor: "orchestrator");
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
        }

        return context;
    }
}
