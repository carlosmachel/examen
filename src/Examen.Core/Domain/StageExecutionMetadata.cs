namespace Examen.Core.Domain;

/// <param name="Endpoint">
/// ADR-017: sanitized <c>scheme://host[:port][path]</c> only (no userinfo, query string or fragment);
/// see <see cref="Security.ProviderDiagnosticsSanitizer.SanitizeEndpoint"/>.
/// </param>
public sealed record StageExecutionMetadata(
    string? Provider = null,
    string? Model = null,
    LlmPricingRate? PricingRate = null,
    string? Endpoint = null);
