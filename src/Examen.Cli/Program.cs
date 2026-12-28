using Examen.Cli;
using Examen.Mcp;
using Microsoft.Extensions.Hosting;

if (args.Length > 0 && string.Equals(args[0], "mcp", StringComparison.OrdinalIgnoreCase))
{
    using var host = ExamenMcpHostBuilder.CreateStdioHostBuilder(args[1..]).Build();
    await host.RunAsync().ConfigureAwait(false);
    return 0;
}

var app = new ExamenCliApp();
return await app.RunAsync(args, Console.Out, Console.Error, Console.In).ConfigureAwait(false);
