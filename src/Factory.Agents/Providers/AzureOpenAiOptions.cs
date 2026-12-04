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

        var normalizedEndpoint = ValidateAndNormalizeEndpoint(endpoint!);

        return new AzureOpenAiOptions(
            Endpoint: normalizedEndpoint,
            DeploymentName: deploymentName!,
            ApiKey: string.IsNullOrWhiteSpace(apiKey) ? null : apiKey);
    }

    public static Uri ValidateEndpointUri(string? endpoint)
    {
        var trimmed = endpoint?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException(
                $"Invalid {EndpointEnvVar} value '{endpoint}'. Expected an absolute http(s) URI.");
        }

        var normalizedPath = uri.AbsolutePath.TrimEnd('/');
        if (HasForbiddenApiPath(normalizedPath))
        {
            throw new InvalidOperationException(
                $"Invalid {EndpointEnvVar} value '{trimmed}': endpoint must be the Azure resource base URL only " +
                "(for example, 'https://<resource>.openai.azure.com/' or 'https://<resource>.cognitiveservices.azure.com/'), " +
                "without API paths such as '/openai', '/openai/v1', '/openai/deployments/...', or '/api/projects/...'.");
        }

        return uri;
    }

    public static string ValidateAndNormalizeEndpoint(string? endpoint) =>
        ValidateEndpointUri(endpoint).ToString();

    private static bool HasForbiddenApiPath(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return false;
        }

        if (normalizedPath.Equals("/openai", StringComparison.OrdinalIgnoreCase)
            || normalizedPath.StartsWith("/openai/", StringComparison.OrdinalIgnoreCase)
            || normalizedPath.Contains("/openai/", StringComparison.OrdinalIgnoreCase)
            || normalizedPath.EndsWith("/openai", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (normalizedPath.Equals("/api/projects", StringComparison.OrdinalIgnoreCase)
            || normalizedPath.StartsWith("/api/projects/", StringComparison.OrdinalIgnoreCase)
            || normalizedPath.Contains("/api/projects/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }
}
