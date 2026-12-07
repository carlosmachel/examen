using System.Globalization;
using System.Text;
using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Agents.Stubs;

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

        if (!request.ForceFinalize && (request.History is null || request.History.Count == 0))
        {
            IReadOnlyList<string> questions = isRevision
                ? [$"Confirm any extra constraints for revising '{request.Title}' based on feedback: '{request.RevisionFeedback!.Trim()}'?"]
                : [$"What are the explicit acceptance criteria and non-goals for '{request.Title}'?"];

            return Task.FromResult(new GrillTurnResult(
                Status: GrillTurnStatus.NeedsMoreInfo,
                Questions: questions,
                Draft: null,
                IterationsUsed: 1,
                TokenUsage: new AgentTokenUsage(InputTokens: 0, OutputTokens: 0, TotalTokens: 0)));
        }

        var answersSection = new StringBuilder();
        if (request.History is { Count: > 0 })
        {
            foreach (var exchange in request.History)
            {
                answersSection.AppendLine(CultureInfo.InvariantCulture, $"- **Round {exchange.RoundNumber}:** {exchange.HumanAnswer}");
            }
        }
        else
        {
            answersSection.AppendLine("- Finalized directly without additional rounds.");
        }

        var revisionSection = isRevision
            ? $"\n\n## Revision Applied\n- **Feedback:** {request.RevisionFeedback!.Trim()}"
            : string.Empty;

        var specMarkdown = $"""
            # Spec: {request.Title} ({request.WorkItemId})

            ## Goal
            {request.InitialIdea.Trim()}

            ## Clarifications & Acceptance Criteria
            {answersSection.ToString().TrimEnd()}{revisionSection}

            ## Verification
            - Must compile cleanly with zero errors.
            - Must pass all deterministic automated tests.
            """;

        var adrMarkdown = $"""
            # ADR: {request.Title} ({request.WorkItemId})

            - **Status:** {(isRevision ? "Revised (HITL 1)" : "Proposed (HITL 1)")}

            ## Context
            {request.InitialIdea.Trim()}

            ## Decisions & Constraints
            {answersSection.ToString().TrimEnd()}{revisionSection}

            ## Consequences
            - Scoped implementation with deterministic build and test verification before HITL 2 acceptance.
            """;

        var summary = isRevision
            ? $"[StubGrillAgent] Revised Spec and ADR for '{request.WorkItemId}' addressing feedback '{request.RevisionFeedback!.Trim()}' after {request.History?.Count ?? 0} round(s)."
            : $"[StubGrillAgent] Consolidated Spec and ADR for '{request.WorkItemId}' after {request.History?.Count ?? 0} round(s).";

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
}
