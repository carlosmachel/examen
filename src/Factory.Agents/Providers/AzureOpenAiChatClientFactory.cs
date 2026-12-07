using System.ClientModel;
using System.ClientModel.Primitives;
using Azure.AI.OpenAI;
using Azure.Identity;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Factory.Agents.Providers;

public static class AzureOpenAiChatClientFactory
{
    private const string CognitiveServicesScope = "https://cognitiveservices.azure.com/.default";

    public static IChatClient Create(AzureOpenAiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var endpointUri = AzureOpenAiOptions.ValidateEndpointUri(options.Endpoint);

        if (string.IsNullOrWhiteSpace(options.DeploymentName))
        {
            throw new InvalidOperationException("Azure OpenAI deployment name must not be empty.");
        }

        return options.ApiMode switch
        {
            AzureOpenAiApiMode.ChatCompletions => CreateChatCompletionsClient(endpointUri, options),
            AzureOpenAiApiMode.Responses => CreateResponsesClient(endpointUri, options),
            _ => throw new InvalidOperationException(
                $"Unsupported Azure OpenAI API mode '{options.ApiMode}'.")
        };
    }

    private static IChatClient CreateChatCompletionsClient(Uri endpointUri, AzureOpenAiOptions options)
    {
        AzureOpenAIClient azureClient = !string.IsNullOrWhiteSpace(options.ApiKey)
            ? new AzureOpenAIClient(endpointUri, new ApiKeyCredential(options.ApiKey))
            : new AzureOpenAIClient(endpointUri, new DefaultAzureCredential());

        return azureClient.GetChatClient(options.DeploymentName).AsIChatClient();
    }

#pragma warning disable OPENAI001
    private static IChatClient CreateResponsesClient(Uri endpointUri, AzureOpenAiOptions options)
    {
        var baseUri = endpointUri.AbsoluteUri.EndsWith('/')
            ? endpointUri
            : new Uri($"{endpointUri.AbsoluteUri}/");
        var v1Endpoint = new Uri(baseUri, "openai/v1/");
        var clientOptions = new ResponsesClientOptions { Endpoint = v1Endpoint };

        ResponsesClient responsesClient = !string.IsNullOrWhiteSpace(options.ApiKey)
            ? new ResponsesClient(new ApiKeyCredential(options.ApiKey), clientOptions)
            : new ResponsesClient(
                new BearerTokenPolicy(new DefaultAzureCredential(), CognitiveServicesScope),
                clientOptions);

        return responsesClient.AsIChatClient(options.DeploymentName);
    }
#pragma warning restore OPENAI001
}
