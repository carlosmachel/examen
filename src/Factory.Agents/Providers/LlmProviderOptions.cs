using System.Globalization;
using System.Text;
using Factory.Core.Security;

namespace Factory.Agents.Providers;

public sealed record LlmProviderOptions(
    string Provider,
    string Model,
    string? Endpoint = null,
    string? ApiKey = null,
    LlmApiMode ApiMode = LlmApiMode.ChatCompletions,
    FactoryAgentRole Role = FactoryAgentRole.Default)
{
    public const string ProviderEnvVar = "FACTORY_LLM_PROVIDER";
    public const string EndpointEnvVar = "FACTORY_LLM_ENDPOINT";
    public const string ModelEnvVar = "FACTORY_LLM_MODEL";
    public const string ApiKeyEnvVar = SecretEnvironmentPolicy.FactoryLlmApiKeyEnvVar;
    public const string ApiModeEnvVar = "FACTORY_LLM_API_MODE";

    public const string OpenAiApiKeyEnvVar = SecretEnvironmentPolicy.OpenAiApiKeyEnvVar;
    public const string OpenAiModelEnvVar = "OPENAI_MODEL";
    public const string OpenAiEndpointEnvVar = "OPENAI_ENDPOINT";

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"Provider = {Provider}, Model = {Model}, Endpoint = {Endpoint}, ");
        builder.Append(CultureInfo.InvariantCulture, $"ApiKey = {(string.IsNullOrEmpty(ApiKey) ? "(none)" : "[REDACTED]")}, ");
        builder.Append(CultureInfo.InvariantCulture, $"ApiMode = {ApiMode}, Role = {Role}");
        return true;
    }

    public static LlmProviderOptions FromEnvironment(
        FactoryAgentRole role = FactoryAgentRole.Default,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        var reader = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var rolePrefix = GetRolePrefix(role);
        var (effectiveProvider, inheritGenericDefaults) = ResolveProviderForRole(role, rolePrefix, reader);
        var (legacyEndpointVar, legacyModelVar, legacyApiKeyVar, legacyApiModeVar) = GetLegacyEnvVars(effectiveProvider);

        var (endpoint, endpointSourceVar) = ResolveField(rolePrefix, "ENDPOINT", inheritGenericDefaults, legacyEndpointVar, reader);
        var (model, _) = ResolveField(rolePrefix, "MODEL", inheritGenericDefaults, legacyModelVar, reader);
        var (apiKey, _) = ResolveField(rolePrefix, "API_KEY", inheritGenericDefaults, legacyApiKeyVar, reader);
        var (rawApiMode, apiModeSourceVar) = ResolveField(rolePrefix, "API_MODE", inheritGenericDefaults, legacyApiModeVar, reader);

        var apiMode = ParseApiMode(rawApiMode, apiModeSourceVar ?? ApiModeEnvVar);
        var normalizedEndpoint = ValidateProviderFields(effectiveProvider, role, model, endpoint, endpointSourceVar, apiKey);

        return new LlmProviderOptions(
            Provider: effectiveProvider,
            Model: model!,
            Endpoint: normalizedEndpoint,
            ApiKey: apiKey,
            ApiMode: apiMode,
            Role: role);
    }

    public static string NormalizeProviderId(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            throw new LlmConfigurationException("LLM provider identifier must not be empty.");
        }

        return provider.Trim().ToLowerInvariant() switch
        {
            "azure" or "azure-openai" or "azure_openai" or "azureopenai" => AzureOpenAiChatClientProvider.DefaultProviderId,
            "openai" => OpenAiChatClientProvider.DefaultProviderId,
            "openai-compatible" or "openai_compatible" or "openaicompatible" => OpenAiCompatibleChatClientProvider.DefaultProviderId,
            var other => other
        };
    }

    public static LlmApiMode ParseApiMode(string? rawApiMode, string sourceEnvVarName = ApiModeEnvVar)
    {
        if (string.IsNullOrWhiteSpace(rawApiMode))
        {
            return LlmApiMode.ChatCompletions;
        }

        return rawApiMode.Trim().ToLowerInvariant() switch
        {
            "chat" or "chat-completions" or "chatcompletions" => LlmApiMode.ChatCompletions,
            "responses" => LlmApiMode.Responses,
            _ => throw new LlmConfigurationException(
                $"Invalid {sourceEnvVarName} value '{rawApiMode}'. Supported values: 'chat' (default), 'chat-completions', or 'responses'.")
        };
    }

    public static Uri ValidateHttpEndpointUri(string? endpoint, string settingName)
    {
        var trimmed = endpoint?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new LlmConfigurationException(
                $"Invalid {settingName} value '{endpoint}'. Expected an absolute http(s) URI.");
        }

        return uri;
    }

    private static string? ReadTrimmed(Func<string, string?> reader, string envVarName)
    {
        var raw = reader(envVarName)?.Trim();
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    private static string? ResolveDefaultProvider(Func<string, string?> reader)
    {
        var genericProvider = ReadTrimmed(reader, ProviderEnvVar);
        if (genericProvider is not null)
        {
            return NormalizeProviderId(genericProvider);
        }

        if (ReadTrimmed(reader, AzureOpenAiOptions.EndpointEnvVar) is not null
            || ReadTrimmed(reader, AzureOpenAiOptions.DeploymentNameEnvVar) is not null)
        {
            return AzureOpenAiChatClientProvider.DefaultProviderId;
        }

        if (ReadTrimmed(reader, OpenAiApiKeyEnvVar) is not null)
        {
            return OpenAiChatClientProvider.DefaultProviderId;
        }

        return null;
    }

    private static (string EffectiveProvider, bool InheritGenericDefaults) ResolveProviderForRole(
        FactoryAgentRole role,
        string? rolePrefix,
        Func<string, string?> reader)
    {
        var defaultProvider = ResolveDefaultProvider(reader);
        var roleProviderRaw = rolePrefix is not null ? ReadTrimmed(reader, $"{rolePrefix}PROVIDER") : null;
        var roleProvider = roleProviderRaw is not null ? NormalizeProviderId(roleProviderRaw) : null;

        var effectiveProvider = roleProvider ?? defaultProvider;
        if (string.IsNullOrWhiteSpace(effectiveProvider))
        {
            throw new LlmConfigurationException(
                $"No LLM provider is configured for role '{role}'. " +
                $"Set {ProviderEnvVar} ('{AzureOpenAiChatClientProvider.DefaultProviderId}', '{OpenAiChatClientProvider.DefaultProviderId}', or '{OpenAiCompatibleChatClientProvider.DefaultProviderId}') and {ModelEnvVar}, " +
                $"or legacy {AzureOpenAiOptions.EndpointEnvVar} and {AzureOpenAiOptions.DeploymentNameEnvVar} (or {OpenAiApiKeyEnvVar}), " +
                "or pass --stub for offline dry-run.");
        }

        var inheritGenericDefaults = roleProvider is null
            || string.Equals(roleProvider, defaultProvider, StringComparison.OrdinalIgnoreCase);

        return (effectiveProvider, inheritGenericDefaults);
    }

    private static (string? Value, string? SourceVar) ResolveField(
        string? rolePrefix,
        string suffix,
        bool inheritGenericDefaults,
        string? legacyEnvVar,
        Func<string, string?> reader)
    {
        if (rolePrefix is not null)
        {
            var roleVar = $"{rolePrefix}{suffix}";
            var roleValue = ReadTrimmed(reader, roleVar);
            if (roleValue is not null)
            {
                return (roleValue, roleVar);
            }
        }

        if (inheritGenericDefaults)
        {
            var genericVar = $"FACTORY_LLM_{suffix}";
            var genericValue = ReadTrimmed(reader, genericVar);
            if (genericValue is not null)
            {
                return (genericValue, genericVar);
            }
        }

        if (legacyEnvVar is not null)
        {
            var legacyValue = ReadTrimmed(reader, legacyEnvVar);
            if (legacyValue is not null)
            {
                return (legacyValue, legacyEnvVar);
            }
        }

        return (null, null);
    }

    private static string? ValidateProviderFields(
        string provider,
        FactoryAgentRole role,
        string? model,
        string? endpoint,
        string? endpointSourceVar,
        string? apiKey) =>
        provider switch
        {
            AzureOpenAiChatClientProvider.DefaultProviderId => ValidateAzureOpenAi(provider, role, model, endpoint),
            OpenAiChatClientProvider.DefaultProviderId => ValidateOpenAi(provider, role, model, endpoint, endpointSourceVar, apiKey),
            OpenAiCompatibleChatClientProvider.DefaultProviderId => ValidateOpenAiCompatible(provider, role, model, endpoint, endpointSourceVar),
            _ => ValidateCustomProvider(provider, role, model, endpoint, endpointSourceVar)
        };

    private static string ValidateAzureOpenAi(string provider, FactoryAgentRole role, string? model, string? endpoint)
    {
        EnsureRequiredFields(
            provider,
            role,
            (endpoint, $"{EndpointEnvVar} / {AzureOpenAiOptions.EndpointEnvVar}"),
            (model, $"{ModelEnvVar} / {AzureOpenAiOptions.DeploymentNameEnvVar}"));

        try
        {
            return AzureOpenAiOptions.ValidateAndNormalizeEndpoint(endpoint);
        }
        catch (InvalidOperationException ex)
        {
            throw new LlmConfigurationException(ex.Message, ex);
        }
    }

    private static string? ValidateOpenAi(
        string provider,
        FactoryAgentRole role,
        string? model,
        string? endpoint,
        string? endpointSourceVar,
        string? apiKey)
    {
        EnsureRequiredFields(
            provider,
            role,
            (apiKey, $"{ApiKeyEnvVar} / {OpenAiApiKeyEnvVar}"),
            (model, $"{ModelEnvVar} / {OpenAiModelEnvVar}"));

        return string.IsNullOrWhiteSpace(endpoint)
            ? null
            : ValidateHttpEndpointUri(endpoint, endpointSourceVar ?? EndpointEnvVar).ToString();
    }

    private static string ValidateOpenAiCompatible(
        string provider,
        FactoryAgentRole role,
        string? model,
        string? endpoint,
        string? endpointSourceVar)
    {
        EnsureRequiredFields(
            provider,
            role,
            (endpoint, EndpointEnvVar),
            (model, ModelEnvVar));

        return ValidateHttpEndpointUri(endpoint, endpointSourceVar ?? EndpointEnvVar).ToString();
    }

    private static string? ValidateCustomProvider(
        string provider,
        FactoryAgentRole role,
        string? model,
        string? endpoint,
        string? endpointSourceVar)
    {
        EnsureRequiredFields(provider, role, (model, ModelEnvVar));

        return string.IsNullOrWhiteSpace(endpoint)
            ? null
            : ValidateHttpEndpointUri(endpoint, endpointSourceVar ?? EndpointEnvVar).ToString();
    }

    private static void EnsureRequiredFields(
        string provider,
        FactoryAgentRole role,
        params (string? Value, string EnvVarHint)[] requiredFields)
    {
        var missing = requiredFields
            .Where(static field => string.IsNullOrWhiteSpace(field.Value))
            .Select(static field => field.EnvVarHint)
            .ToArray();

        if (missing.Length > 0)
        {
            throw new LlmConfigurationException(
                $"Missing required configuration for provider '{provider}' (role '{role}'): {string.Join(", ", missing)}. " +
                "Configure the required variables or pass --stub for offline dry-run.");
        }
    }

    private static string? GetRolePrefix(FactoryAgentRole role) => role switch
    {
        FactoryAgentRole.Default => null,
        FactoryAgentRole.Grill => "FACTORY_GRILL_LLM_",
        FactoryAgentRole.Coding => "FACTORY_CODING_LLM_",
        FactoryAgentRole.Review => "FACTORY_REVIEW_LLM_",
        _ => throw new LlmConfigurationException($"Unsupported agent role '{role}'.")
    };

    private static (string? Endpoint, string? Model, string? ApiKey, string? ApiMode) GetLegacyEnvVars(string provider) =>
        provider switch
        {
            AzureOpenAiChatClientProvider.DefaultProviderId => (
                AzureOpenAiOptions.EndpointEnvVar,
                AzureOpenAiOptions.DeploymentNameEnvVar,
                AzureOpenAiOptions.ApiKeyEnvVar,
                AzureOpenAiOptions.ApiModeEnvVar),
            OpenAiChatClientProvider.DefaultProviderId => (
                OpenAiEndpointEnvVar,
                OpenAiModelEnvVar,
                OpenAiApiKeyEnvVar,
                null),
            _ => (null, null, null, null)
        };
}
