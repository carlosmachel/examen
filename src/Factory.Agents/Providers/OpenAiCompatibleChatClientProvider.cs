using System.ClientModel;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;

namespace Factory.Agents.Providers;

public sealed class OpenAiCompatibleChatClientProvider : ILlmChatClientProvider
{
    public const string DefaultProviderId = "openai-compatible";
    public const string PlaceholderApiKey = "not-required";

    public string ProviderId => DefaultProviderId;

    public IChatClient Create(LlmProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var endpointUri = LlmProviderOptions.ValidateHttpEndpointUri(options.Endpoint, LlmProviderOptions.EndpointEnvVar);

        if (string.IsNullOrWhiteSpace(options.Model))
        {
            throw new LlmConfigurationException(
                $"Provider '{DefaultProviderId}' requires a model name ({LlmProviderOptions.ModelEnvVar}).");
        }

        var apiKey = string.IsNullOrWhiteSpace(options.ApiKey)
            ? PlaceholderApiKey
            : options.ApiKey.Trim();
        var credential = new ApiKeyCredential(apiKey);
        var model = options.Model.Trim();

        return options.ApiMode switch
        {
            LlmApiMode.ChatCompletions => new OpenAIClient(credential, new OpenAIClientOptions { Endpoint = endpointUri })
                .GetChatClient(model)
                .AsIChatClient(),
            LlmApiMode.Responses => CreateResponsesClient(credential, endpointUri, model),
            _ => throw new LlmConfigurationException($"Unsupported LLM API mode '{options.ApiMode}'.")
        };
    }

#pragma warning disable OPENAI001
    private static IChatClient CreateResponsesClient(ApiKeyCredential credential, Uri endpointUri, string model)
    {
        var responsesClient = new ResponsesClient(
            credential,
            new ResponsesClientOptions { Endpoint = endpointUri });

        return responsesClient.AsIChatClient(model);
    }
#pragma warning restore OPENAI001
}
