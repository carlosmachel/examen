using System.Globalization;
using System.Text;
using Examen.Core.Domain;
using Examen.Core.Ports;

namespace Examen.Agents.Stubs;

/// <summary>
/// Deterministic offline grill agent used with --stub and automated CLI tests.
/// </summary>
public sealed class StubGrillAgent : IGrillAgent
{
    public Task<GrillTurnResult> RunTurnAsync(
        GrillSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var isRevision = !string.IsNullOrWhiteSpace(request.RevisionFeedback);

        if (ShouldAskQuestion(request))
        {
            return Task.FromResult(CreateQuestionResult(request, isRevision));
        }

        var answersSection = BuildAnswersSection(request.History);
        var revisionSection = BuildRevisionSection(request.RevisionFeedback);
        var specMarkdown = BuildSpecMarkdown(request, answersSection, revisionSection);
        var adrMarkdown = BuildAdrMarkdown(request, answersSection, revisionSection, isRevision);
        var summary = BuildSummary(request, isRevision);

        var draft = new GrillDraft(
            SpecMarkdown: specMarkdown,
            AdrMarkdown: adrMarkdown,
            Summary: summary);

        return Task.FromResult(new GrillTurnResult(
            Status: GrillTurnStatus.ReadyToDraft,
            Questions: [],
            Draft: draft,
            IterationsUsed: 1,
            TokenUsage: new AgentTokenUsage(InputTokens: 0, OutputTokens: 0, TotalTokens: 0)));
    }

    private static bool ShouldAskQuestion(GrillSessionRequest request) =>
        !request.ForceFinalize && (request.History is null || request.History.Count == 0);

    private static GrillTurnResult CreateQuestionResult(GrillSessionRequest request, bool isRevision)
    {
        var question = isRevision
            ? $"Confirm any extra constraints for revising '{request.Title}' based on feedback: '{request.RevisionFeedback!.Trim()}'?"
            : $"What are the explicit acceptance criteria and non-goals for '{request.Title}'?";

        return new GrillTurnResult(
            Status: GrillTurnStatus.NeedsMoreInfo,
            Questions: [question],
            Draft: null,
            IterationsUsed: 1,
            TokenUsage: new AgentTokenUsage(InputTokens: 0, OutputTokens: 0, TotalTokens: 0));
    }

    private static string BuildAnswersSection(IReadOnlyList<GrillExchange> history)
    {
        var answers = new StringBuilder();
        if (history is { Count: > 0 })
        {
            foreach (var exchange in history)
            {
                answers.AppendLine(CultureInfo.InvariantCulture, $"- **Round {exchange.RoundNumber}:** {exchange.HumanAnswer}");
            }

            return answers.ToString().TrimEnd();
        }

        return "- Finalized directly without additional rounds.";
    }

    private static string BuildRevisionSection(string? revisionFeedback) =>
        string.IsNullOrWhiteSpace(revisionFeedback)
            ? string.Empty
            : $"\n\n## Revision Applied\n- **Feedback:** {revisionFeedback.Trim()}";

    private static string BuildSpecMarkdown(
        GrillSessionRequest request,
        string answersSection,
        string revisionSection) =>
        $"""
            # Spec: {request.Title} ({request.WorkItemId})

            ## Goal
            {request.InitialIdea.Trim()}

            ## Clarifications & Acceptance Criteria
            {answersSection}{revisionSection}

            ## Verification
            - Must compile cleanly with zero errors.
            - Must pass all deterministic automated tests.
            """;

    private static string? BuildAdrMarkdown(
        GrillSessionRequest request,
        string answersSection,
        string revisionSection,
        bool isRevision)
    {
        if (!request.IncludeAdr)
        {
            return null;
        }

        var status = isRevision ? "Revised (HITL 1)" : "Proposed (HITL 1)";
        return $"""
            # ADR: {request.Title} ({request.WorkItemId})

            - **Status:** {status}

            ## Context
            {request.InitialIdea.Trim()}

            ## Decisions & Constraints
            {answersSection}{revisionSection}

            ## Consequences
            - Scoped implementation with deterministic build and test verification before HITL 2 acceptance.
            """;
    }

    private static string BuildSummary(GrillSessionRequest request, bool isRevision)
    {
        var itemSummary = isRevision ? "Revised" : "Consolidated";
        var artifactSummary = request.IncludeAdr ? "Spec and ADR" : "Spec";
        var feedback = isRevision ? $" addressing feedback '{request.RevisionFeedback!.Trim()}'" : string.Empty;
        return $"[StubGrillAgent] {itemSummary} {artifactSummary} for '{request.WorkItemId}'{feedback} after {request.History?.Count ?? 0} round(s).";
    }
}
