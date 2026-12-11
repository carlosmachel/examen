# ADR-007: Dogfooding Hardening — `Resume` Guidance, Responses API, Grounded `CodingAgent` + `delete_file`, Real `DiffSummary` and `Spectre.Console` TUI

- **Status:** Accepted
- **Date:** 2026-12-05
- **Related:** ADR-001 (Base Flow and Topology), ADR-003 (`NativeLlmCodingAgent` & ACI), ADR-004 (`Factory.Cli` Composition Root), ADR-005 (`IGrillAgent`), ADR-006 (Dogfooding Fixes)

## Context

In the real end-to-end *dogfooding* of `SoftwareFactory` generating `Repo2Mermaid` (Milestone 3), four concrete bottlenecks showed up during real runs with frontier models:

1. **Loss of human guidance on `resume`:** `WorkItemContext.ResumeFromEscalation(guidance, returnToSpecApproval: false)` reset `LastFailureReason = null`, preventing `WorkflowEngine` from delivering the human `--guidance` to the `ICodingAgent` in `AgentExecutionRequest.PreviousFailureSummary`.
2. **Incompatibility with Responses-API-only models:** newer models in Azure AI Foundry (e.g. `gpt-6-astra`) reject the legacy Chat Completions API and require the **Responses API (`/openai/v1/responses`)**.
3. **Coding agent without real Spec/ADR context and without a safe deletion tool:** `NativeLlmCodingAgent` received only the `SpecPath`/`AdrPath` paths (possibly generating stubs or placeholders), could not remove obsolete/duplicate files (e.g. an `MSB1011` conflict between multiple `.csproj`/`.sln`) without `delete_file`, and `AcceptanceEvidence.DiffSummary` did not reflect the real files modified by the agent.
4. **Poor readability and opacity in the terminal:** long questions broke without *word-wrap* and LLM waits did not show which tool the agent was running in real time.

## Decision

### 1. Preserving `--guidance` in `WorkItemContext.ResumeFromEscalation`
- When `returnToSpecApproval == false`, `ResumeFromEscalation` writes `LastFailureReason = guidance.Trim()` (aligned with the behavior of `RequestChanges`), ensuring that `WorkflowEngine` injects the `--guidance` into `AgentExecutionRequest.PreviousFailureSummary` on the next attempt.
- When `returnToSpecApproval == true`, `LastFailureReason` remains `null`.

### 2. Responses API Support (`/openai/v1/responses`) in `Factory.Agents/Providers`
- Introduce `AzureOpenAiApiMode` (`ChatCompletions` as the backward-compatible default, and `Responses`) in `AzureOpenAiOptions`, configurable via the optional environment variable `AZURE_OPENAI_API_MODE` (`chat` | `chat-completions` | `responses`), with an actionable error (`CliExitCodes.ConfigurationError`) for invalid values.
- In `AzureOpenAiChatClientFactory`:
  - `ChatCompletions`: keeps `AzureOpenAIClient.GetChatClient(deployment).AsIChatClient()`.
  - `Responses`: creates an `OpenAI.Responses.ResponsesClient` pointing to `<endpoint>/openai/v1/` (supporting `ApiKeyCredential` and `DefaultAzureCredential` via `BearerTokenPolicy` with scope `https://cognitiveservices.azure.com/.default`) and adapts it to `IChatClient` via `.AsIChatClient(deployment)` (isolating `[Experimental("OPENAI001")]` with `#pragma` in the minimal scope to keep 0 warnings).

### 3. Grounded `NativeLlmCodingAgent` + Safe `delete_file` + `IProgress<string>` + Real `DiffSummary`
- **`WorkspaceAciToolkit`:**
  - Adds the 5th tool `delete_file` exclusively in `CreateTools()` (for `ICodingAgent`), protected by `IWorkspacePathGuard` (blocking `.git/`, `bin/`, `obj/`, *path traversal*, *symlink escape* and directories) and recording deleted files in `ModifiedFiles`.
  - Keeps `CreateReadOnlyTools()` (used by `IGrillAgent`) strictly with 2 tools (`list_files`, `read_file`).
  - Accepts an optional `IProgress<string>?` to emit live tool statuses (`Reading ...`, `Editing ...`, `Writing ...`, `Deleting ...`, `Listing ...`).
- **`NativeLlmCodingAgent` and `NativeGrillAgent`:**
  - Accept an optional `IProgress<string>?` and report the start of model turns and tool execution.
  - `NativeLlmCodingAgent.BuildPrompt` safely reads via `IWorkspacePathGuard` (limited by `MaxReadBytes`) and injects the real content of `SpecPath` and `AdrPath` directly into the prompt when present in the workspace.
  - `NativeCodingAgentOptions.DefaultSystemInstructions` reinforces complete implementation of the Spec + real tests (forbidding stubs/placeholders, downgrading `TargetFramework`, or disabling/unrequested creation of solution/project files) and instructs safe use of `delete_file`.
- **`WorkflowEngine`:** accumulates the `ModifiedFiles` reported by the `ICodingAgent` and enriches `AcceptanceEvidence.DiffSummary` with the files actually touched during execution.

### 4. Evolution of ADR-004 — Readable TUI with `Spectre.Console` Strictly in `Factory.Cli`
- **Explicit evolution of ADR-004:** `Spectre.Console` is allowed **exclusively in `Factory.Cli`** as a TUI presentation library.
  - Referencing LLM provider SDKs (`Azure.AI.OpenAI`, `Azure.Identity`, `Microsoft.Extensions.AI.OpenAI`, `OpenAI`) in `Factory.Cli` remains strictly forbidden.
  - The 4 internal projects (`Factory.Core`, `Factory.Infrastructure`, `Factory.Agents`, `Factory.Orchestrator`) remain forbidden from referencing `Spectre.Console` (validated in `ArchitectureBoundaryTests`).
- In a real interactive (non-redirected) console, `Factory.Cli` uses `Spectre.Console` with a same-line *spinner* (`Spinner.Known.Dots`), live status via `IProgress<string>` + elapsed seconds on `stderr`, *word-wrap* respecting the terminal width and readable panels for `grill`, `revise-spec`, `run` and `status`.
- When run with an injected `TextWriter` (xUnit tests) or redirected output, keeps 100% deterministic plain-text output with no ANSI codes leaking into `stdout`.

## Consequences
- **Positive:** Human escalations now effectively guide the agent's resumption; modern models that require the Responses API work via a simple env var change; the coding agent works grounded in the real content of the Spec/ADR with safe cleanup capability (`delete_file`) and real traceability in the `DiffSummary`; the terminal experience becomes clear and professional without sacrificing deterministic testability.
- **Trade-offs:** Adds `Spectre.Console` as a presentation dependency in `Factory.Cli` and increases the size of the `NativeLlmCodingAgent`'s initial prompt with the Spec/ADR content (mitigated by the configurable `MaxReadBytes` ceiling).

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
