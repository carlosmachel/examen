using System.Text.RegularExpressions;

namespace Examen.Core.Security;

/// <summary>
/// ADR-017: pure helpers that keep provider diagnostics (exception messages, persisted telemetry summaries)
/// free of credentials. Raw SDK messages can echo request URLs, headers or keys, so they are never trusted.
/// </summary>
public static partial class ProviderDiagnosticsSanitizer
{
    public const string RedactedPlaceholder = "[REDACTED]";

    private const int RegexTimeoutMilliseconds = 250;

    /// <summary>
    /// Returns <c>scheme://host[:port][path]</c>, dropping userinfo, query string and fragment;
    /// <see langword="null"/> when the value is empty or not an absolute URI (it cannot be proven safe).
    /// </summary>
    public static string? SanitizeEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)
            || !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri)
            || string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        var port = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        return $"{uri.Scheme}://{uri.Host}{port}{uri.AbsolutePath}";
    }

    public static string RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var redacted = UrlPattern().Replace(text, static match => SanitizeEndpoint(match.Value) ?? RedactedPlaceholder);
        redacted = BearerTokenPattern().Replace(redacted, $"$1{RedactedPlaceholder}");
        redacted = KeyValueSecretPattern().Replace(redacted, $"$1{RedactedPlaceholder}");
        return OpenAiStyleKeyPattern().Replace(redacted, RedactedPlaceholder);
    }

    [GeneratedRegex(@"\b[a-zA-Z][a-zA-Z0-9+.\-]*://[^\s""'<>()]+", RegexOptions.CultureInvariant, RegexTimeoutMilliseconds)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"(\bBearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMilliseconds)]
    private static partial Regex BearerTokenPattern();

    [GeneratedRegex(
        @"(\b(?:api[-_ ]?key|subscription[-_]key|access[-_]token|client[-_]secret|password)[""']?\s*[:=]\s*[""']?)[^\s""',;&]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeoutMilliseconds)]
    private static partial Regex KeyValueSecretPattern();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_\-]{16,}", RegexOptions.CultureInvariant, RegexTimeoutMilliseconds)]
    private static partial Regex OpenAiStyleKeyPattern();
}
