using System.Text;
using System.Text.Json;
using Examen.Cli;
using Examen.Orchestrator.Application;

namespace Examen.Tests;

public sealed class McpSetupMergeTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), $"examen-mcp-merge-{Guid.NewGuid():N}");

    public McpSetupMergeTests() => Directory.CreateDirectory(_workspace);

    public void Dispose() => Directory.Delete(_workspace, recursive: true);

    [Theory]
    [InlineData("agy", ".agents/plugins/examen/mcp_config.json")]
    [InlineData("claude", ".mcp.json")]
    public async Task CreatesAndMergesWithoutLosingPropertiesAndIsIdempotent(string agent, string relativePath)
    {
        var path = ConfigPath(relativePath);
        var created = await RunAsync(agent, "--with-mcp", "--json");
        Assert.Equal(CliExitCodes.Success, created.Code);
        Assert.Contains(relativePath, JsonStrings(created.Stdout, "createdFiles"));
        AssertEntry(path);

        const string noWrapper = "{\r\n  \"other\": {\"token\": \"sibling-secret\"}\r\n}\r\n";
        await File.WriteAllTextAsync(path, noWrapper, new UTF8Encoding(true));
        var merged = await RunAsync(agent, "--with-mcp", "--json");
        Assert.Equal(CliExitCodes.Success, merged.Code);
        Assert.Contains(relativePath, JsonStrings(merged.Stdout, "updatedFiles"));
        Assert.DoesNotContain("sibling-secret", merged.Stdout, StringComparison.Ordinal);
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
        var content = await File.ReadAllTextAsync(path);
        Assert.Contains("\"other\": {\"token\": \"sibling-secret\"}", content, StringComparison.Ordinal);
        Assert.Contains("\r\n", content, StringComparison.Ordinal);
        AssertEntry(path);

        const string withSiblings = """
            {
              "settings": {"enabled": true},
              "mcpServers": {
                "other": {"url": "https://private.example", "env": {"TOKEN": "secret"}}
              }
            }
            """;
        await File.WriteAllTextAsync(path, withSiblings);
        var inserted = await RunAsync(agent, "--with-mcp", "--json");
        Assert.Equal(CliExitCodes.Success, inserted.Code);
        Assert.Contains(relativePath, JsonStrings(inserted.Stdout, "updatedFiles"));
        content = await File.ReadAllTextAsync(path);
        Assert.Contains("\"settings\": {\"enabled\": true}", content, StringComparison.Ordinal);
        Assert.Contains("\"other\": {\"url\": \"https://private.example\", \"env\": {\"TOKEN\": \"secret\"}}", content, StringComparison.Ordinal);
        AssertEntry(path);
        var repeat = await RunAsync(agent, "--with-mcp", "--force", "--json");
        Assert.Equal(CliExitCodes.Success, repeat.Code);
        Assert.Contains(relativePath, JsonStrings(repeat.Stdout, "skippedFiles"));
        Assert.Equal(content, await File.ReadAllTextAsync(path));

        const string reordered = """{"mcpServers":{"examen":{"args":["mcp"],"command":"examen"}}}""";
        await File.WriteAllTextAsync(path, reordered);
        var match = await RunAsync(agent, "--with-mcp", "--json");
        Assert.Equal(CliExitCodes.Success, match.Code);
        Assert.Equal(reordered, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("agy", ".agents/plugins/examen/mcp_config.json")]
    [InlineData("claude", ".mcp.json")]
    public async Task ConflictsAreSafeAndForceReplacesOnlyEntry(string agent, string relativePath)
    {
        var path = ConfigPath(relativePath);
        const string existing = """{"settings":{"secret":"top-secret"},"mcpServers":{"other":{"url":"private-url"},"examen":{"args":["mcp","secret-argument"],"command":"secret-command","env":{"TOKEN":"secret-token"}}}}""";
        await File.WriteAllTextAsync(path, existing);

        var text = await RunAsync(agent, "--with-mcp");
        Assert.Equal(CliExitCodes.ConfigurationError, text.Code);
        Assert.Contains("conflict", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("--force", text.Stdout, StringComparison.Ordinal);
        AssertNoSecrets(text.Stdout + text.Stderr);
        Assert.Equal(existing, await File.ReadAllTextAsync(path));

        var json = await RunAsync(agent, "--with-mcp", "--json");
        Assert.Equal(CliExitCodes.ConfigurationError, json.Code);
        using (var document = JsonDocument.Parse(json.Stdout))
        {
            var issue = Assert.Single(document.RootElement.GetProperty("mcpIssues").EnumerateArray());
            Assert.Equal(relativePath, issue.GetProperty("path").GetString());
            Assert.Equal("conflict", issue.GetProperty("code").GetString());
            Assert.Contains("--force", issue.GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        AssertNoSecrets(json.Stdout + json.Stderr);
        Assert.Equal(existing, await File.ReadAllTextAsync(path));
        var forced = await RunAsync(agent, "--with-mcp", "--force", "--json");
        Assert.Equal(CliExitCodes.Success, forced.Code);
        Assert.Contains(relativePath, JsonStrings(forced.Stdout, "updatedFiles"));
        AssertNoSecrets(forced.Stdout + forced.Stderr);
        var updated = await File.ReadAllTextAsync(path);
        Assert.Equal("""{"settings":{"secret":"top-secret"},"mcpServers":{"other":{"url":"private-url"},"examen":{"command":"examen","args":["mcp"]}}}""", updated);
        AssertEntry(path);
    }

    [Theory]
    [InlineData("agy", ".agents/plugins/examen/mcp_config.json", false)]
    [InlineData("agy", ".agents/plugins/examen/mcp_config.json", true)]
    [InlineData("claude", ".mcp.json", false)]
    [InlineData("claude", ".mcp.json", true)]
    public async Task InvalidConfigurationsAreReportedWithoutContentsOrChanges(string agent, string relativePath, bool force)
    {
        var path = ConfigPath(relativePath);
        string[] invalid =
        [
            """{"secret-token":""",
            """["secret-token"]""",
            """{"mcpServers":"secret-token"}""",
            """{"custom":{"command":"secret-token"}}""",
            """{"custom":{"url":"secret-token"}}""",
            """{"mcpServers":{},"mcpServers":{"secret-token":{}}}""",
            """{"mcpServers":{"examen":{},"examen":{"command":"secret-token"}}}"""
        ];
        foreach (var original in invalid)
        {
            await File.WriteAllTextAsync(path, original);
            var args = force ? new[] { "--with-mcp", "--force", "--json" } : ["--with-mcp", "--json"];
            var result = await RunAsync(agent, args);
            Assert.Equal(CliExitCodes.ConfigurationError, result.Code);
            Assert.DoesNotContain("secret-token", result.Stdout + result.Stderr, StringComparison.Ordinal);
            using var document = JsonDocument.Parse(result.Stdout);
            var issue = Assert.Single(document.RootElement.GetProperty("mcpIssues").EnumerateArray());
            Assert.Equal("invalidConfig", issue.GetProperty("code").GetString());
            Assert.Equal(relativePath, issue.GetProperty("path").GetString());
            Assert.Contains("rerun setup", issue.GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }

        var textArgs = force ? new[] { "--with-mcp", "--force" } : ["--with-mcp"];
        var text = await RunAsync(agent, textArgs);
        Assert.Equal(CliExitCodes.ConfigurationError, text.Code);
        Assert.Contains("invalidConfig", text.Stdout, StringComparison.Ordinal);
        Assert.Contains(relativePath, text.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", text.Stdout + text.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("agy", ".agents/plugins/examen/mcp_config.json")]
    [InlineData("claude", ".mcp.json")]
    public async Task WithoutWithMcpNeverTouchesConfigEvenWithForce(string agent, string relativePath)
    {
        var path = ConfigPath(relativePath);
        const string original = "{\"broken\":\"secret-token";
        await File.WriteAllTextAsync(path, original);
        var result = await RunAsync(agent, "--force", "--json");
        Assert.Equal(CliExitCodes.Success, result.Code);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.DoesNotContain(relativePath, JsonStrings(result.Stdout, "skippedFiles"));
        Assert.DoesNotContain("secret-token", result.Stdout + result.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("agy", ".agents/plugins/examen/mcp_config.json")]
    [InlineData("claude", ".mcp.json")]
    public async Task DifferentArraysOrAdditionalEntryPropertiesConflict(string agent, string relativePath)
    {
        var path = ConfigPath(relativePath);
        string[] entries =
        [
            """{"command":"examen","args":["extra","mcp"]}""",
            """{"command":"examen","args":["mcp","extra"]}""",
            """{"command":"examen","args":["mcp"],"env":{}}""",
            """null"""
        ];
        foreach (var entry in entries)
        {
            var original = "{\"mcpServers\":{\"examen\":" + entry + "}}";
            await File.WriteAllTextAsync(path, original);
            var result = await RunAsync(agent, "--with-mcp", "--json");
            Assert.Equal(CliExitCodes.ConfigurationError, result.Code);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }
    }

    [Fact]
    public async Task ServiceReportsEachAffectedPathAndLeavesOtherSelectedConfigUsable()
    {
        var agyPath = ConfigPath(".agents/plugins/examen/mcp_config.json");
        var claudePath = ConfigPath(".mcp.json");
        const string conflict = """{"mcpServers":{"examen":{"command":"secret-command"}}}""";
        await File.WriteAllTextAsync(agyPath, conflict);
        await File.WriteAllTextAsync(claudePath, """{"settings":{"name":"café"},"mcpServers":{}}""");
        var service = new ProjectSetupService(_ => null, defaultStateBaseOverride: Path.Combine(Path.GetTempPath(), "examen-state-tests"));
        var outcome = await service.SetupAsync(new ProjectSetupRequest
        {
            WorkspacePath = _workspace,
            AgentTargets = ["all"],
            WithMcp = true
        });

        var issue = Assert.Single(outcome.McpIssues);
        Assert.Equal(".agents/plugins/examen/mcp_config.json", issue.Path);
        Assert.Equal("conflict", issue.Code);
        Assert.DoesNotContain("secret-command", issue.Message, StringComparison.Ordinal);
        Assert.Equal(conflict, await File.ReadAllTextAsync(agyPath));
        AssertEntry(claudePath);
        Assert.Contains("café", await File.ReadAllTextAsync(claudePath), StringComparison.Ordinal);
        Assert.Contains(".mcp.json", outcome.UpdatedFiles);
    }

    [Fact]
    public async Task WithoutWithMcpDoesNotCreateEitherSelectedConfig()
    {
        var result = await RunAsync("all", "--force", "--json");
        Assert.Equal(CliExitCodes.Success, result.Code);
        Assert.False(File.Exists(Path.Combine(_workspace, ".mcp.json")));
        Assert.False(File.Exists(Path.Combine(_workspace, ".agents/plugins/examen/mcp_config.json")));
        Assert.False(File.Exists(Path.Combine(_workspace, "opencode.json")));
        Assert.False(File.Exists(Path.Combine(_workspace, ".opencode/opencode.json")));
        Assert.False(File.Exists(Path.Combine(_workspace, ".github/mcp.json")));
    }

    [Theory]
    [InlineData("opencode", ".opencode/opencode.json")]
    [InlineData("github-copilot", ".github/mcp.json")]
    public async Task ClientSpecificMcpSchemasMergePreserveAndForceOnlyExamenEntry(
        string agent,
        string relativePath)
    {
        var path = ConfigPath(relativePath);
        var created = await RunAsync(agent, "--with-mcp", "--json");
        Assert.Equal(CliExitCodes.Success, created.Code);
        Assert.Contains(relativePath, JsonStrings(created.Stdout, "createdFiles"));
        AssertProfileEntry(path, agent);

        var existing = agent == "opencode"
            ? """{"settings":{"keep":true},"mcp":{"enabled":true,"servers":{"other":{"type":"remote","url":"private-url"}}}}"""
            : """{"settings":{"keep":true},"mcpServers":{"other":{"type":"local","command":"other","args":["run"]}}}""";
        await File.WriteAllTextAsync(path, existing);

        var merged = await RunAsync(agent, "--with-mcp", "--json");
        Assert.Equal(CliExitCodes.Success, merged.Code);
        Assert.Contains(relativePath, JsonStrings(merged.Stdout, "updatedFiles"));
        Assert.DoesNotContain("private-url", merged.Stdout + merged.Stderr, StringComparison.Ordinal);
        AssertProfileEntry(path, agent);
        using (var mergedDocument = JsonDocument.Parse(await File.ReadAllTextAsync(path)))
        {
            var root = mergedDocument.RootElement;
            Assert.True(root.GetProperty("settings").GetProperty("keep").GetBoolean());
            Assert.True(agent == "opencode"
                ? root.GetProperty("mcp").GetProperty("enabled").GetBoolean()
                : root.GetProperty("mcpServers").TryGetProperty("other", out _));
        }

        var conflict = agent == "opencode"
            ? """{"settings":{"keep":true},"mcp":{"enabled":true,"servers":{"other":{"url":"private-url"},"examen":{"type":"local","command":["other"]}}}}"""
            : """{"settings":{"keep":true},"mcpServers":{"other":{"url":"private-url"},"examen":{"type":"local","command":"other","args":["run"]}}}""";
        await File.WriteAllTextAsync(path, conflict);
        var blocked = await RunAsync(agent, "--with-mcp", "--json");
        Assert.Equal(CliExitCodes.ConfigurationError, blocked.Code);
        Assert.DoesNotContain("private-url", blocked.Stdout + blocked.Stderr, StringComparison.Ordinal);
        Assert.Equal(conflict, await File.ReadAllTextAsync(path));

        var forced = await RunAsync(agent, "--with-mcp", "--force", "--json");
        Assert.Equal(CliExitCodes.Success, forced.Code);
        AssertProfileEntry(path, agent);
        Assert.DoesNotContain("private-url", forced.Stdout + forced.Stderr, StringComparison.Ordinal);
        using var forcedDocument = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var forcedRoot = forcedDocument.RootElement;
        Assert.True(forcedRoot.GetProperty("settings").GetProperty("keep").GetBoolean());
        var servers = agent == "opencode"
            ? forcedRoot.GetProperty("mcp").GetProperty("servers")
            : forcedRoot.GetProperty("mcpServers");
        Assert.True(servers.TryGetProperty("other", out _));
    }

    [Theory]
    [InlineData("opencode", "opencode.json", """{"mcp":"private-config"}""")]
    [InlineData("github-copilot", ".github/mcp.json", """{"mcpServers":"private-config"}""")]
    public async Task ClientSpecificInvalidMcpContainerIsNotModifiedOrExposed(
        string agent,
        string relativePath,
        string original)
    {
        var path = ConfigPath(relativePath);
        await File.WriteAllTextAsync(path, original);

        var result = await RunAsync(agent, "--with-mcp", "--force", "--json");

        Assert.Equal(CliExitCodes.ConfigurationError, result.Code);
        Assert.DoesNotContain("private-config", result.Stdout + result.Stderr, StringComparison.Ordinal);
        Assert.Contains(relativePath, result.Stdout, StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task OpenCode_ReusesRootJsoncAndPreservesCommentsAndTrailingCommas()
    {
        var path = ConfigPath("opencode.jsonc");
        const string original = """
            {
              // preserve root comment
              "theme": "dark",
              "mcp": {
                "servers": {
                  "other": {"type": "local", "command": ["other"],}, // preserve server comment
                },
              },
            }
            """;
        await File.WriteAllTextAsync(path, original);

        var result = await RunAsync("opencode", "--with-mcp", "--json");

        Assert.Equal(CliExitCodes.Success, result.Code);
        Assert.Contains("opencode.jsonc", JsonStrings(result.Stdout, "updatedFiles"));
        Assert.DoesNotContain(".opencode/opencode.json", JsonStrings(result.Stdout, "createdFiles"));
        Assert.False(File.Exists(Path.Combine(_workspace, ".opencode/opencode.json")));
        var updated = await File.ReadAllTextAsync(path);
        Assert.Contains("// preserve root comment", updated, StringComparison.Ordinal);
        Assert.Contains("// preserve server comment", updated, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(updated, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        var servers = document.RootElement.GetProperty("mcp").GetProperty("servers");
        Assert.True(servers.TryGetProperty("other", out _));
        AssertProfileEntry(path, "opencode");
    }

    [Fact]
    public async Task OpenCode_HigherPrecedenceConfigWinsAndExistingConflictsAreNeverShadowed()
    {
        var rootPath = ConfigPath("opencode.json");
        var scopedPath = ConfigPath(".opencode/opencode.json");
        const string rootConfig = """{"settings":{"keep":true},"mcp":{"servers":{"examen":{"type":"local","command":["wrong"]}}}}""";
        const string scopedConfig = """{"mcp":{"servers":{}},"theme":"dark"}""";
        await File.WriteAllTextAsync(rootPath, rootConfig);
        await File.WriteAllTextAsync(scopedPath, scopedConfig);

        var blocked = await RunAsync("opencode", "--with-mcp", "--json");

        Assert.Equal(CliExitCodes.ConfigurationError, blocked.Code);
        Assert.Contains("opencode.json", blocked.Stdout, StringComparison.Ordinal);
        Assert.Equal(rootConfig, await File.ReadAllTextAsync(rootPath));
        Assert.Equal(scopedConfig, await File.ReadAllTextAsync(scopedPath));

        var forced = await RunAsync("opencode", "--with-mcp", "--force", "--json");

        Assert.Equal(CliExitCodes.Success, forced.Code);
        AssertProfileEntry(rootPath, "opencode");
        AssertProfileEntry(scopedPath, "opencode");
        using var rootDocument = JsonDocument.Parse(await File.ReadAllTextAsync(rootPath));
        Assert.True(rootDocument.RootElement.GetProperty("settings").GetProperty("keep").GetBoolean());
        using var scopedDocument = JsonDocument.Parse(await File.ReadAllTextAsync(scopedPath));
        Assert.Equal("dark", scopedDocument.RootElement.GetProperty("theme").GetString());
    }

    [Fact]
    public async Task OpenCode_SamePrecedenceConfigsAreReportedAsAmbiguousWithoutModification()
    {
        var jsonPath = ConfigPath("opencode.json");
        var jsoncPath = ConfigPath("opencode.jsonc");
        const string json = """{"mcp":{"servers":{}}}""";
        const string jsonc = """{"mcp":{"servers":{},},}""";
        await File.WriteAllTextAsync(jsonPath, json);
        await File.WriteAllTextAsync(jsoncPath, jsonc);

        var result = await RunAsync("opencode", "--with-mcp", "--force", "--json");

        Assert.Equal(CliExitCodes.ConfigurationError, result.Code);
        Assert.Contains("ambiguousConfig", result.Stdout, StringComparison.Ordinal);
        Assert.Equal(json, await File.ReadAllTextAsync(jsonPath));
        Assert.Equal(jsonc, await File.ReadAllTextAsync(jsoncPath));
        Assert.False(File.Exists(Path.Combine(_workspace, ".opencode/opencode.json")));
    }

    private string ConfigPath(string relativePath)
    {
        var path = Path.Combine(_workspace, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private async Task<(int Code, string Stdout, string Stderr)> RunAsync(string agent, params string[] options)
    {
        var app = TestCliApp.Create(getEnvironmentVariable: _ => null, getCurrentDirectory: () => _workspace);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var args = new[] { "setup", "--workspace", _workspace, "--agent", agent }.Concat(options).ToArray();
        var code = await app.RunAsync(args, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static string[] JsonStrings(string json, string property)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(property).EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    private static void AssertEntry(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var entry = document.RootElement.GetProperty("mcpServers").GetProperty("examen");
        Assert.Equal(2, entry.EnumerateObject().Count());
        Assert.Equal("examen", entry.GetProperty("command").GetString());
        Assert.Equal(["mcp"], entry.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    private static void AssertProfileEntry(string path, string agent)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        if (agent == "opencode")
        {
            var entry = document.RootElement.GetProperty("mcp").GetProperty("servers").GetProperty("examen");
            Assert.Equal("local", entry.GetProperty("type").GetString());
            Assert.Equal(["examen", "mcp"], entry.GetProperty("command").EnumerateArray().Select(e => e.GetString()!).ToArray());
            return;
        }

        var copilotEntry = document.RootElement.GetProperty("mcpServers").GetProperty("examen");
        Assert.Equal("local", copilotEntry.GetProperty("type").GetString());
        Assert.Equal("examen", copilotEntry.GetProperty("command").GetString());
        Assert.Equal(["mcp"], copilotEntry.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    private static void AssertNoSecrets(string output)
    {
        foreach (var secret in new[] { "top-secret", "private-url", "secret-argument", "secret-command", "secret-token" })
        {
            Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
        }
    }
}
