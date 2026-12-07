namespace Factory.Core.Domain;

public sealed record AcceptanceEvidence(
    bool BuildSucceeded,
    bool TestsSucceeded,
    string DiffSummary,
    string ExecutionOutput,
    DateTimeOffset CollectedAtUtc,
    IReadOnlyList<VerificationStepResult>? VerificationSteps = null,
    IReadOnlyList<string>? VerifiedTargets = null,
    string? ReviewSummary = null)
{
    public bool IsSufficientForAcceptance =>
        BuildSucceeded
        && TestsSucceeded
        && !string.IsNullOrWhiteSpace(DiffSummary)
        && !string.IsNullOrWhiteSpace(ExecutionOutput)
        && (VerificationSteps is null || VerificationSteps.All(step => step.Succeeded && !step.TimedOut));
}
