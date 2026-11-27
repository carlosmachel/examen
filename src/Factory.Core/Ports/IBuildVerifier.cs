using Factory.Core.Domain;

namespace Factory.Core.Ports;

public sealed record VerificationResult(
    bool Passed,
    AcceptanceEvidence? Evidence,
    string? FailureReason)
{
    public static VerificationResult Success(AcceptanceEvidence evidence) =>
        new(Passed: true, Evidence: evidence, FailureReason: null);

    public static VerificationResult Failure(string reason) =>
        new(Passed: false, Evidence: null, FailureReason: reason);
}

public interface IBuildVerifier
{
    Task<VerificationResult> VerifyAsync(WorkItemContext context, CancellationToken cancellationToken = default);
}
