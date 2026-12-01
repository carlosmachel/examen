using Factory.Core.Domain;

namespace Factory.Core.Ports;

public sealed record VerificationResult(
    bool Passed,
    AcceptanceEvidence? Evidence,
    string? FailureReason,
    IReadOnlyList<VerificationStepResult>? Steps = null)
{
    public bool Succeeded => Passed;

    public bool TimedOut => Steps is not null && Steps.Any(step => step.TimedOut);

    public int? ExitCode => Steps is { Count: > 0 } ? Steps[^1].ExitCode : null;

    public TimeSpan Duration => Steps is { Count: > 0 }
        ? Steps.Aggregate(TimeSpan.Zero, (total, step) => total + step.Duration)
        : TimeSpan.Zero;

    public string? Summary => Steps is { Count: > 0 }
        ? string.Join(Environment.NewLine, Steps.Select(step => step.Summary))
        : FailureReason ?? Evidence?.ExecutionOutput;

    public string? LogFilePath => Steps is { Count: > 0 }
        ? Steps.LastOrDefault(step => !string.IsNullOrWhiteSpace(step.LogFilePath))?.LogFilePath
        : null;

    public static VerificationResult Success(
        AcceptanceEvidence evidence,
        IReadOnlyList<VerificationStepResult>? steps = null) =>
        new(Passed: true, Evidence: evidence, FailureReason: null, Steps: steps);

    public static VerificationResult Failure(
        string reason,
        IReadOnlyList<VerificationStepResult>? steps = null) =>
        new(Passed: false, Evidence: null, FailureReason: reason, Steps: steps);
}

public interface IBuildVerifier
{
    Task<VerificationResult> VerifyAsync(WorkItemContext context, CancellationToken cancellationToken = default);
}
