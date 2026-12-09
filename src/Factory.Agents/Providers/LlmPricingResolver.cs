using System.Globalization;
using Factory.Core.Domain;

namespace Factory.Agents.Providers;

public static class LlmPricingResolver
{
    public const string InputCostPer1MEnvVar = "FACTORY_LLM_INPUT_COST_PER_1M";
    public const string OutputCostPer1MEnvVar = "FACTORY_LLM_OUTPUT_COST_PER_1M";

    private const string InputCostSuffix = "INPUT_COST_PER_1M";
    private const string OutputCostSuffix = "OUTPUT_COST_PER_1M";

    public static LlmPricingRate? ResolveFromEnvironment(
        FactoryAgentRole role,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        var reader = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var rolePrefix = GetRolePrefix(role);

        if (rolePrefix is not null)
        {
            var roleRate = TryResolvePair(
                $"{rolePrefix}{InputCostSuffix}",
                $"{rolePrefix}{OutputCostSuffix}",
                reader);
            if (roleRate is not null)
            {
                return roleRate;
            }
        }

        return TryResolvePair(InputCostPer1MEnvVar, OutputCostPer1MEnvVar, reader);
    }

    private static LlmPricingRate? TryResolvePair(
        string inputEnvVar,
        string outputEnvVar,
        Func<string, string?> reader)
    {
        var rawInput = ReadTrimmed(reader, inputEnvVar);
        var rawOutput = ReadTrimmed(reader, outputEnvVar);

        if (rawInput is null && rawOutput is null)
        {
            return null;
        }

        var inputCost = rawInput is null ? 0m : ParseNonNegativeCost(rawInput, inputEnvVar);
        var outputCost = rawOutput is null ? 0m : ParseNonNegativeCost(rawOutput, outputEnvVar);
        return new LlmPricingRate(inputCost, outputCost);
    }

    private static decimal ParseNonNegativeCost(string rawValue, string envVarName)
    {
        const NumberStyles styles = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign;
        if (!decimal.TryParse(rawValue, styles, CultureInfo.InvariantCulture, out var parsed) || parsed < 0m)
        {
            throw new LlmConfigurationException(
                $"Invalid {envVarName} value '{rawValue}'. Expected a non-negative decimal number in USD per 1M tokens (invariant culture, e.g. '2.50').");
        }

        return parsed;
    }

    private static string? ReadTrimmed(Func<string, string?> reader, string envVarName)
    {
        var raw = reader(envVarName)?.Trim();
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    private static string? GetRolePrefix(FactoryAgentRole role) => role switch
    {
        FactoryAgentRole.Default => null,
        FactoryAgentRole.Grill => "FACTORY_GRILL_LLM_",
        FactoryAgentRole.Coding => "FACTORY_CODING_LLM_",
        FactoryAgentRole.Review => "FACTORY_REVIEW_LLM_",
        _ => throw new LlmConfigurationException($"Unsupported agent role '{role}'.")
    };
}
