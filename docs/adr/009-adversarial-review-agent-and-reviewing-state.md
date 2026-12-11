# ADR-009: Adversarial Review Agent (`IReviewAgent`) & `WorkItemState.Reviewing`

- **Status:** Accepted
- **Date:** 2026-12-07
- **Related:** None

## Context

During real dogfooding against the `Repo2Mermaid` repository (branch `demo/fake-stub-passed-tests`), the coding model (`gpt-5-mini`) generated a 44-line stub implementation that compiled cleanly and passed the empty template test `UnitTest1.Test1()`. Because the deterministic build and test verifier (`IBuildVerifier`) can only prove compilation and execution of existing tests, the work item reached HITL Checkpoint 2 (`AwaitingAcceptance`) as "green" despite failing to implement the approved Spec and lacking meaningful automated tests.

Deterministic verification is necessary, but it is blind to semantic spec compliance, placeholder/stub shortcuts, and trivial test suites. Relying solely on the coding agent to self-audit inside the same context window also suffers from *self-preference bias* and confirmation bias.

## Decision

### 1. Explicit `WorkItemState.Reviewing` State in the Deterministic FSM
We introduce `WorkItemState.Reviewing` between `Verifying` and `EscalatedToHuman` in `Factory.Core.Domain.WorkItemState`:

```
Implementing -> Verifying -> Reviewing -> AwaitingAcceptance
                     |            |
                     v            v
               Implementing  Implementing (AttemptCount++ up to MaxAttempts -> EscalatedToHuman)
```

- `WorkItemContext.CanRunAutonomousStep` includes `Reviewing`.
- `BeginReview(AcceptanceEvidence pendingEvidence, ...)` validates `Verifying -> Reviewing` and stores the verified `pendingEvidence` while awaiting semantic review.
- `RecordReviewApproved(string? reviewSummary, ...)` validates `Reviewing -> AwaitingAcceptance`, enriches `Evidence.ReviewSummary`, clears `LastFailureReason`, and advances to HITL Checkpoint 2.
- `RecordReviewRejected(string failureReason, ...)` validates `Reviewing`, increments `AttemptCount`, sets `LastFailureReason`, clears `Evidence`, and transitions either back to `Implementing` or to `EscalatedToHuman` when `AttemptCount >= MaxAttempts`.
- Existing `RecordVerificationSuccess(AcceptanceEvidence, ...)` remains valid from `Verifying -> AwaitingAcceptance` for backward compatibility when `WorkflowEngine` runs without an `IReviewAgent` (e.g., `--skip-review` or legacy unit tests).

Keeping `Reviewing` distinct from `Verifying` preserves a clear audit trail separating deterministic OS/compiler/test failures from semantic adversarial review rejections.

### 2. Agnostic `IReviewAgent` Port & Deterministic Severity Gate
In `Factory.Core` (100% pure, zero AI/IO dependencies):
- `ReviewSeverity` (`Warning`, `Blocking`), `ReviewFinding`, `ReviewResult`, `ReviewRequest`, and `IReviewAgent`.
- `ReviewResult.HasBlockingFindings` and `ReviewResult.IsApproved` (`Succeeded && !HasBlockingFindings`) make the pass/fail gate **deterministic in the shell**:
  - `Warning` findings never block acceptance or waste autonomous retry attempts; they are surfaced to the human reviewer in `AcceptanceEvidence.ReviewSummary` at Checkpoint 2.
  - Only `Blocking` findings (or agent/parse failure) reject the work item and feed actionable feedback back into the next `ICodingAgent` attempt via `LastFailureReason` / `PreviousFailureSummary`.

### 3. Least-Privilege `NativeReviewAgent` (Clean Context, Read-Only ACI)
In `Factory.Agents`:
- `NativeReviewAgent` uses **strictly** `WorkspaceAciToolkit.CreateReadOnlyTools()` (`list_files` and `read_file` only — zero write/edit/delete capabilities).
- It runs in a fresh, clean conversation context separate from `ICodingAgent` to mitigate *self-preference bias*.
- It grounds its audit by injecting the real contents of `SpecPath`, `AdrPath`, `docs/CODING-STANDARDS.md` (when present in workspace), `ModifiedFiles`, and `VerificationEvidence.DiffSummary` (bounded by `MaxReadBytes` through `IWorkspacePathGuard`).
- Its adversarial instructions explicitly flag stubs, placeholders, missing Spec requirements, empty/trivial tests, logical bugs, and security/architecture violations as `blocking`, while keeping minor style/naming suggestions as `warning`.
- `StubReviewAgent` supports offline `--stub` dry-runs and deterministic testing.

### 4. Role-Based Multi-Provider Routing (ADR-008) & CLI Opt-Out
In `Factory.Cli`:
- `RunCommandHandler` resolves `LlmProviderOptions.FromEnvironment(FactoryAgentRole.Review, ...)` (`FACTORY_REVIEW_LLM_*`, inheriting defaults from `FACTORY_LLM_*` or legacy vars).
- When `Review` resolves to the exact same provider, model, endpoint, credentials, and API mode as `Coding`, the existing `IChatClient` instance is reused; otherwise a separate `IChatClient` is created and disposed cleanly in `finally`, enabling cross-model / cross-provider adversarial review (e.g., coding with one model and reviewing with a stronger or different vendor model).
- `--skip-review` is supported as an explicit opt-out flag on `factory run`, and `ReviewSummary` is rendered in both `Spectre.Console` ANSI panels and plain-text output for `run` and `status`.

## Consequences

- **Extra LLM call on green verification:** Review runs only *after* deterministic `Verifying` passes, avoiding wasted review tokens on broken builds. Users can still opt out via `--skip-review`.
- **Explicit opt-out (Pit of Success):** `WorkflowEngine` requires an explicit `IReviewAgent? reviewAgent` constructor parameter (no silent `= null` default), forcing every caller to either wire a reviewer or consciously pass `reviewAgent: null` (e.g., `--skip-review` or focused verifier unit tests). `AcceptanceEvidence.ReviewSummary` remains optional to preserve snapshot compatibility.
- **Deterministic resilience:** Malformed/empty review JSON fails closed (`Succeeded = false`, `StopReason = Failed`), triggering a bounded retry or escalation rather than silently approving unverified code.

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
