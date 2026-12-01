namespace Factory.Core.Domain;

public sealed record AgentTokenUsage(
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens);
