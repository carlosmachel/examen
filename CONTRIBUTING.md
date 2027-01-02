# Contributing to Examen

Thanks for your interest in Examen. This project keeps a strict quality floor: every change must build with zero warnings, keep the full offline test suite green, and respect the architecture boundaries described below. Please read this guide, [AGENTS.md](AGENTS.md) and [docs/CODING-STANDARDS.md](docs/CODING-STANDARDS.md) before opening a pull request.

## 1. Clean-Room Rules

Examen is a **clean-room** implementation.

- Never copy, paraphrase or reuse code, prompts, rule sets, configuration, names or identifiers from external commercial projects or proprietary products.
- Design from first principles and public specifications only (for example the MCP specification, the official `ModelContextProtocol` C# SDK documentation, and .NET documentation).
- If you are unsure whether something counts as reuse, open an issue and ask before writing the code.

## 2. Build & Test Verification

Every pull request must pass both commands locally before review:

```bash
# 0 warnings, 0 errors (TreatWarningsAsErrors=true, SonarAnalyzer.CSharp)
dotnet build Examen.slnx --no-incremental

# 100% green, deterministic and offline
dotnet test Examen.slnx --no-build
```

The same commands run in CI (`.github/workflows/ci.yml`) on every push and pull request to `main`.

- Tests must be deterministic and offline: no live API keys, no network calls, no dependence on wall-clock timing. Use `ScriptedFakeChatClient`, `--stub` and temporary workspaces cleaned up in `Dispose`.
- Every bug fix needs a regression test that proves the failure mode stays fixed.

## 3. Architecture Boundaries

The project boundaries are enforced by `tests/Examen.Tests/ArchitectureBoundaryTests.cs`, and the build enforces the maintainability floor:

- `Examen.Core` stays pure: no `System.IO`, `System.Diagnostics.Process`, AI SDKs or `Spectre.Console`.
- `Examen.Infrastructure` and `Examen.Agents` never reference each other.
- `Examen.Cli` is the sole executable Composition Root. It may reference `Examen.Mcp` only from `Program.cs` for direct MCP dispatch, before any CLI or `Spectre.Console` output. `Examen.Mcp` is a library and the only project that references `ModelContextProtocol`; it never references `Examen.Cli` or `Spectre.Console`. Neither `Examen.Cli` nor `Examen.Mcp` may directly reference LLM provider SDKs. MCP protocol stdout contains only protocol frames, without CLI/`Spectre.Console` output.
- `Examen.Orchestrator` splits `Application/` (use cases shared by CLI and MCP) from the pure `Engine/` (`WorkflowEngine`, which depends only on `Examen.Core` and the BCL).
- Cognitive complexity `S3776 <= 15` is a build error in `src/`. Refactor into small, cohesive methods or classes instead of suppressing it.
- **Zero `#pragma warning disable`** and no `.editorconfig` suppressions to hide analyzer warnings (`S3776`, `S107`, `S1144`, `CA*`). The only exception is a narrowly scoped `#pragma warning disable OPENAI001` around official `[Experimental("OPENAI001")]` OpenAI Responses API calls in `Examen.Agents/Providers`.

## 4. Architecture Decision Records (ADRs)

Significant design changes start with an ADR under `docs/adr/`.

- Follow [`docs/adr/TEMPLATE.md`](docs/adr/TEMPLATE.md) and the ADR rules in [`docs/CODING-STANDARDS.md`](docs/CODING-STANDARDS.md), section 6.
- ADRs are written in English, with the header bullets `Status` / `Date` / `Related`, then `Context`, `Decision`, `Consequences` and `Verification Criteria`, in that order.
- Every "must/only/never" in `Decision` must appear in `Verification Criteria` as a test or a deterministic check.
- A translation or format change never amends a decision. Amendments need a new ADR or an explicit amendment note.

## 5. Commits & Pull Requests

- Use [Conventional Commits](https://www.conventionalcommits.org/), following the style in `git log` (for example `feat(core,cli): ... (ADR-0NN)`).
- Commits must **not** include AI attribution trailers (`Co-Authored-By` for an AI tool, `Generated with ...`, or similar), whichever tool or agent wrote the change.
- Keep each pull request focused on one ADR or one fix, and fill in the pull request template.
