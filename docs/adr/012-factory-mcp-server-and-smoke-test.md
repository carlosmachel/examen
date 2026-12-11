# ADR-012: `Factory.Mcp` — Official C# MCP Server (`Tools` + `Prompts` + `Resources`) and Safe In-Worktree `factory_smoke_test`

- **Status:** Accepted
- **Date:** 2026-12-10
- **Related:** ADR-001, ADR-002, ADR-004, ADR-009, ADR-010, ADR-011, ADR-013 (partially supersedes section 4)

## Context

With Milestone 4 complete (`ADR-001`..`ADR-011`), `SoftwareFactory` has a complete deterministic core driven through the CLI (`Factory.Cli`). However, in daily use with AI clients (Antigravity CLI, Claude Code, GitHub Copilot, Cursor, VS Code), two real pain points surfaced during dogfooding (`Repo2Mermaid WI-R2M-02`):

1. **Constant context switching outside the developer's terminal/IDE:** to run `init`, `approve-spec`, `run`, `status`, `diff` and `accept`, the user has to leave the conversation with their agent/IDE and type commands by hand.
2. **Functional validation before acceptance (Checkpoint 2):** before accepting a work item isolated in a `git worktree`, the developer needs to test the generated artifact (for example, running the `Repo2Mermaid --stats` CLI inside the isolated worktree) without contaminating `main` and without opening arbitrary shell execution through prompt injection.

In addition, when operating over MCP, an interactive `stdin`-based `grill` loop would block the `stdio` protocol. MCP solves this natively through its **3 official primitives** (`Tools`, `Prompts` and `Resources`).

## Decision

### 1. Topology & DRY — `src/Factory.Mcp` as the 2nd Composition Root (`1A`)
- Create the executable project `src/Factory.Mcp/Factory.Mcp.csproj` (`net10.0`) using the official **`ModelContextProtocol`** SDK (+ `Microsoft.Extensions.Hosting`) with the `stdio` transport (`WithStdioServerTransport()`).
- **Absolute `stdio` transport rule:** `stdout` belongs 100% to MCP JSON-RPC. All host/diagnostic logging must be routed exclusively to `stderr` (`LogToStandardErrorThreshold = LogLevel.Trace`). No code that can be loaded in the `Factory.Mcp` process (`Factory.Mcp`, `Factory.Orchestrator` — `Engine/` and `Application/` —, `Factory.Infrastructure`, `Factory.Agents`, `Factory.Core`) may write to `stdout` (`Console.Write`, `Console.WriteLine`, `Console.Out`, `Console.OpenStandardOutput`, `Console.SetOut`, including fully-qualified `System.Console.*`). `Factory.Cli` and the walkthrough executable `src/Factory.Orchestrator/Program.cs` are excluded because they never run inside the MCP server.
- Extract shared use cases and application helpers (Control/Data plane validation, worktree preparation, `WorkflowEngine` execution, `status`, `diff`, `accept`, `request-changes`, `resume`, `reject`, `smoke-test`) into a reusable layer with no dependency on `Spectre.Console` or `ModelContextProtocol`, shared between `Factory.Cli` and `Factory.Mcp`.
- **Architectural boundary (`ArchitectureBoundaryTests`):** `ModelContextProtocol` remains strictly forbidden in `Factory.Core`, `Factory.Infrastructure`, `Factory.Agents`, `Factory.Orchestrator` and `Factory.Cli`.
- **Shared application layer vs. pure engine:** the shared application layer lives in `src/Factory.Orchestrator/Application/` (composition/wiring shared between `Factory.Cli` and `Factory.Mcp`; it may reference `Factory.Infrastructure` and `Factory.Agents`), while `src/Factory.Orchestrator/Engine/` (`WorkflowEngine`) stays pure, depending only on `Factory.Core` and the BCL. This separation is enforced by `ArchitectureBoundaryTests` (consistent with ADR-001: `Factory.Orchestrator` = composition point + engine).

### 2. The 3 MCP Primitives Working Together (`2A`)
The `Factory.Mcp` server exposes the protocol's 3 official primitives:

1. **MCP Prompts (`[McpServerPromptType]` / `[McpServerPrompt]`):**
   - `factory_grill_protocol(idea, workspacePath, stateDir, workItemId?)`: gives the MCP client the factory's rigorous protocol (inspect the repository before asking, ask 1 short/atomic question per turn in the user's language, write `docs/specs/<id>.md` and `docs/adr/<id>.md`, call `factory_init` and **stop at Checkpoint 1**).
   - `factory_acceptance_protocol(workItemId, stateDir)`: guides the client through Checkpoint 2 (query `factory_status` and `factory_diff`, offer a controlled in-worktree `factory_smoke_test`, and only call `factory_accept` or `factory_request_changes` after explicit human confirmation).

2. **MCP Resources (`[McpServerResourceType]` / `[McpServerResource]`):**
   - `factory://guides/grill-spec-template`: official Spec and ADR template and Grill readiness criteria.
   - `factory://guides/workflow-rules`: FSM rules, the 2 HITL checkpoints, the 3-attempt ceiling (`MaxAttempts = 3`) and worktree isolation.

3. **MCP Tools (`[McpServerToolType]` / `[McpServerTool]`) — 10 deterministic tools:**
   - `factory_init`: validates plans/paths/targets and registers the work item in `AwaitingSpecApproval` (HITL 1).
   - `factory_approve_spec`: approves the Spec/ADR (`AwaitingSpecApproval -> Implementing`) — HITL 1.
   - `factory_run`: runs the autonomous loop (`Implementing -> Verifying -> Reviewing`) in the isolated worktree, supporting `useStub`, `skipReview`, `noWorktree`, `allowProtectedPaths`, `protectPaths`, `maxIterations`, `timeoutSeconds`, `verifyTimeoutSeconds`.
   - `factory_status`: returns a structured JSON summary (FSM state, worktree, adversarial review summary, transition history and the FinOps `ExecutionHistory` ledger).
   - `factory_diff`: returns the real diff (tracked + untracked) of the active or post-accept worktree, with a `statOnly` option.
   - `factory_smoke_test`: runs a controlled functional validation inside the isolated worktree.
   - `factory_accept`: accepts the work item (HITL 2), with a `merge` option (`--merge`).
   - `factory_request_changes`: returns an item in `AwaitingAcceptance` to `Implementing` with human feedback.
   - `factory_resume`: resumes an item in `EscalatedToHuman` with `guidance` or `returnToSpecApproval`.
   - `factory_reject`: transitions to `Rejected` with zero-residue cleanup of the worktree/branch.

### 3. `factory_smoke_test` Security Boundary (`3A`)
To allow functional test-driving without opening RCE through prompt injection:
- **Required state & worktree:** runs only when the work item is in `AwaitingAcceptance` or `EscalatedToHuman` **and** has an active `WorktreePath` that exists on disk.
- **Zero shell & path confinement:** reuses `ProcessVerificationStepRunner` (`UseShellExecute = false`, `CreateNoWindow = true`, structured `ArgumentList` — never shell command concatenation), with `WorkingDirectory` (and the optional relative subdirectory) validated through `SafePathGuard` strictly inside the isolated worktree.
- **Executable allowlist:** accepts only permitted executables (default: `dotnet`; explicitly extensible through the `FACTORY_MCP_ALLOWED_SMOKE_COMMANDS` environment variable, a comma/semicolon-separated list, validated by base name only, without path separators).
- **Short timeout & context containment:** default timeout `30s` (configurable maximum `120s`) with `Kill(entireProcessTree: true)`; output returned to the MCP client is safely truncated at `8 KB` (with a truncation marker) and the full raw log is saved under `--state-dir` (Control Plane).
- **No secrets in child processes:** LLM-written code runs in child processes (`factory_smoke_test` with `dotnet run`, and `dotnet test` during verification), so `ProcessVerificationStepRunner` — shared by verification and smoke testing — removes secrets from the child `ProcessStartInfo.Environment`: the known provider key variables (`FACTORY_LLM_API_KEY`, `OPENAI_API_KEY`, `AZURE_OPENAI_API_KEY`, from the shared `Factory.Core.Security.SecretEnvironmentPolicy` constants, which the `Factory.Agents` provider options reuse) plus any variable whose name ends with `_API_KEY`, `_TOKEN`, `_SECRET` or `_PASSWORD` (case-insensitive, which also covers role-scoped keys such as `FACTORY_CODING_LLM_API_KEY`). All other variables (`PATH`, `HOME`, `DOTNET_*`, `NUGET_*`, ...) are preserved.

### 4. Anti-Bypass Defense at the HITL Checkpoints (`4A`)
> **Partially superseded by ADR-013:** human confirmation now goes through MCP elicitation by default; the `humanApprovalConfirmed` guard below survives only as the `confirmation-flag` opt-in, on all six tools.

To prevent an MCP client from autonomously running `init -> approve -> run -> accept` without human review:
- Official MCP annotations on the 5 human-decision tools (`factory_approve_spec`, `factory_accept`, `factory_reject`, `factory_request_changes`, `factory_resume`): `Destructive = true` (for terminal actions/critical mutations) and explicit descriptions requiring prior human confirmation.
- **Mandatory deterministic guard:** all 5 human-decision tools (`factory_approve_spec`, `factory_accept`, `factory_reject`, `factory_request_changes`, `factory_resume`) require `humanApprovalConfirmed: true` and a non-empty `actor`; calls with `humanApprovalConfirmed != true` (false or missing) fail deterministically before mutating the FSM. The actor is persisted in the audit trail with the `mcp:` prefix (e.g. `mcp:carlos`). `factory_request_changes` and `factory_resume` reset `AttemptCount`, so without this guard an autonomous client could loop `run -> EscalatedToHuman -> resume -> run` and defeat `MaxAttempts = 3`.

## Consequences

- **Positive:**
  - Full `SoftwareFactory` operation without leaving the terminal/IDE (Antigravity, Claude Code, Copilot, Cursor, VS Code).
  - Grill and Checkpoint 2 protocols versioned inside the server itself through MCP `Prompts` and `Resources`.
  - Real functional test-driving inside the isolated worktree with no risk of shell injection or pollution of `main`.
  - Zero duplication of application logic between CLI and MCP, and clean boundaries verified by tests.
- **Trade-offs:**
  - Adds `ModelContextProtocol` and `Microsoft.Extensions.Hosting` exclusively in `src/Factory.Mcp`.
  - `factory_run` over MCP runs synchronously per call (waiting for the autonomous loop to finish); MCP streaming/progress notifications may evolve in a future ADR if needed.

## Verification Criteria
1. `dotnet build SoftwareFactory.slnx --no-incremental` with **0 warnings** (`SonarAnalyzer.CSharp`, `S3776 <= 15`, zero `#pragma`).
2. `dotnet test SoftwareFactory.slnx --no-build` 100% green with new deterministic offline tests covering:
   - All 10 MCP tools in `--stub` mode.
   - Prompts (`factory_grill_protocol`, `factory_acceptance_protocol`) and Resources (`factory://guides/*`).
   - Deterministic `humanApprovalConfirmed` guard on all 5 human-decision tools (`factory_approve_spec`, `factory_accept`, `factory_reject`, `factory_request_changes`, `factory_resume`): rejects `false`/missing (including over real JSON-RPC) without changing state, `AttemptCount`, evidence or transition history, and records `mcp:<actor>`.
   - `factory_smoke_test` security: rejects outside the allowed states, rejects without a worktree, rejects executables outside the allowlist (including path attempts such as `/bin/sh`), rejects path traversal (`../`), and runs a real allowed command (`dotnet --version`), truncating output and saving the log under `--state-dir`.
   - `ArchitectureBoundaryTests`: forbids `ModelContextProtocol` in `Factory.Core`, `Factory.Infrastructure`, `Factory.Agents`, `Factory.Orchestrator` and `Factory.Cli`.
   - `stdio` host logging to `stderr` only: the real host options (`FactoryMcpHostBuilder.CreateStdioHostBuilder`) route every level to `stderr` (`LogToStandardErrorThreshold = LogLevel.Trace`), and a log written through the host's `ILogger` never reaches `stdout`.
   - No `stdout` writes in code loaded by the MCP process (`ArchitectureBoundaryTests`): source scan of `src/Factory.Mcp`, `src/Factory.Orchestrator` (`Engine/` and `Application/`), `src/Factory.Infrastructure`, `src/Factory.Agents` and `src/Factory.Core` forbids `Console.Write`, `Console.WriteLine`, `Console.Out`, `Console.OpenStandardOutput`, `Console.SetOut` (also fully-qualified `System.Console.*` and `using static System.Console`), excluding `src/Factory.Cli` and `src/Factory.Orchestrator/Program.cs`.
   - `factory_smoke_test` from `EscalatedToHuman` with an active worktree runs a real allowed command, honoring the timeout bounds (default `30s`, maximum `120s`).
   - End-to-end `factory_smoke_test` timeout: a command that outlives the timeout returns `timedOut = true`, kills the process tree (`Kill(entireProcessTree: true)`), truncates output at `8 KB` and still persists the full log under `--state-dir`.
   - Engine purity (`ArchitectureBoundaryTests`): all code in `src/Factory.Orchestrator/Engine/` depends only on `Factory.Core` and the BCL (no `Factory.Infrastructure`, `Factory.Agents`, `Factory.Orchestrator.Application`, `Microsoft.Extensions.AI`, `ModelContextProtocol`, `Spectre.Console` or LLM SDKs).
   - Secret isolation in child processes: a child process started through `ProcessVerificationStepRunner` cannot see fake secrets set in the parent environment (e.g. `FACTORY_LLM_API_KEY`, `SOME_SERVICE_TOKEN`), while non-secret variables (`DOTNET_*`, `NUGET_*`, `PATH`, ...) remain visible.
