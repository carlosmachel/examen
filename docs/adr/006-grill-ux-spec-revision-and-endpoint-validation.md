# ADR-006: Dogfooding Fixes — `revise-spec`, Workspace-Grounded `NativeGrillAgent`, CLI Progress and Endpoint Fail-Fast

- **Status:** Accepted
- **Date:** 2026-12-04
- **Related:** ADR-001 (Flow with 2 Human Gates), ADR-004 (`Factory.Cli` & Control Plane vs Data Plane), ADR-005 (`IGrillAgent` & `factory grill`)

## Context

In the first real *dogfooding* of the `factory grill` command over the `Repo2Mermaid` guinea-pig repository (Milestone 3), five concrete UX, reliability and architectural-adherence defects showed up in local production:

1. **Incomplete loop at Human Checkpoint 1 (HITL 1):** `WorkItemContext` already had `RequestSpecRevision(...)` (`AwaitingSpecApproval -> Draft`), but `Factory.Cli` did not expose a `revise-spec` command to revise `spec.md`/`adr.md` based on human feedback and atomically resubmit to HITL 1.
2. **Context hallucination in the `NativeGrillAgent`:** the agent could ask questions or generate a Spec/ADR without first inspecting the workspace (e.g. confusing an XML `.slnx` with a legacy text `.sln`).
3. **Poor ergonomics in the terminal interview:** the agent combined multiple sub-questions in a single round and answered in English even when the human's idea/feedback was in Portuguese.
4. **Absolute silence during LLM calls:** waits of several seconds in `grill`, `revise-spec` and `run` gave no sign of life in the terminal.
5. **Late failure on a malformed Azure endpoint:** configuring `AZURE_OPENAI_ENDPOINT` with API paths (`/openai/v1`, `/openai/deployments/...`, `/api/projects/...`) passed URI validation and only failed later with a barely actionable HTTP 404 error.

## Decision

### 1. `factory revise-spec` Command (Closing the HITL 1 Loop)
- Extend `GrillSessionRequest` in `Factory.Core` in a 100% backward-compatible way with 3 optional fields: `ExistingSpecMarkdown`, `ExistingAdrMarkdown` and `RevisionFeedback`.
- Expose `revise-spec --workspace <dir> --state-dir <dir> --id <id> --feedback <msg> [--max-rounds <n>] [--actor <name>] [--max-iterations <n>] [--timeout-seconds <n>] [--stub]` in `Factory.Cli`:
  - Validates Control Plane vs Data Plane (`ControlDataPlaneGuard`), existence of the workspace, existence of the `WorkItem` in the `AwaitingSpecApproval` state and existence of the `SpecPath`/`AdrPath` files validated by `SafePathGuard`.
  - Shares the same interactive loop as `grill` (`/done`, `/cancel`, deterministic `ForceFinalize` guard, injectable `stdin`/`stdout`/`stderr`).
  - **Atomicity:** only when `finalDraft` converges successfully does it run `RequestSpecRevision` (`AwaitingSpecApproval -> Draft`), write the updated documents via atomic writing (temporary file + `File.Move`), run `SubmitForSpecApproval` (`Draft -> AwaitingSpecApproval`) and save to the `JsonFileWorkItemStore`. On `/cancel`, timeout or failure, no file or state is changed.

### 2. Workspace-Grounded `NativeGrillAgent`, 1 Atomic Question and Same Language
- Update the `NativeGrillAgent`'s `DefaultSystemInstructions` and `BuildPrompt` to require:
  1. **Mandatory read-only inspection** (`list_files` + `read_file` of structural files such as `.slnx`, `.sln`, `.csproj`, `package.json`, `README.md`) before asking or drafting a Spec/ADR — forbidding assuming a stack or format without actually reading.
  2. **Same language as the user** (`InitialIdea` / `RevisionFeedback`) in questions, `spec_markdown`, `adr_markdown` and `summary`.
  3. **Exactly 1 short, atomic question per round** when `status == "needs_more_info"`, with short options and a recommendation when applicable.
  4. In revision mode, inject `ExistingSpecMarkdown`, `ExistingAdrMarkdown` and `RevisionFeedback`, preserving valid decisions and fully resolving the human feedback.
- Raise the `--max-rounds` default in `grill` and `revise-spec` from `5` to `8` to accommodate 1 short question per round.

### 3. Progress Indicator on `stderr` (`CliProgressIndicator`)
- Introduce `CliProgressIndicator` in `Factory.Cli` based on `PeriodicTimer`, writing periodic updates exclusively to `stderr` (e.g. `[progress] Waiting for model... (3s)`) during LLM calls in `grill`, `revise-spec` and `run`, with a clean stop via `IAsyncDisposable`.
- Keep the interval configurable/injectable in `FactoryCliApp` (default `3s`) and do not pollute `stdout` or offline `--stub` runs.

### 4. Endpoint Fail-Fast in `AzureOpenAiOptions` and `AzureOpenAiChatClientFactory`
- Reject with `InvalidOperationException` (mapped to `CliExitCodes.ConfigurationError`) any `AZURE_OPENAI_ENDPOINT` whose path contains `/openai` (e.g. `/openai/v1`, `/openai/deployments/...`) or `/api/projects`, explicitly instructing to provide only the resource base URL (`https://<resource>.openai.azure.com/` or `https://<resource>.cognitiveservices.azure.com/`).

## Consequences
- **Positive:** The full Checkpoint 1 cycle (`grill` -> `revise-spec` -> `approve-spec`) closes atomically in the CLI; interviews become faster, more natural and grounded in real facts of the repository; network waits give visual feedback without breaking `stdout` automation; endpoint errors fail immediately with an actionable diagnosis.
- **Trade-offs:** One-question-at-a-time interviews may consume more rounds (mitigated by the new default ceiling of `8` rounds and `/done`); the atomic writing of two files (`spec` and `adr`) remains dependent on the local filesystem (mitigated by writing both to temporary files before the final replacement).

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
