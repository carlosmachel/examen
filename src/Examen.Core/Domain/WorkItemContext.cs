namespace Examen.Core.Domain;

public sealed class WorkItemContext
{
    public const int DefaultMaxAttempts = 3;

    private readonly List<StateTransition> _transitionHistory;
    private readonly List<VerificationTarget> _verificationTargets;
    private readonly List<ExecutionTelemetryRecord> _executionHistory;

    private WorkItemContext(WorkItemSnapshot snapshot, bool isLoadedFromSnapshot)
    {
        Id = snapshot.Id;
        Version = isLoadedFromSnapshot ? snapshot.Version : 0;
        IsLoadedFromSnapshot = isLoadedFromSnapshot;
        Title = snapshot.Title;
        State = snapshot.State;
        FailedAttemptCount = snapshot.FailedAttemptCount;
        MaxAttempts = snapshot.MaxAttempts;
        SpecPath = snapshot.SpecPath;
        AdrPath = string.IsNullOrWhiteSpace(snapshot.AdrPath) ? null : snapshot.AdrPath.Trim();
        IsSpecApproved = snapshot.IsSpecApproved;
        LastFailureReason = snapshot.LastFailureReason;
        Evidence = snapshot.Evidence;
        WorkspaceIsolation = snapshot.WorkspaceIsolation;
        _transitionHistory = snapshot.TransitionHistory is null ? [] : [.. snapshot.TransitionHistory];
        _verificationTargets = snapshot.VerificationTargets is null ? [] : [.. snapshot.VerificationTargets];
        _executionHistory = snapshot.ExecutionHistory is null ? [] : [.. snapshot.ExecutionHistory];
    }

    public string Id { get; }
    public string Title { get; }

    // ADR-018: the persisted version this instance was read from (or last written as); 0 for a never-saved item.
    public long Version { get; private set; }
    public bool IsLoadedFromSnapshot { get; }
    public WorkItemState State { get; private set; }
    public int FailedAttemptCount { get; private set; }
    public int MaxAttempts { get; }
    public string? SpecPath { get; private set; }
    public string? AdrPath { get; private set; }
    public bool IsSpecApproved { get; private set; }
    public string? LastFailureReason { get; private set; }
    public AcceptanceEvidence? Evidence { get; private set; }
    public WorkspaceIsolationInfo? WorkspaceIsolation { get; private set; }
    public IReadOnlyList<StateTransition> TransitionHistory => _transitionHistory.AsReadOnly();
    public IReadOnlyList<VerificationTarget> VerificationTargets => _verificationTargets.AsReadOnly();
    public IReadOnlyList<ExecutionTelemetryRecord> ExecutionHistory => _executionHistory.AsReadOnly();

    public AgentTokenUsage? TotalTokenUsage => ComputeTotalTokenUsage();
    public decimal? TotalEstimatedCostUsd => ComputeTotalEstimatedCostUsd();
    public long TotalDurationMs => _executionHistory.Sum(static entry => entry.DurationMs);

    public bool IsTerminal => State is WorkItemState.Accepted or WorkItemState.Rejected;

    public bool IsWaitingForHuman => State is WorkItemState.AwaitingSpecApproval
        or WorkItemState.EscalatedToHuman
        or WorkItemState.AwaitingAcceptance;

    public bool CanRunAutonomousStep => State is WorkItemState.Implementing
        or WorkItemState.Verifying
        or WorkItemState.Reviewing;

    public bool CanReopenSpec => CanRunAutonomousStep;

    public bool CanReject => State is WorkItemState.AwaitingSpecApproval
        or WorkItemState.Implementing
        or WorkItemState.Verifying
        or WorkItemState.Reviewing
        or WorkItemState.EscalatedToHuman
        or WorkItemState.AwaitingAcceptance;

    public static WorkItemContext Create(
        string id,
        string title,
        int maxAttempts = DefaultMaxAttempts,
        IEnumerable<VerificationTarget>? verificationTargets = null)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Work item ID must not be empty.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Work item title must not be empty.", nameof(title));
        }

        if (maxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "MaxAttempts must be at least 1.");
        }

        var initialSnapshot = new WorkItemSnapshot(
            Id: id.Trim(),
            Title: title.Trim(),
            State: WorkItemState.Draft,
            FailedAttemptCount: 0,
            MaxAttempts: maxAttempts,
            SpecPath: null,
            AdrPath: null,
            IsSpecApproved: false,
            LastFailureReason: null,
            Evidence: null,
            TransitionHistory: [],
            VerificationTargets: verificationTargets is null ? null : [.. verificationTargets]);

        return new WorkItemContext(initialSnapshot, isLoadedFromSnapshot: false);
    }

    public void ConfigureVerificationTargets(IEnumerable<VerificationTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);

        var list = targets.ToList();
        if (list.Any(static t => t is null || string.IsNullOrWhiteSpace(t.Stack) || string.IsNullOrWhiteSpace(t.WorkingDirectory)))
        {
            throw new ArgumentException("Each verification target must specify a non-empty Stack and WorkingDirectory.", nameof(targets));
        }

        _verificationTargets.Clear();
        _verificationTargets.AddRange(list);
    }

    public static WorkItemContext FromSnapshot(WorkItemSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (string.IsNullOrWhiteSpace(snapshot.Id))
        {
            throw new ArgumentException("Snapshot ID must not be empty.", nameof(snapshot));
        }

        if (string.IsNullOrWhiteSpace(snapshot.Title))
        {
            throw new ArgumentException("Snapshot title must not be empty.", nameof(snapshot));
        }

        if (snapshot.MaxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(snapshot), "Snapshot MaxAttempts must be at least 1.");
        }

        if (snapshot.FailedAttemptCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(snapshot), "Snapshot FailedAttemptCount must not be negative.");
        }

        if (snapshot.Version < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(snapshot), "Snapshot Version must not be negative.");
        }

        return new WorkItemContext(snapshot, isLoadedFromSnapshot: true);
    }

    public void MarkPersistedVersion(long version)
    {
        if (version < 1 || version <= Version)
        {
            throw new ArgumentOutOfRangeException(
                nameof(version),
                $"Persisted version must be at least 1 and greater than the current version {Version} (got {version}).");
        }

        Version = version;
    }

    public WorkItemSnapshot ToSnapshot() => new(
        Id,
        Title,
        State,
        FailedAttemptCount,
        MaxAttempts,
        SpecPath,
        AdrPath,
        IsSpecApproved,
        LastFailureReason,
        Evidence,
        [.. _transitionHistory],
        _verificationTargets.Count > 0 ? [.. _verificationTargets] : null,
        WorkspaceIsolation,
        _executionHistory.Count > 0 ? [.. _executionHistory] : null,
        Version);

    public void RecordExecutionTelemetry(ExecutionTelemetryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (record.AttemptNumber < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "AttemptNumber must not be negative.");
        }

        if (record.DurationMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "DurationMs must not be negative.");
        }

        if (record.EstimatedCostUsd is < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "EstimatedCostUsd must not be negative.");
        }

        _executionHistory.Add(record);
    }

    public void AttachWorkspaceIsolation(WorkspaceIsolationInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        EnsureNonEmpty(info.SourceRepositoryRoot, nameof(info));
        EnsureNonEmpty(info.WorktreePath, nameof(info));
        EnsureNonEmpty(info.BranchName, nameof(info));
        EnsureNonEmpty(info.BaseCommitSha, nameof(info));

        WorkspaceIsolation = info;
    }

    public void MarkWorkspaceIsolationFinalized(string? acceptedCommitSha)
    {
        if (WorkspaceIsolation is null)
        {
            throw new InvalidOperationException("Cannot finalize workspace isolation when no isolation metadata is attached.");
        }

        var normalizedSha = string.IsNullOrWhiteSpace(acceptedCommitSha)
            ? WorkspaceIsolation.AcceptedCommitSha
            : acceptedCommitSha.Trim();

        WorkspaceIsolation = WorkspaceIsolation with
        {
            IsActive = false,
            AcceptedCommitSha = normalizedSha
        };
    }

    public void MarkWorkspaceIsolationMerged()
    {
        if (WorkspaceIsolation is not { IsActive: false })
        {
            throw new InvalidOperationException(
                "Cannot mark workspace isolation as merged before it has been finalized.");
        }

        WorkspaceIsolation = WorkspaceIsolation with { MergedIntoSource = true };
    }

    // ADR-018: AcceptAsync validates the FSM precondition before any Git side effect, so an invalid accept
    // never commits, removes a worktree or merges a branch.
    public void EnsureCanAccept()
    {
        EnsureState(WorkItemState.AwaitingAcceptance, WorkItemState.Accepted);
        EnsureSufficientAcceptanceEvidence();
    }

    public void ClearWorkspaceIsolation()
    {
        WorkspaceIsolation = null;
    }

    public void SubmitForSpecApproval(
        string specPath,
        string? adrPath = null,
        string actor = "human",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureState(WorkItemState.Draft, WorkItemState.AwaitingSpecApproval);

        if (string.IsNullOrWhiteSpace(specPath))
        {
            throw new ArgumentException("Spec path is required before submitting for approval.", nameof(specPath));
        }

        SpecPath = specPath.Trim();
        AdrPath = string.IsNullOrWhiteSpace(adrPath) ? null : adrPath.Trim();
        IsSpecApproved = false;

        TransitionTo(
            WorkItemState.AwaitingSpecApproval,
            AdrPath is null
                ? $"Submitted Spec '{SpecPath}' for HITL 1 approval."
                : $"Submitted Spec '{SpecPath}' and ADR '{AdrPath}' for HITL 1 approval.",
            actor,
            occurredAtUtc);
    }

    public void ReopenSpec(
        string reason,
        string actor = "human",
        DateTimeOffset? occurredAtUtc = null)
    {
        if (!CanReopenSpec)
        {
            throw new InvalidStateTransitionException(
                State,
                $"Cannot reopen spec from state '{State}'. Reopening is only valid during autonomous execution.",
                WorkItemState.AwaitingSpecApproval);
        }

        EnsureNonEmpty(reason, nameof(reason));
        var trimmedReason = reason.Trim();
        FailedAttemptCount = 0;
        IsSpecApproved = false;
        Evidence = null;
        LastFailureReason = trimmedReason;

        TransitionTo(
            WorkItemState.AwaitingSpecApproval,
            $"Human reopened spec from '{State}': {trimmedReason}",
            actor,
            occurredAtUtc);
    }

    public void RequestSpecRevision(
        string reason,
        string actor = "human",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureState(WorkItemState.AwaitingSpecApproval, WorkItemState.Draft);
        EnsureNonEmpty(reason, nameof(reason));

        IsSpecApproved = false;
        LastFailureReason = reason.Trim();

        TransitionTo(WorkItemState.Draft, reason.Trim(), actor, occurredAtUtc);
    }

    public void ApproveSpec(
        string actor = "human",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureState(WorkItemState.AwaitingSpecApproval, WorkItemState.Implementing);

        if (string.IsNullOrWhiteSpace(SpecPath))
        {
            throw new InvalidStateTransitionException(
                State,
                "Cannot approve spec without SpecPath defined.",
                WorkItemState.Implementing);
        }

        IsSpecApproved = true;
        LastFailureReason = null;

        TransitionTo(
            WorkItemState.Implementing,
            AdrPath is null
                ? "HITL 1 approved Spec; starting autonomous implementation loop."
                : "HITL 1 approved Spec and ADR; starting autonomous implementation loop.",
            actor,
            occurredAtUtc);
    }

    public void BeginVerification(
        string actor = "orchestrator",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureState(WorkItemState.Implementing, WorkItemState.Verifying);

        if (!IsSpecApproved)
        {
            throw new InvalidStateTransitionException(
                State,
                "Cannot verify implementation without HITL 1 spec approval.",
                WorkItemState.Verifying);
        }

        TransitionTo(
            WorkItemState.Verifying,
            $"Implementation step completed; running deterministic verification (attempt {FailedAttemptCount + 1}/{MaxAttempts}).",
            actor,
            occurredAtUtc);
    }

    public void RecordVerificationSuccess(
        AcceptanceEvidence evidence,
        string actor = "orchestrator",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureState(WorkItemState.Verifying, WorkItemState.AwaitingAcceptance);
        EnsureCompleteEvidence(
            evidence,
            WorkItemState.AwaitingAcceptance,
            "Cannot transition to AwaitingAcceptance without complete verification evidence (build, tests, diff summary, execution output, and all configured targets).");

        Evidence = evidence;
        LastFailureReason = null;

        TransitionTo(
            WorkItemState.AwaitingAcceptance,
            "Deterministic verification passed with complete evidence; awaiting HITL 2 acceptance.",
            actor,
            occurredAtUtc);
    }

    public void BeginReview(
        AcceptanceEvidence pendingEvidence,
        string actor = "orchestrator",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureState(WorkItemState.Verifying, WorkItemState.Reviewing);
        EnsureCompleteEvidence(
            pendingEvidence,
            WorkItemState.Reviewing,
            "Cannot transition to Reviewing without complete verification evidence (build, tests, diff summary, execution output, and all configured targets).");

        Evidence = pendingEvidence;

        TransitionTo(
            WorkItemState.Reviewing,
            $"Deterministic verification passed; starting adversarial semantic review (attempt {FailedAttemptCount + 1}/{MaxAttempts}).",
            actor,
            occurredAtUtc);
    }

    public void RecordReviewApproved(
        string? reviewSummary = null,
        string actor = "orchestrator",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureState(WorkItemState.Reviewing, WorkItemState.AwaitingAcceptance);
        EnsureCompleteEvidence(
            Evidence,
            WorkItemState.AwaitingAcceptance,
            "Cannot approve review without complete pending verification evidence.");

        if (!string.IsNullOrWhiteSpace(reviewSummary))
        {
            Evidence = Evidence! with { ReviewSummary = reviewSummary.Trim() };
        }

        LastFailureReason = null;

        TransitionTo(
            WorkItemState.AwaitingAcceptance,
            "Adversarial semantic review approved deliverable; awaiting HITL 2 acceptance.",
            actor,
            occurredAtUtc);
    }

    public void RecordReviewRejected(
        string failureReason,
        string actor = "orchestrator",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureState(WorkItemState.Reviewing, WorkItemState.Implementing);
        EnsureNonEmpty(failureReason, nameof(failureReason));

        RecordAutonomousFailure("Review rejected", failureReason, actor, occurredAtUtc);
    }

    public void RecordVerificationFailure(
        string failureReason,
        string actor = "orchestrator",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureState(WorkItemState.Verifying, WorkItemState.Implementing);
        EnsureNonEmpty(failureReason, nameof(failureReason));

        RecordAutonomousFailure("Verification failed", failureReason, actor, occurredAtUtc);
    }

    public void ResumeFromEscalation(
        string guidance,
        bool returnToSpecApproval = false,
        string actor = "human",
        DateTimeOffset? occurredAtUtc = null)
    {
        var targetState = returnToSpecApproval
            ? WorkItemState.AwaitingSpecApproval
            : WorkItemState.Implementing;

        EnsureState(WorkItemState.EscalatedToHuman, targetState);
        EnsureNonEmpty(guidance, nameof(guidance));

        FailedAttemptCount = 0;
        LastFailureReason = returnToSpecApproval ? null : guidance.Trim();
        Evidence = null;

        if (returnToSpecApproval)
        {
            IsSpecApproved = false;
        }

        TransitionTo(targetState, $"Human resumed from escalation: {guidance.Trim()}", actor, occurredAtUtc);
    }

    public void Accept(
        string actor = "human",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureCanAccept();

        TransitionTo(
            WorkItemState.Accepted,
            "HITL 2 accepted deliverable based on verified evidence.",
            actor,
            occurredAtUtc);
    }

    public void RequestChanges(
        string feedback,
        string actor = "human",
        DateTimeOffset? occurredAtUtc = null)
    {
        EnsureState(WorkItemState.AwaitingAcceptance, WorkItemState.Implementing);
        EnsureNonEmpty(feedback, nameof(feedback));

        FailedAttemptCount = 0;
        Evidence = null;
        LastFailureReason = feedback.Trim();

        TransitionTo(
            WorkItemState.Implementing,
            $"HITL 2 requested changes: {feedback.Trim()}",
            actor,
            occurredAtUtc);
    }

    public void Reject(
        string reason,
        string actor = "human",
        DateTimeOffset? occurredAtUtc = null)
    {
        if (!CanReject)
        {
            throw new InvalidStateTransitionException(
                State,
                $"Cannot reject work item from state '{State}'.",
                WorkItemState.Rejected);
        }

        EnsureNonEmpty(reason, nameof(reason));

        LastFailureReason = reason.Trim();
        TransitionTo(WorkItemState.Rejected, reason.Trim(), actor, occurredAtUtc);
    }

    private void EnsureSufficientAcceptanceEvidence()
    {
        if (Evidence is null || !Evidence.IsSufficientForAcceptance || !HasRequiredTargetEvidence(Evidence))
        {
            throw new InvalidStateTransitionException(
                State,
                "Cannot accept work item without sufficient acceptance evidence.",
                WorkItemState.Accepted);
        }
    }

    private void EnsureCompleteEvidence(
        AcceptanceEvidence? evidence,
        WorkItemState attemptedTarget,
        string message)
    {
        if (evidence is null || !evidence.IsSufficientForAcceptance || !HasRequiredTargetEvidence(evidence))
        {
            throw new InvalidStateTransitionException(State, message, attemptedTarget);
        }
    }

    private void RecordAutonomousFailure(
        string phaseLabel,
        string failureReason,
        string actor,
        DateTimeOffset? occurredAtUtc)
    {
        FailedAttemptCount++;
        LastFailureReason = failureReason.Trim();
        Evidence = null;

        if (FailedAttemptCount >= MaxAttempts)
        {
            TransitionTo(
                WorkItemState.EscalatedToHuman,
                $"Reached MaxAttempts ({MaxAttempts}). Last failure: {LastFailureReason}",
                actor,
                occurredAtUtc);
            return;
        }

        TransitionTo(
            WorkItemState.Implementing,
            $"{phaseLabel} (attempt {FailedAttemptCount}/{MaxAttempts}): {LastFailureReason}",
            actor,
            occurredAtUtc);
    }

    private bool HasRequiredTargetEvidence(AcceptanceEvidence evidence)
    {
        if (_verificationTargets.Count <= 1)
        {
            return true;
        }

        if (evidence.VerifiedTargets is null || evidence.VerifiedTargets.Count == 0)
        {
            return false;
        }

        var verifiedSet = new HashSet<string>(evidence.VerifiedTargets, StringComparer.OrdinalIgnoreCase);
        return _verificationTargets.All(target => verifiedSet.Contains(target.DisplayLabel));
    }

    private void EnsureState(WorkItemState expectedState, WorkItemState attemptedTarget)
    {
        if (State != expectedState)
        {
            throw new InvalidStateTransitionException(
                State,
                $"Invalid state transition: expected '{expectedState}' to move to '{attemptedTarget}', but current state is '{State}'.",
                attemptedTarget);
        }
    }

    private static void EnsureNonEmpty(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value must not be empty.", paramName);
        }
    }

    private AgentTokenUsage? ComputeTotalTokenUsage()
    {
        var usages = _executionHistory
            .Select(static entry => entry.TokenUsage)
            .Where(static usage => usage is not null)
            .ToArray();

        if (usages.Length == 0)
        {
            return null;
        }

        long inputTokens = 0;
        long outputTokens = 0;
        long totalTokens = 0;

        foreach (var usage in usages)
        {
            var entryInput = usage!.InputTokens ?? 0L;
            var entryOutput = usage.OutputTokens ?? 0L;
            inputTokens += entryInput;
            outputTokens += entryOutput;
            totalTokens += usage.TotalTokens ?? (entryInput + entryOutput);
        }

        return new AgentTokenUsage(inputTokens, outputTokens, totalTokens);
    }

    private decimal? ComputeTotalEstimatedCostUsd()
    {
        var costs = _executionHistory
            .Select(static entry => entry.EstimatedCostUsd)
            .Where(static cost => cost.HasValue)
            .Select(static cost => cost!.Value)
            .ToArray();

        return costs.Length == 0
            ? null
            : Math.Round(costs.Sum(), 6, MidpointRounding.AwayFromZero);
    }

    private void TransitionTo(
        WorkItemState nextState,
        string reason,
        string actor,
        DateTimeOffset? occurredAtUtc)
    {
        var previousState = State;
        State = nextState;

        _transitionHistory.Add(new StateTransition(
            From: previousState,
            To: nextState,
            Reason: reason,
            Actor: string.IsNullOrWhiteSpace(actor) ? "unknown" : actor.Trim(),
            OccurredAtUtc: occurredAtUtc ?? DateTimeOffset.UtcNow));
    }
}
