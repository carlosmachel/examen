namespace Factory.Core.Domain;

public sealed record VerificationTarget(
    string Stack,
    string WorkingDirectory,
    string? TargetPath = null,
    string? Label = null,
    IReadOnlyList<VerificationStep>? Steps = null)
{
    public string DisplayLabel =>
        !string.IsNullOrWhiteSpace(Label)
            ? Label.Trim()
            : $"{Stack}:{WorkingDirectory}";
}
