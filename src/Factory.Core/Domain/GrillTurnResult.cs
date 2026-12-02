namespace Factory.Core.Domain;

public sealed record GrillTurnResult(
    GrillTurnStatus Status,
    IReadOnlyList<string> Questions,
    GrillDraft? Draft,
    int IterationsUsed,
    AgentTokenUsage? TokenUsage = null,
    string? ErrorMessage = null);
