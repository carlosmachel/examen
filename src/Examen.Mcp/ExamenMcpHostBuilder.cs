using Examen.Agents.Providers;
using Examen.Core.Ports;
using Examen.Infrastructure.Git;
using Examen.Mcp.Runs;
using Examen.Mcp.Tools;
using Examen.Orchestrator.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Examen.Mcp;

public static class ExamenMcpHostBuilder
{
    public static HostApplicationBuilder CreateStdioHostBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        ConfigureStdioSafeLogging(builder.Logging);
        AddExamenMcpServices(builder.Services).WithStdioServerTransport();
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

    public static IMcpServerBuilder AddExamenMcpServices(
        IServiceCollection services,
        Func<string, string?>? getEnvironmentVariable = null,
        Func<LlmProviderOptions, IChatClient>? chatClientFactory = null,
        IWorkspaceIsolationManager? isolationManager = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var envReader = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var isolation = isolationManager ?? new GitWorktreeManager();
        var hitlOptions = ExamenMcpHitlOptions.FromEnvironment(envReader);

        services.AddSingleton(hitlOptions);
        services.AddSingleton(isolation);
        services.AddSingleton(new ExamenWorkItemApplicationService(isolation));
        var runService = new ExamenRunApplicationService(envReader, chatClientFactory, isolation);
        services.AddSingleton(runService);
        // ADR-018: one manager per server process, shared by examen_run and examen_run_start/status/cancel; as a
        // hosted service it cancels active runs on shutdown and waits a bounded grace period for them.
        services.AddSingleton(_ => new McpBackgroundRunManager(runService, new McpBackgroundRunOptions()));
        services.AddHostedService(static provider => provider.GetRequiredService<McpBackgroundRunManager>());
        services.AddSingleton(new ExamenSmokeTestService(envReader));

        var assembly = typeof(ExamenMcpHostBuilder).Assembly;
        return services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new()
                {
                    Name = "Examen",
                    Version = "1.0.0"
                };
            })
            .WithToolsFromAssembly(assembly)
            .WithPromptsFromAssembly(assembly)
            .WithResourcesFromAssembly(assembly);
    }
}
