# SoftwareFactory

[![License](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Tests](https://img.shields.io/badge/xUnit_Tests-188%2F188_passing-brightgreen.svg)](#quickstart-net-10)
[![Warnings](https://img.shields.io/badge/Build_Warnings-0-brightgreen.svg)](#engineering-standards--quality-floor)
[![ADRs](https://img.shields.io/badge/ADRs-12_Accepted_(ADR--001..012)-informational.svg)](#architecture-decision-records-adrs)

A clean-room, deterministic **Software Factory** written in **C# / .NET 10** (`SoftwareFactory.slnx`) built around a strict **Finite State Machine (FSM)**, **two Human-in-the-Loop (HITL) approval checkpoints**, bounded autonomous retries (`MaxAttempts = 3`), **adversarial read-only code review**, **Git worktree isolation with two-layer protected-path defense**, **multi-provider per-role LLM routing**, and **OpenTelemetry + FinOps observability**.

> **Milestone 4 (Marco 4) Complete:** All 11 ADRs (`ADR-001` through `ADR-011`) are implemented and verified with **154/154 deterministic offline xUnit tests** and **0 build warnings** (`TreatWarningsAsErrors=true`, `SonarAnalyzer.CSharp`, and `ArchitectureBoundaryTests`).

---

## Core Capabilities

- **Deterministic FSM Orchestration (`Factory.Core` + `Factory.Orchestrator`):** Pure, state-validated workflow (`Draft -> AwaitingSpecApproval -> Implementing -> Verifying -> Reviewing -> AwaitingAcceptance -> Accepted | Rejected`, with safe `EscalatedToHuman` pause after `MaxAttempts = 3`).
- **Interactive Spec Discovery (`IGrillAgent`):** Read-only grounded interview agent (`list_files`, `read_file` only) that drafts your Spec and ADR before any code is written, with iterative `revise-spec` support.
- **Confined Coding Agent (`ICodingAgent`):** In-process `NativeLlmCodingAgent` built on `Microsoft.Extensions.AI` with a minimal 5-tool file ACI (no shell/build/test tools), Spec/ADR grounding, and `IWorkspacePathGuard` confinement (blocks path traversal, symlink escapes, and `.git/`/`bin/`/`obj/`).
- **Deterministic OS Verification (`IBuildVerifier`):** Out-of-process `ProcessBuildVerifier` + multi-stack adapter contract (`DotNetVerificationAdapter`) with process-tree timeout kills and real stdout/stderr evidence.
- **Adversarial Read-Only Review (`IReviewAgent`, ADR-009):** Runs in a clean context after deterministic build/test verification passes, using strictly read-only tools (`list_files`, `read_file`) to catch stubs, missing spec requirements, and trivial tests. Deterministic severity gate: `Warning` findings surface to humans at HITL Checkpoint 2; `Blocking` findings loop back to `Implementing` with actionable feedback.
- **Git Worktree Isolation & 2-Layer `ProtectedPathPolicy` (ADR-010):** By default, `factory run` executes inside an isolated Control-Plane worktree (`<state-dir>/worktrees/<id>` on branch `factory/<id>`), keeping your active `--workspace` branch untouched. Governance, build/analyzer configs, CI workflows, architecture boundary tests, and approved Spec/ADR files are protected across **Layer 1 (preventive ACI guard)** and **Layer 2 (detective `ProtectedPathsBuildVerifier` Git gate)**.
- **Multi-Provider LLM Registry & Per-Role Routing (ADR-008):** Built-in providers for **Azure OpenAI / Azure AI Foundry** (`azure-openai`, `DefaultAzureCredential` or API key), **OpenAI** (`openai`), and **OpenAI-compatible local/custom endpoints** (`openai-compatible`, e.g., **Ollama** / **LM Studio**), supporting both `chat` and `responses` API modes with strict cross-provider credential isolation across `Grill`, `Coding`, and `Review` roles.
- **OpenTelemetry Observability & FinOps Ledger (ADR-011):** Zero `OpenTelemetry.*` NuGet packages in the 4 core libraries (pure BCL `System.Diagnostics.ActivitySource` and `Meter`), opt-in OTLP export in `Factory.Cli` (ready for **.NET Aspire Dashboard**), immutable per-stage `ExecutionHistory` persisted in WorkItem JSON snapshots, optional per-1M token USD pricing, and a live iteration meter (`turn X/Y | 18.4k tok | 4.2s`).

---

## Clean Architecture & Project Boundaries

`SoftwareFactory` enforces a strict Clean Architecture split into **4 internal library/engine projects + 1 Composition Root (`Factory.Cli`)**, automatically verified by `tests/Factory.Tests/ArchitectureBoundaryTests.cs`.

### Actual `.csproj` Dependency Graph — *Dogfooding via `Repo2Mermaid`*

The diagram below was generated automatically by running **`Repo2Mermaid`** (the first product built end-to-end by `SoftwareFactory` itself) against `SoftwareFactory.slnx`:

```mermaid
flowchart LR
Factory_Agents["Factory.Agents"]
Factory_Cli["Factory.Cli"]
Factory_Core["Factory.Core"]
Factory_Infrastructure["Factory.Infrastructure"]
Factory_Orchestrator["Factory.Orchestrator"]
Factory_Tests["Factory.Tests"]
Factory_Agents --> Factory_Core
Factory_Cli --> Factory_Agents
Factory_Cli --> Factory_Core
Factory_Cli --> Factory_Infrastructure
Factory_Cli --> Factory_Orchestrator
Factory_Infrastructure --> Factory_Core
Factory_Orchestrator --> Factory_Agents
Factory_Orchestrator --> Factory_Core
Factory_Orchestrator --> Factory_Infrastructure
Factory_Tests --> Factory_Agents
Factory_Tests --> Factory_Cli
Factory_Tests --> Factory_Core
Factory_Tests --> Factory_Infrastructure
Factory_Tests --> Factory_Orchestrator
```

### Project Responsibilities

| Project | Role | Enforced Boundaries |
|---|---|---|
| **`Factory.Core`** | Pure domain model, FSM (`WorkItemContext`, `WorkItemState`), `ProtectedPathPolicy`, FinOps `ExecutionHistory`, BCL `FactoryTelemetry` contract, and ports (`IWorkItemStore`, `IGrillAgent`, `ICodingAgent`, `IReviewAgent`, `IBuildVerifier`, `IWorkspacePathGuard`, `IWorkspaceIsolationManager`). | Zero external NuGet packages; zero `System.IO`, `System.Diagnostics.Process`, AI SDKs, or `Spectre.Console`. |
| **`Factory.Infrastructure`** | Atomic JSON persistence (`JsonFileWorkItemStore`), path/symlink security (`SafePathGuard`), OS verification (`ProcessBuildVerifier`, `DotNetVerificationAdapter`), Git worktree lifecycle (`GitWorktreeManager`), and Layer-2 tamper gate (`ProtectedPathsBuildVerifier`). | Never references `Factory.Agents`, `Factory.Orchestrator`, `Factory.Cli`, AI SDKs, `OpenTelemetry.*`, or `Spectre.Console`. |
| **`Factory.Agents`** | In-process agents (`NativeGrillAgent`, `NativeLlmCodingAgent`, `NativeReviewAgent`), confined ACI (`WorkspaceAciToolkit`), live iteration meter (`AgentInvocationTrackingChatClient`), multi-provider `LlmChatClientRegistry`, `LlmPricingResolver`, and deterministic `--stub` agents. | Never references `Factory.Infrastructure`, `Factory.Orchestrator`, `Factory.Cli`, `OpenTelemetry.*`, or `Spectre.Console`. |
| **`Factory.Orchestrator`** | Deterministic `WorkflowEngine` driving the bounded `Implementing -> Verifying -> Reviewing` loop, `ModifiedFiles` accumulation, and per-stage telemetry/FinOps recording. | Never references `Factory.Cli`, LLM provider SDKs, `OpenTelemetry.*`, or `Spectre.Console`. |
| **`Factory.Cli`** | Sole Composition Root, physical **Control Plane (`--state-dir`) vs Data Plane (`--workspace`)** guard, 1:1 FSM subcommands, optional OTLP telemetry host (`FactoryTelemetryHost`), and `Spectre.Console` TUI. | Never references LLM provider SDKs directly (`Azure.AI.OpenAI`, `Azure.Identity`, `OpenAI`) and owns zero domain transition rules. |

---

## FSM Lifecycle (`WorkItemContext` + `WorkflowEngine`)

```mermaid
flowchart LR
    Draft["Draft"] -->|"factory grill (Read-Only)"| HITL1["AwaitingSpecApproval (HITL 1)"]
    HITL1 -->|"factory revise-spec"| Draft
    HITL1 -->|"factory reject"| Rejected["Rejected (Terminal)"]

    HITL1 -->|"factory approve-spec"| Impl["Implementing (ICodingAgent)"]

    subgraph AUTO["Autonomous Loop - WorkflowEngine (MaxAttempts = 3, Isolated Worktree)"]
        Impl -->|"BeginVerification()"| Verify["Verifying (IBuildVerifier + Layer-2 Guard)"]
        Verify -->|"Failed (FailedAttemptCount < 3)"| Impl
        Verify -->|"Passed"| Review["Reviewing (IReviewAgent - Read-Only)"]
        Review -->|"Blocking Finding (FailedAttemptCount < 3)"| Impl
    end

    Verify -->|"Failed (3/3)"| Escalated["EscalatedToHuman (Safe Pause)"]
    Review -->|"Blocking (3/3)"| Escalated
    Escalated -->|"factory resume --guidance"| Impl
    Escalated -->|"factory resume --return-to-spec"| HITL1
    Escalated -->|"factory reject"| Rejected

    Review -->|"Approved (or --skip-review)"| HITL2["AwaitingAcceptance (HITL 2)"]
    HITL2 -->|"factory diff [--stat]"| HITL2
    HITL2 -->|"factory accept [--merge]"| Accepted["Accepted (Terminal)"]
    HITL2 -->|"factory request-changes"| Impl
    HITL2 -->|"factory reject (Zero-Residue Rollback)"| Rejected
```

There is also a standalone interactive FSM visualizer in [docs/visual/fsm-visualizer.html](docs/visual/fsm-visualizer.html).

---

## Quickstart (.NET 10)

### Prerequisites
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**
- **Git** (used by default for per-work-item worktree isolation)

### 1. Clone, Build & Run All 188 Deterministic Tests

```bash
# Clean build (0 warnings, 0 errors — TreatWarningsAsErrors + SonarAnalyzer enabled)
dotnet build SoftwareFactory.slnx --no-incremental

# Run the complete offline xUnit suite (188/188 tests, including ArchitectureBoundaryTests)
dotnet test SoftwareFactory.slnx --no-build

# Inspect all CLI commands and environment variables
dotnet run --project src/Factory.Cli -- --help
```

### 2. Offline Dry-Run (No API Keys Required)

You can exercise the complete Control Plane / Data Plane lifecycle locally using `--stub` against any clean Git repository:

```bash
# Control Plane (--state-dir) and Data Plane (--workspace) must be physically disjoint
export WORKSPACE=/path/to/your-git-repo
export STATE_DIR=/path/to/factory-state

# 1) Interactive Spec & ADR discovery (HITL Checkpoint 1)
dotnet run --project src/Factory.Cli -- grill \
  --workspace "$WORKSPACE" --state-dir "$STATE_DIR" \
  --id WI-001 --title "Add feature" --idea "Implement a new CLI option" --stub

# Optional: revise Spec/ADR before approving
dotnet run --project src/Factory.Cli -- revise-spec \
  --workspace "$WORKSPACE" --state-dir "$STATE_DIR" \
  --id WI-001 --feedback "Add edge-case validation" --stub

# 2) Approve Spec & ADR (opens the autonomous loop)
dotnet run --project src/Factory.Cli -- approve-spec \
  --state-dir "$STATE_DIR" --id WI-001

# 3) Run autonomous loop (Implementing -> Verifying -> Reviewing) in isolated Git worktree
dotnet run --project src/Factory.Cli -- run \
  --workspace "$WORKSPACE" --state-dir "$STATE_DIR" \
  --id WI-001 --stub

# 4) Inspect isolated diff & FinOps/review status (HITL Checkpoint 2)
dotnet run --project src/Factory.Cli -- status --state-dir "$STATE_DIR" --id WI-001
dotnet run --project src/Factory.Cli -- diff   --state-dir "$STATE_DIR" --id WI-001 --stat

# 5) Deliver or iterate
dotnet run --project src/Factory.Cli -- accept --state-dir "$STATE_DIR" --id WI-001 --merge
# Or: request-changes --feedback "..." | resume --guidance "..." [--return-to-spec] | reject --reason "..."
```

---

## Full CLI Reference

| Command | Purpose |
|---|---|
| `grill` | Runs read-only `IGrillAgent` interview, writes grounded Spec & ADR, and moves item to `AwaitingSpecApproval`. |
| `revise-spec` | Re-enters `IGrillAgent` with `--feedback` to refine Spec & ADR before HITL 1 approval. |
| `init` | Registers an existing Spec & ADR directly at `AwaitingSpecApproval` (skips interactive grill). |
| `approve-spec` | HITL Checkpoint 1 approval (`AwaitingSpecApproval -> Implementing`). |
| `run` | Executes `Implementing -> Verifying -> Reviewing` inside an isolated Git worktree (`--stub`, `--skip-review`, `--no-worktree`, `--protect-path <glob>`, `--allow-protected-paths`, `--max-iterations`, `--timeout-seconds`, `--verify-timeout-seconds`). |
| `status` | Shows FSM state, transition audit trail, worktree metadata, review summary, and FinOps execution ledger. |
| `diff` | Displays tracked & untracked changes in the active worktree (or `<BaseCommitSha>..<AcceptedCommitSha>` post-accept). Supports `--stat`. |
| `accept` | HITL Checkpoint 2 acceptance: commits worktree to `factory/<id>`, cleans ephemeral worktree, and optionally merges into source branch with `--merge`. |
| `request-changes` | Returns an `AwaitingAcceptance` item to `Implementing` with human `--feedback` and reset failed-attempt counter. |
| `resume` | Resumes an `EscalatedToHuman` item with `--guidance` (or `--return-to-spec` back to HITL 1). |
| `reject` | Transitions to terminal `Rejected` and performs zero-residue cleanup of active worktree and `factory/<id>` branch. |

---

## Configuration: Multi-Provider LLM Registry, FinOps & OpenTelemetry

### Multi-Provider & Per-Role Routing (ADR-008)

Configure a default provider via `FACTORY_LLM_*`, and optionally override any individual role (`FACTORY_GRILL_LLM_*`, `FACTORY_CODING_LLM_*`, `FACTORY_REVIEW_LLM_*`) — for example, running a local Ollama model for `Grill`, Azure OpenAI for `Coding`, and an independent OpenAI model for adversarial `Review`. Changing a role's `PROVIDER` automatically isolates its endpoint/key/model from the default provider to prevent credential leakage.

| Variable | Values / Notes |
|---|---|
| `FACTORY_LLM_PROVIDER` | `azure-openai` \| `openai` \| `openai-compatible` |
| `FACTORY_LLM_MODEL` | Model name or Azure deployment name |
| `FACTORY_LLM_ENDPOINT` | Required for `azure-openai` (base URL only, no `/openai/...`) and `openai-compatible` (e.g., `http://localhost:11434/v1`); optional for `openai` |
| `FACTORY_LLM_API_KEY` | Required for `openai`; optional for `azure-openai` (falls back to `DefaultAzureCredential`) and `openai-compatible` (local Ollama/LM Studio) |
| `FACTORY_LLM_API_MODE` | Optional: `chat` (default) or `responses` (for reasoning models via OpenAI Responses API) |
| `FACTORY_<ROLE>_LLM_*` | Per-role overrides for `ROLE` in `{GRILL, CODING, REVIEW}` |
| Legacy compatibility | `AZURE_OPENAI_ENDPOINT`, `AZURE_OPENAI_DEPLOYMENT_NAME`, `AZURE_OPENAI_API_KEY`, `AZURE_OPENAI_API_MODE`, `OPENAI_API_KEY`, `OPENAI_MODEL` |

#### Example: Mixed Azure OpenAI + Ollama + Independent Reviewer

```bash
# Default provider (Azure OpenAI / Foundry using DefaultAzureCredential)
export FACTORY_LLM_PROVIDER=azure-openai
export FACTORY_LLM_ENDPOINT="https://<resource>.openai.azure.com/"
export FACTORY_LLM_MODEL="gpt-5"
export FACTORY_LLM_API_MODE="responses"

# Local Ollama for interactive Grill interviews (zero token cost)
export FACTORY_GRILL_LLM_PROVIDER=openai-compatible
export FACTORY_GRILL_LLM_ENDPOINT="http://localhost:11434/v1"
export FACTORY_GRILL_LLM_MODEL="qwen2.5-coder:14b"

# Independent OpenAI model for adversarial Review
export FACTORY_REVIEW_LLM_PROVIDER=openai
export FACTORY_REVIEW_LLM_MODEL="gpt-5-mini"
export FACTORY_REVIEW_LLM_API_KEY="your-openai-api-key"
```

### OpenTelemetry & FinOps Pricing (ADR-011)

`Factory.Cli` emits correlated OpenTelemetry traces (`SoftwareFactory`, including child `factory.llm.turn` spans) and low-cardinality metrics (`factory.stage.executions`, `factory.stage.duration_ms`, `gen_ai.client.token.usage.input`, `gen_ai.client.token.usage.output`, `factory.finops.estimated_cost_usd`) without ever attaching prompts, source code, or API keys to telemetry tags.

```bash
# Optional: export traces & metrics to .NET Aspire Dashboard (or any OTLP collector)
docker run --rm -it -d -p 18888:18888 -p 4317:18889 --name aspire-dashboard \
  mcr.microsoft.com/dotnet/aspire-dashboard:latest

export OTEL_EXPORTER_OTLP_ENDPOINT="http://localhost:4317"
export OTEL_SERVICE_NAME="SoftwareFactory"

# Optional: configure per-1M token USD pricing for immutable FinOps ledger estimates
export FACTORY_LLM_INPUT_COST_PER_1M="1.25"
export FACTORY_LLM_OUTPUT_COST_PER_1M="10.00"
# Per-role pricing overrides also supported:
# FACTORY_{GRILL|CODING|REVIEW}_LLM_{INPUT|OUTPUT}_COST_PER_1M
```

---

## Engineering Standards & Quality Floor

- **Build-Time Static Analysis:** `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, and `SonarAnalyzer.CSharp` (`S3776` cognitive complexity <= 15 enforced as a build error in `src/`).
- **Architecture Enforcement:** `ArchitectureBoundaryTests` verifies project dependency rules, anti-`#pragma warning disable` discipline, and zero `OpenTelemetry.*` / LLM SDK leakage into restricted layers.
- **Documentation:** See [docs/CODING-STANDARDS.md](docs/CODING-STANDARDS.md) and [AGENTS.md](AGENTS.md).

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

---

## License

Licensed under the **Apache License, Version 2.0** — see [LICENSE](LICENSE) for details.
