# ADR-015: Verify on Budget Exhaustion

- **Status:** Accepted
- **Date:** 2026-12-13
- **Related:** ADR-002 (deterministic gate), ADR-003 (coding agent, 1 attempt = 1 editing pass), ADR-009 (adversarial review), ADR-010 (worktree reused across attempts)

## Context

When the coding agent stops without declaring completion, `WorkflowEngine.ExecuteImplementingStepAsync` records a verification failure **without running the verifier**: every non-successful `AgentStopReason` burns one failed attempt. Two of those stop reasons do not mean the work is wrong. They only mean the agent ran out of budget:

- `MaxIterationsReached` (default 12 tool iterations per attempt);
- `TimedOut` (default per-attempt timeout).

The "harness × model" experiment (Mentor repo, `docs/experimentos/harness-x-modelo.md`, Emenda 8) measured the cost of this:

- With `gpt-6-luna` on HEAD, 2 of 3 runs (E-r2, E-r3) were escalated after 3 attempts that **all** stopped at the iteration cap. The deterministic gate never ran, yet the code in the worktree passed the black-box oracle (4/4 cases).
- Even `gpt-6-astra` hit the cap (or the timeout) on its **first attempt in all 3 runs**, so a failed attempt was spent without evidence.

Because the worktree is reused across attempts (ADR-010), the code is not lost. What is lost is the verification, an attempt from the budget, and, in the end, the right outcome: working code is escalated as "failed 3/3". Build and tests cost zero LLM tokens and a few seconds. Skipping them saves almost nothing.

Raising the iteration cap is not the fix. It only moves the cliff, and the same experiment showed that a weaker model given more room spends more tokens without getting better.

## Decision

1. **Budget stops are verified.** When the coding agent returns `AgentStopReason.MaxIterationsReached` or `AgentStopReason.TimedOut`, the engine **must** run the deterministic verification (ADR-002) on the current workspace, exactly as it does after `Completed`. It must not record a failure before verifying.
2. **Same gates, no shortcut.** A verified budget stop follows the normal path: if verification passes, the item goes to `Reviewing` (or to `AwaitingAcceptance` only when review is skipped explicitly, as today). If verification fails, the failure is recorded as a normal verification failure and becomes the feedback for the next attempt.
3. **The feedback names both facts.** When a budget-stopped attempt fails verification, `LastFailureReason` **must** state the stop reason (for example `MaxIterationsReached`) **and** the verification failure summary, so the next attempt knows it was both cut off and broken.
4. **Empty work is never verified.** If a budget-stopped attempt leaves **no modified files** in the work item's accumulated set (nothing written since the work item started implementing), the engine **must** record the failure without running verification, as today. Verifying an untouched scaffold would let a template test (`UnitTest1`) produce a false green.
5. **Other stop reasons are unchanged.** `Cancelled` and `Failed` **must** keep today's behavior (no verification, failure recorded).
6. **The evidence shows the stop.** The `ExecutionHistory` record of the implementing step keeps `Succeeded = false` and the real `StopReason`. The human at Checkpoint 2 can see that the accepted attempt was budget-stopped. `factory status` **must** show it on the attempt's line.
7. No change to `MaxAttempts`, to the iteration cap or the timeout defaults, to `WorkItemState` or to the transition set. `Implementing → Verifying` already exists.

## Consequences

- **Positive:** cheap models that produce working code near the budget limit are no longer escalated without evidence. The decision to retry is based on the build and the tests, not on the agent's bookkeeping. This is free: zero LLM tokens, seconds of CPU.
- **Positive:** a cleaner A/B for the experiment: re-running rung E after this ADR measures only this change.
- **Trade-off:** a budget-stopped attempt may be accepted by the gates while the agent "felt" unfinished (for example, missing tests for an edge case). The adversarial reviewer (ADR-009) and Checkpoint 2 still apply, and rule 6 makes the budget stop visible to the human.
- **Trade-off:** a `TimedOut` stop may leave a file half-written. Verification then fails as a normal build failure, which is the correct outcome.
- **Deferred:** tuning the iteration cap or the timeout per model; continuing the same attempt with a fresh budget ("continuation"); a richer oracle for agent-written tests (mutation testing, see the Mentor's parked list).

## Verification Criteria

1. `dotnet build SoftwareFactory.slnx` with **0 warnings, 0 errors**.
2. `dotnet test SoftwareFactory.slnx --no-build` 100% green, with tests covering:
   - Agent stops with `MaxIterationsReached` after modifying files, and verification passes: the verifier is called once, and the item reaches `Reviewing` (and `AwaitingAcceptance` with review skipped). `FailedAttemptCount` does not increase. (Decision 1, 2)
   - The same for `TimedOut`. (Decision 1)
   - Agent stops with `MaxIterationsReached` after modifying files, and verification fails: `FailedAttemptCount` increases by 1, and `LastFailureReason` contains both `MaxIterationsReached` and the verification failure summary. (Decision 2, 3)
   - Agent stops with `MaxIterationsReached` with **no** accumulated modified files: the verifier is **not** called, and the failure is recorded as today. (Decision 4)
   - Agent stops with `Cancelled` and with `Failed`: the verifier is **not** called, and the behavior is identical to before this ADR. (Decision 5)
   - The implementing `ExecutionHistory` record keeps `Succeeded = false` and the real `StopReason` when the attempt was verified and passed. `factory status` output shows the stop reason for that attempt. (Decision 6)
   - `WorkItemState` and the allowed transition set are unchanged: the existing FSM transition tests pass without edits to their expectations. (Decision 7)
