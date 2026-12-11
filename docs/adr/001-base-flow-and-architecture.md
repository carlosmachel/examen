# ADR-001: Flow with Two Human Gates and Four-Project Architecture (.NET)

- **Status:** Accepted
- **Date:** 2026-11-26
- **Related:** None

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

### Alternatives Considered

- **Three formal human gates from the start:** discarded at this stage to reduce operational friction and unnecessary intermediate states, keeping the automatic stop on the failure ceiling as the protection mechanism.
- **Free orchestration controlled by an LLM:** discarded because it compromises predictability, auditability and token-free testability.

### Implementation Constraints

- `Factory.Core` cannot reference AI SDKs, `System.Diagnostics.Process` or direct file system APIs.
- Every disk write must validate paths against *path traversal* and persist state atomically.
- State changes occur exclusively through validated transitions in the deterministic FSM.

## Consequences

Not recorded at decision time.

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
