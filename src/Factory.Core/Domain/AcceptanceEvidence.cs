namespace Factory.Core.Domain;

public sealed record AcceptanceEvidence(
    bool BuildSucceeded,
    bool TestsSucceeded,
    string DiffSummary,
    string ExecutionOutput,
    DateTimeOffset CollectedAtUtc)
{
    public bool IsSufficientForAcceptance =>
        BuildSucceeded
        && TestsSucceeded
        && !string.IsNullOrWhiteSpace(DiffSummary)
        && !string.IsNullOrWhiteSpace(ExecutionOutput);
}
