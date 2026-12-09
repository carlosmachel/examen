using Factory.Agents.Stubs;
using Factory.Cli;
using Factory.Core.Domain;
using Factory.Infrastructure.Security;
using Factory.Orchestrator.Engine;

namespace Factory.Tests;

public sealed class ArchitectureBoundaryTests
{
    [Fact]
    public void FactoryCore_MustNotReferenceForbiddenAssemblies()
    {
        var coreAssembly = typeof(WorkItemContext).Assembly;
        var referencedNames = coreAssembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        string[] forbiddenPrefixes =
        [
            "Factory.Infrastructure",
            "Factory.Agents",
            "Factory.Orchestrator",
            "Microsoft.Agents",
            "Microsoft.Extensions.AI",
            "ModelContextProtocol",
            "OpenTelemetry",
            "System.Diagnostics.Process"
        ];

        foreach (var forbidden in forbiddenPrefixes)
        {
            Assert.DoesNotContain(
                referencedNames,
                name => name.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void FactoryInfrastructure_And_FactoryAgents_MustNotReferenceEachOther()
    {
        var infraRefs = typeof(SafePathGuard).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        var agentRefs = typeof(StubCodingAgent).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain("Factory.Agents", infraRefs);
        Assert.DoesNotContain("Factory.Orchestrator", infraRefs);
        Assert.DoesNotContain("Factory.Infrastructure", agentRefs);
        Assert.DoesNotContain("Factory.Orchestrator", agentRefs);
    }

    [Fact]
    public void FactoryCore_SourceMustNotContainProcessFilesystemOrStackCommandCoupling()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var coreDir = Path.Combine(repoRoot, "src", "Factory.Core");
        Assert.True(Directory.Exists(coreDir), $"Expected Factory.Core directory at '{coreDir}'.");

        var sourceFiles = Directory.GetFiles(coreDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToArray();

        Assert.NotEmpty(sourceFiles);

        string[] forbiddenTokens =
        [
            "System.Diagnostics.Process",
            "ProcessStartInfo",
            "System.IO",
            "File.Read",
            "File.Write",
            "Directory.Exists",
            "Directory.CreateDirectory",
            "dotnet",
            "cargo",
            "npm",
            "pytest"
        ];

        foreach (var file in sourceFiles)
        {
            var content = File.ReadAllText(file);
            foreach (var token in forbiddenTokens)
            {
                Assert.DoesNotContain(token, content, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void InternalProjects_MustNotReferenceFactoryCli_AndCliMustNotReferenceLlmProviderSdksDirectly()
    {
        var internalAssemblies = new[]
        {
            typeof(WorkItemContext).Assembly,
            typeof(SafePathGuard).Assembly,
            typeof(StubCodingAgent).Assembly,
            typeof(WorkflowEngine).Assembly
        };

        foreach (var assembly in internalAssemblies)
        {
            var refs = assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToArray();
            Assert.DoesNotContain("Factory.Cli", refs);
            Assert.DoesNotContain(
                refs,
                name => name.StartsWith("Spectre.Console", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(
                refs,
                name => name.StartsWith("OpenTelemetry", StringComparison.OrdinalIgnoreCase));
        }

        var cliRefs = typeof(FactoryCliApp).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        string[] forbiddenCliProviderSdks =
        [
            "Azure.AI.OpenAI",
            "Azure.Identity",
            "Microsoft.Extensions.AI.OpenAI",
            "OpenAI"
        ];

        foreach (var forbidden in forbiddenCliProviderSdks)
        {
            Assert.DoesNotContain(
                cliRefs,
                name => name.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase));
        }

        // Factory.Core and Factory.Orchestrator must also remain free of LLM provider SDK references.
        foreach (var assembly in new[] { typeof(WorkItemContext).Assembly, typeof(WorkflowEngine).Assembly })
        {
            var refs = assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToArray();
            foreach (var forbidden in forbiddenCliProviderSdks)
            {
                Assert.DoesNotContain(
                    refs,
                    name => name.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase));
            }
        }

        // FactoryCliApp public API must stay decoupled from AzureOpenAiOptions (ADR-008).
        var cliPublicParameters = typeof(FactoryCliApp)
            .GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Concat(typeof(FactoryCliApp).GetMethods().SelectMany(m => m.GetParameters()));

        foreach (var param in cliPublicParameters)
        {
            Assert.DoesNotContain("AzureOpenAiOptions", param.ParameterType.FullName ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SourceCode_MustNotSuppressAnalyzers_AndEditorConfigMustKeepCognitiveComplexityEnforced()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var srcDir = Path.Combine(repoRoot, "src");
        Assert.True(Directory.Exists(srcDir), $"Expected src directory at '{srcDir}'.");

        var sourceFiles = Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.NotEmpty(sourceFiles);

        var violations = new List<string>();
        foreach (var file in sourceFiles)
        {
            var relativePath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var isInProvidersDir = relativePath.StartsWith("src/Factory.Agents/Providers/", StringComparison.OrdinalIgnoreCase);
            var lines = File.ReadAllLines(file);

            for (var i = 0; i < lines.Length; i++)
            {
                var lineNumber = i + 1;
                var rawLine = lines[i];
                var trimmed = rawLine.Trim();

                if (TryExtractPragmaWarningDisableTargets(trimmed, out var disabledTargets))
                {
                    // Explicit, narrow allowlist: official [Experimental("OPENAI001")] Responses API in Factory.Agents/Providers only.
                    var isAllowedOpenAiExperimental = isInProvidersDir
                        && string.Equals(disabledTargets, "OPENAI001", StringComparison.Ordinal);

                    if (!isAllowedOpenAiExperimental)
                    {
                        violations.Add(
                            $"{relativePath}:{lineNumber}: Forbidden '#pragma warning disable' ({trimmed}). " +
                            "Only '#pragma warning disable OPENAI001' strictly inside 'src/Factory.Agents/Providers/' is allowed.");
                    }
                }

                if (ContainsSuppressMessageAttribute(trimmed))
                {
                    violations.Add(
                        $"{relativePath}:{lineNumber}: Forbidden SuppressMessage attribute ({trimmed}). " +
                        "Fix analyzer findings cleanly instead of suppressing them in src/.");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Analyzer suppression violations found in src/:" + Environment.NewLine + string.Join(Environment.NewLine, violations));

        var editorConfigPath = Path.Combine(repoRoot, ".editorconfig");
        Assert.True(File.Exists(editorConfigPath), $"Expected .editorconfig at '{editorConfigPath}'.");

        var s3776Severity = ReadEditorConfigSetting(editorConfigPath, "[src/**/*.cs]", "dotnet_diagnostic.S3776.severity");
        Assert.True(
            string.Equals(s3776Severity, "warning", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s3776Severity, "error", StringComparison.OrdinalIgnoreCase),
            $"Expected .editorconfig section '[src/**/*.cs]' to enforce 'dotnet_diagnostic.S3776.severity = warning' (or 'error'), but found '{s3776Severity ?? "(missing)"}'.");
    }

    private static bool TryExtractPragmaWarningDisableTargets(string trimmedLine, out string targets)
    {
        targets = string.Empty;
        if (!trimmedLine.StartsWith('#'))
        {
            return false;
        }

        var withoutHash = trimmedLine[1..].TrimStart();
        var tokens = withoutHash.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 3
            || !string.Equals(tokens[0], "pragma", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(tokens[1], "warning", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(tokens[2], "disable", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var disableIndex = withoutHash.IndexOf("disable", StringComparison.OrdinalIgnoreCase);
        var remainder = withoutHash[(disableIndex + "disable".Length)..];

        var lineCommentIndex = remainder.IndexOf("//", StringComparison.Ordinal);
        if (lineCommentIndex >= 0)
        {
            remainder = remainder[..lineCommentIndex];
        }

        var blockCommentIndex = remainder.IndexOf("/*", StringComparison.Ordinal);
        if (blockCommentIndex >= 0)
        {
            remainder = remainder[..blockCommentIndex];
        }

        targets = remainder.Trim();
        return true;
    }

    private static bool ContainsSuppressMessageAttribute(string trimmedLine)
    {
        if (trimmedLine.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        return trimmedLine.Contains("[SuppressMessage", StringComparison.Ordinal)
            || trimmedLine.Contains("[System.Diagnostics.CodeAnalysis.SuppressMessage", StringComparison.Ordinal)
            || (trimmedLine.Contains('[')
                && trimmedLine.Contains("SuppressMessage", StringComparison.Ordinal)
                && trimmedLine.Contains('('));
    }

    private static string? ReadEditorConfigSetting(string editorConfigPath, string sectionHeader, string key)
    {
        string? currentSection = null;
        string? effectiveValue = null;

        foreach (var rawLine in File.ReadAllLines(editorConfigPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                currentSection = line;
                continue;
            }

            if (!string.Equals(currentSection, sectionHeader, StringComparison.Ordinal))
            {
                continue;
            }

            var equalsIndex = line.IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            var settingKey = line[..equalsIndex].Trim();
            if (string.Equals(settingKey, key, StringComparison.OrdinalIgnoreCase))
            {
                effectiveValue = line[(equalsIndex + 1)..].Trim();
            }
        }

        return effectiveValue;
    }
}
