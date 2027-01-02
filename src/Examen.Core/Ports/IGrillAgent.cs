using Examen.Core.Domain;

namespace Examen.Core.Ports;

public sealed record GrillSessionRequest(
    string WorkItemId,
    string Title,
    string InitialIdea,
    IReadOnlyList<GrillExchange> History,
    int RoundNumber,
    int MaxRounds,
    bool ForceFinalize = false,
    bool IncludeAdr = true,
    string? ExistingSpecMarkdown = null,
    string? ExistingAdrMarkdown = null,
    string? RevisionFeedback = null);

public interface IGrillAgent
{
    Task<GrillTurnResult> RunTurnAsync(
        GrillSessionRequest request,
        CancellationToken cancellationToken = default);
}
