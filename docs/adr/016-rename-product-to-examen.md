# ADR-016: Product Rename from SoftwareFactory to Examen

- **Status:** Accepted
- **Date:** 2026-12-14
- **Related:** ADR-001 (Base Flow and Topology), ADR-004 (`Factory.Cli` Composition Root), ADR-008 (Multi-Provider LLM Registry), ADR-010 (Git Worktree Isolation), ADR-011 (OpenTelemetry & FinOps), ADR-012 (`Factory.Mcp` Server), ADR-013 (MCP Elicitation), ADR-015 (Verify on Budget Exhaustion)

## Context

The project started under the working name `SoftwareFactory` (`carlosmachel/software-factory`, `SoftwareFactory.slnx`, `Factory.*` namespaces, `FACTORY_*` environment variables, and `factory_*` MCP primitives). As the project moves from internal lab milestones toward public open-source positioning and field validation, it needs a distinctive, searchable, collision-free product name:

- **Examen** (Latin for the pointer of a balance: *"code only gets in when the scale is level"*).
- The name is unambiguous in search, readable across English/Spanish/Portuguese, free on NuGet, and unused in the AI coding-agent / deterministic harness niche.

Because the repository is pre-1.0 (`v0.5.0`) with zero external NuGet or MCP consumers, carrying dual names (`examen` repo + `factory` CLI + `FACTORY_*` env vars + `Factory.*` namespaces) would create needless cognitive friction in documentation, videos, and client configurations.

## Decision

Perform a single clean-cut rename from **SoftwareFactory** to **Examen**, without maintaining legacy `FACTORY_*` environment aliases or dual product names in production code:

1. **Solution, Projects, Assemblies & Namespaces:**
   - `SoftwareFactory.slnx` must be renamed to `Examen.slnx`.
   - The six production projects and one test project must be renamed to `src/Examen.Core`, `src/Examen.Infrastructure`, `src/Examen.Agents`, `src/Examen.Orchestrator`, `src/Examen.Cli`, `src/Examen.Mcp`, and `tests/Examen.Tests`, with matching root namespaces (`Examen.*`).
   - Every project must keep the default `<AssemblyName>` equal to its project name (`Examen.Core`, `Examen.Cli`, `Examen.Mcp`, etc.) so assembly names, namespaces, `InternalsVisibleTo`, stack traces, and `ArchitectureBoundaryTests` remain aligned. When packaged as a `dotnet tool` in the future, the CLI command names (`examen`, `examen-mcp`) will be exposed via `<ToolCommandName>` rather than overriding `<AssemblyName>`.
   - Product-prefixed types (`FactoryCliApp`, `FactoryTelemetry`, `FactoryMcpTools`, `FactoryWorkItemApplicationService`, etc.) must be renamed to `Examen*`. GoF design-pattern names (`AzureOpenAiChatClientFactory`, `LlmChatClientFactory`, `AIFunctionFactory`, etc.) must keep their `*Factory` suffix.

2. **Environment Variables (Clean Cut, Zero `FACTORY_*` Fallbacks):**
   - `FACTORY_LLM_*` becomes `EXAMEN_LLM_*`.
   - `FACTORY_{GRILL|CODING|REVIEW}_LLM_*` becomes `EXAMEN_{GRILL|CODING|REVIEW}_LLM_*`.
   - `FACTORY_MCP_HITL_MODE` becomes `EXAMEN_MCP_HITL_MODE`.
   - `FACTORY_MCP_ALLOWED_SMOKE_COMMANDS` becomes `EXAMEN_MCP_ALLOWED_SMOKE_COMMANDS`.
   - Third-party/standard environment variables (`AZURE_OPENAI_*`, `OPENAI_*`, `OTEL_*`) remain unchanged.
   - `SecretEnvironmentPolicy` must define `ExamenLlmApiKeyEnvVar = "EXAMEN_LLM_API_KEY"` and continue stripping all `*_API_KEY`, `*_TOKEN`, `*_SECRET`, and `*_PASSWORD` variables from child processes.

3. **MCP Server (`Examen.Mcp`):**
   - `ServerInfo.Name` must be `"Examen"`.
   - The 10 tools must be renamed from `factory_*` to `examen_*` (`examen_init`, `examen_approve_spec`, `examen_run`, `examen_status`, `examen_diff`, `examen_smoke_test`, `examen_accept`, `examen_request_changes`, `examen_resume`, `examen_reject`).
   - The 2 prompts must be renamed to `examen_grill_protocol` and `examen_acceptance_protocol`.
   - The 2 resources must use `examen://guides/grill-spec-template` and `examen://guides/workflow-rules` (embedded resources under `Examen.Mcp.Guides.*`), and HITL elicitation prompts must reference `Examen`.

4. **Git Isolation, Snapshot Persistence & OpenTelemetry:**
   - Isolated worktree branches must use `examen/<sanitizedId>`, synced Spec/ADR commits must use `examen(<id>): sync approved spec and ADR`, and fallback Git identity must be `"Examen"` / `"examen@local"`.
   - `WorkItemSnapshot` JSON schema remains backward-compatible with existing persisted state files.
   - `ExamenTelemetry` must use `SourceName = "Examen"`, `MeterName = "Examen"`, `DefaultServiceName = "Examen"`, and `examen.*` tags/metrics/spans (`gen_ai.*` OpenTelemetry semantic conventions remain unchanged).

5. **Repository, Active Docs & Historical ADRs:**
   - The GitHub repository must be renamed from `carlosmachel/software-factory` to `carlosmachel/examen`.
   - CI (`.github/workflows/ci.yml`), `README.md` (noting *"formerly SoftwareFactory"*), `CONTRIBUTING.md`, `AGENTS.md`, `CLAUDE.md`, `docs/CODING-STANDARDS.md`, and `.github/` templates must be updated to `Examen`.
   - Historical ADRs (`docs/adr/001-*.md` through `docs/adr/015-*.md`) must **never** be rewritten; they preserve the historical names from when those decisions were made.

6. **Zero Legacy Product Tokens in `src/`:**
   - No file under `src/` may retain `"SoftwareFactory"`, `"FACTORY_"`, `"factory_"`, `"factory://"`, or `"software-factory@local"`.

## Consequences

- **Positive:** Single cohesive brand across repository, solution, CLI, MCP server, telemetry, and NuGet namespace; avoids maintaining fallback aliases or confusing newcomers across two names.
- **Trade-offs / Breaking Change:** Pre-1.0 breaking rename over `v0.5.0` (existing local `--state-dir` branches named `factory/<id>` or env vars named `FACTORY_*` are not migrated automatically; next release will be `v0.6.0`).

## Verification Criteria

1. `dotnet build Examen.slnx --no-incremental` succeeds with **0 warnings, 0 errors**.
2. `dotnet test Examen.slnx --no-build` passes **100%** (`>= 436` deterministic offline tests), including:
   - Updated `ArchitectureBoundaryTests` enforcing all layer/SDK/stdout/elicitation/analyzer boundaries across the 6 `Examen.*` production projects (`Examen.Core`, `Examen.Infrastructure`, `Examen.Agents`, `Examen.Orchestrator`, `Examen.Cli`, `Examen.Mcp`).
   - A boundary test verifying that no source file under `src/` contains legacy product tokens (`"SoftwareFactory"`, `"FACTORY_"`, `"factory_"`, `"factory://"`, `"software-factory@local"`).
   - Tests covering `EXAMEN_LLM_*`, `EXAMEN_MCP_*`, `examen_*` MCP tools/prompts, `examen://guides/*`, `examen/<id>` branches, and `"Examen"` / `examen.*` telemetry.
3. `git diff` over `docs/adr/001-*.md` through `docs/adr/015-*.md` is empty.
4. `src/` and `tests/` contain only `Examen.*` project directories (no leftover `Factory.*` directories).
5. Zero `#pragma warning disable` (other than `OPENAI001` in `src/Examen.Agents/Providers/`), zero `[SuppressMessage]`, and `.editorconfig` remains unchanged.
