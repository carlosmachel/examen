# Examen

[![License](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![CI](https://github.com/carlosmachel/examen/actions/workflows/ci.yml/badge.svg)](https://github.com/carlosmachel/examen/actions/workflows/ci.yml)
[![Tests](https://img.shields.io/badge/xUnit_Tests-650%2F650_passing-brightgreen.svg)](#quickstart-zero-clone-recommended)
[![Warnings](https://img.shields.io/badge/Build_Warnings-0-brightgreen.svg)](#engineering-standards--quality-floor)
[![ADRs](https://img.shields.io/badge/ADRs-18_Accepted_(ADR--001..013,015..019)-informational.svg)](#architecture-decision-records-adrs)

> *Examen is Latin for the pointer of a balance: code only gets in when the scale is level.*
>
> *(formerly **SoftwareFactory**; renamed in [ADR-016](docs/adr/016-rename-product-to-examen.md))*

**Examen** is a clean-room, deterministic **harness for AI coding agents** written in **C# / .NET 10** (`Examen.slnx`), distributed as a **single self-contained `examen` binary** (no `.NET SDK` or repository clone required for users). LLM coding agents work inside a strict **Finite State Machine (FSM)** with **two Human-in-the-Loop (HITL) approval checkpoints**. CLI + Skill instructs the agent to seek human approval rather than technically enforcing it; `examen mcp` uses **MCP form elicitation** through a trusted client host by default (see [integration limitations](#cli--skill-vs-examen-mcp)). Each work item gets **bounded autonomous retries** (`MaxAttempts = 3`) with **verify-on-budget-exhaustion**, deterministic build/test verification, **adversarial read-only code review**, **Git worktree isolation with two-layer protected-path defense**, **multi-provider per-role LLM routing** (Azure OpenAI, OpenAI, Ollama / LM Studio), and **OpenTelemetry + FinOps observability**.

> **18 Accepted ADRs** (`ADR-001` through `ADR-013`, plus `ADR-015` through `ADR-019`; `ADR-014` is reserved for the Discovery Brief) are implemented and verified with **650/650 deterministic offline xUnit tests** and **0 build warnings** (`TreatWarningsAsErrors=true`, `SonarAnalyzer.CSharp`, and `ArchitectureBoundaryTests`).

---

## Core Capabilities

- **Deterministic FSM Orchestration (`Examen.Core` + `Examen.Orchestrator`):** Pure, state-validated workflow (`Draft -> AwaitingSpecApproval -> Implementing -> Verifying -> Reviewing -> AwaitingAcceptance -> Accepted | Rejected`, with safe `EscalatedToHuman` pause after `MaxAttempts = 3`).
- **Interactive Spec Discovery (`IGrillAgent`):** Read-only grounded interview agent (`list_files`, `read_file` only) that drafts your Spec and ADR before any code is written, with iterative `revise-spec` support.
- **Confined Coding Agent (`ICodingAgent`):** In-process `NativeLlmCodingAgent` built on `Microsoft.Extensions.AI` with a minimal 5-tool file ACI (no shell/build/test tools), Spec/ADR grounding, and `IWorkspacePathGuard` confinement (blocks path traversal, symlink escapes, and `.git/`/`bin/`/`obj/`).
- **Deterministic OS Verification (`IBuildVerifier`, ADR-002):** Out-of-process `ProcessBuildVerifier` with process-tree timeout kills and real stdout/stderr evidence. `IBuildVerifier` / `ProcessBuildVerifier` is a stack-agnostic contract designed for multiple stacks; today the **`.NET` adapter (`DotNetVerificationAdapter`) is the one implemented**.
- **Verify on Budget Exhaustion (ADR-015):** When the coding agent stops on `MaxIterationsReached` or `TimedOut` after modifying files, `WorkflowEngine` still runs the deterministic build/test verification and the adversarial review instead of discarding valid work. The budget stop stays visible in the `ExecutionHistory` ledger and in `examen status`.
- **Adversarial Read-Only Review (`IReviewAgent`, ADR-009):** Runs in a clean context after deterministic build/test verification passes, using strictly read-only tools (`list_files`, `read_file`) to catch stubs, missing spec requirements, and trivial tests. Deterministic severity gate: `Warning` findings surface to humans at HITL Checkpoint 2; `Blocking` findings loop back to `Implementing` with actionable feedback.
- **Git Worktree Isolation & 2-Layer `ProtectedPathPolicy` (ADR-010):** By default, `examen run` executes inside an isolated Control-Plane worktree (`<state-dir>/worktrees/<id>` on branch `examen/<id>`), keeping your active `--workspace` branch untouched. Governance, build/analyzer configs, CI workflows, architecture boundary tests, and approved Spec/ADR files are protected across **Layer 1 (preventive ACI guard)** and **Layer 2 (detective `ProtectedPathsBuildVerifier` Git gate)**.
- **`Examen.Mcp` & MCP Form Elicitation (ADR-012, ADR-013, ADR-018, ADR-019):** Official C# MCP Server (`examen mcp`, `stdio`, 13 tools, 2 prompts, 2 resources) packaged inside the unified `examen` binary that drives the whole lifecycle from VS Code, Claude Desktop, Cursor, or any MCP client. Supports background run tools (`examen_run_start`/`status`/`cancel`), `examen_smoke_test` with secret stripping (`SecretEnvironmentPolicy`), and fail-closed human confirmations via MCP form elicitation + TOCTOU revalidation (`HitlAuditedWorkItemStore`).
- **Multi-Provider LLM Registry & Per-Role Routing (ADR-008):** Built-in providers for **Azure OpenAI / Azure AI Foundry** (`azure-openai`, `DefaultAzureCredential` or API key), **OpenAI** (`openai`), and **OpenAI-compatible local/custom endpoints** (`openai-compatible`, e.g., **Ollama** / **LM Studio**), supporting both `chat` and `responses` API modes with strict cross-provider credential isolation across `Grill`, `Coding`, and `Review` roles.
- **OpenTelemetry Observability & FinOps Ledger (ADR-011):** Zero `OpenTelemetry.*` NuGet packages in the 4 core libraries (pure BCL `System.Diagnostics.ActivitySource` and `Meter`), opt-in OTLP export in `Examen.Cli` (ready for **.NET Aspire Dashboard**), immutable per-stage `ExecutionHistory` persisted in WorkItem JSON snapshots, optional per-1M token USD pricing, and a live iteration meter (`turn X/Y | 18.4k tok | 4.2s`).

---

## Clean Architecture & Project Boundaries

`Examen` enforces a strict Clean Architecture split into **6 production projects** (5 library/engine projects + 1 unified single-binary Composition Root: `Examen.Cli` producing `examen`, where `Examen.Mcp` is an isolated library dispatched only by `src/Examen.Cli/Program.cs` on `examen mcp`) plus `tests/Examen.Tests`, automatically verified by `tests/Examen.Tests/ArchitectureBoundaryTests.cs`.

### Actual `.csproj` Dependency Graph — *Dogfooding via `Repo2Mermaid`*

The diagram below matches the `<ProjectReference>` entries in `src/*/*.csproj` and `tests/Examen.Tests/Examen.Tests.csproj` (including the ADR-019 unified host edge `Examen_Cli --> Examen_Mcp`):

```mermaid
flowchart LR
Examen_Agents["Examen.Agents"]
Examen_Cli["Examen.Cli (examen)"]
Examen_Core["Examen.Core"]
Examen_Infrastructure["Examen.Infrastructure"]
Examen_Mcp["Examen.Mcp (Library)"]
Examen_Orchestrator["Examen.Orchestrator"]
Examen_Tests["Examen.Tests"]
Examen_Agents --> Examen_Core
Examen_Cli --> Examen_Agents
Examen_Cli --> Examen_Core
Examen_Cli --> Examen_Infrastructure
Examen_Cli --> Examen_Mcp
Examen_Cli --> Examen_Orchestrator
Examen_Infrastructure --> Examen_Core
Examen_Mcp --> Examen_Agents
Examen_Mcp --> Examen_Core
Examen_Mcp --> Examen_Infrastructure
Examen_Mcp --> Examen_Orchestrator
Examen_Orchestrator --> Examen_Agents
Examen_Orchestrator --> Examen_Core
Examen_Orchestrator --> Examen_Infrastructure
Examen_Tests --> Examen_Agents
Examen_Tests --> Examen_Cli
Examen_Tests --> Examen_Core
Examen_Tests --> Examen_Infrastructure
Examen_Tests --> Examen_Mcp
Examen_Tests --> Examen_Orchestrator
```

### Project Responsibilities

| Project | Role | Enforced Boundaries |
|---|---|---|
| **`Examen.Core`** | Pure domain model, FSM (`WorkItemContext`, `WorkItemState`), `ProtectedPathPolicy`, FinOps `ExecutionHistory`, BCL `ExamenTelemetry` contract, and ports (`IWorkItemStore`, `IGrillAgent`, `ICodingAgent`, `IReviewAgent`, `IBuildVerifier`, `IWorkspacePathGuard`, `IWorkspaceIsolationManager`). | Zero external NuGet packages; zero `System.IO`, `System.Diagnostics.Process`, AI SDKs, or `Spectre.Console`. |
| **`Examen.Infrastructure`** | Atomic JSON persistence (`JsonFileWorkItemStore`), path/symlink security (`SafePathGuard`), OS verification (`ProcessBuildVerifier`, `DotNetVerificationAdapter`), Git worktree lifecycle & greenfield bootstrap (`GitWorktreeManager`, `GitRepositoryBootstrapper`), and Layer-2 tamper gate (`ProtectedPathsBuildVerifier`). | Never references `Examen.Agents`, `Examen.Orchestrator`, `Examen.Cli`/`examen`, AI SDKs, `OpenTelemetry.*`, or `Spectre.Console`. |
| **`Examen.Agents`** | In-process agents (`NativeGrillAgent`, `NativeLlmCodingAgent`, `NativeReviewAgent`), confined ACI (`WorkspaceAciToolkit`), live iteration meter (`AgentInvocationTrackingChatClient`), multi-provider `LlmChatClientRegistry`, `LlmPricingResolver`, and deterministic `--stub` agents. | Never references `Examen.Infrastructure`, `Examen.Orchestrator`, `Examen.Cli`/`examen`, `OpenTelemetry.*`, or `Spectre.Console`. |
| **`Examen.Orchestrator`** | Split in two. `Application/`: use-case services shared by both Composition Roots (`WorkspaceDefaultsResolver`, `ProjectSetupService`, Control/Data plane validation, worktree preparation, `run`, `status`, `diff`, `accept`, `request-changes`, `resume`, `reject`, `smoke-test`), which may compose `Examen.Infrastructure` and `Examen.Agents`. `Engine/`: the pure, deterministic `WorkflowEngine` driving the bounded `Implementing -> Verifying -> Reviewing` loop, `ModifiedFiles` accumulation, verify-on-budget-exhaustion, and per-stage telemetry/FinOps recording. | Never references `Examen.Cli`/`examen`, `Examen.Mcp`, LLM provider SDKs, `ModelContextProtocol`, `OpenTelemetry.*`, or `Spectre.Console`. `Engine/` source depends only on `Examen.Core` and the BCL. |
| **`Examen.Cli`** | Unified single-binary host (`<AssemblyName>examen</AssemblyName>`, ADR-004, ADR-019): terminal TUI (`Spectre.Console`), `setup` project onboarding, portable defaults, `--json` output, optional OTLP telemetry host (`ExamenTelemetryHost`), and early `mcp` subcommand dispatch in `Program.cs`. | Only `src/Examen.Cli/Program.cs` may reference `Examen.Mcp` (and `Program.cs` never writes `Console.Write*` or uses `Spectre.Console`). Never references `ModelContextProtocol` or LLM provider SDKs directly and owns zero domain transition rules. |
| **`Examen.Mcp`** | Isolated MCP `stdio` server library (`<OutputType>Library</OutputType>`, ADR-012, ADR-013, ADR-018, ADR-019) built on the official `ModelContextProtocol` C# SDK and invoked via `examen mcp`: 13 tools, 2 prompts, 2 resources, HITL confirmation through MCP form elicitation (`McpHumanConfirmation`, `HitlAuditedWorkItemStore`). | The only project that references `ModelContextProtocol`. Never references `Examen.Cli`/`examen`, `Spectre.Console`, or LLM provider SDKs directly, never writes to `stdout`, and owns zero domain transition rules. |

---

## FSM Lifecycle (`WorkItemContext` + `WorkflowEngine`)

```mermaid
flowchart LR
    Draft["Draft"] -->|"examen grill (Read-Only)"| HITL1["AwaitingSpecApproval (HITL 1)"]
    HITL1 -->|"examen revise-spec"| Draft
    HITL1 -->|"examen reject"| Rejected["Rejected (Terminal)"]

    HITL1 -->|"examen approve-spec"| Impl["Implementing (ICodingAgent)"]

    subgraph AUTO["Autonomous Loop - WorkflowEngine (MaxAttempts = 3, Isolated Worktree)"]
        Impl -->|"BeginVerification()"| Verify["Verifying (IBuildVerifier + Layer-2 Guard)"]
        Verify -->|"Failed (FailedAttemptCount < 3)"| Impl
        Verify -->|"Passed"| Review["Reviewing (IReviewAgent - Read-Only)"]
        Review -->|"Blocking Finding (FailedAttemptCount < 3)"| Impl
    end

    Verify -->|"Failed (3/3)"| Escalated["EscalatedToHuman (Safe Pause)"]
    Review -->|"Blocking (3/3)"| Escalated
    Escalated -->|"examen resume --guidance"| Impl
    Escalated -->|"examen resume --return-to-spec"| HITL1
    Escalated -->|"examen reject"| Rejected

    Review -->|"Approved (or --skip-review)"| HITL2["AwaitingAcceptance (HITL 2)"]
    HITL2 -->|"examen diff [--stat]"| HITL2
    HITL2 -->|"examen accept [--merge]"| Accepted["Accepted (Terminal)"]
    HITL2 -->|"examen request-changes"| Impl
    HITL2 -->|"examen reject (Zero-Residue Rollback)"| Rejected
```

There is also a standalone interactive FSM visualizer in [docs/visual/fsm-visualizer.html](docs/visual/fsm-visualizer.html).

---

## Quickstart (Zero-Clone, Recommended)

No repository clone or `.NET SDK` required — just **Git** and an LLM provider configured via `EXAMEN_LLM_*` (or `--stub` for offline dry-runs):

```bash
# 1) Install the single self-contained 'examen' binary (SHA-256 verified, no root/Admin required)
# macOS / Linux:
curl -fsSL https://raw.githubusercontent.com/carlosmachel/examen/main/scripts/install.sh | bash
# Windows (PowerShell):
# irm https://raw.githubusercontent.com/carlosmachel/examen/main/scripts/install.ps1 | iex

# 2) Initialize any new (greenfield) or existing (brownfield) project directory
cd my-project
examen setup

# 3) Ask a supported shell agent (agy, Claude Code, OpenCode, or Copilot CLI):
#    "Use Examen to implement <feature>"
```

The installers fetch `SHA256SUMS.txt` from the same release as the archive. This verifies the archive against that manifest but does not independently establish release provenance.

`examen setup` defaults to all built-in agent-client profiles: `agy`, `claude` (Claude Code), `opencode`, and `github-copilot` (GitHub Copilot CLI). Select one with `--agent opencode`, or repeat the option for multiple clients, for example `--agent opencode --agent github-copilot`. `--agent all` selects every built-in profile and cannot be combined with explicit IDs. Setup writes each client's own portable rules/skills; pass `--with-mcp` to merge its MCP entry into that client's configuration (`mcp_config.json`, `.mcp.json`, `.opencode/opencode.json`, or `.github/mcp.json`). For OpenCode, an existing root or `.opencode/` JSON/JSONC config is reused at the effective precedence; new configs use `.opencode/opencode.json`. When `--workspace` and `--state-dir` are omitted, `examen` automatically discovers the enclosing `.git` root and stores Control Plane state out-of-tree under `~/.examen/states/<repo>-<hash>` (or `%LOCALAPPDATA%\examen\states\<repo>-<hash>` on Windows).

`examen setup --json` reports `gitInitializedBySetup` and `initialCommitCreatedBySetup` as actions performed by that invocation, not whether Git or an initial commit already exists.

With `--with-mcp`, setup merges the Examen server into each selected wrapped MCP config, preserving other settings and servers. A conflicting entry is left untouched and reported; review it and use `--force` to replace only that entry. Invalid or unwrapped configs must be corrected manually, even with `--force`. Conflicts and invalid configs return exit code 4 and appear in JSON as `mcpIssues` (path, code, and safe message); other generated files still follow their usual skip/force rules. Without `--with-mcp`, MCP configs are untouched.

For GitHub Copilot CLI, `--with-mcp` writes `.github/mcp.json`, but Copilot CLI does not load the project MCP config until you approve folder trust. See the [official GitHub Copilot CLI MCP configuration docs](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-mcp-servers).

### CLI + Skill vs. `examen mcp`

| Client Type | Recommended Integration | Why |
|---|---|---|
| **Shell-capable coding agents** (`agy`, Claude Code CLI, OpenCode, GitHub Copilot CLI) | **CLI + Skill** (`examen setup`) | Uses native background execution for `examen run`, avoids `examen_run_status` polling permission prompts, instructs the agent to seek explicit human confirmation, and enables direct local diagnosis. |
| **Shell-less clients & form-elicitation IDEs** (VS Code Copilot Agent, Claude Desktop, Cursor) | **`examen mcp`** (`examen setup --with-mcp`) | Exposes the full FSM over `stdio` JSON-RPC with native MCP form elicitation at HITL 1 & 2 and background run tools (`examen_run_start`/`status`/`cancel`). |

**Human-approval limitation:** In CLI + Skill, explicit human confirmation before `approve-spec`, `accept`, `request-changes`, `resume`, and `reject` is a behavioral convention, not a technical authorization check. An agent with sufficient CLI and state access can bypass the instructions. The CLI `actor` value is a caller-supplied audit label, not proof of human identity or approval. MCP form elicitation relies on a trusted client host; it does not prevent bypass through independently accessible CLI or state, and `confirmation-flag` mode has weaker guarantees. A Git worktree separates working changes; it is not an operating-system sandbox.

---

## Build from Source (.NET 10)

### Prerequisites
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**
- **Git** (used by default for per-work-item worktree isolation)

### 1. Clone, Build & Run All 650 Deterministic Tests

```bash
# Clean build (0 warnings, 0 errors — TreatWarningsAsErrors + SonarAnalyzer enabled)
dotnet build Examen.slnx --no-incremental

# Run the complete offline xUnit suite (650/650 tests, including ArchitectureBoundaryTests)
dotnet test Examen.slnx --no-build

# Inspect all CLI commands and environment variables
dotnet run --project src/Examen.Cli -- --help
```

### 2. Offline Dry-Run (No API Keys Required)

You can exercise the complete Control Plane / Data Plane lifecycle locally using `--stub` inside any Git repository (`--workspace` and `--state-dir` are optional when running inside the repository, or can be passed explicitly):

```bash
# Optional explicit overrides (Control Plane and Data Plane remain physically disjoint)
export WORKSPACE=/path/to/your-git-repo
export STATE_DIR=/path/to/examen-state

# 1) Interactive Spec & ADR discovery (HITL Checkpoint 1)
dotnet run --project src/Examen.Cli -- grill \
  --workspace "$WORKSPACE" --state-dir "$STATE_DIR" \
  --id WI-001 --title "Add feature" --idea "Implement a new CLI option" --stub

# Optional: revise Spec/ADR before approving
dotnet run --project src/Examen.Cli -- revise-spec \
  --workspace "$WORKSPACE" --state-dir "$STATE_DIR" \
  --id WI-001 --feedback "Add edge-case validation" --stub

# 2) Approve Spec & ADR (opens the autonomous loop)
dotnet run --project src/Examen.Cli -- approve-spec \
  --state-dir "$STATE_DIR" --id WI-001

# 3) Run autonomous loop (Implementing -> Verifying -> Reviewing) in isolated Git worktree
dotnet run --project src/Examen.Cli -- run \
  --workspace "$WORKSPACE" --state-dir "$STATE_DIR" \
  --id WI-001 --stub

# 4) Inspect isolated diff & FinOps/review status (HITL Checkpoint 2)
dotnet run --project src/Examen.Cli -- status --state-dir "$STATE_DIR" --id WI-001 --json
dotnet run --project src/Examen.Cli -- diff   --state-dir "$STATE_DIR" --id WI-001 --stat

# 5) Deliver or iterate
dotnet run --project src/Examen.Cli -- accept --state-dir "$STATE_DIR" --id WI-001 --merge
# Or: request-changes --feedback "..." | resume --guidance "..." [--return-to-spec] | reject --reason "..."
```

### 3. MCP Server (`examen mcp`)

`Examen.Mcp` is built into the unified `examen` binary and exposes the same lifecycle over `stdio` (13 tools including `examen_init`, `examen_run`, `examen_run_start`/`status`/`cancel`, `examen_status`, `examen_diff`, `examen_smoke_test`, and `examen_accept`; the `examen_grill_protocol` and `examen_acceptance_protocol` prompts; and the `examen://guides/*` resources).

```bash
# Start the server over stdio (stdout carries only MCP JSON-RPC; logs go to stderr)
examen mcp
# Or from source: dotnet run --project src/Examen.Cli -- mcp
```

Register that command as a `stdio` server in your MCP client configuration. Both variables below are read once at server startup, from the configuration the human owns, never from tool arguments:

| Variable | Values / Notes |
|---|---|
| `EXAMEN_MCP_HITL_MODE` | `elicitation` (default, also used when unset): human decisions and `examen_smoke_test` need an MCP form confirmation, and fail closed on clients without form elicitation support. `confirmation-flag`: explicit opt-in that falls back to the `humanApprovalConfirmed: true` + `actor` arguments. Any other value fails startup. |
| `EXAMEN_MCP_ALLOWED_SMOKE_COMMANDS` | Executables `examen_smoke_test` may run inside the isolated worktree (default: `dotnet`). Comma/semicolon-separated bare names, without path separators. |

---

## Full CLI Reference

All lifecycle subcommands resolve `--workspace` (via `EXAMEN_WORKSPACE` or upward `.git` walk) and `--state-dir` (via `EXAMEN_STATE_DIR` or `~/.examen/states/<repo>-<hash>`) automatically when omitted.

| Command | Purpose |
|---|---|
| `setup` | Onboards Greenfield or Brownfield projects; targets `agy`, `claude`, `opencode`, and `github-copilot` (default/all selects all; repeat `--agent` for multiple); supports `--stack`, `--with-mcp`, `--force`, `--json`, and non-secret LLM preflight. |
| `grill` | Runs read-only `IGrillAgent` interview, writes grounded Spec & ADR, and moves item to `AwaitingSpecApproval`. |
| `revise-spec` | Re-enters `IGrillAgent` with `--feedback` to refine Spec & ADR before HITL 1 approval. |
| `init` | Registers an existing Spec & ADR directly at `AwaitingSpecApproval` (skips interactive grill). |
| `approve-spec` | HITL Checkpoint 1 approval (`AwaitingSpecApproval -> Implementing`). |
| `run` | Executes `Implementing -> Verifying -> Reviewing` inside an isolated Git worktree (`--stub`, `--skip-review`, `--no-worktree`, `--protect-path <glob>`, `--allow-protected-paths`, `--max-iterations`, `--timeout-seconds`, `--verify-timeout-seconds`). |
| `status` | Shows FSM state, transition audit trail, worktree metadata, review summary, and FinOps execution ledger (`--json` supported). |
| `diff` | Displays tracked & untracked changes in the active worktree (or `<BaseCommitSha>..<AcceptedCommitSha>` post-accept). Supports `--stat` and `--json`. |
| `accept` | HITL Checkpoint 2 acceptance: commits worktree to `examen/<id>`, cleans ephemeral worktree, and optionally merges into source branch with `--merge`. |
| `request-changes` | Returns an `AwaitingAcceptance` item to `Implementing` with human `--feedback` and reset failed-attempt counter. |
| `resume` | Resumes an `EscalatedToHuman` item with `--guidance` (or `--return-to-spec` back to HITL 1). |
| `reject` | Transitions to terminal `Rejected` and performs zero-residue cleanup of active worktree and `examen/<id>` branch. |
| `mcp` | Starts the `Examen.Mcp` stdio server directly (pure JSON-RPC on `stdout`; logs on `stderr`). |
| `--version`, `-v` | Prints the `examen` version and exits `0`. |

---

## Configuration: Multi-Provider LLM Registry, FinOps & OpenTelemetry

### Multi-Provider & Per-Role Routing (ADR-008)

Configure a default provider via `EXAMEN_LLM_*`, and optionally override any individual role (`EXAMEN_GRILL_LLM_*`, `EXAMEN_CODING_LLM_*`, `EXAMEN_REVIEW_LLM_*`) — for example, running a local Ollama model for `Grill`, Azure OpenAI for `Coding`, and an independent OpenAI model for adversarial `Review`. Changing a role's `PROVIDER` automatically isolates its endpoint/key/model from the default provider to prevent credential leakage.

| Variable | Values / Notes |
|---|---|
| `EXAMEN_LLM_PROVIDER` | `azure-openai` \| `openai` \| `openai-compatible` |
| `EXAMEN_LLM_MODEL` | Model name or Azure deployment name |
| `EXAMEN_LLM_ENDPOINT` | Required for `azure-openai` (base URL only, no `/openai/...`) and `openai-compatible` (e.g., `http://localhost:11434/v1`); optional for `openai` |
| `EXAMEN_LLM_API_KEY` | Required for `openai`; optional for `azure-openai` (falls back to `DefaultAzureCredential`) and `openai-compatible` (local Ollama/LM Studio) |
| `EXAMEN_LLM_API_MODE` | Optional: `chat` (default) or `responses` (for reasoning models via OpenAI Responses API) |
| `EXAMEN_<ROLE>_LLM_*` | Per-role overrides for `ROLE` in `{GRILL, CODING, REVIEW}` |
| Legacy compatibility | `AZURE_OPENAI_ENDPOINT`, `AZURE_OPENAI_DEPLOYMENT_NAME`, `AZURE_OPENAI_API_KEY`, `AZURE_OPENAI_API_MODE`, `OPENAI_API_KEY`, `OPENAI_MODEL` |

#### Example: Mixed Azure OpenAI + Ollama + Independent Reviewer

```bash
# Default provider (Azure OpenAI / Foundry using DefaultAzureCredential)
export EXAMEN_LLM_PROVIDER=azure-openai
export EXAMEN_LLM_ENDPOINT="https://<resource>.openai.azure.com/"
export EXAMEN_LLM_MODEL="gpt-5"
export EXAMEN_LLM_API_MODE="responses"

# Local Ollama for interactive Grill interviews (zero token cost)
export EXAMEN_GRILL_LLM_PROVIDER=openai-compatible
export EXAMEN_GRILL_LLM_ENDPOINT="http://localhost:11434/v1"
export EXAMEN_GRILL_LLM_MODEL="qwen2.5-coder:14b"

# Independent OpenAI model for adversarial Review
export EXAMEN_REVIEW_LLM_PROVIDER=openai
export EXAMEN_REVIEW_LLM_MODEL="gpt-5-mini"
export EXAMEN_REVIEW_LLM_API_KEY="your-openai-api-key"
```

### OpenTelemetry & FinOps Pricing (ADR-011)

`Examen.Cli` emits correlated OpenTelemetry traces (`Examen`, including child `examen.llm.turn` spans) and low-cardinality metrics (`examen.stage.executions`, `examen.stage.duration_ms`, `gen_ai.client.token.usage.input`, `gen_ai.client.token.usage.output`, `examen.finops.estimated_cost_usd`) without ever attaching prompts, source code, or API keys to telemetry tags.

```bash
# Optional: export traces & metrics to .NET Aspire Dashboard (or any OTLP collector)
docker run --rm -it -d -p 18888:18888 -p 4317:18889 --name aspire-dashboard \
  mcr.microsoft.com/dotnet/aspire-dashboard:latest

export OTEL_EXPORTER_OTLP_ENDPOINT="http://localhost:4317"
export OTEL_SERVICE_NAME="Examen"

# Optional: configure per-1M token USD pricing for immutable FinOps ledger estimates
export EXAMEN_LLM_INPUT_COST_PER_1M="1.25"
export EXAMEN_LLM_OUTPUT_COST_PER_1M="10.00"
# Per-role pricing overrides also supported:
# EXAMEN_{GRILL|CODING|REVIEW}_LLM_{INPUT|OUTPUT}_COST_PER_1M
```

---

## Engineering Standards & Quality Floor

- **Build-Time Static Analysis:** `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, and `SonarAnalyzer.CSharp` (`S3776` cognitive complexity <= 15 enforced as a build error in `src/`).
- **Architecture Enforcement:** `ArchitectureBoundaryTests` verifies project dependency rules, anti-`#pragma warning disable` discipline, and zero `OpenTelemetry.*` / LLM SDK leakage into restricted layers.
- **Documentation:** See [CONTRIBUTING.md](CONTRIBUTING.md), [docs/CODING-STANDARDS.md](docs/CODING-STANDARDS.md) and [AGENTS.md](AGENTS.md).

---

## Architecture Decision Records (ADRs)

1. [ADR-001: Flow with Two Human Gates and Four-Project Architecture (.NET)](docs/adr/001-base-flow-and-architecture.md)
2. [ADR-002: Deterministic Verification Gate via OS Process and Multi-Stack Adaptability](docs/adr/002-process-build-verifier-multi-stack.md)
3. [ADR-003: First Real Agent (`NativeLlmCodingAgent`), Minimal ACI and Multi-Backend Boundary](docs/adr/003-native-coding-agent-and-aci.md)
4. [ADR-004: `Factory.Cli` — Composition Root, Control Plane vs Data Plane and Real `IChatClient` Provider](docs/adr/004-factory-cli-composition-root.md)
5. [ADR-005: `IGrillAgent` & `factory grill` — HITL 1 Entry into the Factory with a Read-Only ACI](docs/adr/005-interactive-grill-agent.md)
6. [ADR-006: Dogfooding Fixes — `revise-spec`, Workspace-Grounded `NativeGrillAgent`, CLI Progress and Endpoint Fail-Fast](docs/adr/006-grill-ux-spec-revision-and-endpoint-validation.md)
7. [ADR-007: Dogfooding Hardening — `Resume` Guidance, Responses API, Grounded `CodingAgent` + `delete_file`, Real `DiffSummary` and `Spectre.Console` TUI](docs/adr/007-dogfooding-hardening-responses-api-and-spectre-tui.md)
8. [ADR-008: Multi-Provider LLM Registry (`LlmChatClientRegistry`) and Per-Role Routing](docs/adr/008-multi-provider-llm-registry-and-role-routing.md)
9. [ADR-009: Adversarial Review Agent (`IReviewAgent`) & `WorkItemState.Reviewing`](docs/adr/009-adversarial-review-agent-and-reviewing-state.md)
10. [ADR-010: Git Worktree Isolation & Two-Layer Protected Paths Policy](docs/adr/010-git-worktree-isolation-and-protected-paths.md)
11. [ADR-011: OpenTelemetry Observability, FinOps Attempt Ledger & Live Iteration Meter](docs/adr/011-opentelemetry-finops-and-live-meter.md)
12. [ADR-012: `Factory.Mcp` — Official C# MCP Server (`Tools` + `Prompts` + `Resources`) and Safe In-Worktree `factory_smoke_test`](docs/adr/012-factory-mcp-server-and-smoke-test.md)
13. [ADR-013: HITL Checkpoints in `Factory.Mcp` via MCP Elicitation (Human Confirmation Outside the Model)](docs/adr/013-mcp-hitl-elicitation.md)
14. [ADR-015: Verify on Budget Exhaustion](docs/adr/015-verify-on-budget-exhaustion.md)
15. [ADR-016: Product Rename from SoftwareFactory to Examen](docs/adr/016-rename-product-to-examen.md)
16. [ADR-017: Fail Fast on Deterministic Provider Configuration and Authentication Errors](docs/adr/017-fail-fast-provider-configuration-errors.md)
17. [ADR-018: Long-Running MCP Execution, Cancellation-Safe FinOps, and Per-Work-Item Concurrency Safety](docs/adr/018-long-running-mcp-execution-and-concurrency-safety.md)
18. [ADR-019: Unified Single-Binary Distribution, Portable Workspace State, and CLI-First Agent Setup](docs/adr/019-unified-distribution-and-cli-first-setup.md)

> `ADR-014` is reserved for the Discovery Brief. ADRs 001–015 keep the historical `SoftwareFactory` / `Factory.*` / `factory_*` names from when they were decided.

---

## License

Licensed under the **Apache License, Version 2.0** — see [LICENSE](LICENSE) for details.
