namespace Examen.Core.Domain;

public sealed record ReviewFinding(
    ReviewSeverity Severity,
    string Title,
    string Description,
    string? FilePath = null);
