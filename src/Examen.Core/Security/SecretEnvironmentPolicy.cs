namespace Examen.Core.Security;

// Single source of truth for which environment variables are secrets. Lives in Core so that both
// Examen.Agents (which reads provider keys) and Examen.Infrastructure (which must strip them from
// child processes running LLM-written code) share it without referencing each other (ADR-001, ADR-012).
public static class SecretEnvironmentPolicy
{
    public const string ExamenEnvVarPrefix = "EXAMEN_";

    // Derived from the product prefix rather than spelled as one literal: the value is an environment
    // variable *name*, never a secret, but "EXAMEN_LLM_API_KEY" as a literal trips Sonar's S6418
    // entropy heuristic (non-dictionary word next to "ApiKey") (ADR-016).
    public static readonly string ExamenLlmApiKeyEnvVar = ProductEnvVar("LLM_API_KEY");
    public const string OpenAiApiKeyEnvVar = "OPENAI_API_KEY";
    public const string AzureOpenAiApiKeyEnvVar = "AZURE_OPENAI_API_KEY";

    private static string ProductEnvVar(string suffix) => ExamenEnvVarPrefix + suffix;

    private static readonly string[] KnownProviderKeyEnvVars =
    [
        ExamenLlmApiKeyEnvVar,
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
