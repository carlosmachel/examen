# Examen Deterministic Workflow Rules

## 1. Finite State Machine (FSM)
```
Draft -> AwaitingSpecApproval (HITL 1)
      -> Implementing -> Verifying (OS Build/Test + Layer-2 Guard) -> Reviewing (Adversarial Read-Only)
      -> AwaitingAcceptance (HITL 2) -> Accepted (Terminal)
```
- **Bounded Autonomy (`MaxAttempts = 3`):** Failed deterministic verification or `Blocking` adversarial review findings retry `Implementing` up to `MaxAttempts`. Reaching the ceiling pauses safely in `EscalatedToHuman`.
- **Terminal States:** `Accepted` and `Rejected`.

## 2. Human-in-the-Loop (HITL) Checkpoints and Decisions
- **HITL Checkpoint 1 (`AwaitingSpecApproval`):** Every work item requires a Spec; an ADR is optional. Human reviews the Spec and any ADR before calling `examen_approve_spec`.
- **HITL Checkpoint 2 (`AwaitingAcceptance`):** Human reviews `examen_status`, `examen_diff`, and optional `examen_smoke_test` results before calling `examen_accept`, `examen_request_changes`, or `examen_reject`.
- **MCP Anti-Bypass Guard (ADR-013):** seven tools need a human decision taken outside the model: `examen_approve_spec`, `examen_accept`, `examen_request_changes`, `examen_resume`, `examen_reopen_spec`, `examen_reject` and `examen_smoke_test` (it runs agent-written code on the host). `examen_request_changes`, `examen_resume` and `examen_reopen_spec` reset the attempt count, so without this guard an autonomous client could loop past `MaxAttempts`.
  - `examen_reopen_spec` moves `Implementing`, `Verifying`, or `Reviewing` to `AwaitingSpecApproval`, revokes Spec approval, and preserves the active worktree unless `discardWorktree: true` is explicitly selected. Discarding deletes the worktree and `examen/<id>` branch but keeps source Spec/ADR files.
  - **Default mode (`EXAMEN_MCP_HITL_MODE` unset or `elicitation`):** before any FSM mutation (or before starting the smoke-test process) the server asks the human directly through an MCP **form elicitation** shown by the client. The form states the work item, the transition (`From -> To`) and its side effect (for the smoke test: executable, arguments, working directory and timeout) and asks for `decision` (`approve` | `deny`) and `actor`. Only `accept` + `approve` + a non-blank `actor` proceeds; decline, cancel, deny, a blank actor, a cancelled request or a transport error change nothing. The audited actor is the one typed in the form (`mcp:<actor>`) and the transition reason records `HITL via elicitation`. The `humanApprovalConfirmed` and `actor` tool arguments are ignored in this mode.
  - **Re-validation:** after an approved answer the server reloads the work item and proceeds only if its state and transition history are still the ones shown in the form; otherwise it fails without mutating.
  - **Clients without form elicitation** (including clients that declare only `url` mode) are refused on all seven tools, even with `humanApprovalConfirmed: true`: use a client with form elicitation support or `Examen.Cli`.
  - **Opt-in `EXAMEN_MCP_HITL_MODE=confirmation-flag`:** falls back to the ADR-012 guard on all seven tools: the call must pass `humanApprovalConfirmed: true` and a non-empty `actor`, and the transition reason records `HITL via confirmation-flag`. This only proves the client asked, not that a human saw anything.
  - The mode is read once when the server starts; an unknown value stops the server.

## 3. Control Plane vs Data Plane & Worktree Isolation (ADR-010)
- `--state-dir` (Control Plane) and `--workspace` (Data Plane) MUST be physically disjoint directories.
- By default, `examen_run` executes in an isolated Git worktree at `<state-dir>/worktrees/<id>` on branch `examen/<id>`, keeping the developer's active branch clean.
- Governance files, analyzer configs, CI workflows, architecture tests, and approved Spec/ADR files are protected by `ProtectedPathPolicy` with two independent layers (ACI preventive guard + Git detective verifier); `examen_run` can extend it via `protectPaths` or disable it only via `allowProtectedPaths`.
- `examen_accept` preserves `examen/<id>` (and merges into the source branch when `merge: true`); `examen_reject` performs zero-residue cleanup of worktree and branch.
- When an ADR is generated, keep it durable and focused on architectural decisions, contracts, boundaries, and trade-offs; do not add brittle source line numbers or private implementation details.

CLI human-decision actions include `approve-spec`, `accept`, `request-changes`, `resume`, `reopen-spec`, and `reject`. CLI + Skill human-confirmation instructions are a behavioral convention, not a technical authorization check; an agent with CLI and state access can bypass them (ADR-019).

## 4. Safe Worktree Smoke Testing (`examen_smoke_test`, ADR-012)
- Allowed ONLY in `AwaitingAcceptance` or `EscalatedToHuman` with an active worktree on disk.
- Zero shell execution (`UseShellExecute = false`, structured `ArgumentList`), `SafePathGuard` worktree confinement, executable allowlist (default: `dotnet`, extensible via `EXAMEN_MCP_ALLOWED_SMOKE_COMMANDS`), 30s default / 120s max timeout with process-tree kill, and 8 KB output cap with full log saved under `<state-dir>/logs`.
