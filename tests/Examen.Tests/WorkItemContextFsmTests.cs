using Examen.Core.Domain;

namespace Examen.Tests;

public sealed class WorkItemContextFsmTests
{
    private static readonly DateTimeOffset FixedTime = new(2026, 11, 26, 18, 0, 0, TimeSpan.Zero);

    private static AcceptanceEvidence ValidEvidence() => new(
        BuildSucceeded: true,
        TestsSucceeded: true,
        DiffSummary: "2 files changed, 42 insertions(+)",
        ExecutionOutput: "Repo2Mermaid exited with code 0",
        CollectedAtUtc: FixedTime);

    [Fact]
    public void HappyPath_FollowsTwoHumanGatesAndRecordsAuditHistory()
    {
        var item = WorkItemContext.Create("WI-100", "Generate Mermaid graph");
        Assert.Equal(WorkItemState.Draft, item.State);
        Assert.Equal(3, item.MaxAttempts);

        item.SubmitForSpecApproval("docs/specs/wi-100.md", "docs/adr/001.md", "carlos", FixedTime);
        Assert.Equal(WorkItemState.AwaitingSpecApproval, item.State);
        Assert.True(item.IsWaitingForHuman);

        item.ApproveSpec("carlos", FixedTime.AddMinutes(1));
        Assert.Equal(WorkItemState.Implementing, item.State);
        Assert.True(item.IsSpecApproved);
        Assert.True(item.CanRunAutonomousStep);

        item.BeginVerification("orchestrator", FixedTime.AddMinutes(2));
        Assert.Equal(WorkItemState.Verifying, item.State);

        item.RecordVerificationSuccess(ValidEvidence(), "orchestrator", FixedTime.AddMinutes(3));
        Assert.Equal(WorkItemState.AwaitingAcceptance, item.State);
        Assert.True(item.IsWaitingForHuman);

        item.Accept("carlos", FixedTime.AddMinutes(4));
        Assert.Equal(WorkItemState.Accepted, item.State);
        Assert.True(item.IsTerminal);
        Assert.Equal(5, item.TransitionHistory.Count);
    }

    [Fact]
    public void CannotStartImplementationOrVerification_BeforeHitl1Approval()
    {
        var item = WorkItemContext.Create("WI-101", "Bypass attempt");

        Assert.Throws<InvalidStateTransitionException>(() => item.BeginVerification());

        item.SubmitForSpecApproval("docs/specs/wi-101.md", "docs/adr/001.md");
        Assert.Throws<InvalidStateTransitionException>(() => item.BeginVerification());
    }

    [Fact]
    public void RequestSpecRevision_ReturnsItemToDraft()
    {
        var item = WorkItemContext.Create("WI-102", "Needs more grilling");
        item.SubmitForSpecApproval("docs/specs/wi-102.md", "docs/adr/001.md");

        item.RequestSpecRevision("Missing edge case for empty .slnx", "carlos");

        Assert.Equal(WorkItemState.Draft, item.State);
        Assert.False(item.IsSpecApproved);
        Assert.Equal("Missing edge case for empty .slnx", item.LastFailureReason);
    }

    [Fact]
    public void VerificationFailures_RetryUntilMaxAttempts_ThenEscalateToHuman()
    {
        var item = WorkItemContext.Create("WI-103", "Failing build", maxAttempts: 3);
        item.SubmitForSpecApproval("docs/specs/wi-103.md", "docs/adr/001.md");
        item.ApproveSpec();

        // Attempt 1 fails -> back to Implementing
        item.BeginVerification();
        item.RecordVerificationFailure("Build error CS0103");
        Assert.Equal(WorkItemState.Implementing, item.State);
        Assert.Equal(1, item.FailedAttemptCount);

        // Attempt 2 fails -> back to Implementing
        item.BeginVerification();
        item.RecordVerificationFailure("Test failed: ParserTests");
        Assert.Equal(WorkItemState.Implementing, item.State);
        Assert.Equal(2, item.FailedAttemptCount);

        // Attempt 3 fails -> hits ceiling -> EscalatedToHuman
        item.BeginVerification();
        item.RecordVerificationFailure("Test failed again");
        Assert.Equal(WorkItemState.EscalatedToHuman, item.State);
        Assert.Equal(3, item.FailedAttemptCount);
        Assert.True(item.IsWaitingForHuman);
        Assert.False(item.CanRunAutonomousStep);
    }

    [Fact]
    public void VerificationFailsOnceThenPasses_FailedAttemptCountIsOneAndReachesAwaitingAcceptance()
    {
        var item = WorkItemContext.Create("WI-103B", "Passes on second attempt", maxAttempts: 3);
        item.SubmitForSpecApproval("docs/specs/wi-103b.md", "docs/adr/001.md");
        item.ApproveSpec();

        item.BeginVerification();
        item.RecordVerificationFailure("Build error CS0103");
        Assert.Equal(WorkItemState.Implementing, item.State);
        Assert.Equal(1, item.FailedAttemptCount);

        item.BeginVerification();
        item.RecordVerificationSuccess(ValidEvidence());

        Assert.Equal(WorkItemState.AwaitingAcceptance, item.State);
        Assert.Equal(1, item.FailedAttemptCount);
    }

    [Theory]
    [InlineData(false, true, "diff", "output")]
    [InlineData(true, false, "diff", "output")]
    [InlineData(true, true, "", "output")]
    [InlineData(true, true, "diff", "   ")]
    public void RecordVerificationSuccess_RejectsIncompleteEvidenceForHitl2(
        bool buildOk,
        bool testsOk,
        string diffSummary,
        string executionOutput)
    {
        var item = WorkItemContext.Create("WI-104", "Incomplete evidence");
        item.SubmitForSpecApproval("docs/specs/wi-104.md", "docs/adr/001.md");
        item.ApproveSpec();
        item.BeginVerification();

        var incomplete = new AcceptanceEvidence(buildOk, testsOk, diffSummary, executionOutput, FixedTime);

        Assert.False(incomplete.IsSufficientForAcceptance);
        Assert.Throws<InvalidStateTransitionException>(() => item.RecordVerificationSuccess(incomplete));
        Assert.Equal(WorkItemState.Verifying, item.State);
    }

    [Fact]
    public void ResumeFromEscalation_ResetsFailedAttemptCountAndReturnsToRequestedState()
    {
        var item = WorkItemContext.Create("WI-105", "Escalation resume", maxAttempts: 1);
        item.SubmitForSpecApproval("docs/specs/wi-105.md", "docs/adr/001.md");
        item.ApproveSpec();
        item.BeginVerification();
        item.RecordVerificationFailure("First attempt failed");
        Assert.Equal(WorkItemState.EscalatedToHuman, item.State);

        item.ResumeFromEscalation("Use invariant culture when parsing XML.", returnToSpecApproval: false);
        Assert.Equal(WorkItemState.Implementing, item.State);
        Assert.Equal(0, item.FailedAttemptCount);
        Assert.Equal("Use invariant culture when parsing XML.", item.LastFailureReason);

        // Escalate again and return to HITL 1
        item.BeginVerification();
        item.RecordVerificationFailure("Spec ambiguity found");
        item.ResumeFromEscalation("Clarify output format in spec.", returnToSpecApproval: true);
        Assert.Equal(WorkItemState.AwaitingSpecApproval, item.State);
        Assert.False(item.IsSpecApproved);
        Assert.Null(item.LastFailureReason);
    }

    [Fact]
    public void RequestChangesAtHitl2_ClearsEvidenceAndReturnsToImplementing()
    {
        var item = WorkItemContext.Create("WI-106", "Hitl 2 rework");
        item.SubmitForSpecApproval("docs/specs/wi-106.md", "docs/adr/001.md");
        item.ApproveSpec();
        item.BeginVerification();
        item.RecordVerificationSuccess(ValidEvidence());

        item.RequestChanges("Include legend in Mermaid output.");

        Assert.Equal(WorkItemState.Implementing, item.State);
        Assert.Null(item.Evidence);
        Assert.Equal(0, item.FailedAttemptCount);
        Assert.Equal("Include legend in Mermaid output.", item.LastFailureReason);
    }

    [Theory]
    [InlineData(WorkItemState.Implementing)]
    [InlineData(WorkItemState.Verifying)]
    [InlineData(WorkItemState.Reviewing)]
    public void ReopenSpec_ResetsHITL1StateAndPreservesArtifactsAndExecutionContext(WorkItemState state)
    {
        var item = WorkItemContext.Create("WI-REOPEN", "Reopen spec", maxAttempts: 3);
        item.SubmitForSpecApproval(" docs/spec.md ", "  ", occurredAtUtc: FixedTime);
        item.ApproveSpec(occurredAtUtc: FixedTime.AddMinutes(1));
        item.RecordExecutionTelemetry(new ExecutionTelemetryRecord(
            ExecutionStage.Implementing,
            0,
            FixedTime,
            10,
            true));
        var isolation = new WorkspaceIsolationInfo("/repo", "/state/worktrees/WI-REOPEN", "examen/WI-REOPEN", "base", IsActive: true);
        item.AttachWorkspaceIsolation(isolation);
        item.BeginVerification(occurredAtUtc: FixedTime.AddMinutes(2));
        item.RecordVerificationFailure("first failure", occurredAtUtc: FixedTime.AddMinutes(3));
        if (state != WorkItemState.Implementing)
        {
            item.BeginVerification(occurredAtUtc: FixedTime.AddMinutes(4));
        }

        if (state == WorkItemState.Reviewing)
        {
            item.BeginReview(ValidEvidence(), occurredAtUtc: FixedTime.AddMinutes(5));
        }

        var priorHistoryCount = item.TransitionHistory.Count;
        var priorExecutionHistory = item.ExecutionHistory.ToArray();

        item.ReopenSpec("  Revisit acceptance criteria  ", "  human  ", FixedTime.AddMinutes(6));

        Assert.Equal(WorkItemState.AwaitingSpecApproval, item.State);
        Assert.Equal(0, item.FailedAttemptCount);
        Assert.False(item.IsSpecApproved);
        Assert.Null(item.Evidence);
        Assert.Equal("Revisit acceptance criteria", item.LastFailureReason);
        Assert.Equal("docs/spec.md", item.SpecPath);
        Assert.Null(item.AdrPath);
        Assert.Equal(isolation, item.WorkspaceIsolation);
        Assert.Equal(priorExecutionHistory, item.ExecutionHistory);
        Assert.False(item.CanReopenSpec);
        Assert.Equal(priorHistoryCount + 1, item.TransitionHistory.Count);
        var transition = item.TransitionHistory[^1];
        Assert.Equal(state, transition.From);
        Assert.Equal(WorkItemState.AwaitingSpecApproval, transition.To);
        Assert.Equal("human", transition.Actor);
        Assert.Contains(state.ToString(), transition.Reason, StringComparison.Ordinal);
        Assert.Contains("Revisit acceptance criteria", transition.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(WorkItemState.Draft)]
    [InlineData(WorkItemState.AwaitingSpecApproval)]
    [InlineData(WorkItemState.EscalatedToHuman)]
    [InlineData(WorkItemState.AwaitingAcceptance)]
    [InlineData(WorkItemState.Accepted)]
    [InlineData(WorkItemState.Rejected)]
    public void ReopenSpec_RejectsStatesOutsideAutonomousExecution(WorkItemState state)
    {
        var item = WorkItemContext.FromSnapshot(
            WorkItemContext.Create("WI-REOPEN-INVALID", "Invalid reopen").ToSnapshot() with { State = state });

        Assert.False(item.CanReopenSpec);
        Assert.Throws<InvalidStateTransitionException>(() => item.ReopenSpec("try again"));
        Assert.Equal(state, item.State);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ReopenSpec_RejectsBlankReasonWithoutMutation(string? reason)
    {
        var item = WorkItemContext.Create("WI-REOPEN-BLANK", "Blank reopen");
        item.SubmitForSpecApproval("docs/spec.md");
        item.ApproveSpec();

        Assert.Throws<ArgumentException>(() => item.ReopenSpec(reason!));
        Assert.Equal(WorkItemState.Implementing, item.State);
        Assert.True(item.IsSpecApproved);
        Assert.Null(item.LastFailureReason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void SubmitAndApproveSpec_AcceptsMissingAdrButStillRequiresSpec(string? adrPath)
    {
        var item = WorkItemContext.Create("WI-SPEC-ONLY", "Spec only");
        item.SubmitForSpecApproval(" docs/spec.md ", adrPath);

        Assert.Equal("docs/spec.md", item.SpecPath);
        Assert.Null(item.AdrPath);
        Assert.Contains("Spec", item.TransitionHistory[^1].Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("ADR ('", item.TransitionHistory[^1].Reason, StringComparison.Ordinal);

        item.ApproveSpec();
        Assert.Equal(WorkItemState.Implementing, item.State);
        Assert.Contains("approved Spec;", item.TransitionHistory[^1].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ApproveSpec_StillRejectsMissingSpecPath()
    {
        var item = WorkItemContext.FromSnapshot(
            WorkItemContext.Create("WI-NO-SPEC", "Missing spec").ToSnapshot() with
            {
                State = WorkItemState.AwaitingSpecApproval,
                IsSpecApproved = false,
                SpecPath = null
            });

        Assert.Throws<InvalidStateTransitionException>(() => item.ApproveSpec());
        Assert.Equal(WorkItemState.AwaitingSpecApproval, item.State);
    }

    [Fact]
    public void Reject_IsAllowedAtEveryCanRejectStateAndForbiddenAtTerminalOrDraftStates()
    {
        WorkItemState[] rejectable =
        [
            WorkItemState.AwaitingSpecApproval,
            WorkItemState.Implementing,
            WorkItemState.Verifying,
            WorkItemState.Reviewing,
            WorkItemState.EscalatedToHuman,
            WorkItemState.AwaitingAcceptance
        ];
        foreach (var state in rejectable)
        {
            var item = CreateInState(state);
            Assert.True(item.CanReject);

            item.Reject("Out of scope for release", "carlos");

            Assert.Equal(WorkItemState.Rejected, item.State);
            Assert.True(item.IsTerminal);
        }

        foreach (var state in new[] { WorkItemState.Draft, WorkItemState.Accepted, WorkItemState.Rejected })
        {
            var item = CreateInState(state);
            Assert.False(item.CanReject);
            Assert.Throws<InvalidStateTransitionException>(() => item.Reject("Cannot reject here"));
            Assert.Equal(state, item.State);
        }
    }

    private static WorkItemContext CreateInState(WorkItemState state) =>
        WorkItemContext.FromSnapshot(
            WorkItemContext.Create("WI-REJECT", "Reject check").ToSnapshot() with { State = state });
}
