using Factory.Mcp;
using Microsoft.Extensions.Hosting;

var builder = FactoryMcpHostBuilder.CreateStdioHostBuilder(args);
await builder.Build().RunAsync().ConfigureAwait(false);
