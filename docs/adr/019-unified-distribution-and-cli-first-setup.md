# ADR-019: Unified Single-Binary Distribution, Portable Workspace State, and CLI-First Agent Setup

- **Status:** Accepted
- **Date:** 2026-12-16
- **Related:** ADR-001 (Base Flow and Topology), ADR-004 (CLI Composition Root), ADR-008 (Provider Registry & Plane Separation), ADR-010 (Git Worktree Isolation), ADR-012 (MCP Server), ADR-013 (MCP HITL Elicitation), ADR-016 (Rename to Examen), ADR-018 (Long-Running MCP Execution & Concurrency Safety)

## Context

Field validation across real Marco 6 tickets exposed four adoption and UX barriers preventing external developers and coding-agent users from using Examen without cloning the source repository:

1. **CLI + Skill vs. MCP asymmetry across clients:** In a controlled field comparison (`WI-CRT-02` vs. `WI-CRT-03`), running shell-capable agents (`agy`, Claude Code) against raw `Examen.Mcp` caused frequent permission prompts for `examen_run_status` polling and 3-minute timeouts on `examen_approve_spec`/`examen_accept` because CLI agent hosts advertise `elicitation` without rendering interactive forms. By contrast, a CLI + Skill workflow using native background execution and instructions to seek human approval eliminated polling interruptions and enabled local diagnosis in that field run. This observation does not establish a technical authorization boundary. `Examen.Mcp` remains high-value specifically for shell-less clients and IDEs with native form elicitation (VS Code Copilot Agent, Claude Desktop, Cursor).
2. **Split binaries & .NET SDK prerequisite:** External users currently must clone `carlosmachel/examen`, build from source using the .NET 10 SDK, and launch `Examen.Cli` and `Examen.Mcp` separately. Target users working in Python, Go, Rust, Node, or .NET should install a single `examen` executable without cloning the repository or installing the .NET SDK.
3. **Hardcoded absolute paths in commands & plugins:** Requiring `--workspace` and `--state-dir` on every CLI command forces machine-specific paths into agent rules/plugins (preventing teams from committing `.agents/` or `.claude/` to shared Git repositories).
4. **Greenfield & Brownfield onboarding friction:** Greenfield folders lack an initial Git repository or `HEAD` commit (causing `git worktree` in ADR-010 to fail), and new users should not need to know internal terminology (`WI-001`, "Grill") to start using Examen from their coding agent.

**Amendment (2026-12-18):** Clarify that CLI + Skill HITL relies on the agent following instructions, rather than technically enforcing human authorization. This accepts the limitation for ADR-019; it does not change the FSM transitions or introduce an isolation mechanism.

**Amendment (2026-12-18):** Retire the unused Orchestrator walkthrough executable so the CLI is the sole executable project. This supersedes ADR-012's exception for the walkthrough in the MCP stdout source guard; the remaining Orchestrator source is subject to that guard.

**Amendment (2026-12-21):** Name setup result indicators for Git initialization and initial commit creation as actions performed by the current invocation, not as repository-state indicators.

**Amendment (2026-12-22):** Add the Examen MCP entry to existing client configuration without discarding other servers or unrelated settings; preserve conflicting Examen entries unless explicitly replaced.

**Amendment (2026-12-22):** Make setup target selection repeatable and data-driven. The built-in agent-client profiles are `agy`, `claude` (Claude Code), `opencode`, and `github-copilot` (GitHub Copilot CLI); default and `--agent all` select all profiles, while explicit IDs may be repeated and are deduplicated case-insensitively. `all` cannot be combined with explicit IDs. Each profile owns its assets and MCP path/schema; DeepSeek remains an LLM provider, not an agent-client profile. OpenCode uses the V2 `mcp.servers` local-server schema, reuses the effective existing root or `.opencode/` JSON/JSONC config, and creates new config at `.opencode/opencode.json`. GitHub Copilot CLI uses `.github/mcp.json` with its documented local-server schema.

**Amendment (2026-12-28):** Align analyzer-suppression verification with the repository's narrowly scoped exception for `#pragma warning disable OPENAI001` strictly inside `Examen.Agents/Providers` for official `[Experimental("OPENAI001")]` OpenAI Responses API calls.

## Decision

### 1. Unified Single-Binary Host (`Examen.Cli` as `examen` + `Examen.Mcp` as Library)
- Keep the exact **6 production projects** in `Examen.slnx`:
  - Update `src/Examen.Cli/Examen.Cli.csproj` (remaining the sole `Exe` project) with `<AssemblyName>examen</AssemblyName>`, `<ProjectReference Include="..\Examen.Mcp\Examen.Mcp.csproj" />`, and `<IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>` for single-file self-contained publishing. Explicitly **do not** enable `PublishTrimmed` or `PublishAot` so `ModelContextProtocol` and `Spectre.Console` reflection stay reliable.
  - Change `src/Examen.Mcp/Examen.Mcp.csproj` to `<OutputType>Library</OutputType>` and remove `src/Examen.Mcp/Program.cs`. `Examen.Mcp` must remain completely isolated (never referencing `Examen.Cli` or `Spectre.Console`, and continuing to pass `McpProcessCode_MustNeverWriteToStdout`).
  - Change `src/Examen.Orchestrator/Examen.Orchestrator.csproj` to a library and remove its walkthrough `Program.cs`. Preserve `SimulatedBuildVerifier`, which is used by existing tests. Remove the walkthrough exception from the MCP stdout source guard without excluding any other Orchestrator source.
- Update `src/Examen.Cli/Program.cs` (~20 lines) to dispatch `args.Length > 0 && string.Equals(args[0], "mcp", StringComparison.OrdinalIgnoreCase)` directly to `ExamenMcpHostBuilder.CreateStdioHostBuilder(args[1..]).Build().RunAsync()` **before** constructing `ExamenCliApp` or writing anything to `Console.Out` / `Spectre.Console` (preserving ADR-012 pure-`stdout` JSON-RPC framing). All other invocations pass through `ExamenCliApp.RunAsync`.
- Add `--version` and `-v` handling in `ExamenCliApp` returning `AssemblyInformationalVersionAttribute` (falling back to the assembly version) with exit code `0`.
- Update `tests/Examen.Tests/ArchitectureBoundaryTests.cs`:
  - Assert that both `"examen"` (the `Examen.Cli` assembly name) and `"Examen.Cli"` are absent from `Examen.Core`, `Examen.Infrastructure`, `Examen.Agents`, `Examen.Orchestrator`, and `Examen.Mcp`.
  - Replace the whole-assembly `Assert.DoesNotContain("Examen.Mcp", cliRefs)` check with a deterministic source-level boundary guard enforcing that **only** `src/Examen.Cli/Program.cs` may reference `Examen.Mcp`, `src/Examen.Cli/Program.cs` must never call `Console.Write*` or reference `Spectre.Console`, and **no other file** in `src/Examen.Cli/` may reference `Examen.Mcp` or `ModelContextProtocol`.

### 2. Portable Workspace & Control-Plane Defaults (`Examen.Orchestrator.Application` + `Examen.Cli`)
- Add `WorkspaceDefaultsResolver` in `Examen.Orchestrator.Application`:
  - **`--workspace` resolution precedence:** explicit `--workspace` -> `EXAMEN_WORKSPACE` environment variable -> deterministic upward walk from `workingDirectory` locating `.git` (directory or file, supporting Git worktrees). When no Git repository is found for a command requiring a workspace, fail cleanly (`CliUsageException` / `ExamenInputValidationException`) guiding the user to pass `--workspace` or run `examen setup`.
  - **`--state-dir` resolution precedence:** explicit `--state-dir` -> `EXAMEN_STATE_DIR` environment variable -> `<DefaultStateBase>/states/<sanitizedRepoName>-<sha256Prefix12>`, where `<DefaultStateBase>` is `~/.examen` (`SpecialFolder.UserProfile` + `.examen`) on macOS/Linux and `%LOCALAPPDATA%\examen` (`SpecialFolder.LocalApplicationData` + `examen`) on Windows, and `<sha256Prefix12>` is the first 12 lowercase hex characters of the SHA-256 hash of the canonical workspace path.
  - Every resolved `(workspace, stateDir)` pair MUST pass through `ControlDataPlaneGuard.ValidateAndResolve` (preserving ADR-008 fail-closed Control/Data Plane isolation).
- Inject an optional `Func<string>? getCurrentDirectory = null` dependency into `ExamenCliApp` (and pass a controlled default or explicit helper in `tests/Examen.Tests/TestCliApp.cs`) so unit tests remain 100% deterministic and isolated from the host repository directory.
- Make `--workspace` and `--state-dir` optional across CLI subcommands (`init`, `approve-spec`, `run`, `status`, `diff`, `accept`, `request-changes`, `resume`, `reject`, `grill`, `revise-spec`) whenever defaults resolve cleanly, while keeping explicit flags 100% backward compatible.

### 3. Project Onboarding Command (`examen setup` — Greenfield & Brownfield)
- Add `examen setup [--workspace <dir>] [--agent agy|claude|opencode|github-copilot|all]... [--stack dotnet|python|go|rust|node] [--with-mcp] [--force] [--json]`:
  - Defaults: `--workspace` defaults to current working directory; `--agent` defaults to all built-in profiles.
  - **Greenfield mode** (directory without `.git`, or Git repo missing `HEAD`):
    - Initialize Git (`git init -b main`, falling back to `git init` if unsupported) when `.git` is absent.
    - Ensure `.gitignore` includes local secret entries (`.env`, `.env.local`, `.examen.local.json`) and **never** adds `.agents/` or `.claude/` so team agent configuration stays version-controlled.
    - When `git rev-parse --verify HEAD` fails (no initial commit), create a minimal `README.md` (only if absent) and stage/commit **only** the bootstrap `.gitignore`/`README.md` (`chore: initialize repository for Examen`) so ADR-010 `git worktree` creation succeeds immediately. Never stage or commit unrelated pre-existing files.
  - **Brownfield mode** (existing Git repo with valid `HEAD`):
    - Never create commits or alter existing application source files.
    - Deterministically detect project stack from root markers (`*.slnx`/`*.sln`/`*.csproj` -> `dotnet`, `pyproject.toml`/`requirements.txt` -> `python`, `go.mod` -> `go`, `Cargo.toml` -> `rust`, `package.json` -> `node`), check host toolchain availability on `PATH`, and note honestly when `dotnet` is the currently active built-in `IVerificationAdapter`.
  - **Portable, team-committable agent assets (zero hardcoded paths, zero secrets):**
    - `--agent agy` or `all`: generates `.agents/plugins/examen/plugin.json`, `.agents/plugins/examen/rules/AGENTS.md`, and `.agents/plugins/examen/skills/examen-cli/SKILL.md`.
    - `--agent claude` or `all`: generates `.claude/skills/examen-cli/SKILL.md`.
    - `--agent opencode` or `all`: generates `.opencode/skills/examen-cli/SKILL.md`.
    - `--agent github-copilot` or `all`: generates `.github/copilot-instructions.md` and `.github/skills/examen-cli/SKILL.md`.
    - `--agent` is repeatable, normalizes IDs case-insensitively, and deduplicates targets deterministically. `all` cannot be combined with explicit IDs.
    - Generated skills translate natural-language requests (*"Use Examen to implement X"*) into automatic sequential `WI-001` / issue ID selection and an interactive Grill, invoke bare `examen` commands with portable defaults, launch `examen run` in native background, instruct the agent to obtain explicit human approval before each human-decision command, document that Class A native coding agents are file-tool-only (shell verification runs in `Verifying`), and forbid manual edits inside worktrees.
    - The human-decision commands are `approve-spec`, `accept`, `request-changes`, `resume`, and `reject`. In CLI + Skill, the instruction is a behavioral convention, not a technical authorization check: an agent with sufficient CLI and state access can bypass it. The CLI `actor` value is a caller-supplied audit label, not proof of human identity or approval.
    - Public CLI + Skill documentation must state this limitation and must not describe the Skill as enforcing human approval. MCP elicitation retains ADR-013's trusted-host assumption; it does not prevent bypass through an independently accessible CLI or state.
    - `--with-mcp` configures the selected profile's client-specific file and schema: `.agents/plugins/examen/mcp_config.json` (`agy`), `.mcp.json` (`claude`), OpenCode's effective root or `.opencode/` JSON/JSONC config (new config uses `.opencode/opencode.json`; V2 `mcp.servers` with `type: local` and `command: ["examen", "mcp"]`), and `.github/mcp.json` (`github-copilot`, `mcpServers` with `type: local`). Without `--with-mcp`, do not create or modify any MCP config.
    - For GitHub Copilot CLI, setup writes `.github/mcp.json`, but the CLI loads project MCP configuration only after the user approves folder trust; setup does not grant that trust.
    - For each selected MCP config: create it when absent; otherwise add missing objects along that profile's schema path or a missing `examen` entry while preserving all unrelated JSON properties and servers. If the existing `examen` entry structurally matches the generated entry (ignoring object-property order, but not array order), leave the file unchanged. If it differs, preserve it and clearly report the conflict in both human and JSON output without exposing existing configuration values; with `--force`, replace only that entry. Never replace the entire existing MCP config, even with `--force`.
    - If an existing MCP config contains invalid JSON, a non-object root or non-object schema container, or (for `mcpServers` profiles) identifiable unwrapped root-level server entries, report an actionable error without displaying its contents or modifying the affected file, even with `--force`. Do not add a wrapper that could make unwrapped servers invisible to a client.
    - For generated files other than the MCP configs, never overwrite existing files unless `--force` is specified. Report created, updated, and skipped paths.
    - Run a non-secret LLM env var preflight (`EXAMEN_LLM_PROVIDER`, `EXAMEN_LLM_MODEL`, auth presence) reporting only `configured` vs. `missing` (never printing credential values).

### 4. Structured JSON Output on CLI (`--json` on `status`, `diff`, `setup`)
- Add `json` (alongside `with-mcp` and `version`) to `CliArgumentParser.KnownBooleanFlags`.
- When `--json` is supplied to `status`, `diff`, or `setup`, write a single `camelCase` JSON object to `stdout` without Spectre markup or extra diagnostic lines.
- The `setup` result uses `GitInitializedBySetup` and `InitialCommitCreatedBySetup` (`gitInitializedBySetup` and `initialCommitCreatedBySetup` in JSON) to report actions performed by this invocation, not whether Git or an initial commit already exists. Human-readable labels must express the same distinction; no legacy JSON aliases are emitted.

### 5. Multi-OS Self-Contained Distribution, Verified Installers, and Documentation
- Add `.github/workflows/release.yml` triggered on `v*.*.*` tags:
  - Publishes self-contained single-file binaries (`-c Release --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:Version=<tag-without-v>`) for **`osx-arm64`**, **`osx-x64`**, **`linux-x64`**, and **`win-x64`**.
  - Runs a binary verification smoke test on the published executable (`examen --version`, `examen --help`, `examen setup --workspace <tmp> --json`, and `examen mcp` JSON-RPC `initialize` + `tools/list`).
  - Packages archives (`.tar.gz` / `.zip`), generates `SHA256SUMS.txt`, and publishes a GitHub Release.
- Add `scripts/install.sh` (macOS/Linux, installs to `~/.local/bin/examen` or `$EXAMEN_INSTALL_DIR`) and `scripts/install.ps1` (Windows, installs to `%LOCALAPPDATA%\examen\bin\examen.exe`). Both installers accept optional `EXAMEN_VERSION`, require no root/Admin privileges, download `SHA256SUMS.txt`, and **fail closed** if SHA-256 verification fails.
- Update `README.md` and `docs/index.html` with:
  - The 3-step zero-clone Quickstart (install -> `examen setup` -> natural-language prompt in `agy`, Claude Code, OpenCode, or GitHub Copilot CLI);
  - A crisp **CLI + Skill vs. `examen mcp`** table documenting when to use CLI+Skill (shell coding agents) vs. `examen mcp` (shell-less clients / form-elicitation IDEs);
  - Updated architecture diagram/notes (`Examen.Cli` -> `examen` binary + `Examen.Mcp` library) and updated ADR/test counts.

## Consequences

- CLI + Skill preserves the observed workflow convenience, but a disobedient or manipulated agent with sufficient access can make human-decision transitions without human approval. Operators accept that risk when using this mode without additional isolation.
- A Git worktree separates working changes; it is not an operating-system sandbox. Strong isolation of the agent, generated code, control-plane state, credentials, and approval channel is outside this decision and requires a separate design if pursued.
- MCP form elicitation moves trust from model output to the client host as described in ADR-013. An automatically responding or compromised host, or an accessible CLI/state bypass, remains outside that protection; explicit `confirmation-flag` mode has weaker guarantees.

## Threat Model & Security Controls

1. **Supply-chain tampering on binary install:** `scripts/install.sh` and `scripts/install.ps1` must download `SHA256SUMS.txt` from the target release and verify the downloaded archive hash before extracting or replacing the binary; mismatches abort with non-zero exit.
2. **Secret or personal-path leakage in team-committable files:** Generated `.agents/`, `.claude/`, `.opencode/`, and `.github/` agent assets and the generated Examen MCP entry must never contain user home paths, tokens, tenant IDs, or API endpoints; unrelated entries in existing MCP configs are preserved rather than regenerated. `.gitignore` protects local secret files (`.env`, `.env.local`, `.examen.local.json`), and `examen setup` preflight only logs `configured`/`missing`.
3. **MCP `stdout` frame corruption (ADR-012):** `src/Examen.Cli/Program.cs` routes `mcp` directly to `ExamenMcpHostBuilder` prior to Spectre/CLI initialization; guarded by `ArchitectureBoundaryTests.cs`.
4. **Control/Data Plane overlap (ADR-008):** Default `--workspace` and `--state-dir` resolution flows unconditionally through `ControlDataPlaneGuard.ValidateAndResolve`.
5. **Non-destructive Brownfield setup:** `examen setup` never modifies existing source code, never stages unrelated files into a bootstrap commit, preserves unrelated MCP config entries and settings even with `--force`, does not overwrite other existing generated config files without `--force`, and skips bootstrap commits whenever `HEAD` already exists.

## Verification Criteria

- `dotnet build Examen.slnx --no-incremental` exits `0` with `0` warnings (`TreatWarningsAsErrors=true`, `SonarAnalyzer.CSharp`, no `#pragma warning disable` except the narrowly scoped `OPENAI001` exception strictly inside `src/Examen.Agents/Providers/` for official `[Experimental("OPENAI001")]` OpenAI Responses API calls, and zero `[SuppressMessage]`).
- `dotnet test Examen.slnx --no-build` exits `0` with 100% passing tests (covering `WorkspaceDefaultsResolver`, `examen setup` greenfield + brownfield + `--with-mcp` + `--force`, `--json` on `status`/`diff`/`setup`, `--version`, `examen mcp` host isolation, and updated `ArchitectureBoundaryTests`).
- `Setup_Greenfield_InitializesGit_BootstrapCommitOnly_AndPortableAssets` verifies `.gitignore` does not add `.agents/` or `.claude/`, only `.gitignore` and `README.md` are committed, and no unrelated files remain staged.
- `Setup_Brownfield_DoesNotCommitOrAlterExistingFiles_AndDetectsStack` verifies the existing source file and `HEAD` remain unchanged and setup creates no commit.
- `Setup_StackDetectionRejectsMarkerSymlinkOutsideWorkspace` verifies project-stack detection rejects workspace marker symlinks escaping the guarded workspace.
- Verify setup's per-invocation Git action flags and human-readable labels for newly initialized and existing repositories, including the new JSON keys and absence of legacy aliases.
- For every selected profile, verify no MCP changes without `--with-mcp`; creation when absent; insertion at the profile's declared container path; preservation of unrelated properties and servers; and idempotent no-change behavior for an already matching Examen entry.
- For every profile's MCP schema, verify a structurally matching entry is unchanged regardless of object-property order, and a differing entry is preserved and safely reported in human and JSON output without exposing existing values when `--force` is absent; with `--force`, verify only that entry is replaced.
- For OpenCode, verify existing root and `.opencode/` JSON/JSONC paths are selected according to precedence, JSONC comments/trailing commas are preserved, same-precedence multiple configs are reported as ambiguous, and conflicting Examen entries across configs are never shadowed silently.
- For each MCP strategy, verify invalid JSON, non-object roots/containers, and applicable identifiable unwrapped root-level server entries produce actionable errors without exposing contents or modifying the affected file, with and without `--force`. Verify other existing generated files are skipped without `--force` and may be replaced with it; created, updated, and skipped paths are reported.
- Verify setup returns configuration exit code `4` for MCP conflicts or invalid configs, and reports each affected path, safe issue code and actionable message in text and in the `mcpIssues` JSON array, without emitting existing values.
- Verify individual generation for each built-in profile, default/all generation, repeated `--agent` selection, case-insensitive normalization and deterministic deduplication, unknown IDs, and an actionable usage error when `all` is combined with explicit targets.
- For every client profile, verify its own MCP file and schema are generated and merged without losing other settings/servers; specifically verify OpenCode's V2 `mcp.servers` schema and GitHub Copilot CLI's `.github/mcp.json` local-server schema.
- Assert that `Examen.Cli` is the only executable project, `Examen.Orchestrator` is a library with no walkthrough entry point, and the MCP stdout source guard scans every remaining Orchestrator source file. Existing tests using `SimulatedBuildVerifier` continue to pass.
- Deterministically check that generated Skill instructions cover explicit human confirmation for all five human-decision commands. Check `README.md` and `docs/index.html` state the CLI + Skill limitation and do not claim that the Skill technically enforces human approval.
- Check setup documentation lists all four built-in profiles, repeatable target selection, `all`, and the default.
- Verify `README.md` explains that Copilot CLI requires folder trust before loading `.github/mcp.json` and links the official GitHub Copilot CLI MCP documentation.
- Single-file self-contained publish smoke test (`dotnet publish src/Examen.Cli/Examen.Cli.csproj -c Release -r osx-arm64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o <tmp>`) passes `--version`, `--help`, `setup --workspace <tmpRepo> --json`, and `mcp` JSON-RPC `initialize` + `tools/list`.
