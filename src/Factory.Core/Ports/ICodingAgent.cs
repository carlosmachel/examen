using Factory.Core.Domain;

namespace Factory.Core.Ports;

public sealed record AgentWorkResult(
    bool Succeeded,
    string Summary,
    string? ErrorMessage = null);

public interface ICodingAgent
{
    Task<AgentWorkResult> ExecuteAsync(WorkItemContext context, CancellationToken cancellationToken = default);
}
