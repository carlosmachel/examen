using Microsoft.Extensions.AI;

namespace Factory.Agents.Providers;

public sealed class LlmChatClientRegistry : ILlmChatClientFactory
{
    private readonly Dictionary<string, ILlmChatClientProvider> _providers;
    private readonly string[] _registeredProviders;

    public LlmChatClientRegistry(IEnumerable<ILlmChatClientProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);

        var map = new Dictionary<string, ILlmChatClientProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            if (provider is null || string.IsNullOrWhiteSpace(provider.ProviderId))
            {
                throw new ArgumentException("Each LLM provider must be non-null with a non-empty ProviderId.", nameof(providers));
            }

            var normalizedId = LlmProviderOptions.NormalizeProviderId(provider.ProviderId);
            if (!map.TryAdd(normalizedId, provider))
            {
                throw new ArgumentException(
                    $"Duplicate LLM provider registration for '{normalizedId}' (from '{provider.ProviderId}').",
                    nameof(providers));
            }
        }

        if (map.Count == 0)
        {
            throw new ArgumentException("At least one LLM provider must be registered.", nameof(providers));
        }

        _providers = map;
        _registeredProviders = [.. map.Keys.OrderBy(static key => key, StringComparer.OrdinalIgnoreCase)];
    }

    public IReadOnlyCollection<string> RegisteredProviders => _registeredProviders;

    public static LlmChatClientRegistry CreateDefault() =>
        new(
        [
            new AzureOpenAiChatClientProvider(),
            new OpenAiChatClientProvider(),
            new OpenAiCompatibleChatClientProvider()
        ]);

    public IChatClient Create(LlmProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var normalizedId = LlmProviderOptions.NormalizeProviderId(options.Provider);
        if (!_providers.TryGetValue(normalizedId, out var provider))
        {
            throw new LlmConfigurationException(
                $"Unknown LLM provider '{options.Provider}'. Registered providers: {string.Join(", ", RegisteredProviders)}.");
        }

        return provider.Create(options);
    }
}
