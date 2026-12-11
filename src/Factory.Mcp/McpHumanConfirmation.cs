using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Factory.Mcp;

internal sealed record HumanConfirmation(string AuditedActor, string Method);

internal sealed record FlagConfirmationArguments(string? Actor, bool HumanApprovalConfirmed);

// Human confirmation for the HITL tools (ADR-013). In elicitation mode the decision and the audited actor come
// only from a form the host shows to the human; tool arguments are model output and are never trusted here.
internal static class McpHumanConfirmation
{
    public const string ElicitationMethod = "HITL via elicitation";
    public const string ConfirmationFlagMethod = "HITL via confirmation-flag";
    public const string DecisionField = "decision";
    public const string ActorField = "actor";
    public const string ApproveDecision = "approve";
    public const string DenyDecision = "deny";

    public static void EnsureFormElicitationSupported(McpServer? server, string toolName)
    {
        // A client that declares only 'url' mode cannot render the in-band form, so it counts as unsupported.
        if (server?.ClientCapabilities?.Elicitation?.Form is not null)
        {
            return;
        }

        throw new McpException(
            $"HITL gate blocked '{toolName}': this MCP client did not declare form-mode elicitation, so no human can confirm the decision here. " +
            "Use an MCP client with form elicitation support (e.g. Claude Code or VS Code 1.102+) or run the decision through Factory.Cli. " +
            $"'humanApprovalConfirmed' and 'actor' tool arguments are ignored while {FactoryMcpHitlOptions.EnvironmentVariable} is '{FactoryMcpHitlOptions.ElicitationValue}'.");
    }

    public static HumanConfirmation ConfirmByFlag(FlagConfirmationArguments arguments, string toolName)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var auditedActor = McpHitlGuard.RequireExplicitHumanApproval(arguments.HumanApprovalConfirmed, arguments.Actor, toolName);
        return new HumanConfirmation(auditedActor, ConfirmationFlagMethod);
    }

    public static async Task<HumanConfirmation> ConfirmByElicitationAsync(
        McpServer server,
        string message,
        string toolName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);

        var result = await ElicitWithoutServerTimerAsync(server, BuildForm(message), toolName, cancellationToken)
            .ConfigureAwait(false);
        return Interpret(result, toolName);
    }

    public static ElicitRequestParams BuildForm(string message) => new()
    {
        Mode = "form",
        Message = message,
        RequestedSchema = new ElicitRequestParams.RequestSchema
        {
            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
            {
                [DecisionField] = new ElicitRequestParams.UntitledSingleSelectEnumSchema
                {
                    Title = "Decision",
                    Description = "Approve only if you reviewed the action described above.",
                    Enum = [ApproveDecision, DenyDecision]
                },
                [ActorField] = new ElicitRequestParams.StringSchema
                {
                    Title = "Your name",
                    Description = "Recorded in the audit trail with the 'mcp:' prefix.",
                    MinLength = 1
                }
            },
            Required = [DecisionField, ActorField]
        }
    };

    // No server-side timer: the human answers at their own pace. Only the request token (client cancellation or
    // closed transport) ends the wait, and every failure mode is reported as a refusal before any mutation.
    private static async Task<ElicitResult> ElicitWithoutServerTimerAsync(
        McpServer server,
        ElicitRequestParams form,
        string toolName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await server.ElicitAsync(form, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new McpException($"HITL gate blocked '{toolName}': the confirmation request was cancelled. Nothing was changed.", ex);
        }
        catch (Exception ex) when (ex is McpException or InvalidOperationException or IOException or ObjectDisposedException)
        {
            throw new McpException($"HITL gate blocked '{toolName}': the confirmation request failed ({ex.Message}). Nothing was changed.", ex);
        }
    }

    private static HumanConfirmation Interpret(ElicitResult result, string toolName)
    {
        if (!string.Equals(result.Action, "accept", StringComparison.Ordinal))
        {
            throw new McpException(
                $"HITL gate blocked '{toolName}': the human did not confirm (action '{result.Action}'). Nothing was changed.");
        }

        var decision = ReadString(result.Content, DecisionField);
        if (!string.Equals(decision, ApproveDecision, StringComparison.Ordinal))
        {
            throw new McpException(
                $"HITL gate blocked '{toolName}': the human answered '{decision ?? "(none)"}' instead of '{ApproveDecision}'. Nothing was changed.");
        }

        var formActor = ReadString(result.Content, ActorField);
        if (string.IsNullOrWhiteSpace(formActor))
        {
            throw new McpException(
                $"HITL gate blocked '{toolName}': the confirmation form returned a blank '{ActorField}'. Nothing was changed.");
        }

        return new HumanConfirmation(McpHitlGuard.FormatActor(formActor, required: true, toolName), ElicitationMethod);
    }

    private static string? ReadString(IDictionary<string, JsonElement>? content, string field) =>
        content is not null
        && content.TryGetValue(field, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
