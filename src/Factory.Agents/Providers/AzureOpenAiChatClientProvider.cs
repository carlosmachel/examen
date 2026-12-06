using Microsoft.Extensions.AI;

namespace Factory.Agents.Providers;

public sealed class AzureOpenAiChatClientProvider : ILlmChatClientProvider
{
    public const string DefaultProviderId = "azure-openai";

    public string ProviderId => DefaultProviderId;

    public IChatClient Create(LlmProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        try
        {
            var normalizedEndpoint = AzureOpenAiOptions.ValidateAndNormalizeEndpoint(options.Endpoint);
            if (string.IsNullOrWhiteSpace(options.Model))
            {
                throw new LlmConfigurationException("Azure OpenAI model/deployment name must not be empty.");
            }

            var azureApiMode = options.ApiMode switch
            {
                LlmApiMode.ChatCompletions => AzureOpenAiApiMode.ChatCompletions,
                LlmApiMode.Responses => AzureOpenAiApiMode.Responses,
                _ => throw new LlmConfigurationException($"Unsupported LLM API mode '{options.ApiMode}'.")
            };

            var azureOptions = new AzureOpenAiOptions(
                Endpoint: normalizedEndpoint,
                DeploymentName: options.Model.Trim(),
                ApiKey: string.IsNullOrWhiteSpace(options.ApiKey) ? null : options.ApiKey.Trim(),
                ApiMode: azureApiMode);

            return AzureOpenAiChatClientFactory.Create(azureOptions);
        }
        catch (LlmConfigurationException)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            throw new LlmConfigurationException(ex.Message, ex);
        }
    }
}
