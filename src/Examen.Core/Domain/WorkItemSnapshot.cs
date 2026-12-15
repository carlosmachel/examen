namespace Examen.Core.Domain;

public sealed record WorkItemSnapshot(
    string Id,
    string Title,
    WorkItemState State,
    int FailedAttemptCount,
    int MaxAttempts,
    string? SpecPath,
    string? AdrPath,
    bool IsSpecApproved,
    string? LastFailureReason,
    AcceptanceEvidence? Evidence,
    IReadOnlyList<StateTransition> TransitionHistory,
    IReadOnlyList<VerificationTarget>? VerificationTargets = null,
    WorkspaceIsolationInfo? WorkspaceIsolation = null,
    IReadOnlyList<ExecutionTelemetryRecord>? ExecutionHistory = null,
    long Version = 0);
