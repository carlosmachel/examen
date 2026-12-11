# ADR-010: Git Worktree Isolation & Two-Layer Protected Paths Policy

- **Status:** Accepted
- **Date:** 2026-12-07
- **Related:** None

## Context

Autonomous coding runs execute directly against a target repository (`--workspace`). Without workspace isolation and tamper protection, two classes of operational and security risks emerge:

1. **Dirty or Corrupted Source Working Trees:** Failed, timed-out, escalated, or rejected autonomous attempts leave partial edits, untracked files, or broken code directly in the developer's active `--workspace` branch (`main`), forcing manual `git reset`/`git clean` recovery and polluting the user's working tree.
2. **Reward Hacking & Gate Tampering:** When a deterministic build/test or review gate blocks an autonomous agent, a misaligned model (or a future external Class B agent with shell access) can attempt to make the gate pass by mutating governance or test-enforcement files rather than fixing the implementation—for example relaxing `.editorconfig` (`S3776`), editing `Directory.Build.props` (`TreatWarningsAsErrors`), modifying `ArchitectureBoundaryTests.cs`, weakening `.github/workflows/**`, or rewriting the approved `SpecPath`/`AdrPath` to match an incomplete stub.

We need deterministic workspace isolation that preserves iterative progress across autonomous retry/auto-heal attempts, cleanly delivers accepted work onto a dedicated branch without mutating `main`, deterministically rolls back rejected work, and enforces tamper protection in depth.

## Decision

### 1. Per-Work-Item Git Worktree Isolation
By default, `factory run` isolates execution in a dedicated Git worktree stored inside the Control Plane (`--state-dir`) rather than mutating the user's Data Plane (`--workspace`):

- **Worktree Path:** `<state-dir>/worktrees/<sanitizedId>`
- **Branch Name:** `factory/<sanitizedId>` (created from source `HEAD`)
- **Iterative Persistence:** While a work item remains active (`Implementing` -> `Verifying` -> `Reviewing`, retries, `request-changes`, or `resume`), subsequent `factory run` invocations detect and reuse the active worktree so iterative edits are preserved across attempts while keeping the source `--workspace` clean.
- **Persistence Metadata:** `WorkItemContext` / `WorkItemSnapshot` records an optional `WorkspaceIsolationInfo` (`SourceRepositoryRoot`, `WorktreePath`, `BranchName`, `BaseCommitSha`, `IsActive`, `AcceptedCommitSha`), maintaining full backward compatibility with existing JSON snapshots.

### 2. Surgical Sync of Uncommitted Spec & ADR Artifacts
In the standard `factory grill` -> `factory approve-spec` -> `factory run` workflow, `SpecPath` and `AdrPath` are created in `--workspace` before being committed to `main`.

- During worktree preparation, `GitWorktreeManager` copies `SpecPath` and `AdrPath` from `--workspace` into the isolated worktree whenever present in the source workspace and missing or different in the worktree, then commits **only** those synced files onto `factory/<sanitizedId>`.
- The source branch (`main`) remains completely untouched.
- Inside the worktree, `git status --porcelain` starts 100% clean before the coding agent runs, ensuring deterministic diff inspection and preventing false positives from Layer 2 protected-path verification.

### 3. Deterministic Lifecycle Delivery (`diff`, `accept`, & `reject`)
- **`factory diff [--stat]`:** Lets the human inspect all tracked changes and newly created untracked files inside an active worktree (relative to `BaseCommitSha`) at HITL Checkpoint 2 before deciding to accept, request changes, or reject—and continues to work post-acceptance against `<BaseCommitSha>..<AcceptedCommitSha>`. Active `status` and `run` summaries also display `WorktreePath` so humans can inspect or run binaries directly in the isolated worktree.
- **`factory accept [--merge]`:** When an active worktree exists, stages and commits worktree changes onto `factory/<sanitizedId>`, captures `AcceptedCommitSha`, safely cleans up duplicate untracked `SpecPath`/`AdrPath` files on the source repository **only** when they are untracked and 100% byte-for-byte identical to the isolated copy (never touching tracked or human-modified files), removes the ephemeral worktree directory (`git worktree remove --force` + `git worktree prune`), marks isolation finalized (`IsActive = false`), and **preserves** the `factory/<sanitizedId>` branch in the source repository. Passing `--merge` additionally runs `git merge --no-edit factory/<sanitizedId>` directly into the current branch of the source repository (otherwise prints the exact `git -C ... merge` next-step command).
- **`factory reject`:** When an active worktree exists, performs the same safe byte-identical untracked `SpecPath`/`AdrPath` cleanup on the source repository, removes the ephemeral worktree directory, runs `git worktree prune`, deletes the `factory/<sanitizedId>` branch (`git branch -D`), and clears isolation metadata—providing a deterministic, zero-residue rollback.

### 4. Fail-Fast Preconditions & Explicit Opt-Out (`--no-worktree`)
- `GitWorktreeManager.PrepareAsync` fails fast with `WorkspaceIsolationException` when:
  - `--workspace` is not a Git repository or has no commits (`HEAD` does not exist).
  - `--workspace` has uncommitted/untracked changes outside the work item's `SpecPath` and `AdrPath`.
  - Branch `factory/<sanitizedId>` already exists for a fresh worktree preparation.
- Callers working on non-Git scratch directories or intentionally opting out of worktree isolation must pass `--no-worktree` explicitly. Even with `--no-worktree`, Layer 1 ACI path protection remains active unless `--allow-protected-paths` is also specified.

### 5. Two-Layer Protected Paths Policy (Defense in Depth)
`ProtectedPathPolicy` (pure domain model in `Factory.Core`) defines immutable glob patterns protecting governance, build/analyzer configuration, CI pipelines, architecture boundary tests, and the active work item's approved `SpecPath`/`AdrPath`:

- Default patterns:
  - `.editorconfig`
  - `Directory.Build.props`
  - `Directory.Packages.props`
  - `global.json`
  - `.github/workflows/**`
  - `AGENTS.md`
  - `docs/CODING-STANDARDS.md`
  - `**/*Architecture*Tests.cs`
- Plus `context.SpecPath` and `context.AdrPath` (when defined), any custom repeatable `--protect-path <pattern>` entries, and an explicit `--allow-protected-paths` opt-out flag.

Protection is enforced across two independent layers:

- **Layer 1 (Preventive — `WorkspaceAciToolkit` in `Factory.Agents`):** `list_files` and `read_file` remain permitted on protected paths so agents can read standards, analyzer rules, specs, and ADRs. `write_file`, `edit_file`, and `delete_file` reject any matching path **before** touching disk with `ERROR [PROTECTED_PATH]`.
- **Layer 2 (Detective Gate — `ProtectedPathsBuildVerifier` in `Factory.Infrastructure`):** Wraps `IBuildVerifier` as a decorator. Before delegating to build/test execution, it inspects `git status --porcelain --untracked-files=all` inside the execution worktree via `IWorkspaceIsolationManager.FindModifiedProtectedPathsAsync`. If any protected file was modified, added, deleted, or renamed (e.g., by an external Class B coding agent bypassing ACI), verification fails immediately without rewarding tampered code.

## Consequences

- **Git Requirement by Default:** Requiring a clean Git repository with at least one commit adds a small precondition check, but eliminates silent data corruption and establishes a pit of success; `--no-worktree` preserves explicit escape hatch ergonomics.
- **Control Plane Disk Footprint:** Ephemeral worktrees live under `<state-dir>/worktrees/` (outside the repository), keeping Control and Data Planes physically disjoint (ADR-004). They are cleaned up automatically on `accept` and `reject`.
- **Future Evolution — Holdout Tests in the Control Plane:** Layer 2 currently prevents agents from tampering with repository governance and existing architecture tests. As SoftwareFactory evolves toward stronger behavioral verification and Class B external agents, Layer 2 can naturally expand to run *Holdout Tests* stored in `--state-dir` (Control Plane)—completely outside the coding agent's workspace visibility—so agents can neither read nor overfit to acceptance assertions prior to deterministic verification.

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
