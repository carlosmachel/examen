using Examen.Mcp;
using Microsoft.Extensions.Hosting;

var builder = ExamenMcpHostBuilder.CreateStdioHostBuilder(args);
await builder.Build().RunAsync().ConfigureAwait(false);
