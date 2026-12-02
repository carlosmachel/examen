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

        if (string.IsNullOrWhiteSpace(options.Endpoint)
            || !Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpointUri)
            || (endpointUri.Scheme != Uri.UriSchemeHttps && endpointUri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException(
                $"Invalid Azure OpenAI endpoint '{options.Endpoint}'. Expected an absolute http(s) URI.");
        }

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
