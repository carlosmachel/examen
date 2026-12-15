using Examen.Agents.Providers;
using Examen.Core.Domain;
using Examen.Core.Security;
using Examen.Infrastructure.Security;
using Examen.Orchestrator.Application;

namespace Examen.Mcp.Runs;

// ADR-018: what examen_run_status may say about a failed background run. Known exceptions carry messages written for
// operators, which are still redacted; anything else could carry raw SDK text, so only a generic message is shown.
// Stack traces are never part of the result.
internal static class McpRunErrorSanitizer
{
    public const string UnexpectedErrorMessage =
        "The background run failed unexpectedly. Inspect the work item with examen_status and the server logs on stderr.";

    public static (string Kind, string Message) Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var kind = Classify(exception);
        var message = kind == "unexpected"
            ? UnexpectedErrorMessage
            : ProviderDiagnosticsSanitizer.RedactSecrets(exception.Message);
        return (kind, message);
    }

    private static string Classify(Exception exception) => exception switch
    {
        ProviderConfigurationException or LlmConfigurationException => "configuration",
        WorkItemConcurrencyException => "concurrency",
        InvalidStateTransitionException or KeyNotFoundException or DuplicateWorkItemException => "domain",
        WorkspaceIsolationException => "workspace",
        ControlDataPlaneViolationException
            or WorkspacePathViolationException
            or PathTraversalException
            or ExamenInputValidationException
            or ArgumentException => "validation",
        _ => "unexpected"
    };
}
