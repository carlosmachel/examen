using Factory.Core.Domain;

namespace Factory.Core.Ports;

public sealed record ReviewRequest(
    WorkItemContext Context,
    int AttemptNumber,
    AcceptanceEvidence VerificationEvidence,
    IReadOnlyList<string>? ModifiedFiles = null);

public interface IReviewAgent
{
    Task<ReviewResult> ReviewAsync(
        ReviewRequest request,
        CancellationToken cancellationToken = default);
}
