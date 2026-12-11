# ADR-005: `IGrillAgent` & `factory grill` — HITL 1 Entry into the Factory with a Read-Only ACI

- **Status:** Accepted
- **Date:** 2026-12-01
- **Related:** ADR-001 (Flow with 2 Human Gates), ADR-003 (Minimal ACI), ADR-004 (`Factory.Cli` & Control Plane vs Data Plane)

## Context

Up to ADR-004, `SoftwareFactory` implemented Spec approval (`approve-spec`), the autonomous loop (`run`) and acceptance with evidence (`accept`), but assumed that the *Grill* process (a structured interview to eliminate ambiguities before code and produce `spec.md` + `adr.md`) happened outside the application. To close the full ADR-001 cycle inside the factory itself — and to inaugurate `Repo2Mermaid` (Milestone 3) 100% through the front door — we introduce the `IGrillAgent` and the `factory grill` command.

## Decision

### 1. Extreme Least Privilege Principle: `GrillAgent` 100% Read-Only
- The `NativeGrillAgent` (in `Factory.Agents`) receives **exclusively 2 read-only tools** from the ACI (`list_files` and `read_file`), confined to `--workspace` via `IWorkspacePathGuard` and blocking `.git/`, `bin/` and `obj/`.
- It **never** receives `write_file`, `edit_file` or shell — making it physically incapable of changing any file in the repository even in the face of *prompt injection* in inspected files.
- When the interview converges, the agent returns a **structured domain contract** (`GrillDraft`: `SpecMarkdown`, `AdrMarkdown`, `Summary`). It is the **deterministic shell** (`Factory.Cli`) that validates the paths via `SafePathGuard` and writes the artifacts to disk.

### 2. `IGrillAgent` Port in `Factory.Core` and Controlled Multi-Turn Loop
- `Factory.Core` remains free of any dependency on `Microsoft.Agents.AI` or `Microsoft.Extensions.AI`, exposing:
  - `IGrillAgent` (`RunTurnAsync(GrillSessionRequest, CancellationToken)`)
  - `GrillSessionRequest` (`WorkItemId`, `Title`, `InitialIdea`, `History`, `RoundNumber`, `MaxRounds`, `ForceFinalize`)
  - `GrillExchange` (`RoundNumber`, `Questions`, `HumanAnswer`)
  - `GrillTurnResult` (`Status`: `NeedsMoreInfo` | `ReadyToDraft` | `TimedOut` | `Cancelled` | `Failed`, `Questions`, `Draft`, `IterationsUsed`, `TokenUsage`, `ErrorMessage`)
  - `GrillDraft` (`SpecMarkdown`, `AdrMarkdown`, `Summary`)
- Probabilistic containment preserved: `MaximumIterationsPerRequest`, timeout via `CancellationToken`, interview round ceiling (`--max-rounds`, default `5`) and strict validation of the structured payload returned by the model.
- Support for `StubGrillAgent` via `--stub` for offline execution and deterministic tests.

### 3. Interactive `factory grill` Protocol and Artifact Destination
- Subcommand in `Factory.Cli`:
  `grill --workspace <dir> --state-dir <dir> --id <id> --title <title> --idea <text> [--spec <rel>] [--adr <rel>] [--target <stack:relDir[:label]>]... [--max-rounds <n>] [--max-attempts <n>] [--actor <name>] [--force] [--stub]`
- Respects `ControlDataPlaneGuard` (`--state-dir` physically separate from `--workspace`) and rejects a duplicate `--id` (`CliExitCodes.DomainStateError`).
- During the interactive loop (`TextReader stdin` / `TextWriter stdout` injectable for xUnit tests):
  - When `NeedsMoreInfo`: displays the numbered questions and waits for the human's answer.
  - `/cancel`: exits without writing files or creating state in the Control Plane.
  - `/done` (or reaching `MaxRounds`): requests finalization (`ForceFinalize = true`) to consolidate the `GrillDraft`.
- When `ReadyToDraft`:
  - Writes `spec.md` (default `docs/specs/<safe-id>.md`) and `adr.md` (default `docs/adr/<safe-id>.md`) into `--workspace`, validated by `SafePathGuard` (refusing to overwrite existing files without `--force`), so that they are versioned in the target repo and readable by the `NativeLlmCodingAgent`.
  - Persists the `WorkItemContext` in `--state-dir` already submitted in `AwaitingSpecApproval` (**HITL 1**), ready for human review followed by `approve-spec -> run -> accept`.

## Consequences
- **Positive:** Closes the ADR-001 end-to-end cycle inside the CLI itself (`grill -> approve-spec -> run -> accept`), demonstrates in practice 2 agents with distinct privilege surfaces (read-only `GrillAgent` vs read-write `CodingAgent`) and keeps 100% offline testability.
- **Trade-offs:** Adds 1 step of parsing/validating the LLM's structured response in the `NativeGrillAgent` (requiring clear handling of malformed responses) and writes the approved documents into `--workspace` before `approve-spec` (mitigated by explicit `--force` and a clean `/cancel`).

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
