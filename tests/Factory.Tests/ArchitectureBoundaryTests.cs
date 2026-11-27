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
}
