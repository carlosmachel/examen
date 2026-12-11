namespace Factory.Mcp;

public enum FactoryMcpHitlMode
{
    Elicitation,
    ConfirmationFlag
}

// The mode is resolved once when the server is composed: it lives in the human-owned MCP server configuration,
// out of reach of tool arguments, so no per-call lookup can be steered by the model.
public sealed record FactoryMcpHitlOptions(FactoryMcpHitlMode Mode)
{
    public const string EnvironmentVariable = "FACTORY_MCP_HITL_MODE";
    public const string ElicitationValue = "elicitation";
    public const string ConfirmationFlagValue = "confirmation-flag";

    public static FactoryMcpHitlOptions FromEnvironment(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        return Parse(getEnvironmentVariable(EnvironmentVariable));
    }

    public static FactoryMcpHitlOptions Parse(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return new FactoryMcpHitlOptions(FactoryMcpHitlMode.Elicitation);
        }

        return rawValue.Trim().ToLowerInvariant() switch
        {
            ElicitationValue => new FactoryMcpHitlOptions(FactoryMcpHitlMode.Elicitation),
            ConfirmationFlagValue => new FactoryMcpHitlOptions(FactoryMcpHitlMode.ConfirmationFlag),
            _ => throw new InvalidOperationException(
                $"Unknown {EnvironmentVariable} value '{rawValue}'. Supported values: '{ElicitationValue}' (default) or '{ConfirmationFlagValue}'.")
        };
    }
}
