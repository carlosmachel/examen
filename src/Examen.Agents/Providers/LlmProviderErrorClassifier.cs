using System.ClientModel;
using System.Net;
using Azure;
using Azure.Identity;
using Examen.Core.Domain;

namespace Examen.Agents.Providers;

/// <summary>
/// ADR-017: separates deterministic provider authentication/configuration failures (which no retry can fix)
/// from transient or prompt-dependent failures (which keep today's <see cref="AgentStopReason.Failed"/> path).
/// </summary>
public static class LlmProviderErrorClassifier
{
    // Bounds the walk over InnerException/AggregateException graphs: SDK wrappers are a few levels deep at most.
    private const int MaxExceptionsInspected = 32;

    private static readonly string[] BadRequestConfigurationMarkers =
    [
        "AADSTS",
        "tenant",
        "AuthenticationTypeDisabled",
        "InvalidAuthenticationToken",
        "invalid_api_key",
        "DeploymentNotFound",
        "model_not_found",
        "unsupported_api_version",
        "api-version",
        "SubscriptionNotFound",
        "AccountNotFound"
    ];

    // A 400 that names a prompt/payload problem depends on the request, not the environment, even if the
    // provider message happens to also mention a configuration marker.
    private static readonly string[] BadRequestPayloadMarkers =
    [
        "context_length_exceeded",
        "content_filter",
        "content_policy_violation"
    ];

    public static AgentStopReason Classify(Exception exception) =>
        TryFindConfigurationError(exception, out _) ? AgentStopReason.ConfigurationError : AgentStopReason.Failed;

    /// <summary>
    /// Walks <paramref name="exception"/>, its <see cref="Exception.InnerException"/> chain and
    /// <see cref="AggregateException.InnerExceptions"/>, returning the first deterministic configuration cause.
    /// </summary>
    public static bool TryFindConfigurationError(Exception exception, out Exception cause)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var configurationCause = EnumerateExceptionGraph(exception).FirstOrDefault(IsConfigurationError);
        cause = configurationCause ?? exception;
        return configurationCause is not null;
    }

    private static IEnumerable<Exception> EnumerateExceptionGraph(Exception root)
    {
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<Exception>();
        pending.Enqueue(root);

        while (pending.Count > 0 && visited.Count < MaxExceptionsInspected)
        {
            var current = pending.Dequeue();
            if (!visited.Add(current))
            {
                continue;
            }

            yield return current;
            EnqueueChildren(current, pending);
        }
    }

    private static void EnqueueChildren(Exception current, Queue<Exception> pending)
    {
        if (current is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                pending.Enqueue(inner);
            }

            return;
        }

        if (current.InnerException is not null)
        {
            pending.Enqueue(current.InnerException);
        }
    }

    private static bool IsConfigurationError(Exception exception)
    {
        if (exception is LlmConfigurationException or AuthenticationFailedException or CredentialUnavailableException)
        {
            return true;
        }

        var status = TryGetHttpStatus(exception);
        return status switch
        {
            (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden or (int)HttpStatusCode.NotFound => true,
            (int)HttpStatusCode.BadRequest => IsConfigurationBadRequest(exception),
            _ => false
        };
    }

    private static int? TryGetHttpStatus(Exception exception) => exception switch
    {
        ClientResultException clientResult when clientResult.Status > 0 => clientResult.Status,
        RequestFailedException requestFailed when requestFailed.Status > 0 => requestFailed.Status,
        HttpRequestException { StatusCode: { } statusCode } => (int)statusCode,
        _ => null
    };

    private static bool IsConfigurationBadRequest(Exception exception)
    {
        var diagnosticText = string.Concat(exception.Message, "\n", TryReadRawResponseContent(exception));
        return !ContainsAny(diagnosticText, BadRequestPayloadMarkers)
            && ContainsAny(diagnosticText, BadRequestConfigurationMarkers);
    }

    private static string? TryReadRawResponseContent(Exception exception)
    {
        try
        {
            return exception switch
            {
                ClientResultException clientResult => clientResult.GetRawResponse()?.Content?.ToString(),
                RequestFailedException requestFailed => requestFailed.GetRawResponse()?.Content?.ToString(),
                _ => null
            };
        }
        catch (InvalidOperationException)
        {
            // An unbuffered streaming response cannot be read twice; the exception message is still classified.
            return null;
        }
    }

    private static bool ContainsAny(string text, string[] markers) =>
        markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
}
