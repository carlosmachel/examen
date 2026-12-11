using Factory.Agents.Stubs;
using Factory.Cli;
using Factory.Core.Domain;
using Factory.Infrastructure.Security;
using Factory.Mcp;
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

    // ADR-001/ADR-012: Factory.Orchestrator = composition point (Application/) + pure engine (Engine/).
    // The assembly legitimately references Infrastructure/Agents for Application/, so the Engine
    // boundary can only be enforced at source level: an allowlist of using directives plus a scan
    // for fully-qualified forbidden namespaces.
    [Fact]
    public void OrchestratorEngine_SourceMustDependOnlyOnFactoryCoreAndBcl()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var orchestratorDir = Path.Combine(repoRoot, "src", "Factory.Orchestrator");
        var engineDir = Path.Combine(orchestratorDir, "Engine");
        Assert.True(Directory.Exists(engineDir), $"Expected Factory.Orchestrator/Engine directory at '{engineDir}'.");

        var engineFiles = GetSourceFiles(engineDir);
        Assert.NotEmpty(engineFiles);
        Assert.Contains(engineFiles, static path => path.EndsWith("WorkflowEngine.cs", StringComparison.Ordinal));

        var violations = new List<string>();
        foreach (var file in engineFiles)
        {
            CollectEngineSourceViolations(repoRoot, file, violations);
        }

        // Global usings anywhere in the project (or <Using> items in the csproj) leak into Engine files silently.
        foreach (var file in GetSourceFiles(orchestratorDir))
        {
            CollectGlobalUsingViolations(repoRoot, file, violations);
        }

        CollectProjectUsingItemViolations(Path.Combine(orchestratorDir, "Factory.Orchestrator.csproj"), violations);

        Assert.True(
            violations.Count == 0,
            "Factory.Orchestrator.Engine must depend only on Factory.Core and the BCL:" + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    // ADR-012: under the MCP stdio transport, stdout carries only JSON-RPC frames. Any code that can be
    // loaded in the Factory.Mcp process must therefore never write to stdout. Factory.Cli and the
    // Factory.Orchestrator walkthrough Program.cs are excluded: they never run inside the MCP server.
    [Fact]
    public void McpProcessCode_MustNeverWriteToStdout()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string[] scannedProjects =
        [
            "Factory.Mcp",
            "Factory.Orchestrator",
            "Factory.Infrastructure",
            "Factory.Agents",
            "Factory.Core"
        ];
        var excludedFiles = new HashSet<string>(StringComparer.Ordinal)
        {
            "src/Factory.Orchestrator/Program.cs"
        };

        var violations = new List<string>();
        var scannedFileCount = 0;
        foreach (var project in scannedProjects)
        {
            var projectDir = Path.Combine(repoRoot, "src", project);
            Assert.True(Directory.Exists(projectDir), $"Expected project directory at '{projectDir}'.");

            foreach (var file in GetSourceFiles(projectDir))
            {
                var relativePath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                if (excludedFiles.Contains(relativePath))
                {
                    continue;
                }

                scannedFileCount++;
                CollectStdoutWriteViolations(relativePath, file, violations);
            }
        }

        Assert.True(scannedFileCount > 0, "Expected to scan source files for stdout writes.");
        Assert.True(
            violations.Count == 0,
            "Code loaded in the Factory.Mcp process must never write to stdout (MCP stdio JSON-RPC channel):"
            + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    // ADR-013: elicitation goes only through McpServer.ElicitAsync, so the SDK owns both protocol eras and the
    // MRTR continuation. Factory.Mcp must never build or resume an input-required result by hand.
    [Fact]
    public void FactoryMcp_MustElicitOnlyThroughMcpServerElicitAsync()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var mcpDir = Path.Combine(repoRoot, "src", "Factory.Mcp");
        Assert.True(Directory.Exists(mcpDir), $"Expected project directory at '{mcpDir}'.");
        string[] forbiddenTokens = ["InputRequiredResult", "InputRequiredException", "MrtrContext", "RequestInputAsync"];

        var violations = new List<string>();
        var sourceFiles = GetSourceFiles(mcpDir);
        foreach (var file in sourceFiles)
        {
            var relativePath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            for (var index = 0; index < lines.Length; index++)
            {
                violations.AddRange(forbiddenTokens
                    .Where(token => ContainsNamespaceToken(lines[index], token))
                    .Select(token => $"{relativePath}:{index + 1}: '{token}'"));
            }
        }

        Assert.NotEmpty(sourceFiles);
        Assert.True(
            violations.Count == 0,
            "Factory.Mcp must elicit only through McpServer.ElicitAsync (no hand-written MRTR):"
            + Environment.NewLine + string.Join(Environment.NewLine, violations));
        Assert.Contains(sourceFiles, file => File.ReadAllText(file).Contains(".ElicitAsync(", StringComparison.Ordinal));
    }

    private static readonly System.Text.RegularExpressions.Regex StdoutWritePattern = new(
        @"(?<![\w.])(?:global::)?(?:System\s*\.\s*)?Console\s*\.\s*(?:WriteLine|Write|Out|OpenStandardOutput|SetOut)\b"
        + @"|\busing\s+static\s+(?:global::)?System\s*\.\s*Console\s*;",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static void CollectStdoutWriteViolations(string relativePath, string file, List<string> violations)
    {
        var lines = File.ReadAllLines(file);
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*'))
            {
                continue;
            }

            var match = StdoutWritePattern.Match(trimmed);
            if (match.Success)
            {
                violations.Add($"{relativePath}:{i + 1}: forbidden stdout access '{match.Value}' ({trimmed}).");
            }
        }
    }

    private static readonly string[] ForbiddenEngineNamespaceTokens =
    [
        "Factory.Infrastructure",
        "Factory.Agents",
        "Factory.Orchestrator.Application",
        "Factory.Cli",
        "Factory.Mcp",
        "Microsoft.Extensions.AI",
        "Microsoft.Agents",
        "ModelContextProtocol",
        "Spectre.Console",
        "OpenAI",
        "Azure.AI",
        "Azure.Identity",
        "Anthropic"
    ];

    private static readonly System.Text.RegularExpressions.Regex UsingDirectivePattern = new(
        @"^(?:global\s+)?using\s+(?:static\s+)?(?:@?\w+\s*=\s*)?(?<target>[A-Za-z_@][\w\.]*)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static string[] GetSourceFiles(string directory) =>
        Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .OrderBy(static path => path, StringComparer.Ordinal)
            .ToArray();

    private static void CollectEngineSourceViolations(string repoRoot, string file, List<string> violations)
    {
        var relativePath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
        var lines = File.ReadAllLines(file);
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            if (TryGetUsingDirectiveTarget(trimmed, out var target) && !IsAllowedEngineNamespace(target))
            {
                violations.Add($"{relativePath}:{i + 1}: using directive '{trimmed}' is outside Factory.Core/BCL.");
            }

            foreach (var token in ForbiddenEngineNamespaceTokens.Where(token => ContainsNamespaceToken(trimmed, token)))
            {
                violations.Add($"{relativePath}:{i + 1}: forbidden reference to '{token}' ({trimmed}).");
            }
        }
    }

    private static void CollectGlobalUsingViolations(string repoRoot, string file, List<string> violations)
    {
        var relativePath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
        var lines = File.ReadAllLines(file);
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith("global ", StringComparison.Ordinal)
                && TryGetUsingDirectiveTarget(trimmed, out var target)
                && !IsAllowedEngineNamespace(target))
            {
                violations.Add($"{relativePath}:{i + 1}: global using '{trimmed}' leaks a non-Core namespace into Engine.");
            }
        }
    }

    private static void CollectProjectUsingItemViolations(string csprojPath, List<string> violations)
    {
        Assert.True(File.Exists(csprojPath), $"Expected project file at '{csprojPath}'.");
        var project = System.Xml.Linq.XDocument.Load(csprojPath);
        var usingItems = project.Descendants()
            .Where(static element => element.Name.LocalName == "Using")
            .Select(static element => element.Attribute("Include")?.Value ?? string.Empty);

        foreach (var include in usingItems.Where(static include => !IsAllowedEngineNamespace(include)))
        {
            violations.Add($"Factory.Orchestrator.csproj: <Using Include=\"{include}\" /> leaks a non-Core namespace into Engine.");
        }
    }

    private static bool TryGetUsingDirectiveTarget(string trimmedLine, out string target)
    {
        var match = UsingDirectivePattern.Match(trimmedLine);
        // Requiring ';' right after the name excludes using statements such as 'using var x = ...;' or 'using (...)'.
        if (!match.Success || !trimmedLine[(match.Index + match.Length)..].TrimStart().StartsWith(';'))
        {
            target = string.Empty;
            return false;
        }

        target = match.Groups["target"].Value.TrimStart('@');
        return true;
    }

    private static bool IsAllowedEngineNamespace(string target) =>
        IsNamespaceOrChild(target, "System")
        || IsNamespaceOrChild(target, "Factory.Core")
        || IsNamespaceOrChild(target, "Factory.Orchestrator.Engine");

    private static bool IsNamespaceOrChild(string target, string root) =>
        string.Equals(target, root, StringComparison.Ordinal)
        || target.StartsWith(root + ".", StringComparison.Ordinal);

    private static bool ContainsNamespaceToken(string line, string token)
    {
        var index = line.IndexOf(token, StringComparison.Ordinal);
        while (index >= 0)
        {
            var startsAtBoundary = index == 0 || !IsIdentifierChar(line[index - 1]);
            var end = index + token.Length;
            var endsAtBoundary = end == line.Length || !IsIdentifierChar(line[end]);
            if (startsAtBoundary && endsAtBoundary)
            {
                return true;
            }

            index = line.IndexOf(token, index + 1, StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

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
            Assert.DoesNotContain("Factory.Mcp", refs);
            Assert.DoesNotContain(
                refs,
                name => name.StartsWith("Spectre.Console", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(
                refs,
                name => name.StartsWith("OpenTelemetry", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(
                refs,
                name => name.StartsWith("ModelContextProtocol", StringComparison.OrdinalIgnoreCase));
        }

        var cliRefs = typeof(FactoryCliApp).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain("Factory.Mcp", cliRefs);
        Assert.DoesNotContain(
            cliRefs,
            name => name.StartsWith("ModelContextProtocol", StringComparison.OrdinalIgnoreCase));

        var mcpRefs = typeof(FactoryMcpHostBuilder).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain("Factory.Cli", mcpRefs);
        Assert.DoesNotContain(
            mcpRefs,
            name => name.StartsWith("Spectre.Console", StringComparison.OrdinalIgnoreCase));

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
            Assert.DoesNotContain(
                mcpRefs,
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

    [Fact]
    public void Tests_MustConstructFactoryCliAppOnlyThroughTestCliApp()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var testsDir = Path.Combine(repoRoot, "tests", "Factory.Tests");
        Assert.True(Directory.Exists(testsDir), $"Expected Factory.Tests directory at '{testsDir}'.");

        var helperPath = Path.Combine(testsDir, "TestCliApp.cs");
        Assert.True(File.Exists(helperPath), $"Expected test helper at '{helperPath}'.");

        var offenders = Directory.GetFiles(testsDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                && !string.Equals(path, helperPath, StringComparison.Ordinal))
            .Where(path => FactoryCliAppConstructionDetector.ConstructsFactoryCliAppDirectly(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(repoRoot, path))
            .ToArray();

        Assert.True(
            offenders.Length == 0,
            $"Tests must build FactoryCliApp through TestCliApp.Create (no wall-clock progress ticks). Offenders: {string.Join(", ", offenders)}");
    }

    // Samples are compile-time concatenations so this file's own text never matches the detector.
    [Theory]
    [InlineData("new " + nameof(FactoryCliApp) + "()")]
    [InlineData("new Factory.Cli." + nameof(FactoryCliApp) + "()")]
    [InlineData("new global::Factory.Cli." + nameof(FactoryCliApp) + "(x)")]
    [InlineData(nameof(FactoryCliApp) + " app = new();")]
    [InlineData("Factory.Cli." + nameof(FactoryCliApp) + " app = new (x);")]
    [InlineData("private readonly " + nameof(FactoryCliApp) + " _app = new(getEnvironmentVariable: _ => null);")]
    [InlineData("var app = new " + nameof(FactoryCliApp) + "\n    (getEnvironmentVariable: _ => null);")]
    public void FactoryCliAppConstructionDetector_FlagsDirectConstruction(string source)
    {
        Assert.True(FactoryCliAppConstructionDetector.ConstructsFactoryCliAppDirectly(source));
    }

    [Theory]
    [InlineData("TestCliApp.Create()")]
    [InlineData("var app = TestCliApp.Create(getEnvironmentVariable: _ => null);")]
    [InlineData("new " + nameof(FactoryCliApp) + "Options()")]
    [InlineData("// " + nameof(FactoryCliApp) + " is built via TestCliApp")]
    [InlineData("public static readonly TimeSpan Interval = " + nameof(FactoryCliApp) + ".DefaultProgressInterval;")]
    public void FactoryCliAppConstructionDetector_IgnoresHelperUsageAndLookalikes(string source)
    {
        Assert.False(FactoryCliAppConstructionDetector.ConstructsFactoryCliAppDirectly(source));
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
