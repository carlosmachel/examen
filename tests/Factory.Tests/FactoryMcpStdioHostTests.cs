using Factory.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Factory.Tests;

// Console.SetOut/SetError are process-global, so these tests must never overlap with other tests.
[Collection(ProcessGlobalStateTestGroup.Name)]
public sealed partial class FactoryMcpStdioHostTests
{
    [Fact]
    public void StdioHost_LoggingOptions_RouteEveryLevelToStderr_WithConsoleAsOnlyProvider()
    {
        using var host = FactoryMcpHostBuilder.CreateStdioHostBuilder([]).Build();

        var consoleOptions = host.Services.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>().CurrentValue;
        Assert.Equal(LogLevel.Trace, consoleOptions.LogToStandardErrorThreshold);

        var providers = host.Services.GetServices<ILoggerProvider>().ToArray();
        Assert.NotEmpty(providers);
        Assert.All(providers, static provider => Assert.IsType<ConsoleLoggerProvider>(provider));
    }

    [Fact]
    public void StdioHost_LogsWrittenThroughHostLogger_NeverReachStdout()
    {
        var marker = $"stdio-log-probe-{Guid.NewGuid():N}";
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var capturedOut = new StringWriter();
        using var capturedError = new StringWriter();

        Console.SetOut(TextWriter.Synchronized(capturedOut));
        Console.SetError(TextWriter.Synchronized(capturedError));
        try
        {
            // Disposing the host flushes the console logger's background queue before we inspect the writers.
            using var host = FactoryMcpHostBuilder.CreateStdioHostBuilder([]).Build();
            var logger = host.Services.GetRequiredService<ILogger<FactoryMcpStdioHostTests>>();
            LogProbeInformation(logger, marker);
            LogProbeWarning(logger, marker);
            LogProbeError(logger, marker);
            LogProbeCritical(logger, marker);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }

        var stdout = capturedOut.ToString();
        var stderr = capturedError.ToString();
        Assert.DoesNotContain(marker, stdout, StringComparison.Ordinal);
        Assert.Contains($"information {marker}", stderr, StringComparison.Ordinal);
        Assert.Contains($"warning {marker}", stderr, StringComparison.Ordinal);
        Assert.Contains($"error {marker}", stderr, StringComparison.Ordinal);
        Assert.Contains($"critical {marker}", stderr, StringComparison.Ordinal);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "information {Marker}")]
    private static partial void LogProbeInformation(ILogger logger, string marker);

    [LoggerMessage(Level = LogLevel.Warning, Message = "warning {Marker}")]
    private static partial void LogProbeWarning(ILogger logger, string marker);

    [LoggerMessage(Level = LogLevel.Error, Message = "error {Marker}")]
    private static partial void LogProbeError(ILogger logger, string marker);

    [LoggerMessage(Level = LogLevel.Critical, Message = "critical {Marker}")]
    private static partial void LogProbeCritical(ILogger logger, string marker);
}
