namespace Factory.Core.Domain;

public sealed record VerificationStepResult(
    string StepName,
    string CommandHeader,
    bool Succeeded,
    int? ExitCode,
    bool TimedOut,
    TimeSpan Duration,
    string Summary,
    string? LogFilePath = null,
    string? LogWriteError = null);
