using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Orchestrator.Simulation;

/// <summary>
/// Deterministic scripted verifier used in Início 2 before ProcessBuildVerifier (Início 3).
/// </summary>
public sealed class SimulatedBuildVerifier : IBuildVerifier
{
    private readonly Queue<VerificationResult> _scriptedResults;

    public SimulatedBuildVerifier(IEnumerable<VerificationResult> scriptedResults)
    {
        _scriptedResults = new Queue<VerificationResult>(scriptedResults);
    }

    public Task<VerificationResult> VerifyAsync(WorkItemContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (_scriptedResults.Count > 0)
        {
            return Task.FromResult(_scriptedResults.Dequeue());
        }

        var evidence = new AcceptanceEvidence(
            BuildSucceeded: true,
            TestsSucceeded: true,
            DiffSummary: $"1 file changed for {context.Id} (simulated)",
            ExecutionOutput: $"[{context.Id}] CLI executed cleanly with exit code 0 (simulated)",
            CollectedAtUtc: DateTimeOffset.UtcNow);

        return Task.FromResult(VerificationResult.Success(evidence));
    }
}
