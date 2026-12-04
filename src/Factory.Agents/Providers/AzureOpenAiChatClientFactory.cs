using System.ClientModel;
using Azure.AI.OpenAI;
using Azure.Identity;
using Microsoft.Extensions.AI;

namespace Factory.Agents.Providers;

public static class AzureOpenAiChatClientFactory
{
    public static IChatClient Create(AzureOpenAiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var endpointUri = AzureOpenAiOptions.ValidateEndpointUri(options.Endpoint);

        if (string.IsNullOrWhiteSpace(options.DeploymentName))
        {
            throw new InvalidOperationException("Azure OpenAI deployment name must not be empty.");
        }

        AzureOpenAIClient azureClient = !string.IsNullOrWhiteSpace(options.ApiKey)
            ? new AzureOpenAIClient(endpointUri, new ApiKeyCredential(options.ApiKey))
            : new AzureOpenAIClient(endpointUri, new DefaultAzureCredential());

        return azureClient.GetChatClient(options.DeploymentName).AsIChatClient();
    }
}
