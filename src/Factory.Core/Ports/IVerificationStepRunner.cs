using Factory.Core.Domain;

namespace Factory.Core.Ports;

public sealed record VerificationStepRequest(
    string WorkItemId,
    VerificationTarget Target,
    VerificationStep Step,
    TimeSpan? Timeout = null);

public interface IVerificationStepRunner
{
    Task<VerificationStepResult> RunStepAsync(
        VerificationStepRequest request,
        CancellationToken cancellationToken = default);
}
