using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Agents.Stubs;

/// <summary>
/// Deterministic stub agent for exercising the workflow without an LLM backend.
/// </summary>
public sealed class StubCodingAgent : ICodingAgent
{
    public Task<AgentExecutionResult> ExecuteAsync(
        AgentExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Context);
        cancellationToken.ThrowIfCancellationRequested();

        var context = request.Context;
        var summary = $"[StubCodingAgent] Applied deterministic change for '{context.Id}' (attempt {request.AttemptNumber}/{context.MaxAttempts}) using spec '{context.SpecPath}'.";

        return Task.FromResult(new AgentExecutionResult(
            Succeeded: true,
            StopReason: AgentStopReason.Completed,
            Summary: summary,
            ModifiedFiles: [],
            IterationsUsed: 1));
    }
}
