# SoftwareFactory — Coding Standards & Maintainability Floor

This repository follows a Clean Room C# / .NET 10 architecture enforced both by `ArchitectureBoundaryTests` and build-time static analysis (`TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, and `SonarAnalyzer.CSharp`).

## 1. Project Boundaries (ADR-001 as amended 2026-12-14, ADR-004, ADR-012, ADR-013)
Six production projects: four library/engine projects and two thin executable Composition Roots (`Factory.Cli`, `Factory.Mcp`).
- **`Factory.Core`**: Pure domain model, deterministic FSM (`WorkItemContext`), and port interfaces. Zero references to `System.IO`, `System.Diagnostics.Process`, AI SDKs, `Spectre.Console`, or any other solution project.
- **`Factory.Infrastructure`**: Deterministic OS/filesystem adapters (`SafePathGuard`, `JsonFileWorkItemStore`, `ProcessBuildVerifier`). Must never reference `Factory.Agents`, `Factory.Orchestrator`, `Factory.Cli`, `Factory.Mcp`, AI SDKs, `ModelContextProtocol`, or `Spectre.Console`.
- **`Factory.Agents`**: LLM agents (`NativeLlmCodingAgent`, `NativeGrillAgent`), ACI tools (`WorkspaceAciToolkit`), and provider registry (`LlmChatClientRegistry`). Must never reference `Factory.Infrastructure`, `Factory.Orchestrator`, `Factory.Cli`, `Factory.Mcp`, `ModelContextProtocol`, or `Spectre.Console`.
- **`Factory.Orchestrator`**: Split into `Application/` (use-case services shared by both Composition Roots, which may compose `Factory.Infrastructure` and `Factory.Agents`) and the pure `Engine/` (deterministic `WorkflowEngine`, whose source depends only on `Factory.Core` and the BCL). Must never reference `Factory.Cli`, `Factory.Mcp`, LLM provider SDKs, `ModelContextProtocol`, or `Spectre.Console`.
- **`Factory.Cli`** (ADR-004): Composition Root and TUI (`Spectre.Console`). Must never reference `Factory.Mcp`, `ModelContextProtocol`, or LLM provider SDKs (`Azure.AI.OpenAI`, `Azure.Identity`, `Microsoft.Extensions.AI.OpenAI`, `OpenAI`) directly and must never own domain transition rules.
- **`Factory.Mcp`** (ADR-012, ADR-013): MCP stdio server Composition Root and the only project that references `ModelContextProtocol`. Must never reference `Factory.Cli`, `Spectre.Console`, or LLM provider SDKs directly, must never write to stdout, and must never own domain transition rules.

## 2. Maintainability & Decomposition
- **Cognitive Complexity <= 15 (`S3776`):** Enforced as a build error in `src/`. Never disable `S3776` or add `#pragma warning disable` to hide complex methods — decompose into short, cohesive private helpers or dedicated classes.
- **Method & File Size Targets:** Aim for methods <= ~40 lines and focused files/classes <= ~350 lines. Prefer *guard clauses* and *early returns* over deeply nested `if`/`else` trees.
- **Clean Parameters & Dead Code:** Keep parameter lists lean (`S107` — group cohesive parameters into records/options) and leave zero unused variables, parameters, or dead private members (`S1144`, `S1481`, `S1172`).

## 3. Comments
- Comments must explain **why** (invariants, non-obvious trade-offs, security boundaries), never **what** the code does.
- If a method needs section comments to separate phases, extract well-named submethods instead.

## 4. Security & Hygiene
- **Zero Secret Leakage:** Never print or log API keys or credentials; redact secrets in `ToString()` / `PrintMembers` (see `LlmProviderOptions`).
- **Workspace Confinement:** All workspace filesystem access MUST pass through `IWorkspacePathGuard` / `SafePathGuard` (blocking path traversal, symlink escapes, and `.git/`/`bin/`/`obj/`). Control Plane (`--state-dir`) and Data Plane (`--workspace`) must remain physically disjoint.
- **Least Privilege for Agents:** Read-only agents (`IGrillAgent`) receive strictly `list_files` and `read_file`; coding agents never receive shell/build/test tools.

## 5. Testing
- All tests in `tests/Factory.Tests` must be deterministic and offline (no live API keys or network calls; use `ScriptedFakeChatClient`, `--stub`, and temp workspaces cleaned up in `Dispose`).
- Every bug fix requires a regression test proving the failure mode stays fixed.
- Tests never depend on wall-clock timing. CLI tests build `FactoryCliApp` only through the test helper (`tests/Factory.Tests/TestCliApp.cs`), which disables progress ticks.
- Before considering any change done, `dotnet build SoftwareFactory.slnx` (0 warnings, 0 errors) and `dotnet test SoftwareFactory.slnx --no-build` must both pass completely.

## 6. Architecture Decision Records
- ADRs under `docs/adr/` are written in **English**.
- Every ADR follows [`docs/adr/TEMPLATE.md`](adr/TEMPLATE.md): header bullets `Status` / `Date` / `Related`, then the sections `Context`, `Decision`, `Consequences` and `Verification Criteria`, in that order. `Status` is `Proposed`, `Accepted` or `Superseded`.
- Every "must/only/never" in `Decision` appears in `Verification Criteria` as a verifiable criterion (a test or a deterministic check).
- A translation or format change never amends a decision. Amendments require a new ADR or an explicit amendment note.
