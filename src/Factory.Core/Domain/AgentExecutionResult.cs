namespace Factory.Core.Domain;

public sealed record AgentExecutionResult(
    bool Succeeded,
    AgentStopReason StopReason,
    string Summary,
    IReadOnlyList<string> ModifiedFiles,
    int IterationsUsed,
    AgentTokenUsage? TokenUsage = null,
    string? ErrorMessage = null);
