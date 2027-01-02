# Agent Client Configuration Notes

Verified against official documentation on 2026-12-22. These notes cover the
integration formats relevant to adding OpenCode and GitHub Copilot CLI to
`examen setup`.

## OpenCode

- Project instructions can use `AGENTS.md`; `opencode.json` / `opencode.jsonc`
  can list additional instruction files through `instructions`.
- Project skills are discovered under `.opencode/skills/<name>/SKILL.md` or
  `.agents/skills/<name>/SKILL.md`.
- Project configuration can be in root `opencode.json(c)` or
  `.opencode/opencode.json(c)`. OpenCode merges direct configs first and
  `.opencode` configs afterward, so `.opencode` configuration takes precedence.
- OpenCode accepts JSONC comments and trailing commas as well as strict JSON.
- MCP servers are configured under `mcp.servers`. A local server uses the V2 shape:
  `{"type":"local","command":["examen","mcp"]}`.

Sources:

- [OpenCode instructions](https://opencode.ai/docs/instructions/)
- [OpenCode skills](https://opencode.ai/docs/skills/)
- [OpenCode MCP servers](https://opencode.ai/docs/mcp-servers/)
- [OpenCode configuration](https://opencode.ai/docs/config/)

## GitHub Copilot CLI

- Repository instructions can use `.github/copilot-instructions.md`,
  `.github/instructions/**/*.instructions.md`, or `AGENTS.md`.
- Repository skills can use `.github/skills/<name>/SKILL.md`,
  `.claude/skills/<name>/SKILL.md`, or `.agents/skills/<name>/SKILL.md`.
  Skill frontmatter requires `name` and `description`.
- MCP configuration can use project `.mcp.json` or `.github/mcp.json`.
  A local server can be represented as:
  `{"type":"local","command":"examen","args":["mcp"]}`.
- Copilot CLI does not read `.vscode/mcp.json`; project configuration requires
  trusted-folder approval.

Sources:

- [Copilot CLI custom instructions](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-custom-instructions)
- [Copilot CLI skills](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-skills)
- [Copilot CLI MCP servers](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-mcp-servers)

## Integration constraints

Do not treat these hosts as interchangeable file layouts. OpenCode MCP uses a
top-level `mcp` object and an argument array, while Copilot's documented local
MCP entry uses `mcpServers` and a `type` property. A setup implementation must
preserve unrelated configuration and merge the Examen entry according to each
host's schema. For OpenCode, account for both supported project config locations
and JSONC syntax so a generated lower-precedence config does not hide or conflict
with the effective project MCP configuration.

GitHub Copilot in VS Code has additional harness-specific behavior. Its
instructions and Skills support overlapping repository locations, but its
current native MCP harness uses `.mcp.json` or user configuration; the
deprecated editor-managed `.vscode/mcp.json` format has a different schema.
This note scopes the initial integration to GitHub Copilot CLI rather than
claiming that every Copilot host is configured identically.

Sources:

- [VS Code custom instructions](https://code.visualstudio.com/docs/agents/reference/custom-instructions-reference)
- [VS Code agent Skills](https://code.visualstudio.com/docs/agents/reference/agent-skills-reference)
- [VS Code MCP configuration](https://code.visualstudio.com/docs/agents/reference/mcp-configuration)
