namespace Factory.Core.Domain;

public sealed record VerificationStep(
    string Name,
    string Executable,
    IReadOnlyList<string> Arguments,
    TimeSpan? Timeout = null);
