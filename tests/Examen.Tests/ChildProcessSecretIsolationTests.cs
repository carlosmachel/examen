using Examen.Agents.Providers;
using Examen.Core.Domain;
using Examen.Core.Ports;
using Examen.Core.Security;
using Examen.Infrastructure.Verification;

namespace Examen.Tests;

// Environment.SetEnvironmentVariable is process-global, so this must not overlap with other tests.
[Collection(ProcessGlobalStateTestGroup.Name)]
public sealed class ChildProcessSecretIsolationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceRoot;
    private readonly string _logDirectory;

    public ChildProcessSecretIsolationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sf-secret-env-tests-{Guid.NewGuid():N}");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        _logDirectory = Path.Combine(_tempRoot, "logs");
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp test directories.
        }
    }

    [Fact]
    public async Task StepRunner_ChildProcess_CannotSeeParentSecrets_ButKeepsNonSecretEnvironment()
    {
        var nonce = Guid.NewGuid().ToString("N");
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LlmProviderOptions.ApiKeyEnvVar] = $"fake-examen-llm-key-{nonce}",
            [LlmProviderOptions.OpenAiApiKeyEnvVar] = $"fake-openai-key-{nonce}",
            ["EXAMEN_CODING_LLM_API_KEY"] = $"fake-role-scoped-key-{nonce}",
            ["SOME_SERVICE_TOKEN"] = $"fake-service-token-{nonce}",
            ["my_db_password"] = $"fake-lowercase-password-{nonce}",
            ["SOME_CLIENT_SECRET"] = $"fake-client-secret-{nonce}"
        };
        var visible = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["EXAMEN_VISIBLE_SETTING"] = $"visible-setting-{nonce}",
            ["DOTNET_EXAMEN_PROBE"] = $"visible-dotnet-{nonce}",
            ["NUGET_EXAMEN_PROBE"] = $"visible-nuget-{nonce}"
        };

        var originals = secrets.Keys.Concat(visible.Keys)
            .ToDictionary(static name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        try
        {
            foreach (var (name, value) in secrets.Concat(visible))
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            var childEnvironmentDump = await RunEnvironmentDumpThroughRunnerAsync();

            foreach (var (name, value) in secrets)
            {
                Assert.DoesNotContain(value, childEnvironmentDump, StringComparison.Ordinal);
                Assert.DoesNotContain(name + "=", childEnvironmentDump, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var (name, value) in visible)
            {
                Assert.Contains($"{name}={value}", childEnvironmentDump, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Contains("PATH=", childEnvironmentDump, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            foreach (var (name, value) in originals)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    private async Task<string> RunEnvironmentDumpThroughRunnerAsync()
    {
        var runner = new ProcessVerificationStepRunner(new ProcessVerificationOptions(
            _workspaceRoot,
            _logDirectory,
            defaultTimeout: TimeSpan.FromSeconds(30)));

        var step = OperatingSystem.IsWindows()
            ? new VerificationStep("env-dump", "cmd.exe", ["/c", "set"])
            : new VerificationStep("env-dump", "/bin/sh", ["-c", "env"]);

        var result = await runner.RunStepAsync(
            new VerificationStepRequest("WI-SECRET-ENV", new VerificationTarget("custom", "."), step));

        Assert.True(result.Succeeded, result.Summary);
        Assert.NotNull(result.LogFilePath);
        return await File.ReadAllTextAsync(result.LogFilePath);
    }
}

public sealed class SecretEnvironmentPolicyTests
{
    [Theory]
    [InlineData("EXAMEN_LLM_API_KEY")]
    [InlineData("OPENAI_API_KEY")]
    [InlineData("AZURE_OPENAI_API_KEY")]
    [InlineData("EXAMEN_GRILL_LLM_API_KEY")]
    [InlineData("GITHUB_TOKEN")]
    [InlineData("some_service_token")]
    [InlineData("AWS_SECRET")]
    [InlineData("Db_Password")]
    public void IsSecret_MatchesKnownProviderKeysAndSecretSuffixes_CaseInsensitive(string name) =>
        Assert.True(SecretEnvironmentPolicy.IsSecret(name));

    [Theory]
    [InlineData("PATH")]
    [InlineData("HOME")]
    [InlineData("DOTNET_ROOT")]
    [InlineData("DOTNET_CLI_HOME")]
    [InlineData("NUGET_PACKAGES")]
    [InlineData("EXAMEN_LLM_MODEL")]
    [InlineData("TOKENIZER_MODE")]
    [InlineData("API_KEY_ROTATION_DAYS")]
    [InlineData("")]
    [InlineData(null)]
    public void IsSecret_LeavesNonSecretVariablesAlone(string? name) =>
        Assert.False(SecretEnvironmentPolicy.IsSecret(name));

    [Fact]
    public void ExamenLlmApiKeyEnvVar_IsTheExamenPrefixedName_AndIsStrippedAsSecret()
    {
        Assert.Equal("EXAMEN_", SecretEnvironmentPolicy.ExamenEnvVarPrefix);
        Assert.Equal("EXAMEN_LLM_API_KEY", SecretEnvironmentPolicy.ExamenLlmApiKeyEnvVar);
        Assert.True(SecretEnvironmentPolicy.IsSecret("EXAMEN_LLM_API_KEY"));
        Assert.True(SecretEnvironmentPolicy.IsSecret("EXAMEN_GRILL_LLM_API_KEY"));
    }

    [Fact]
    public void ProviderKeyConstants_AreSharedWithCorePolicy_NotDuplicated()
    {
        Assert.Equal(SecretEnvironmentPolicy.ExamenLlmApiKeyEnvVar, LlmProviderOptions.ApiKeyEnvVar);
        Assert.Equal(SecretEnvironmentPolicy.OpenAiApiKeyEnvVar, LlmProviderOptions.OpenAiApiKeyEnvVar);
        Assert.Equal(SecretEnvironmentPolicy.AzureOpenAiApiKeyEnvVar, AzureOpenAiOptions.ApiKeyEnvVar);
        Assert.Contains(LlmProviderOptions.ApiKeyEnvVar, SecretEnvironmentPolicy.KnownProviderKeys);
        Assert.Contains(LlmProviderOptions.OpenAiApiKeyEnvVar, SecretEnvironmentPolicy.KnownProviderKeys);
        Assert.Contains(AzureOpenAiOptions.ApiKeyEnvVar, SecretEnvironmentPolicy.KnownProviderKeys);
    }
}
