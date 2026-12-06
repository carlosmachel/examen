using Microsoft.Extensions.AI;

namespace Factory.Agents.Providers;

public interface ILlmChatClientProvider
{
    string ProviderId { get; }

    IChatClient Create(LlmProviderOptions options);
}

public interface ILlmChatClientFactory
{
    IChatClient Create(LlmProviderOptions options);
}
