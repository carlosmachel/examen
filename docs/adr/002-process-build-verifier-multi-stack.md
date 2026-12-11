# ADR-002: Deterministic Verification Gate via OS Process and Multi-Stack Adaptability

- **Status:** Accepted
- **Date:** 2026-11-26
- **Related:** None

## Context

`SoftwareFactory.sln` has a deterministic state machine, atomic persistence and protection against *path traversal* in .NET 10 (`ADR-001`), but it still needs real verification on the operating system (starting with `dotnet build` and `dotnet test`) without trusting the agent's textual response, without leaking `System.Diagnostics.Process` into `Factory.Core`, without bloating `WorkItemContext.json` with raw logs, and keeping the core agnostic to support future stacks (such as .NET/Blazor, Rust/Tauri, Node/Frontend, Python and fullstack scenarios).

## Decision

1. **Agnostic Port in `Factory.Core` and Typed Models:**
   - Define in `Factory.Core` the verification contract and the target/step/result/evidence types in stack-neutral terms (target/execution directory, explicit steps with arguments, `Succeeded`, `ExitCode`, `TimedOut`, `Duration`, lean summary/header and log reference), with no references to `System.Diagnostics.Process`, specific commands (`dotnet`, `cargo`, `npm`, `pytest`) or filesystem APIs.
   - Structure the `WorkItem` / execution target contract so that the corresponding stack or adapter can be associated without coupling the domain to ecosystem-specific files (`.sln`, `package.json`, `Cargo.toml`, `pyproject.toml`).

2. **Concrete Per-Stack Adapters in `Factory.Infrastructure` (Starting with .NET):**
   - Implement in `Factory.Infrastructure` the OS-process verification adapter for `.NET` (`dotnet build` and `dotnet test` in explicit steps).
   - Keep the structure open to add dedicated adapters for other stacks in the future (e.g. `Node/Frontend`, `Blazor`, `Rust/Tauri`, `Python`) without changing state rules in `Factory.Core`.

3. **Isolated Execution, Timeout and Process Tree Termination:**
   - Configure `ProcessStartInfo` with `UseShellExecute = false`, `CreateNoWindow = true`, an explicit `ArgumentList` (no vulnerable command-string concatenation) and a `WorkingDirectory` validated against the allowed workspace (`SafePathGuard`), failing in a controlled way if the directory is invalid or out of scope.
   - Support `CancellationToken` and a configurable `timeout` (via `CancellationTokenSource.CreateLinkedTokenSource`), terminating the process and child processes with `Kill(entireProcessTree: true)` on timeout or cancellation.

4. **No Raw Log in `WorkItemContext.json`: Log Reference, Lean Summary and Evidence:**
   - Consume `StandardOutput` and `StandardError` asynchronously before `WaitForExitAsync` completes to avoid buffer *deadlock*.
   - **Do not persist raw or extensive logs inside `WorkItemContext.json`.** The state/evidence must store only the objective result (`Succeeded`, `ExitCode`, `TimedOut`, `Duration`), a lean header/summary (status, command and relevant diagnostic excerpt) and the reference to the log file path on disk (when generated).
   - Handle failures when writing the log file safely so as not to bring down the main verification, recording what happened without breaking the flow.
   - In scenarios involving multiple parts or layers (e.g. backend and frontend), require evidence of the corresponding verifications for Human Checkpoint 2 acceptance.

### Alternatives Considered

- **Save the complete raw log inside `WorkItemContext.json`:** discarded because it bloats the state file, degrades atomic read/write and pollutes the context passed to the flow.
- **Couple the `Factory.Core` contract directly to `dotnet build` / `dotnet test`:** discarded because it would make it harder to evolve the factory to Blazor, Rust/Tauri, Node frontend or other stack projects without refactoring the domain.
- **Trust the agent's claim that build and tests passed:** discarded because it violates independent, deterministic verification via the operating system.
- **Implement adapters for all stacks (Node, Rust, Python) right away:** discarded to avoid premature complexity before validating the `.NET` adapter on `SoftwareFactory.sln` and on the `Repo2Mermaid` guinea pig.

### Implementation Constraints

- `Factory.Core` cannot reference `System.Diagnostics.Process`, AI SDKs or direct file system APIs.
- `WorkingDirectory` must be validated with `SafePathGuard` / path normalization before starting the process, returning a controlled failure without an unhandled exception when invalid.
- Child processes must be terminated on timeout or cancellation (`Kill(entireProcessTree: true)`).
- `WorkItemContext.json` cannot receive raw logs; it must contain only a lean summary/header and a log file reference (with safe handling if writing the log fails).

## Consequences

Not recorded at decision time.

## Verification Criteria

Not recorded at decision time (pre-standard ADR). This section was added during the 2026-12-11 ADR standardization and does not amend the decision; enforcement lives in the existing test suite.
