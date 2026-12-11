namespace Factory.Core.Security;

// Single source of truth for which environment variables are secrets. Lives in Core so that both
// Factory.Agents (which reads provider keys) and Factory.Infrastructure (which must strip them from
// child processes running LLM-written code) share it without referencing each other (ADR-001, ADR-012).
public static class SecretEnvironmentPolicy
{
    public const string FactoryLlmApiKeyEnvVar = "FACTORY_LLM_API_KEY";
    public const string OpenAiApiKeyEnvVar = "OPENAI_API_KEY";
    public const string AzureOpenAiApiKeyEnvVar = "AZURE_OPENAI_API_KEY";

    private static readonly string[] KnownProviderKeyEnvVars =
    [
        FactoryLlmApiKeyEnvVar,
        OpenAiApiKeyEnvVar,
        AzureOpenAiApiKeyEnvVar
    ];

    private static readonly string[] SecretNameSuffixes =
    [
        "_API_KEY",
        "_TOKEN",
        "_SECRET",
        "_PASSWORD"
    ];

    public static IReadOnlyList<string> KnownProviderKeys => KnownProviderKeyEnvVars;

    public static IReadOnlyList<string> SecretSuffixes => SecretNameSuffixes;

    public static bool IsSecret(string? variableName)
    {
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return false;
        }

        return KnownProviderKeyEnvVars.Contains(variableName, StringComparer.OrdinalIgnoreCase)
            || SecretNameSuffixes.Any(suffix => variableName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }
}
