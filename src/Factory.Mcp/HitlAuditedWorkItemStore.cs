using Factory.Core.Domain;
using Factory.Core.Ports;
using ModelContextProtocol;

namespace Factory.Mcp;

// What the human saw in the confirmation form. The decision only applies to this exact work item version.
internal sealed record WorkItemDecisionBaseline(WorkItemState State, IReadOnlyList<StateTransition> TransitionHistory)
{
    public static WorkItemDecisionBaseline Capture(WorkItemContext item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new WorkItemDecisionBaseline(item.State, [.. item.TransitionHistory]);
    }

    public bool Matches(WorkItemContext item) =>
        item.State == State && item.TransitionHistory.SequenceEqual(TransitionHistory);
}

// Wraps the store handed to FactoryWorkItemApplicationService for one HITL decision, so that Factory.Core and the
// application layer stay untouched (ADR-013, section 6):
// - LoadAsync is the post-answer reload: it refuses to proceed when the work item no longer matches the form
//   (TOCTOU), which leaves only the reload-to-save window open (accepted residual risk in ADR-013).
// - SaveAsync records how the human decision was confirmed in the reason of the transitions this call appended,
//   within the single atomic write the application service already performs.
internal sealed class HitlAuditedWorkItemStore : IWorkItemStore
{
    private readonly IWorkItemStore _inner;
    private readonly WorkItemDecisionBaseline? _expected;
    private readonly string _confirmationMethod;
    private readonly string _toolName;
    private int? _loadedTransitionCount;

    public HitlAuditedWorkItemStore(
        IWorkItemStore inner,
        WorkItemDecisionBaseline? expected,
        string confirmationMethod,
        string toolName)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _expected = expected;
        _confirmationMethod = confirmationMethod;
        _toolName = toolName;
    }

    public async Task<WorkItemContext?> LoadAsync(string workItemId, CancellationToken cancellationToken = default)
    {
        var item = await _inner.LoadAsync(workItemId, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return null;
        }

        if (_expected is not null && !_expected.Matches(item))
        {
            throw new McpException(
                $"HITL gate blocked '{_toolName}': work item '{item.Id}' changed after the confirmation form was shown " +
                $"(form showed state '{_expected.State}' with {_expected.TransitionHistory.Count} transitions; now '{item.State}' with {item.TransitionHistory.Count}). " +
                "Nothing was changed; review the current state and confirm again.");
        }

        _loadedTransitionCount = item.TransitionHistory.Count;
        return item;
    }

    public Task SaveAsync(WorkItemContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _inner.SaveAsync(AnnotateNewTransitions(context), cancellationToken);
    }

    public Task<bool> ExistsAsync(string workItemId, CancellationToken cancellationToken = default) =>
        _inner.ExistsAsync(workItemId, cancellationToken);

    private WorkItemContext AnnotateNewTransitions(WorkItemContext context)
    {
        var firstNewIndex = _loadedTransitionCount ?? context.TransitionHistory.Count;
        if (firstNewIndex >= context.TransitionHistory.Count)
        {
            return context;
        }

        var snapshot = context.ToSnapshot();
        var history = snapshot.TransitionHistory
            .Select((transition, index) => index >= firstNewIndex
                ? transition with { Reason = $"{transition.Reason} [{_confirmationMethod}]" }
                : transition)
            .ToArray();

        return WorkItemContext.FromSnapshot(snapshot with { TransitionHistory = history });
    }
}
