using System.ClientModel;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;

namespace Factory.Agents.Providers;

public sealed class OpenAiChatClientProvider : ILlmChatClientProvider
{
    public const string DefaultProviderId = "openai";

    public string ProviderId => DefaultProviderId;

    public IChatClient Create(LlmProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new LlmConfigurationException(
                $"Provider '{DefaultProviderId}' requires an API key ({LlmProviderOptions.ApiKeyEnvVar} or {LlmProviderOptions.OpenAiApiKeyEnvVar}).");
        }

        if (string.IsNullOrWhiteSpace(options.Model))
        {
            throw new LlmConfigurationException(
                $"Provider '{DefaultProviderId}' requires a model name ({LlmProviderOptions.ModelEnvVar} or {LlmProviderOptions.OpenAiModelEnvVar}).");
        }

        Uri? endpointUri = string.IsNullOrWhiteSpace(options.Endpoint)
            ? null
            : LlmProviderOptions.ValidateHttpEndpointUri(options.Endpoint, LlmProviderOptions.EndpointEnvVar);

        var credential = new ApiKeyCredential(options.ApiKey.Trim());
        var model = options.Model.Trim();

        return options.ApiMode switch
        {
            LlmApiMode.ChatCompletions => CreateChatCompletionsClient(credential, endpointUri, model),
            LlmApiMode.Responses => CreateResponsesClient(credential, endpointUri, model),
            _ => throw new LlmConfigurationException($"Unsupported LLM API mode '{options.ApiMode}'.")
        };
    }

    private static IChatClient CreateChatCompletionsClient(ApiKeyCredential credential, Uri? endpointUri, string model)
    {
        var openAiClient = endpointUri is not null
            ? new OpenAIClient(credential, new OpenAIClientOptions { Endpoint = endpointUri })
            : new OpenAIClient(credential);

        return openAiClient.GetChatClient(model).AsIChatClient();
    }

#pragma warning disable OPENAI001
    private static IChatClient CreateResponsesClient(ApiKeyCredential credential, Uri? endpointUri, string model)
    {
        var responsesOptions = endpointUri is not null
            ? new ResponsesClientOptions { Endpoint = endpointUri }
            : new ResponsesClientOptions();

        var responsesClient = new ResponsesClient(credential, responsesOptions);
        return responsesClient.AsIChatClient(model);
    }
#pragma warning restore OPENAI001
}
