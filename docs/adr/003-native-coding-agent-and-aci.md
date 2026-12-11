# ADR-003: First Real Agent (`NativeLlmCodingAgent`), Minimal ACI and Multi-Backend Boundary

- **Status:** Accepted
- **Date:** 2026-11-27
- **Related:** ADR-001 (Base Flow and Topology), ADR-002 (Deterministic Gate via OS & Multi-Stack)

## Context

With the deterministic shell (Milestone 0) and real verification via the OS (`ProcessBuildVerifier`, Milestone 1) complete, we need to replace the `StubCodingAgent` in `Factory.Agents` with the first real LLM-based agent, preserving the *Deterministic Shell, Probabilistic Core* principle and keeping the architecture open to multiple future backends (such as `Microsoft.Agents.AI.GitHub.Copilot`, Claude Code via ACP or external workers).

## Decision

### 1. Rigid Shell (1 Attempt = 1 Editing Pass)
- The `ICodingAgent` acts strictly on code editing in the workspace; it does **not** receive a shell tool nor run `dotnet build`/`dotnet test`.
- Official validation remains under the exclusive control of the `WorkflowEngine` via `IBuildVerifier` (ADR-002), which injects the lean failure summary into the next attempt up to `MaxAttempts = 3`.

### 2. Backend-Agnostic `ICodingAgent` Port (2 Adapter Classes)
- `Factory.Core` remains free of any dependency on `Microsoft.Agents.AI` or `Microsoft.Extensions.AI`.
- The `ICodingAgent` port supports two distinct implementation profiles in `Factory.Agents`, with different security models:
  - **Class A (In-Process):** `NativeLlmCodingAgent` over `IChatClient` + a lean `ChatClientAgent` (`Microsoft.Agents.AI`), protected at the application layer (`SafePathGuard` + restricted tools).
  - **Class B (External / *Batteries-Included* — future):** agents such as the GitHub Copilot SDK (`Microsoft.Agents.AI.GitHub.Copilot`) and Claude Code (ACP), which bring their own ACI and require isolation at the OS/worktree/container layer (Milestone 4/5).
- In Milestone 2 we implement **Class A (`NativeLlmCodingAgent`)**, without adopting `AsHarnessAgent()` to avoid two orchestrators competing with the `WorkflowEngine`.

### 3. Minimal In-Process ACI (4 `AIFunction`, no MCP in this milestone)
- Tools exposed via `AIFunctionFactory.Create(...)` directly in `Factory.Agents`, all validated by `SafePathGuard` and with explicit blocking of `.git/`, `bin/` and `obj/`:
  1. `list_files(relativePath, pattern?)` — listing with an entry ceiling.
  2. `read_file(relativePath, startLine?, endLine?)` — reading with line numbers and an explicit warning on truncation.
  3. `write_file(relativePath, content)` — explicit creation/writing within the size limit.
  4. `edit_file(relativePath, oldText, newText)` — exact block replacement with structured, actionable error messages on absence or ambiguity.
- MCP is reserved for when there is a real process boundary or integration with external tools.

### 4. Internal Containment of the Probabilistic Core
To avoid internal *tool calling* loops within a single FSM attempt:
1. Iteration ceiling per attempt (`MaximumIterationsPerRequest`).
2. Explicit timeout via `CancellationToken`.
3. Size ceiling on file reads/writes.
4. Structured domain return in `Factory.Core` (`AgentExecutionResult` with summary, touched files, stop reason and basic usage/token count).

### 5. Keeping Our Own `WorkflowEngine`
- We keep our own deterministic FSM in `Factory.Orchestrator` for proportional simplicity, readability of the on-disk state and isolation from `--prerelease` APIs.
- `Microsoft.Agents.AI.Workflows` will be re-evaluated in `Factory.Orchestrator` when the flow requires real parallelism (Fan-Out/Fan-In) or long-running distributed checkpointing.

## Consequences
- **Positive:** Deterministic control of cost/retry, full testability of `Factory.Agents` with a fake `IChatClient` before calling a real provider, and an `ICodingAgent` port ready to evolve to external adapters.
- **Trade-offs:** Initial construction of the minimal ACI (4 functions) instead of delegating to a ready-made harness; no multi-agent parallelism in the orchestrator until there is a concrete need.

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
