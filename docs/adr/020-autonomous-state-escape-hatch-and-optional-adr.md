# ADR-020: Human Escape Hatch from Autonomous States and Optional ADR Governance

- **Status:** Accepted
- **Date:** 2026-12-30
- **Related:** ADR-001 (Base Flow and Topology), ADR-005 (Interactive Grill Agent), ADR-006 (Spec Revision), ADR-010 (Git Worktree Isolation), ADR-012 (MCP Server), ADR-013 (MCP HITL Elicitation), ADR-017 (Fail-Fast Provider Errors), ADR-018 (Concurrency Safety & Exclusive Lock), ADR-019 (Unified Distribution & CLI-First Setup), Issue #33

## Context

Field validation of Examen `v0.6.0` across real brownfield and greenfield `.NET 10` projects exposed two tightly coupled FSM and HITL-governance friction points:

1. **No human escape hatch from autonomous states:** Once a work item enters `Implementing`—or pauses in `Verifying` or `Reviewing` after a provider configuration error (ADR-017) or caller cancellation (ADR-018)—operators have no way to return the item to HITL Checkpoint 1 (`AwaitingSpecApproval`) or terminate it (`Rejected`). Returning to spec review currently requires exhausting `MaxAttempts` to reach `EscalatedToHuman`. Furthermore, terminal rejection deletes identical untracked Spec/ADR files from the source repository to guarantee zero-residue cleanup (ADR-010); reusing that cleanup blindly when reopening a spec would destroy the very artifacts the human intends to revise.
2. **Mandatory ADR on every work item creates governance theater:** Domain snapshots and downstream components (protected paths, worktree sync, coding/review agents, status rendering) already tolerate an absent `AdrPath`, yet spec submission, HITL 1 approval, work item initialization, and Grill/spec-revision still enforce a non-empty ADR path. Requiring a dedicated ADR for small tactical changes or sibling feature slices sharing an already-decided architecture produces boilerplate artifacts without improving safety or design quality.

## Decision

### 1. Human Escape Hatch from Autonomous States (`reopen-spec` & `reject`)

- **Domain FSM (`Examen.Core`):**
  - Define `CanReopenSpec` (covering `Implementing`, `Verifying`, and `Reviewing`) and `CanReject` (covering `AwaitingSpecApproval`, `Implementing`, `Verifying`, `Reviewing`, `EscalatedToHuman`, and `AwaitingAcceptance`; never `Draft`, `Accepted`, or `Rejected`) on `WorkItemContext` as the single source of truth shared by application services and MCP HITL gates.
  - Add `WorkItemContext.ReopenSpec(string reason, string actor = "human", DateTimeOffset? occurredAtUtc = null)`:
    - It must succeed **only** when `CanReopenSpec` is `true` and `reason` is non-empty; otherwise it must fail without mutating state.
    - It must reset `FailedAttemptCount = 0`, revoke `IsSpecApproved = false`, clear `Evidence = null`, record the trimmed human reason in `LastFailureReason` and `TransitionHistory` (including the previous state), and transition to `AwaitingSpecApproval`.
    - It must **never** mutate `SpecPath`, `AdrPath`, `ExecutionHistory`, or `WorkspaceIsolation`.
  - Extend `WorkItemContext.Reject` to allow all `CanReject` states (including the three autonomous states) while continuing to forbid `Draft`, `Accepted`, and `Rejected`.
- **Concurrency & Safe Worktree Rollback (`Examen.Orchestrator`, `Examen.Infrastructure`):**
  - Both `reopen-spec` and `reject` must acquire the per-work-item exclusive operation lock (`IWorkItemExclusiveLock`, ADR-018) before reading or mutating state, failing fast with a concurrency error if an active `run` or another exclusive operation holds the lock.
  - `reopen-spec` must validate state and reason preconditions **before** executing any Git operation.
  - By default (`discardWorktree: false`), `reopen-spec` must preserve any active isolated worktree (matching `resume --return-to-spec`) so a subsequent `run` reuses it and re-syncs the revised Spec (and optional ADR).
  - With opt-in rollback (`--discard-worktree` / `discardWorktree: true`), `reopen-spec` must remove the active worktree, delete branch `examen/<id>`, clear `WorkspaceIsolation`, persist the updated state even if the caller token is subsequently cancelled, and **never** delete untracked `SpecPath` or `AdrPath` files in the source repository.
  - `reject` from autonomous states retains ADR-010/ADR-018 zero-residue rollback semantics (removing worktree, deleting `examen/<id>`, cleaning identical untracked Spec/ADR copies, and persisting `Rejected` safely after rollback).
- **CLI, MCP HITL Gate & Guides (`Examen.Cli`, `Examen.Mcp`, `Examen.Orchestrator`):**
  - Add CLI command `examen reopen-spec [--workspace <dir>] [--state-dir <dir>] --id <id> --reason <msg> [--discard-worktree] [--actor <name>]` and extend `examen reject` to all `CanReject` states.
  - Add MCP tool `examen_reopen_spec` (`Destructive = true`) accepting `discardWorktree` (default `false`), and extend `examen_reject` to all `CanReject` states.
  - Because `reopen-spec` resets `FailedAttemptCount` and revokes `IsSpecApproved`, `examen_reopen_spec` **must** pass through the ADR-013 human decision gate (expanding the guarded MCP tool set from 6 to **7**), enforcing default fail-closed form `elicitation` (with TOCTOU baseline + version CAS), opt-in `confirmation-flag`, clear side-effect disclosure (including whether the worktree is preserved or deleted while keeping source Spec/ADR files), and transition audit annotation.
  - Update embedded MCP workflow guides and generated CLI Skill/Rules templates to include `reopen-spec` / `examen_reopen_spec` among human-decision actions while preserving ADR-019's disclosure that CLI + Skill confirmation is a behavioral convention.

### 2. Optional `AdrPath` Governance (`string?`)

- **Domain & Initialization (`Examen.Core`, `Examen.Orchestrator`, `Examen.Cli`, `Examen.Mcp`):**
  - `SpecPath` must remain strictly mandatory on every work item; `AdrPath` becomes optional (`string?`), normalized to `null` whenever null or whitespace.
  - `SubmitForSpecApproval` and `ApproveSpec` must succeed when `AdrPath` is `null` (never blocking HITL 1 approval solely for an absent ADR) while continuing to reject missing `SpecPath`.
  - Work item initialization (`examen init` with optional `[--adr <rel>]`, `examen_init` with nullable `adrPath`) must succeed without an ADR and must still enforce workspace path confinement (`SafePathGuard`) whenever an ADR path is provided.
- **Grill, Spec Revision & Agent Grounding (`Examen.Core`, `Examen.Agents`, `Examen.Cli`, `Examen.Mcp`):**
  - `GrillDraft.AdrMarkdown` becomes nullable (`string?`) and `GrillSessionRequest` gains `bool IncludeAdr = true` (preserving default Spec + ADR behavior for backward compatibility).
  - `examen grill` must default to generating Spec + ADR and accept `--no-adr` for Spec-only work items (writing no ADR file). Combining `--no-adr` with `--adr <rel>` must fail fast as a CLI usage error (exit `2`).
  - When `IncludeAdr` is `false`, Grill agents (`NativeGrillAgent`, `StubGrillAgent`) must require only Spec markdown and always return `AdrMarkdown = null`.
  - `examen revise-spec` must follow the work item's existing governance mode: revising only `SpecPath` when `AdrPath` is `null`, and revising both Spec and ADR when `AdrPath` is present.
  - Coding and adversarial review agent instructions/prompts, HITL 1 confirmation text, CLI renderers, and Grill guides/instructions must treat ADR as optional ("Spec, and ADR when present") so agents never flag a missing ADR on a Spec-only work item as a blocking defect. When an ADR is generated, Grill templates and instructions must keep ADRs durable (architectural decisions, contracts, boundaries, and trade-offs—without brittle source line numbers or private implementation details).
- **Compatibility & Security:**
  - Existing persisted work item snapshots (with or without `adrPath`) must load and transition without migration.
  - Protected paths and worktree sync must continue enforcing protection and synchronization on `SpecPath` unconditionally and on `AdrPath` whenever present.

## Consequences

- **Positive:** Eliminates autonomous-state dead-ends safely under per-work-item exclusive locks, including work items paused in `Verifying` or `Reviewing` after provider failures or cancellations.
- **Positive:** Removes boilerplate ADR *governance theater* on tactical changes and sibling feature slices while preserving strict Spec grounding and path-confinement guarantees.
- **Positive:** Keeps full backward compatibility for existing snapshots, `grill`, `init`, `examen_init`, and `revise-spec`.
- **Trade-off:** Expands the ADR-013 HITL-gated MCP surface from 6 to 7 tools (`examen_reopen_spec`).
- **Trade-off:** Preserving active worktrees by default on `reopen-spec` favors continuity over automatic clean slate; operators must opt into `--discard-worktree` / `discardWorktree: true` to drop stale edits.
- **Deferred:** Carrying structured previous blocking findings across review attempts in `ReviewRequest` (anti-"peeling the onion") and configurable review strictness are deferred to a future ADR to keep each ADR small and cohesive.

## Verification Criteria

1. `dotnet build Examen.slnx --no-incremental` succeeds with **0 warnings, 0 errors** (no unauthorized analyzer suppressions, `.editorconfig` unchanged).
2. `dotnet test Examen.slnx --no-build` passes **100%** with deterministic offline tests covering:
   - **Autonomous-state escape hatch (Domain):** `ReopenSpec` succeeds from `Implementing`, `Verifying`, and `Reviewing` (resetting `FailedAttemptCount`, revoking `IsSpecApproved`, clearing `Evidence`, recording reason and previous state, leaving `SpecPath`/`AdrPath`/`ExecutionHistory`/`WorkspaceIsolation` intact), and fails from all other states or with blank `reason`. `Reject` succeeds from `Implementing`, `Verifying`, and `Reviewing` (plus existing HITL states) and fails from `Draft`, `Accepted`, and `Rejected`.
   - **Concurrency & Worktree safety:** `reopen-spec` and `reject` fail fast with `WorkItemConcurrencyException` while `.op.lock` is held; invalid state or blank reason performs zero Git side effects; `reopen-spec` preserves the active worktree by default and re-syncs revised Spec on next `run`; `reopen-spec --discard-worktree` removes worktree and deletes `examen/<id>`, persists safely post-rollback, and **never** deletes untracked source `SpecPath`/`AdrPath` files; `reject` from autonomous states performs full zero-residue rollback.
   - **CLI & MCP HITL surfaces:** `examen reopen-spec` and `examen reject` work end-to-end from autonomous states (including exit `5` on invalid state or active lock, and CLI help updates); `examen_reopen_spec` enforces default fail-closed `elicitation` (refusing unsupported clients, decline/cancel/deny/blank actor, and TOCTOU drift), supports opt-in `confirmation-flag`, audits transition reasons, and supports `discardWorktree`; `examen_reject` works from autonomous states through the same HITL gate; MCP workflow guides and generated CLI skills list `reopen-spec` / `examen_reopen_spec` with ADR-019's behavioral-convention disclosure preserved.
   - **Optional `AdrPath` governance:** `SubmitForSpecApproval` and `ApproveSpec` accept `null`/whitespace `AdrPath` (normalized to `null`) while rejecting missing `SpecPath`; `init` / `examen_init` succeed without ADR and still block path traversal when ADR is supplied; `grill --no-adr` writes only Spec, `grill --no-adr --adr <rel>` exits `2`, default `grill` still writes Spec + ADR, and `NativeGrillAgent`/`StubGrillAgent` honor `IncludeAdr = false`; `revise-spec` updates Spec-only items without requiring an ADR; coding/review prompts, HITL 1 messages, protected paths, worktree sync, CLI/JSON rendering, and legacy snapshot deserialization all handle `AdrPath == null` cleanly; and Grill templates/instructions state that Spec is required while ADR is optional and kept durable without source line numbers.
