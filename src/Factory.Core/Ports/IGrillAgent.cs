using Factory.Core.Domain;

namespace Factory.Core.Ports;

public sealed record GrillSessionRequest(
    string WorkItemId,
    string Title,
    string InitialIdea,
    IReadOnlyList<GrillExchange> History,
    int RoundNumber,
    int MaxRounds,
    bool ForceFinalize = false,
    string? ExistingSpecMarkdown = null,
    string? ExistingAdrMarkdown = null,
    string? RevisionFeedback = null);

public interface IGrillAgent
{
    Task<GrillTurnResult> RunTurnAsync(
        GrillSessionRequest request,
        CancellationToken cancellationToken = default);
}
