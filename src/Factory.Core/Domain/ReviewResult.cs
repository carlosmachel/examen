namespace Factory.Core.Domain;

public sealed record ReviewResult(
    bool Succeeded,
    string Summary,
    IReadOnlyList<ReviewFinding> Findings,
    AgentStopReason StopReason = AgentStopReason.Completed,
    string? ErrorMessage = null,
    AgentTokenUsage? TokenUsage = null,
    int IterationsUsed = 0)
{
    public bool HasBlockingFindings =>
        Findings is not null && Findings.Any(static f => f.Severity == ReviewSeverity.Blocking);

    public bool IsApproved => Succeeded && !HasBlockingFindings;
}
