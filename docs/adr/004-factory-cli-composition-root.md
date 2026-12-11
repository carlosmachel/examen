# ADR-004: `Factory.Cli` — Composition Root, Control Plane vs Data Plane and Real `IChatClient` Provider

- **Status:** Accepted
- **Date:** 2026-12-01
- **Related:** ADR-001 (Base Flow and Topology), ADR-002 (Deterministic Gate via OS & Multi-Stack), ADR-003 (First Real Agent & Minimal ACI)

## Context

With Milestones 0, 1 and 2 complete, `SoftwareFactory` has the 4 isolated library projects (`Factory.Core`, `Factory.Infrastructure`, `Factory.Agents`, `Factory.Orchestrator`) validated by 62 deterministic tests. To run the factory end to end against the first external target repository (`Repo2Mermaid`, Milestone 3), we need an executable that acts as the **Composition Root**, exposes the **2 human points (HITL 1 and HITL 2)** via the command line and connects a real `IChatClient` provider without violating isolation between libraries.

## Decision

### 1. `src/Factory.Cli` as Composition Root
- We create `src/Factory.Cli` (a .NET 10 console project added to `SoftwareFactory.slnx`).
- `Factory.Cli` is the **only production project** authorized to reference `Factory.Core`, `Factory.Infrastructure`, `Factory.Agents` and `Factory.Orchestrator`.
- The `ArchitectureBoundaryTests` keep shielding the 4 library projects (especially: `Factory.Core` without AI/IO SDKs; `Factory.Infrastructure` and `Factory.Agents` never reference each other).

### 2. Physical Separation: Control Plane (`--state-dir`) vs Data Plane (`--workspace`)
- **Data Plane (`--workspace`):** directory of the target repository that the coding agent inspects/edits via `SafePathGuard` and where the `ProcessBuildVerifier` runs `dotnet build` / `dotnet test`.
- **Control Plane (`--state-dir`):** directory where the factory persists `WorkItemContext.json` (`JsonFileWorkItemStore`) and the `ProcessBuildVerifier` log files (`<state-dir>/logs`).
- **Security invariant:** `Factory.Cli` **rejects** a `--state-dir` equal to or contained within `--workspace` (and vice versa). This way, no agent (in-process Class A or future external Class B) can physically reach the machine's state or the audit evidence, and the target repository stays clean in Git.

### 3. Real `IChatClient` Provider in `Factory.Agents` (Azure AI Foundry / Azure OpenAI) + `--stub` Mode
- To respect separation by axis of change (ADR-001), the LLM provider packages (`Azure.AI.OpenAI`, `Microsoft.Extensions.AI.OpenAI`, `Azure.Identity`) live in **`Factory.Agents`** (e.g. `Factory.Agents/Providers/AzureOpenAiChatClientFactory.cs` + `AzureOpenAiOptions`), and **not** in `Factory.Cli` or `Factory.Infrastructure`.
- `Factory.Cli` remains free of direct dependencies on LLM provider SDKs: it only reads the environment variables, builds `AzureOpenAiOptions` and delegates creation of the `IChatClient` (via `.AsIChatClient()`) to `Factory.Agents`.
- Configuration 100% through environment variables (zero secrets on disk or in code):
  - `AZURE_OPENAI_ENDPOINT` (required in real mode)
  - `AZURE_OPENAI_DEPLOYMENT_NAME` (required in real mode)
  - Authentication: `DefaultAzureCredential` by default; if `AZURE_OPENAI_API_KEY` is set, uses `ApiKeyCredential`.
- The `--stub` flag on the `run` command enables a deterministic offline *dry-run* using `StubCodingAgent` (no API cost) for operational validation and end-to-end CLI tests.

### 4. Explicit Subcommands Mapped 1:1 to the FSM (`WorkItemContext`)
The commands directly mirror the human and autonomous transitions of ADR-001:
- `init` — creates the `WorkItemContext`, configures `VerificationTargets` (e.g. `--target dotnet:.`) and submits Spec + ADR for approval (`SubmitForSpecApproval` -> `AwaitingSpecApproval`, HITL 1).
- `approve-spec` — approves Spec/ADR (`ApproveSpec` -> `Implementing`).
- `run` — instantiates the `WorkflowEngine` (with the real `NativeLlmCodingAgent` or `--stub`) + `ProcessBuildVerifier` and runs `RunAutonomousLoopAsync` until `AwaitingAcceptance` or `EscalatedToHuman`.
- `status` — prints current state, `AttemptCount`/`MaxAttempts`, `LastFailureReason`, targets and `AcceptanceEvidence` (including the verification log path).
- `accept` — approves the delivery based on the evidence (`Accept` -> `Accepted`, HITL 2).
- `request-changes` — requests adjustments from `AwaitingAcceptance` (`RequestChanges` -> `Implementing`).
- `resume` — resumes from `EscalatedToHuman` with human guidance (`ResumeFromEscalation`).
- `reject` — rejects the item at any human point (`Reject` -> `Rejected`).

## Consequences
- **Positive:** Real end-to-end execution against external repositories without polluting `Factory.Core` or mixing factory state with the target project's code; offline testability preserved via `--stub` and CLI tests.
- **Trade-offs:** Requires providing/configuring `--state-dir` outside `--workspace` (mitigated by a safe default outside the workspace when omitted, or clear explicit validation); initial focus on Azure OpenAI/Foundry, keeping `IChatClient` open to other providers later.

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
