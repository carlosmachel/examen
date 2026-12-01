using Factory.Core.Domain;

namespace Factory.Core.Ports;

public interface IStackVerificationAdapter
{
    string StackName { get; }

    IReadOnlyList<VerificationStep> BuildSteps(VerificationTarget target);

    Task<VerificationResult> VerifyTargetAsync(
        string workItemId,
        VerificationTarget target,
        CancellationToken cancellationToken = default);
}
