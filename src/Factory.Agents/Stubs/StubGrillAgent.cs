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

        if (!request.ForceFinalize && (request.History is null || request.History.Count == 0))
        {
            return Task.FromResult(new GrillTurnResult(
                Status: GrillTurnStatus.NeedsMoreInfo,
                Questions:
                [
                    $"What are the explicit acceptance criteria and non-goals for '{request.Title}'?",
                    "Are there any edge cases, performance constraints, or compatibility requirements to capture in the ADR?"
                ],
                Draft: null,
                IterationsUsed: 1,
                TokenUsage: new AgentTokenUsage(InputTokens: 0, OutputTokens: 0, TotalTokens: 0)));
        }

        var answersSection = new StringBuilder();
        if (request.History is { Count: > 0 })
        {
            foreach (var exchange in request.History)
            {
                answersSection.AppendLine($"- **Round {exchange.RoundNumber}:** {exchange.HumanAnswer}");
            }
        }
        else
        {
            answersSection.AppendLine("- Finalized directly without additional rounds.");
        }

        var specMarkdown = $"""
            # Spec: {request.Title} ({request.WorkItemId})

            ## Goal
            {request.InitialIdea.Trim()}

            ## Clarifications & Acceptance Criteria
            {answersSection.ToString().TrimEnd()}

            ## Verification
            - Must compile cleanly with zero errors.
            - Must pass all deterministic automated tests.
            """;

        var adrMarkdown = $"""
            # ADR: {request.Title} ({request.WorkItemId})

            - **Status:** Proposed (HITL 1)

            ## Context
            {request.InitialIdea.Trim()}

            ## Decisions & Constraints
            {answersSection.ToString().TrimEnd()}

            ## Consequences
            - Scoped implementation with deterministic build and test verification before HITL 2 acceptance.
            """;

        var draft = new GrillDraft(
            SpecMarkdown: specMarkdown,
            AdrMarkdown: adrMarkdown,
            Summary: $"[StubGrillAgent] Consolidated Spec and ADR for '{request.WorkItemId}' after {request.History?.Count ?? 0} round(s).");

        return Task.FromResult(new GrillTurnResult(
            Status: GrillTurnStatus.ReadyToDraft,
            Questions: [],
            Draft: draft,
            IterationsUsed: 1,
            TokenUsage: new AgentTokenUsage(InputTokens: 0, OutputTokens: 0, TotalTokens: 0)));
    }
}
