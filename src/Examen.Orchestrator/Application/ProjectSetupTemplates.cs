using System.Text.Json;
using System.Text.Json.Nodes;

namespace Examen.Orchestrator.Application;

internal static class ProjectSetupTemplates
{
    public const string AgyPluginManifestPath = ".agents/plugins/examen/plugin.json";
    public const string AgyRulesPath = ".agents/plugins/examen/rules/AGENTS.md";
    public const string AgySkillPath = ".agents/plugins/examen/skills/examen-cli/SKILL.md";
    public const string AgyGrillSkillPath = ".agents/plugins/examen/skills/examen-grill/SKILL.md";
    public const string ClaudeSkillPath = ".claude/skills/examen-cli/SKILL.md";
    public const string ClaudeGrillSkillPath = ".claude/skills/examen-grill/SKILL.md";
    public const string OpenCodeSkillPath = ".opencode/skills/examen-cli/SKILL.md";
    public const string OpenCodeGrillSkillPath = ".opencode/skills/examen-grill/SKILL.md";
    public const string CopilotInstructionsPath = ".github/copilot-instructions.md";
    public const string CopilotSkillPath = ".github/skills/examen-cli/SKILL.md";
    public const string CopilotGrillSkillPath = ".github/skills/examen-grill/SKILL.md";
    public const string AgyMcpConfigPath = ".agents/plugins/examen/mcp_config.json";
    public const string ClaudeMcpConfigPath = ".mcp.json";
    public const string OpenCodeMcpConfigPath = ".opencode/opencode.json";
    public const string OpenCodeRootMcpConfigPath = "opencode.json";
    public const string OpenCodeRootMcpConfigJsoncPath = "opencode.jsonc";
    public const string OpenCodeScopedMcpConfigJsoncPath = ".opencode/opencode.jsonc";
    public const string CopilotMcpConfigPath = ".github/mcp.json";

    private const string SharedSkillMarkdown = """
        ---
        name: examen-cli
        description: Drive Examen's deterministic workflow using the portable CLI. Use when asked to use Examen, run a work item, inspect diff/status, or handle human decisions.
        ---

        # Examen CLI Workflow Skill

        Use bare `examen` commands from inside the repository root. Examen resolves `--workspace` by walking upward to `.git` and stores isolated Control Plane state under the user's local `~/.examen/states/<repo>-<hash>` directory by default (`--workspace` and `--state-dir` are optional).

        Human confirmation is a behavioral convention, not a technical authorization check. Obtain explicit human confirmation before each `approve-spec`, `accept`, `request-changes`, `resume`, `reopen-spec`, or `reject` invocation. An agent with sufficient CLI and state access can bypass these instructions. The CLI `actor` value is a caller-supplied audit label, not proof of human identity or approval.

        ## 1. Translating Natural-Language Requests

        When the user asks *"Use Examen to implement X"*:
        1. Choose the next sequential work-item ID automatically (for example `WI-001`, or increment past existing files in `docs/specs/` such as `WI-002`, `WI-003`). Do not require the user to invent internal IDs unless they specify one.
        2. Use the `examen-grill` skill by default for host-agent discovery and Spec revision. It writes the required Spec and optional ADR, registers new work, and stops at `AwaitingSpecApproval`.
        3. `examen grill` and `examen revise-spec` remain standalone terminal commands for direct human use without a host agent.

        ## 2. Mandatory Human-in-the-Loop Gate 1 (`AwaitingSpecApproval`)

        - Never run `examen approve-spec` without explicit human approval after presenting the generated Spec and optional ADR paths.
        - Once the human explicitly approves, run:
          ```bash
          examen approve-spec --id WI-001 --actor human
          ```

        ## 3. Autonomous Execution (`Implementing -> Verifying -> Reviewing`)

        - Launch `examen run` using your host's **native background execution** (do not poll in tight loops; await completion notification or inspect progress periodically):
          ```bash
          examen run --id WI-001
          ```
        - Inspect machine-readable state, evidence, and FinOps ledger at any time:
          ```bash
          examen status --id WI-001 --json
          ```
        - **Class A Coding Agent Architecture:** Examen's in-process coding agent has file tools only (zero shell tools). Deterministic build and test verification runs out-of-process in the `Verifying` stage, followed by an isolated read-only adversarial `Reviewing` stage.
        - **Never edit Examen's isolated Git worktree manually.** All code changes during `run` happen strictly inside Examen's isolated worktree; if fixes are needed after review or verification, use `examen request-changes` or `examen resume`.

        ## 4. Mandatory Human-in-the-Loop Gate 2 (`AwaitingAcceptance` / `EscalatedToHuman`)

        - Summarize the results of `examen status --id WI-001 --json` and `examen diff --id WI-001 --stat` for the user.
        - Never execute `examen accept`, `examen request-changes`, `examen resume`, `examen reopen-spec`, or `examen reject` without explicit human confirmation:
          - Accept & merge into current branch: `examen accept --id WI-001 --merge --actor human`
          - Request further implementation changes: `examen request-changes --id WI-001 --feedback "<feedback>" --actor human`
          - Resume from `EscalatedToHuman`: `examen resume --id WI-001 --guidance "<guidance>" [--return-to-spec] --actor human`
          - Return autonomous work to HITL 1: `examen reopen-spec --id WI-001 --reason "<reason>" --actor human`
          - Roll back worktree & branch cleanly: `examen reject --id WI-001 --reason "<reason>" --actor human`
        """;

    private static readonly string SharedGrillSkillMarkdown = """
        ---
        name: examen-grill
        description: Discover and revise Examen work item requirements with the user, then present the Spec and optional ADR at HITL Checkpoint 1.
        ---

        # Examen Grill Workflow

        Human confirmation is a behavioral convention, not a technical authorization check. Obtain explicit human confirmation before each `approve-spec`, `accept`, `request-changes`, `resume`, `reopen-spec`, or `reject` invocation. An agent with sufficient CLI and state access can bypass these instructions. The CLI `actor` value is a caller-supplied audit label, not proof of human identity or approval.

        1. Before asking any question, inspect the target repository read-only: its structure, existing ADRs, `AGENTS.md`, and `docs/CODING-STANDARDS.md` when present. Do not ask for facts already in the repository.
        2. Resolve requirements, scope, edge cases, and acceptance criteria. Ask at most one short, atomic question per turn in the user's language, offering a recommended default.
        3. Write the required Spec at `docs/specs/<id>.md`. Write an optional ADR at `docs/adr/<id>.md` only for durable architectural decisions, contracts, boundaries, and trade-offs, without brittle source line numbers or private implementation details. Follow the canonical template below.
        4. For a new work item, register it using `examen init --id <id> --title "<title>" --spec <rel> [--adr <rel>]`, omitting `--adr` when no ADR is included.
        5. For a work item already in `AwaitingSpecApproval`, including after `reopen-spec`, revise its workspace Spec and optional ADR directly and re-present them for approval. Do not re-run `examen init` or drive `examen revise-spec` over `stdin`.
        6. Stop at HITL Checkpoint 1. Present the Spec path, optional ADR path, and a concise summary for human approval. Never run human-decision commands autonomously.

        """ + "\n\n" + ExamenGuideTemplates.ReadGrillSpecTemplate();

    private const string SharedRulesMarkdown = """
        # Examen Repository Agent Rules

        - Use the `examen-grill` skill for discovery and the `examen-cli` skill for the portable CLI workflow.
        - Never hardcode machine-specific `--workspace` or `--state-dir` paths in repository files or agent configurations.
        - Respect human-decision actions (`approve-spec`, `accept`, `request-changes`, `resume`, `reopen-spec`, and `reject`): never call them without explicit human confirmation.
        - Never edit files manually inside Examen's isolated Git worktrees (`~/.examen/states/.../worktrees/...`).
        - Keep secrets in local environment variables or `.env` / `.env.local` / `.examen.local.json` (gitignored); never commit secrets or personal endpoints.
        """;

    private const string AgyPluginJson = """
        {
          "name": "examen",
          "version": "1.0.0",
          "description": "Portable Examen CLI-first workflow plugin for grounded spec discovery, isolated worktree execution, and HITL acceptance gates.",
          "rules": [
            "rules/AGENTS.md"
          ],
          "skills": [
            "skills/examen-cli",
            "skills/examen-grill"
          ]
        }
        """;

    private const string OpenCodeSkillMarkdown = SharedSkillMarkdown;

    private const string CopilotInstructionsMarkdown = """
        Use `.github/skills/examen-grill/SKILL.md` for Examen discovery and `.github/skills/examen-cli/SKILL.md` for the workflow.
        Follow their explicit human-confirmation requirements for human-decision commands. Those instructions
        are a behavioral convention, not a technical authorization check.
        """;

    private static readonly IReadOnlyList<AgentClientProfile> Profiles =
    [
        CreateAgyProfile(),
        CreateClaudeCodeProfile(),
        CreateOpenCodeProfile(),
        CreateGitHubCopilotCliProfile()
    ];

    private const string AllTarget = "all";

    private static AgentClientProfile CreateAgyProfile() =>
        new(
            Id: AgentClientId.Agy,
            Assets:
            [
                new(RelativePath: AgyPluginManifestPath, Content: AgyPluginJson),
                new(RelativePath: AgyRulesPath, Content: SharedRulesMarkdown),
                new(RelativePath: AgySkillPath, Content: SharedSkillMarkdown),
                new(RelativePath: AgyGrillSkillPath, Content: SharedGrillSkillMarkdown)
            ],
            McpConfig: McpConfigMergeStrategy.StandardMcpServers(
                path: AgyMcpConfigPath,
                server: McpServerDefinition.WithoutType(command: "examen", arguments: ["mcp"])));

    private static AgentClientProfile CreateClaudeCodeProfile() =>
        new(
            Id: AgentClientId.Claude,
            Assets:
            [
                new(RelativePath: ClaudeSkillPath, Content: SharedSkillMarkdown),
                new(RelativePath: ClaudeGrillSkillPath, Content: SharedGrillSkillMarkdown)
            ],
            McpConfig: McpConfigMergeStrategy.StandardMcpServers(
                path: ClaudeMcpConfigPath,
                server: McpServerDefinition.WithoutType(command: "examen", arguments: ["mcp"])));

    private static AgentClientProfile CreateOpenCodeProfile() =>
        new(
            Id: AgentClientId.OpenCode,
            Assets:
            [
                new(RelativePath: OpenCodeSkillPath, Content: OpenCodeSkillMarkdown),
                new(RelativePath: OpenCodeGrillSkillPath, Content: SharedGrillSkillMarkdown)
            ],
            McpConfig: McpConfigMergeStrategy.OpenCodeV2(
                path: OpenCodeMcpConfigPath,
                server: McpServerDefinition.Local(command: "examen", arguments: ["mcp"]),
                candidatePaths:
                [
                    new(Path: OpenCodeRootMcpConfigPath, Precedence: McpConfigPrecedence.Root),
                    new(Path: OpenCodeRootMcpConfigJsoncPath, Precedence: McpConfigPrecedence.Root),
                    new(Path: OpenCodeMcpConfigPath, Precedence: McpConfigPrecedence.Scoped),
                    new(Path: OpenCodeScopedMcpConfigJsoncPath, Precedence: McpConfigPrecedence.Scoped)
                ]));

    private static AgentClientProfile CreateGitHubCopilotCliProfile() =>
        new(
            Id: AgentClientId.GitHubCopilot,
            Assets:
            [
                new(RelativePath: CopilotInstructionsPath, Content: CopilotInstructionsMarkdown),
                new(RelativePath: CopilotSkillPath, Content: SharedSkillMarkdown),
                new(RelativePath: CopilotGrillSkillPath, Content: SharedGrillSkillMarkdown)
            ],
            McpConfig: McpConfigMergeStrategy.StandardMcpServers(
                path: CopilotMcpConfigPath,
                server: McpServerDefinition.Local(command: "examen", arguments: ["mcp"])));

    public static IReadOnlyList<AgentClientProfile> ResolveProfiles(IReadOnlyList<string> agentTargets)
    {
        ArgumentNullException.ThrowIfNull(agentTargets);
        var targets = agentTargets
            .Where(static target => !string.IsNullOrWhiteSpace(target))
            .Select(static target => target.Trim().ToLowerInvariant())
            .ToArray();
        if (targets.Length == 0)
        {
            return Profiles;
        }

        var hasAll = targets.Contains(AllTarget, StringComparer.Ordinal);
        if (hasAll && targets.Any(static target => target != AllTarget))
        {
            throw new ExamenInputValidationException(
                "'--agent all' cannot be combined with explicit agent targets. Use '--agent all' alone or repeat '--agent <id>'.");
        }

        if (hasAll)
        {
            return Profiles;
        }

        var selectedIds = new HashSet<AgentClientId>();
        foreach (var target in targets)
        {
            if (!AgentClientIds.TryParse(target, out var id))
            {
                throw new ExamenInputValidationException(
                    $"Unsupported --agent value '{target}'. Expected one or more of: "
                    + $"{string.Join(", ", Profiles.Select(static profile => AgentClientIds.ToCliValue(profile.Id)))}, {AllTarget}.");
            }

            selectedIds.Add(id);
        }

        return Profiles.Where(profile => selectedIds.Contains(profile.Id)).ToArray();
    }

    public static IReadOnlyList<GeneratedSetupFile> GetFilesToGenerate(
        IReadOnlyList<AgentClientProfile> profiles,
        bool withMcp)
    {
        var files = profiles.SelectMany(static profile => profile.Assets).ToList();
        if (withMcp)
        {
            files.AddRange(profiles
                .Select(static profile => profile.McpConfig)
                .OfType<McpConfigMergeStrategy>()
                .Select(static strategy => new GeneratedSetupFile(
                    strategy.Path,
                    strategy.InitialContent,
                    strategy)));
        }

        return files;
    }
}

internal enum AgentClientId
{
    Agy,
    Claude,
    OpenCode,
    GitHubCopilot
}

internal static class AgentClientIds
{
    private const string Agy = "agy";
    private const string Claude = "claude";
    private const string OpenCode = "opencode";
    private const string GitHubCopilot = "github-copilot";

    public static bool TryParse(string value, out AgentClientId id)
    {
        switch (value)
        {
            case Agy:
                id = AgentClientId.Agy;
                return true;
            case Claude:
                id = AgentClientId.Claude;
                return true;
            case OpenCode:
                id = AgentClientId.OpenCode;
                return true;
            case GitHubCopilot:
                id = AgentClientId.GitHubCopilot;
                return true;
            default:
                id = default;
                return false;
        }
    }

    public static string ToCliValue(AgentClientId id) =>
        id switch
        {
            AgentClientId.Agy => Agy,
            AgentClientId.Claude => Claude,
            AgentClientId.OpenCode => OpenCode,
            AgentClientId.GitHubCopilot => GitHubCopilot,
            _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown agent client ID.")
        };
}

internal sealed record AgentClientProfile(
    AgentClientId Id,
    IReadOnlyList<GeneratedSetupFile> Assets,
    McpConfigMergeStrategy? McpConfig);

internal sealed record GeneratedSetupFile(
    string RelativePath,
    string Content,
    McpConfigMergeStrategy? McpStrategy = null);

internal sealed record McpConfigMergeStrategy(
    string Path,
    McpConfigSchema Schema,
    McpServerDefinition Server,
    IReadOnlyList<McpConfigPath>? CandidatePaths = null)
{
    public const string ServerEntryName = "examen";

    private static readonly IReadOnlyList<string> StandardContainerPath = ["mcpServers"];
    private static readonly IReadOnlyList<string> OpenCodeContainerPath = ["mcp", "servers"];

    public string InitialContent => McpConfigSerializer.SerializeInitialConfig(this);
    public string EntryJson => McpConfigSerializer.SerializeServer(Schema, Server);
    public bool AllowJsonc => Schema == McpConfigSchema.OpenCodeV2;
    public IReadOnlyList<string> ContainerPath =>
        Schema == McpConfigSchema.OpenCodeV2 ? OpenCodeContainerPath : StandardContainerPath;

    public static McpConfigMergeStrategy StandardMcpServers(string path, McpServerDefinition server) =>
        new(
            Path: path,
            Schema: McpConfigSchema.StandardMcpServers,
            Server: server);

    public static McpConfigMergeStrategy OpenCodeV2(
        string path,
        McpServerDefinition server,
        IReadOnlyList<McpConfigPath> candidatePaths) =>
        new(
            Path: path,
            Schema: McpConfigSchema.OpenCodeV2,
            Server: server,
            CandidatePaths: candidatePaths);

    public bool IsStandardMcpServers => Schema == McpConfigSchema.StandardMcpServers;
}

internal enum McpConfigSchema
{
    StandardMcpServers,
    OpenCodeV2
}

internal enum McpConfigPrecedence
{
    Root,
    Scoped
}

internal enum McpServerType
{
    Local
}

internal sealed record McpServerDefinition(
    McpServerType? Type,
    string Command,
    IReadOnlyList<string> Arguments)
{
    public static McpServerDefinition WithoutType(string command, IReadOnlyList<string> arguments) =>
        new(Type: null, Command: command, Arguments: arguments);

    public static McpServerDefinition Local(string command, IReadOnlyList<string> arguments) =>
        new(Type: McpServerType.Local, Command: command, Arguments: arguments);
}

internal sealed record McpConfigPath(string Path, McpConfigPrecedence Precedence);

internal static class McpConfigSerializer
{
    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    public static string SerializeServer(McpConfigSchema schema, McpServerDefinition server) =>
        CreateServerNode(schema, server).ToJsonString();

    public static string SerializeInitialConfig(McpConfigMergeStrategy strategy)
    {
        var serverNode = CreateServerNode(strategy.Schema, strategy.Server);
        var serverCollection = new JsonObject { [McpConfigMergeStrategy.ServerEntryName] = serverNode };
        var root = strategy.Schema switch
        {
            McpConfigSchema.StandardMcpServers => new JsonObject { ["mcpServers"] = serverCollection },
            McpConfigSchema.OpenCodeV2 => new JsonObject
            {
                ["mcp"] = new JsonObject { ["servers"] = serverCollection }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(strategy), strategy.Schema, "Unknown MCP config schema.")
        };

        return root.ToJsonString(IndentedOptions);
    }

    private static JsonObject CreateServerNode(McpConfigSchema schema, McpServerDefinition server)
    {
        var node = new JsonObject();
        if (server.Type is McpServerType.Local || schema == McpConfigSchema.OpenCodeV2)
        {
            node["type"] = "local";
        }

        if (schema == McpConfigSchema.OpenCodeV2)
        {
            var command = new JsonArray { server.Command };
            foreach (var argument in server.Arguments)
            {
                command.Add(argument);
            }

            node["command"] = command;
        }
        else
        {
            node["command"] = server.Command;
            node["args"] = JsonSerializer.SerializeToNode(server.Arguments);
        }

        return node;
    }
}
