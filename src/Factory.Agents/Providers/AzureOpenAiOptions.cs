namespace Factory.Agents.Providers;

public sealed record AzureOpenAiOptions(
    string Endpoint,
    string DeploymentName,
    string? ApiKey = null)
{
    public const string EndpointEnvVar = "AZURE_OPENAI_ENDPOINT";
    public const string DeploymentNameEnvVar = "AZURE_OPENAI_DEPLOYMENT_NAME";
    public const string ApiKeyEnvVar = "AZURE_OPENAI_API_KEY";

    public static AzureOpenAiOptions FromEnvironment(Func<string, string?>? getEnvironmentVariable = null)
    {
        var reader = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;

        var endpoint = reader(EndpointEnvVar)?.Trim();
        var deploymentName = reader(DeploymentNameEnvVar)?.Trim();
        var apiKey = reader(ApiKeyEnvVar)?.Trim();

        var missing = new List<string>(2);
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            missing.Add(EndpointEnvVar);
        }

        if (string.IsNullOrWhiteSpace(deploymentName))
        {
            missing.Add(DeploymentNameEnvVar);
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Missing required Azure OpenAI environment variable(s): {string.Join(", ", missing)}. " +
                $"Configure {EndpointEnvVar} and {DeploymentNameEnvVar} (and optionally {ApiKeyEnvVar}; otherwise DefaultAzureCredential is used), or pass --stub for offline dry-run.");
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException(
                $"Invalid {EndpointEnvVar} value '{endpoint}'. Expected an absolute http(s) URI.");
        }

        return new AzureOpenAiOptions(
            Endpoint: uri.ToString(),
            DeploymentName: deploymentName!,
            ApiKey: string.IsNullOrWhiteSpace(apiKey) ? null : apiKey);
    }
}
