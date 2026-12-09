using Factory.Agents.Providers;
using Factory.Core.Telemetry;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Factory.Cli;

internal static class FactoryTelemetryHost
{
    public const string OtlpEndpointEnvVar = "OTEL_EXPORTER_OTLP_ENDPOINT";
    public const string ServiceNameEnvVar = "OTEL_SERVICE_NAME";
    public const string DefaultServiceName = "SoftwareFactory";

    public static IDisposable StartIfConfigured(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var endpointRaw = getEnvironmentVariable(OtlpEndpointEnvVar)?.Trim();
        if (string.IsNullOrWhiteSpace(endpointRaw))
        {
            return NoOpDisposable.Instance;
        }

        if (!Uri.TryCreate(endpointRaw, UriKind.Absolute, out var endpointUri)
            || (endpointUri.Scheme != Uri.UriSchemeHttp && endpointUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new LlmConfigurationException(
                $"Invalid {OtlpEndpointEnvVar} value '{endpointRaw}'. Expected an absolute http(s) URI.");
        }

        var configuredServiceName = getEnvironmentVariable(ServiceNameEnvVar)?.Trim();
        var serviceName = string.IsNullOrWhiteSpace(configuredServiceName)
            ? DefaultServiceName
            : configuredServiceName;

        var resourceBuilder = ResourceBuilder
            .CreateDefault()
            .AddService(serviceName: serviceName, serviceVersion: "1.0.0");

        TracerProvider? tracerProvider = null;
        MeterProvider? meterProvider = null;

        try
        {
            tracerProvider = Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(resourceBuilder)
                .AddSource(FactoryTelemetry.SourceName)
                .AddOtlpExporter(options => options.Endpoint = endpointUri)
                .Build();

            meterProvider = Sdk.CreateMeterProviderBuilder()
                .SetResourceBuilder(resourceBuilder)
                .AddMeter(FactoryTelemetry.MeterName)
                .AddOtlpExporter(options => options.Endpoint = endpointUri)
                .Build();

            return new TelemetryProviderScope(tracerProvider, meterProvider);
        }
        catch
        {
            meterProvider?.Dispose();
            tracerProvider?.Dispose();
            throw;
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class TelemetryProviderScope(
        TracerProvider? tracerProvider,
        MeterProvider? meterProvider) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            tracerProvider?.ForceFlush();
            meterProvider?.ForceFlush();
            tracerProvider?.Dispose();
            meterProvider?.Dispose();
        }
    }
}
