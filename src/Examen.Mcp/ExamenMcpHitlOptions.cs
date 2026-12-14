namespace Examen.Mcp;

public enum ExamenMcpHitlMode
{
    Elicitation,
    ConfirmationFlag
}

// The mode is resolved once when the server is composed: it lives in the human-owned MCP server configuration,
// out of reach of tool arguments, so no per-call lookup can be steered by the model.
public sealed record ExamenMcpHitlOptions(ExamenMcpHitlMode Mode)
{
    public const string EnvironmentVariable = "EXAMEN_MCP_HITL_MODE";
    public const string ElicitationValue = "elicitation";
    public const string ConfirmationFlagValue = "confirmation-flag";

    public static ExamenMcpHitlOptions FromEnvironment(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        return Parse(getEnvironmentVariable(EnvironmentVariable));
    }

    public static ExamenMcpHitlOptions Parse(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return new ExamenMcpHitlOptions(ExamenMcpHitlMode.Elicitation);
        }

        return rawValue.Trim().ToLowerInvariant() switch
        {
            ElicitationValue => new ExamenMcpHitlOptions(ExamenMcpHitlMode.Elicitation),
            ConfirmationFlagValue => new ExamenMcpHitlOptions(ExamenMcpHitlMode.ConfirmationFlag),
            _ => throw new InvalidOperationException(
                $"Unknown {EnvironmentVariable} value '{rawValue}'. Supported values: '{ElicitationValue}' (default) or '{ConfirmationFlagValue}'.")
        };
    }
}
