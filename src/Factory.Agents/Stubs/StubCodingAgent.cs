using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Agents.Stubs;

/// <summary>
/// Deterministic stub agent for exercising the workflow before integrating Microsoft.Agents.AI (Início 4).
/// </summary>
public sealed class StubCodingAgent : ICodingAgent
{
    public Task<AgentWorkResult> ExecuteAsync(WorkItemContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var attempt = context.AttemptCount + 1;
        var summary = $"[StubCodingAgent] Applied deterministic change for '{context.Id}' (attempt {attempt}/{context.MaxAttempts}) using spec '{context.SpecPath}'.";

        return Task.FromResult(new AgentWorkResult(Succeeded: true, Summary: summary));
    }
}
