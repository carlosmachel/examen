# SoftwareFactory Deterministic Workflow Rules

## 1. Finite State Machine (FSM)
```
Draft -> AwaitingSpecApproval (HITL 1)
      -> Implementing -> Verifying (OS Build/Test + Layer-2 Guard) -> Reviewing (Adversarial Read-Only)
      -> AwaitingAcceptance (HITL 2) -> Accepted (Terminal)
```
- **Bounded Autonomy (`MaxAttempts = 3`):** Failed deterministic verification or `Blocking` adversarial review findings retry `Implementing` up to `MaxAttempts`. Reaching the ceiling pauses safely in `EscalatedToHuman`.
- **Terminal States:** `Accepted` and `Rejected`.

## 2. Two Mandatory Human-in-the-Loop (HITL) Checkpoints
- **HITL Checkpoint 1 (`AwaitingSpecApproval`):** Human reviews the Spec and ADR before calling `factory_approve_spec`.
- **HITL Checkpoint 2 (`AwaitingAcceptance`):** Human reviews `factory_status`, `factory_diff`, and optional `factory_smoke_test` results before calling `factory_accept`, `factory_request_changes`, or `factory_reject`.
- **MCP Anti-Bypass Guard:** all five human-decision tools (`factory_approve_spec`, `factory_accept`, `factory_request_changes`, `factory_resume`, `factory_reject`) are marked `Destructive = true` and deterministically require `humanApprovalConfirmed: true` plus a non-empty `actor` (recorded as `mcp:<actor>`) before any FSM mutation. `factory_request_changes` and `factory_resume` reset the attempt count, so without this guard an autonomous client could loop past `MaxAttempts`.

## 3. Control Plane vs Data Plane & Worktree Isolation (ADR-010)
- `--state-dir` (Control Plane) and `--workspace` (Data Plane) MUST be physically disjoint directories.
- By default, `factory_run` executes in an isolated Git worktree at `<state-dir>/worktrees/<id>` on branch `factory/<id>`, keeping the developer's active branch clean.
- Governance files, analyzer configs, CI workflows, architecture tests, and approved Spec/ADR files are protected by `ProtectedPathPolicy` with two independent layers (ACI preventive guard + Git detective verifier); `factory_run` can extend it via `protectPaths` or disable it only via `allowProtectedPaths`.
- `factory_accept` preserves `factory/<id>` (and merges into the source branch when `merge: true`); `factory_reject` performs zero-residue cleanup of worktree and branch.

## 4. Safe Worktree Smoke Testing (`factory_smoke_test`, ADR-012)
- Allowed ONLY in `AwaitingAcceptance` or `EscalatedToHuman` with an active worktree on disk.
- Zero shell execution (`UseShellExecute = false`, structured `ArgumentList`), `SafePathGuard` worktree confinement, executable allowlist (default: `dotnet`, extensible via `FACTORY_MCP_ALLOWED_SMOKE_COMMANDS`), 30s default / 120s max timeout with process-tree kill, and 8 KB output cap with full log saved under `<state-dir>/logs`.
