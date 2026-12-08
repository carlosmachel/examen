using Factory.Agents.Providers;
using Factory.Cli;
using Microsoft.Extensions.AI;

namespace Factory.Tests;

public sealed class LlmProviderRegistryTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceRoot;
    private readonly string _stateDir;

    public LlmProviderRegistryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"software-factory-llm-registry-tests-{Guid.NewGuid():N}");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        _stateDir = Path.Combine(_tempRoot, "state");

        Directory.CreateDirectory(_workspaceRoot);
        Directory.CreateDirectory(_stateDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void FromEnvironment_BackwardsCompatibleWithLegacyAzureOpenAiEnvVars()
    {
        var env = new Dictionary<string, string?>
        {
            [AzureOpenAiOptions.EndpointEnvVar] = "https://legacy.openai.azure.com",
            [AzureOpenAiOptions.DeploymentNameEnvVar] = "gpt-5-mini",
            [AzureOpenAiOptions.ApiKeyEnvVar] = "legacy-secret-key",
            [AzureOpenAiOptions.ApiModeEnvVar] = "responses"
        };

        var options = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Coding, key => env.GetValueOrDefault(key));

        Assert.Equal("azure-openai", options.Provider);
        Assert.Equal("gpt-5-mini", options.Model);
        Assert.Equal("https://legacy.openai.azure.com/", options.Endpoint);
        Assert.Equal("legacy-secret-key", options.ApiKey);
        Assert.Equal(LlmApiMode.Responses, options.ApiMode);
        Assert.Equal(FactoryAgentRole.Coding, options.Role);
    }

    [Fact]
    public void FromEnvironment_SupportsGenericFactoryLlmVars_ForAllThreeBuiltInProviders()
    {
        // 1. azure-openai (alias 'azure')
        var azureEnv = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "azure",
            ["FACTORY_LLM_ENDPOINT"] = "https://my-res.cognitiveservices.azure.com/",
            ["FACTORY_LLM_MODEL"] = "gpt-5-mini"
        };
        var azureOpts = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Default, key => azureEnv.GetValueOrDefault(key));
        Assert.Equal("azure-openai", azureOpts.Provider);
        Assert.Null(azureOpts.ApiKey);

        // 2. openai
        var openAiEnv = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "openai",
            ["FACTORY_LLM_MODEL"] = "gpt-5",
            ["FACTORY_LLM_API_KEY"] = "sk-live-secret",
            ["FACTORY_LLM_API_MODE"] = "responses"
        };
        var openAiOpts = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Default, key => openAiEnv.GetValueOrDefault(key));
        Assert.Equal("openai", openAiOpts.Provider);
        Assert.Equal("gpt-5", openAiOpts.Model);
        Assert.Equal("sk-live-secret", openAiOpts.ApiKey);
        Assert.Equal(LlmApiMode.Responses, openAiOpts.ApiMode);
        Assert.Null(openAiOpts.Endpoint);

        // 3. openai-compatible without API key (Ollama / LM Studio)
        var compatEnv = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "openai_compatible",
            ["FACTORY_LLM_ENDPOINT"] = "http://localhost:11434/v1",
            ["FACTORY_LLM_MODEL"] = "qwen2.5-coder:14b"
        };
        var compatOpts = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Default, key => compatEnv.GetValueOrDefault(key));
        Assert.Equal("openai-compatible", compatOpts.Provider);
        Assert.Equal("http://localhost:11434/v1", compatOpts.Endpoint);
        Assert.Equal("qwen2.5-coder:14b", compatOpts.Model);
        Assert.Null(compatOpts.ApiKey);
    }

    [Fact]
    public void FromEnvironment_RoleOverrideSameProvider_InheritsDefaultEndpointKeyAndMode()
    {
        var env = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "azure-openai",
            ["FACTORY_LLM_ENDPOINT"] = "https://shared.openai.azure.com/",
            ["FACTORY_LLM_MODEL"] = "gpt-5-mini",
            ["FACTORY_LLM_API_KEY"] = "shared-az-key",
            ["FACTORY_LLM_API_MODE"] = "chat",
            ["FACTORY_CODING_LLM_MODEL"] = "gpt-6-astra",
            ["FACTORY_CODING_LLM_API_MODE"] = "responses"
        };

        var grillOpts = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Grill, key => env.GetValueOrDefault(key));
        var codingOpts = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Coding, key => env.GetValueOrDefault(key));

        Assert.Equal("gpt-5-mini", grillOpts.Model);
        Assert.Equal(LlmApiMode.ChatCompletions, grillOpts.ApiMode);
        Assert.Equal("shared-az-key", grillOpts.ApiKey);

        Assert.Equal("azure-openai", codingOpts.Provider);
        Assert.Equal("gpt-6-astra", codingOpts.Model);
        Assert.Equal("https://shared.openai.azure.com/", codingOpts.Endpoint);
        Assert.Equal("shared-az-key", codingOpts.ApiKey);
        Assert.Equal(LlmApiMode.Responses, codingOpts.ApiMode);
    }

    [Fact]
    public void FromEnvironment_RoleSwitchesProvider_DoesNotLeakDefaultEndpointOrApiKey()
    {
        var env = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "azure-openai",
            ["FACTORY_LLM_ENDPOINT"] = "https://azure-only.openai.azure.com/",
            ["FACTORY_LLM_MODEL"] = "gpt-5-mini",
            ["FACTORY_LLM_API_KEY"] = "azure-secret-must-not-leak",
            ["FACTORY_LLM_API_MODE"] = "responses",
            ["AZURE_OPENAI_API_KEY"] = "legacy-azure-secret-must-not-leak",
            ["FACTORY_REVIEW_LLM_PROVIDER"] = "openai",
            ["FACTORY_REVIEW_LLM_MODEL"] = "o4-mini",
            ["OPENAI_API_KEY"] = "sk-openai-review-key"
        };

        var reviewOpts = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Review, key => env.GetValueOrDefault(key));

        Assert.Equal("openai", reviewOpts.Provider);
        Assert.Equal("o4-mini", reviewOpts.Model);
        Assert.Equal("sk-openai-review-key", reviewOpts.ApiKey);
        Assert.Null(reviewOpts.Endpoint);
        Assert.Equal(LlmApiMode.ChatCompletions, reviewOpts.ApiMode);

        // Also ensure switching to openai WITHOUT OPENAI_API_KEY or FACTORY_REVIEW_LLM_API_KEY fails instead of leaking Azure key
        var envMissingOpenAiKey = new Dictionary<string, string?>(env) { ["OPENAI_API_KEY"] = null };
        Assert.Throws<LlmConfigurationException>(() =>
            LlmProviderOptions.FromEnvironment(FactoryAgentRole.Review, key => envMissingOpenAiKey.GetValueOrDefault(key)));
    }

    [Fact]
    public void LlmProviderOptions_ToString_RedactsApiKey()
    {
        const string secret = "super-secret-api-key-99999";
        var options = new LlmProviderOptions(
            Provider: "openai",
            Model: "gpt-5",
            Endpoint: "https://api.openai.com/v1",
            ApiKey: secret,
            ApiMode: LlmApiMode.Responses,
            Role: FactoryAgentRole.Review);

        var formatted = options.ToString();

        Assert.DoesNotContain(secret, formatted, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", formatted, StringComparison.Ordinal);
        Assert.Contains("openai", formatted, StringComparison.Ordinal);
        Assert.Contains("gpt-5", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void FromEnvironment_ThrowsLlmConfigurationException_ForMissingOrInvalidFields()
    {
        // Empty env
        Assert.Throws<LlmConfigurationException>(() =>
            LlmProviderOptions.FromEnvironment(FactoryAgentRole.Default, _ => null));

        // Invalid ApiMode
        var badMode = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "openai",
            ["FACTORY_LLM_MODEL"] = "gpt-5",
            ["FACTORY_LLM_API_KEY"] = "sk-test",
            ["FACTORY_LLM_API_MODE"] = "invalid-mode"
        };
        Assert.Throws<LlmConfigurationException>(() =>
            LlmProviderOptions.FromEnvironment(FactoryAgentRole.Default, key => badMode.GetValueOrDefault(key)));

        // openai-compatible missing endpoint
        var missingEndpoint = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "openai-compatible",
            ["FACTORY_LLM_MODEL"] = "llama3"
        };
        Assert.Throws<LlmConfigurationException>(() =>
            LlmProviderOptions.FromEnvironment(FactoryAgentRole.Default, key => missingEndpoint.GetValueOrDefault(key)));

        // openai-compatible invalid endpoint URI
        var badEndpoint = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "openai-compatible",
            ["FACTORY_LLM_ENDPOINT"] = "not-a-valid-uri",
            ["FACTORY_LLM_MODEL"] = "llama3"
        };
        Assert.Throws<LlmConfigurationException>(() =>
            LlmProviderOptions.FromEnvironment(FactoryAgentRole.Default, key => badEndpoint.GetValueOrDefault(key)));

        // azure-openai endpoint with /openai/v1 rejected fail-fast as LlmConfigurationException
        var badAzureEndpoint = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "azure-openai",
            ["FACTORY_LLM_ENDPOINT"] = "https://res.openai.azure.com/openai/v1",
            ["FACTORY_LLM_MODEL"] = "gpt-5"
        };
        Assert.Throws<LlmConfigurationException>(() =>
            LlmProviderOptions.FromEnvironment(FactoryAgentRole.Default, key => badAzureEndpoint.GetValueOrDefault(key)));
    }

    [Fact]
    public void LlmChatClientRegistry_CreatesBuiltInAndCustomProviders_AndRejectsUnknownProvider()
    {
        var registry = LlmChatClientRegistry.CreateDefault();
        Assert.Equal(["azure-openai", "openai", "openai-compatible"], registry.RegisteredProviders);

        using var azureChat = registry.Create(new LlmProviderOptions("azure-openai", "gpt-5-mini", "https://res.openai.azure.com/", "key", LlmApiMode.ChatCompletions));
        using var azureResp = registry.Create(new LlmProviderOptions("azure-openai", "gpt-6-astra", "https://res.openai.azure.com/", null, LlmApiMode.Responses));
        using var openAiChat = registry.Create(new LlmProviderOptions("openai", "gpt-5", null, "sk-test", LlmApiMode.ChatCompletions));
        using var openAiResp = registry.Create(new LlmProviderOptions("openai", "gpt-5", "https://api.openai.com/v1", "sk-test", LlmApiMode.Responses));
        using var compatLocal = registry.Create(new LlmProviderOptions("openai-compatible", "qwen2.5-coder", "http://localhost:11434/v1", null, LlmApiMode.ChatCompletions));
        using var compatResp = registry.Create(new LlmProviderOptions("openai-compatible", "qwen2.5-coder", "http://localhost:11434/v1", null, LlmApiMode.Responses));

        Assert.NotNull(azureChat);
        Assert.NotNull(azureResp);
        Assert.NotNull(openAiChat);
        Assert.NotNull(openAiResp);
        Assert.NotNull(compatLocal);
        Assert.NotNull(compatResp);

        // Unknown provider throws LlmConfigurationException listing registered providers
        var unknownEx = Assert.Throws<LlmConfigurationException>(() =>
            registry.Create(new LlmProviderOptions("anthropic-unregistered", "claude-4", null, "key")));
        Assert.Contains("azure-openai", unknownEx.Message);
        Assert.Contains("openai-compatible", unknownEx.Message);

        // Custom provider registration works cleanly
        var customFakeClient = new StubMinimalChatClient();
        var customRegistry = new LlmChatClientRegistry([new FakeCustomProvider("custom-local", customFakeClient)]);
        var created = customRegistry.Create(new LlmProviderOptions("custom-local", "my-model"));
        Assert.Same(customFakeClient, created);
    }

    [Fact]
    public void LlmChatClientRegistry_RejectsDuplicateNormalizedProviderId()
    {
        var clientA = new StubMinimalChatClient();
        var clientB = new StubMinimalChatClient();

        // Duplicate via alias normalization ("azure-openai" vs "azure")
        var aliasEx = Assert.Throws<ArgumentException>(() =>
            new LlmChatClientRegistry(
            [
                new FakeCustomProvider("azure-openai", clientA),
                new FakeCustomProvider("azure", clientB)
            ]));
        Assert.Contains("Duplicate LLM provider registration", aliasEx.Message);
        Assert.Contains("azure-openai", aliasEx.Message);

        // Duplicate via case-insensitive exact ID
        var caseEx = Assert.Throws<ArgumentException>(() =>
            new LlmChatClientRegistry(
            [
                new FakeCustomProvider("custom-local", clientA),
                new FakeCustomProvider("CUSTOM-LOCAL", clientB)
            ]));
        Assert.Contains("Duplicate LLM provider registration", caseEx.Message);
    }

    [Fact]
    public async Task FactoryCliApp_RoutesDifferentProvidersAndModels_ForGrillAndRunFromSameEnvironment()
    {
        var captured = new List<LlmProviderOptions>();
        var env = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "azure-openai",
            ["FACTORY_LLM_ENDPOINT"] = "https://shared.openai.azure.com/",
            ["FACTORY_LLM_MODEL"] = "gpt-5-mini",
            ["FACTORY_LLM_API_KEY"] = "az-key",
            ["FACTORY_GRILL_LLM_PROVIDER"] = "openai-compatible",
            ["FACTORY_GRILL_LLM_ENDPOINT"] = "http://localhost:11434/v1",
            ["FACTORY_GRILL_LLM_MODEL"] = "qwen2.5-coder",
            ["FACTORY_CODING_LLM_MODEL"] = "gpt-6-astra",
            ["FACTORY_CODING_LLM_API_MODE"] = "responses"
        };

        var app = new FactoryCliApp(
            getEnvironmentVariable: key => env.GetValueOrDefault(key),
            chatClientFactory: options =>
            {
                captured.Add(options);
                return new StubMinimalChatClient(
                    """
                    {
                      "status": "ready_to_draft",
                      "questions": [],
                      "spec_markdown": "# Spec\n\nOK.",
                      "adr_markdown": "# ADR\n\nOK.",
                      "summary": "Ready."
                    }
                    """);
            });

        // 1. grill resolves FactoryAgentRole.Grill -> openai-compatible (isolated from azure-openai key/endpoint)
        var (grillCode, _, grillErr) = await InvokeAsync(
            app,
            stdinText: "",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-ROUTE-01",
            "--title", "Role Routing",
            "--idea", "Verify per-role provider routing.");

        Assert.Equal(CliExitCodes.Success, grillCode);
        Assert.Equal(string.Empty, grillErr);

        Assert.Single(captured);
        Assert.Equal(FactoryAgentRole.Grill, captured[0].Role);
        Assert.Equal("openai-compatible", captured[0].Provider);
        Assert.Equal("http://localhost:11434/v1", captured[0].Endpoint);
        Assert.Equal("qwen2.5-coder", captured[0].Model);
        Assert.Null(captured[0].ApiKey);

        // 2. approve-spec -> run resolves FactoryAgentRole.Coding -> azure-openai + gpt-6-astra + responses
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync(
            app, null, "approve-spec", "--state-dir", _stateDir, "--id", "WI-ROUTE-01")).ExitCode);

        var (runCode, _, _) = await InvokeAsync(
            app,
            null,
            "run",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-ROUTE-01",
            "--no-worktree");

        Assert.Equal(CliExitCodes.Success, runCode);
        Assert.Equal(3, captured.Count);
        Assert.Equal(FactoryAgentRole.Coding, captured[1].Role);
        Assert.Equal("azure-openai", captured[1].Provider);
        Assert.Equal("https://shared.openai.azure.com/", captured[1].Endpoint);
        Assert.Equal("gpt-6-astra", captured[1].Model);
        Assert.Equal("az-key", captured[1].ApiKey);
        Assert.Equal(LlmApiMode.Responses, captured[1].ApiMode);

        // 3. Review inherits default FACTORY_LLM_* when FACTORY_REVIEW_LLM_* is not explicitly overridden (ADR-008 + ADR-009)
        Assert.Equal(FactoryAgentRole.Review, captured[2].Role);
        Assert.Equal("azure-openai", captured[2].Provider);
        Assert.Equal("https://shared.openai.azure.com/", captured[2].Endpoint);
        Assert.Equal("gpt-5-mini", captured[2].Model);
        Assert.Equal("az-key", captured[2].ApiKey);
        Assert.Equal(LlmApiMode.ChatCompletions, captured[2].ApiMode);
    }

    [Fact]
    public async Task FactoryCliApp_UnknownProviderInEnv_ReturnsConfigurationError()
    {
        var env = new Dictionary<string, string?>
        {
            ["FACTORY_LLM_PROVIDER"] = "unknown-vendor",
            ["FACTORY_LLM_MODEL"] = "model-x"
        };

        var app = new FactoryCliApp(getEnvironmentVariable: key => env.GetValueOrDefault(key));

        var (code, _, stderr) = await InvokeAsync(
            app,
            stdinText: "",
            "grill",
            "--workspace", _workspaceRoot,
            "--state-dir", _stateDir,
            "--id", "WI-UNK-PROV",
            "--title", "Unknown provider",
            "--idea", "Should fail with ConfigurationError.");

        Assert.Equal(CliExitCodes.ConfigurationError, code);
        Assert.Contains("Unknown LLM provider 'unknown-vendor'", stderr);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(
        FactoryCliApp app,
        string? stdinText,
        params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var stdin = stdinText is not null ? new StringReader(stdinText) : null;
        var exitCode = await app.RunAsync(args, stdout, stderr, stdin);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private sealed class FakeCustomProvider(string providerId, IChatClient client) : ILlmChatClientProvider
    {
        public string ProviderId => providerId;

        public IChatClient Create(LlmProviderOptions options) => client;
    }

    private sealed class StubMinimalChatClient(string responseText = "Done.") : IChatClient
    {
        public ChatClientMetadata Metadata { get; } = new("StubMinimalChatClient");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseText)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
