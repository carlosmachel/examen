using System.Text;
using Examen.Core.Security;

namespace Examen.Core.Domain;

/// <summary>
/// ADR-017: a deterministic provider authentication/configuration failure that aborted the autonomous loop
/// without consuming an attempt. Every diagnostic field is sanitized here so no caller can leak secrets by
/// forgetting to redact.
/// </summary>
public sealed class ProviderConfigurationException : InvalidOperationException
{
    public ProviderConfigurationException(
        string role,
        string? provider,
        string? model,
        string? endpoint,
        string cause)
        : base(BuildMessage(role, provider, model, ProviderDiagnosticsSanitizer.SanitizeEndpoint(endpoint), cause))
    {
        Role = role;
        Provider = provider;
        Model = model;
        Endpoint = ProviderDiagnosticsSanitizer.SanitizeEndpoint(endpoint);
    }

    public string Role { get; }

    public string? Provider { get; }

    public string? Model { get; }

    public string? Endpoint { get; }

    private static string BuildMessage(string role, string? provider, string? model, string? sanitizedEndpoint, string cause)
    {
        var builder = new StringBuilder();
        builder.Append("LLM provider configuration error for role '").Append(role).Append('\'');
        builder.Append(" (provider='").Append(provider ?? "(unknown)").Append('\'');
        builder.Append(", model='").Append(model ?? "(unknown)").Append('\'');
        if (sanitizedEndpoint is not null)
        {
            builder.Append(", endpoint='").Append(sanitizedEndpoint).Append('\'');
        }

        builder.Append("): ").Append(ProviderDiagnosticsSanitizer.RedactSecrets(cause).Trim());
        builder.Append(" | Work item state and FailedAttemptCount were preserved (no attempt consumed); ");
        builder.Append("fix the provider credentials, tenant, deployment or endpoint configuration and re-run to resume.");
        return builder.ToString();
    }
}
