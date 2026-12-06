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
}
