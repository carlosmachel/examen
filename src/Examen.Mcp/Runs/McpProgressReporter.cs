using Examen.Core.Security;
using ModelContextProtocol;

namespace Examen.Mcp.Runs;

// Bridges the application layer's IProgress<string> to MCP notifications/progress. The SDK-injected target ignores
// reports when the client sent no progressToken, so reporting is always safe.
internal sealed class McpProgressReporter : IProgress<string>
{
    private readonly IProgress<ProgressNotificationValue>? _target;
    private int _sequence;

    public McpProgressReporter(IProgress<ProgressNotificationValue>? target)
    {
        _target = target;
    }

    public void Report(string value)
    {
        if (_target is null || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var sequence = Interlocked.Increment(ref _sequence);
        _target.Report(new ProgressNotificationValue
        {
            Progress = sequence,
            Message = ProviderDiagnosticsSanitizer.RedactSecrets(value.Trim())
        });
    }
}
