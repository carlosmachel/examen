using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Agents.Stubs;

/// <summary>
/// Deterministic offline review agent used with --stub and automated tests.
/// Approves by default, or returns an injected fixed <see cref="ReviewResult"/>.
/// </summary>
public sealed class StubReviewAgent : IReviewAgent
{
    private readonly ReviewResult? _fixedResult;

    public StubReviewAgent(ReviewResult? fixedResult = null)
    {
        _fixedResult = fixedResult;
    }

    public Task<ReviewResult> ReviewAsync(
        ReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Context);
        cancellationToken.ThrowIfCancellationRequested();

        if (_fixedResult is not null)
        {
            return Task.FromResult(_fixedResult);
        }

        var result = new ReviewResult(
            Succeeded: true,
            Summary: $"[StubReviewAgent] Approved attempt {request.AttemptNumber} for '{request.Context.Id}' against Spec/ADR.",
            Findings: [],
            StopReason: AgentStopReason.Completed,
            ErrorMessage: null,
            TokenUsage: new AgentTokenUsage(InputTokens: 0, OutputTokens: 0, TotalTokens: 0));

        return Task.FromResult(result);
    }
}
