namespace Examen.Core.Domain;

public sealed record ExecutionTelemetryRecord(
    ExecutionStage Stage,
    int AttemptNumber,
    DateTimeOffset StartedAtUtc,
    long DurationMs,
    bool Succeeded,
    AgentStopReason? StopReason = null,
    string? Provider = null,
    string? Model = null,
    int? IterationsUsed = null,
    AgentTokenUsage? TokenUsage = null,
    decimal? EstimatedCostUsd = null,
    string? Summary = null,
    IReadOnlyList<string>? ModifiedFiles = null);
