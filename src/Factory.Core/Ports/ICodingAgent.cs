using Factory.Core.Domain;

namespace Factory.Core.Ports;

public sealed record AgentExecutionRequest(
    WorkItemContext Context,
    int AttemptNumber,
    string? PreviousFailureSummary = null);

public interface ICodingAgent
{
    Task<AgentExecutionResult> ExecuteAsync(
        AgentExecutionRequest request,
        CancellationToken cancellationToken = default);
}
