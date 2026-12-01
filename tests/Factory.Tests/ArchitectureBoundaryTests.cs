using Factory.Agents.Stubs;
using Factory.Core.Domain;
using Factory.Infrastructure.Security;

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
}
