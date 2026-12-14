# ADR-001: Flow with Two Human Gates and Four-Project Architecture (.NET)

- **Status:** Accepted
- **Date:** 2026-11-26
- **Related:** ADR-004 (Factory.Cli Composition Root), ADR-012 (Factory.Mcp Server and Application Layer)

## Context

Build `SoftwareFactory.slnx` in C# / .NET (clean room) with `Microsoft.Agents.AI` and the official MCP SDK, keeping human control over architecture and specification without creating an operational bottleneck in manual code review.

## Decision

1. **Lean Flow with 2 Human Checkpoints (HITL) + Automatic Ceiling:**
   - **Human Checkpoint 1 (Entry - Grill & Spec/ADR):** no implementation starts without prior questioning (*grilling*) and formal approval of the specification and architectural decisions.
   - **Autonomous Intermediate Loop:** confined execution with deterministic verification via the OS (`dotnet build` and `dotnet test`) and an automatic attempt limit (`MaxAttempts = 3`). If the limit is reached, execution pauses automatically and returns control to the human.
   - **Human Checkpoint 2 (Exit - Acceptance with Evidence):** final acceptance based on verifiable evidence (green build/tests, diff adherent to the spec and real execution of the artifact), avoiding the bottleneck of line-by-line manual review.

2. **Separation into 4 Projects by Axis of Change and Isolation:**
   - `Factory.Core`: state rules, `WorkItemContext`, deterministic transitions and port contracts, with no I/O or AI SDK dependencies.
   - `Factory.Infrastructure`: deterministic operating system, persistence, Git, MCP and telemetry adapters.
   - `Factory.Agents`: specialized agents (`Microsoft.Agents.AI` / `IChatClient`) with typed contracts and restricted tools.
   - `Factory.Orchestrator`: composition point and deterministic flow engine.

### Amendment (2026-12-14): Evolution from 4 to 6 Production Projects

The original decision above is preserved as written on 2026-11-26. Since then the solution grew from 4 to 6 production projects without changing the axes of isolation:

1. The 4 original library/engine projects (`Factory.Core`, `Factory.Infrastructure`, `Factory.Agents`, `Factory.Orchestrator`) remain, and their boundaries remain enforced by `ArchitectureBoundaryTests`:
   - `Factory.Core` must never reference `Factory.Infrastructure`, `Factory.Agents`, `Factory.Orchestrator`, AI SDKs, `ModelContextProtocol`, `OpenTelemetry` or `System.Diagnostics.Process`.
   - `Factory.Infrastructure` and `Factory.Agents` must never reference each other nor `Factory.Orchestrator`.
2. Two thin executable Composition Roots were added on top of them:
   - `Factory.Cli` (ADR-004): TUI (`Spectre.Console`) and CLI Composition Root.
   - `Factory.Mcp` (ADR-012, ADR-013): MCP stdio server Composition Root; the only project that references `ModelContextProtocol`.
   - Neither Composition Root references the other, and neither references LLM provider SDKs (`Azure.AI.OpenAI`, `Azure.Identity`, `Microsoft.Extensions.AI.OpenAI`, `OpenAI`) directly. `Factory.Mcp` never references `Spectre.Console`.
   - No library/engine project references `Factory.Cli`, `Factory.Mcp`, `Spectre.Console`, `OpenTelemetry` or `ModelContextProtocol`.
3. `Factory.Orchestrator` now houses two layers:
   - `Application/`: the use-case layer shared by both Composition Roots (CLI and MCP), which legitimately composes `Factory.Infrastructure` and `Factory.Agents`.
   - `Engine/`: the pure deterministic flow engine (`WorkflowEngine`), whose source must depend only on `Factory.Core` and the BCL.

### Alternatives Considered

- **Three formal human gates from the start:** discarded at this stage to reduce operational friction and unnecessary intermediate states, keeping the automatic stop on the failure ceiling as the protection mechanism.
- **Free orchestration controlled by an LLM:** discarded because it compromises predictability, auditability and token-free testability.

### Implementation Constraints

- `Factory.Core` cannot reference AI SDKs, `System.Diagnostics.Process` or direct file system APIs.
- Every disk write must validate paths against *path traversal* and persist state atomically.
- State changes occur exclusively through validated transitions in the deterministic FSM.

## Consequences

Not recorded at decision time.

**Amendment (2026-12-14):** documentation now matches the 6 production projects that `ArchitectureBoundaryTests` already enforce. The `Application/` vs `Engine/` split inside `Factory.Orchestrator` is enforced at the source level (namespaces/usings), not at the assembly level, because both layers ship in one assembly.

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.

### Amendment (2026-12-14) Verification Criteria

1. `dotnet build SoftwareFactory.slnx` with **0 warnings, 0 errors**.
2. `dotnet test SoftwareFactory.slnx --no-build` 100% green, with `ArchitectureBoundaryTests` covering:
   - `Factory.Core` forbidden references: `FactoryCore_MustNotReferenceForbiddenAssemblies`.
   - `Factory.Infrastructure` and `Factory.Agents` never referencing each other nor `Factory.Orchestrator`: `FactoryInfrastructure_And_FactoryAgents_MustNotReferenceEachOther`.
   - `Factory.Orchestrator/Engine` depending only on `Factory.Core` and the BCL: `OrchestratorEngine_SourceMustDependOnlyOnFactoryCoreAndBcl`.
   - No library/engine project referencing `Factory.Cli`, `Factory.Mcp`, `Spectre.Console`, `OpenTelemetry` or `ModelContextProtocol`; `Factory.Cli` and `Factory.Mcp` not referencing each other; `ModelContextProtocol` absent from `Factory.Cli`; `Spectre.Console` absent from `Factory.Mcp`; LLM provider SDKs absent from both Composition Roots, `Factory.Core` and `Factory.Orchestrator`: `InternalProjects_MustNotReferenceFactoryCli_AndCliMustNotReferenceLlmProviderSdksDirectly`.
