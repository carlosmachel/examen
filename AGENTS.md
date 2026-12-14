# AGENTS.md — Guidelines for Coding Agents in SoftwareFactory

Before editing any file in this repository:
1. Read [docs/CODING-STANDARDS.md](docs/CODING-STANDARDS.md) and the relevant ADRs under `docs/adr/`.
2. Respect all project boundaries enforced by `tests/Factory.Tests/ArchitectureBoundaryTests.cs`:
   - `Factory.Core` stays 100% pure (no `System.IO`, `System.Diagnostics.Process`, or AI SDKs).
   - `Factory.Infrastructure` and `Factory.Agents` never reference each other.
   - `Factory.Cli` (TUI, `Spectre.Console`) and `Factory.Mcp` (MCP stdio server) are the only two Composition Roots; neither references the other nor any LLM provider SDK directly. `ModelContextProtocol` is isolated to `Factory.Mcp`, which has zero `Spectre.Console` references.
   - `Factory.Orchestrator` splits `Application/` (use cases shared by CLI and MCP) from the pure `Engine/` (`WorkflowEngine`, depending only on `Factory.Core` and the BCL).
3. Do **not** add `#pragma warning disable` or `.editorconfig` suppressions to hide analyzer warnings (`S3776` cognitive complexity, `S107`, `S1144`, `CA*`). Refactor complex code into small, cohesive methods/classes instead (exception: narrowly scoped `#pragma warning disable OPENAI001` strictly for official `[Experimental("OPENAI001")]` OpenAI Responses API calls in `Factory.Agents/Providers`).
4. Keep tests deterministic and offline (no live API keys), and add regression tests for every bug fix.
5. Always verify both commands before reporting completion:
   - `dotnet build SoftwareFactory.slnx` (**0 Warnings, 0 Errors**)
   - `dotnet test SoftwareFactory.slnx --no-build` (**100% passing**)
6. When writing or editing an ADR, follow `docs/adr/TEMPLATE.md` and the ADR rules in `docs/CODING-STANDARDS.md` section 6.

## Commit conventions

- Use Conventional Commits, following the style in `git log` (e.g. `feat(core,cli): ... (ADR-0NN)`).
- Commits must not include AI attribution trailers (Co-Authored-By, Generated with, etc.), regardless of which agent makes the commit.
