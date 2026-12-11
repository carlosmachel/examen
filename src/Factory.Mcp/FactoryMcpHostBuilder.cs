using Factory.Agents.Providers;
using Factory.Core.Ports;
using Factory.Infrastructure.Git;
using Factory.Mcp.Tools;
using Factory.Orchestrator.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Factory.Mcp;

public static class FactoryMcpHostBuilder
{
    public static HostApplicationBuilder CreateStdioHostBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        ConfigureStdioSafeLogging(builder.Logging);
        AddFactoryMcpServices(builder.Services).WithStdioServerTransport();
        return builder;
    }

    // MCP stdio transport owns stdout exclusively for JSON-RPC frames; any log line on stdout would
    // corrupt the protocol stream, so every level is routed to stderr.
    public static ILoggingBuilder ConfigureStdioSafeLogging(ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);

        logging.ClearProviders();
        logging.AddConsole(static options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        return logging;
    }

    public static IMcpServerBuilder AddFactoryMcpServices(
        IServiceCollection services,
        Func<string, string?>? getEnvironmentVariable = null,
        Func<LlmProviderOptions, IChatClient>? chatClientFactory = null,
        IWorkspaceIsolationManager? isolationManager = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var envReader = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var isolation = isolationManager ?? new GitWorktreeManager();
        var hitlOptions = FactoryMcpHitlOptions.FromEnvironment(envReader);

        services.AddSingleton(hitlOptions);
        services.AddSingleton(isolation);
        services.AddSingleton(new FactoryWorkItemApplicationService(isolation));
        services.AddSingleton(new FactoryRunApplicationService(envReader, chatClientFactory, isolation));
        services.AddSingleton(new FactorySmokeTestService(envReader));

        var assembly = typeof(FactoryMcpHostBuilder).Assembly;
        return services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new()
                {
                    Name = "SoftwareFactory",
                    Version = "1.0.0"
                };
            })
            .WithToolsFromAssembly(assembly)
            .WithPromptsFromAssembly(assembly)
            .WithResourcesFromAssembly(assembly);
    }
}
