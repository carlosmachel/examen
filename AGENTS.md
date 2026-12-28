# AGENTS.md — Guidelines for Coding Agents in Examen

Before editing any file in this repository:
1. Read [docs/CODING-STANDARDS.md](docs/CODING-STANDARDS.md) and the relevant ADRs under `docs/adr/`.
2. Respect all project boundaries enforced by `tests/Examen.Tests/ArchitectureBoundaryTests.cs`:
   - `Examen.Core` stays 100% pure (no `System.IO`, `System.Diagnostics.Process`, or AI SDKs).
   - `Examen.Infrastructure` and `Examen.Agents` never reference each other.
   - `Examen.Cli` (TUI, `Spectre.Console`) is the sole executable Composition Root. It may reference `Examen.Mcp` only from `Program.cs` for direct MCP dispatch, before any CLI or `Spectre.Console` output. `Examen.Mcp` is a library and the only project that references `ModelContextProtocol`; it never references `Examen.Cli` or `Spectre.Console`. Neither `Examen.Cli` nor `Examen.Mcp` may directly reference LLM provider SDKs. MCP protocol stdout contains only protocol frames, without CLI/`Spectre.Console` output.
   - `Examen.Orchestrator` splits `Application/` (use cases shared by CLI and MCP) from the pure `Engine/` (`WorkflowEngine`, depending only on `Examen.Core` and the BCL).
3. Do **not** add `#pragma warning disable` or `.editorconfig` suppressions to hide analyzer warnings (`S3776` cognitive complexity, `S107`, `S1144`, `CA*`). Refactor complex code into small, cohesive methods/classes instead (exception: narrowly scoped `#pragma warning disable OPENAI001` strictly for official `[Experimental("OPENAI001")]` OpenAI Responses API calls in `Examen.Agents/Providers`).
4. Keep tests deterministic and offline (no live API keys), and add regression tests for every bug fix.
5. Always verify both commands before reporting completion:
   - `dotnet build Examen.slnx` (**0 Warnings, 0 Errors**)
   - `dotnet test Examen.slnx --no-build` (**100% passing**)
6. When writing or editing an ADR, follow `docs/adr/TEMPLATE.md` and the ADR rules in `docs/CODING-STANDARDS.md` section 6.

## Commit conventions

- Use Conventional Commits, following the style in `git log` (e.g. `feat(core,cli): ... (ADR-0NN)`).
- Commits must not include AI attribution trailers (Co-Authored-By, Generated with, etc.), regardless of which agent makes the commit.
