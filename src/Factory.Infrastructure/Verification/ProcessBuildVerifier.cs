using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Infrastructure.Verification;

public sealed class ProcessBuildVerifier : IBuildVerifier
{
    private readonly IReadOnlyDictionary<string, IStackVerificationAdapter> _adapters;
    private readonly VerificationTarget? _defaultTarget;

    public ProcessBuildVerifier(
        ProcessVerificationOptions options,
        VerificationTarget? defaultTarget = null)
        : this(
            [new DotNetVerificationAdapter(new ProcessVerificationStepRunner(options))],
            defaultTarget)
    {
    }

    public ProcessBuildVerifier(
        IEnumerable<IStackVerificationAdapter> adapters,
        VerificationTarget? defaultTarget = null)
    {
        ArgumentNullException.ThrowIfNull(adapters);

        var map = new Dictionary<string, IStackVerificationAdapter>(StringComparer.OrdinalIgnoreCase);
        foreach (var adapter in adapters)
        {
            if (adapter is null || string.IsNullOrWhiteSpace(adapter.StackName))
            {
                throw new ArgumentException("Each verification adapter must be non-null with a non-empty StackName.", nameof(adapters));
            }

            map[adapter.StackName.Trim()] = adapter;
        }

        if (map.Count == 0)
        {
            throw new ArgumentException("At least one verification adapter must be registered.", nameof(adapters));
        }

        _adapters = map;
        _defaultTarget = defaultTarget;
    }

    public async Task<VerificationResult> VerifyAsync(
        WorkItemContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<VerificationTarget> targets = context.VerificationTargets.Count > 0
            ? context.VerificationTargets
            : _defaultTarget is not null
                ? [_defaultTarget]
                : [];

        if (targets.Count == 0)
        {
            return VerificationResult.Failure(
                $"No verification target configured for work item '{context.Id}'.");
        }

        var allSteps = new List<VerificationStepResult>();
        var verifiedTargets = new List<string>(targets.Count);

        foreach (var target in targets)
        {
            if (string.IsNullOrWhiteSpace(target.Stack)
                || !_adapters.TryGetValue(target.Stack.Trim(), out var adapter))
            {
                return VerificationResult.Failure(
                    $"No verification adapter registered for stack '{target.Stack}' (target '{target.DisplayLabel}').",
                    allSteps.Count > 0 ? allSteps : null);
            }

            var targetResult = await adapter.VerifyTargetAsync(context.Id, target, cancellationToken).ConfigureAwait(false);
            if (targetResult.Steps is { Count: > 0 })
            {
                allSteps.AddRange(targetResult.Steps);
            }

            if (!targetResult.Passed)
            {
                var failureReason = targetResult.FailureReason
                    ?? $"Verification failed for target '{target.DisplayLabel}'.";
                return VerificationResult.Failure(failureReason, allSteps.Count > 0 ? allSteps : null);
            }

            verifiedTargets.Add(target.DisplayLabel);
        }

        var conciseOutput = string.Join(Environment.NewLine, allSteps.Select(step => step.Summary));
        var evidence = new AcceptanceEvidence(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: $"Deterministic verification succeeded for {verifiedTargets.Count} target(s): {string.Join(", ", verifiedTargets)}.",
            ExecutionOutput: conciseOutput,
            CollectedAtUtc: DateTimeOffset.UtcNow,
            VerificationSteps: allSteps,
            VerifiedTargets: verifiedTargets);

        return VerificationResult.Success(evidence, allSteps);
    }
}
