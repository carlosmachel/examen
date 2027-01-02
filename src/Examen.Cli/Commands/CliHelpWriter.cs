using Examen.Agents.Providers;
using Examen.Orchestrator.Application;

namespace Examen.Cli.Commands;

internal static class CliHelpWriter
{
    public static void Write(TextWriter stdout)
    {
        stdout.WriteLine("Examen CLI (Unified Single-Binary Host — ADR-004 / ADR-019)");
        stdout.WriteLine();
        stdout.WriteLine("Commands:");
        stdout.WriteLine("  setup           [--workspace <dir>] [--agent agy|claude|opencode|github-copilot|all]... [--stack dotnet|python|go|rust|node] [--with-mcp] [--force] [--json]");
        stdout.WriteLine("                  --agent is repeatable; defaults to all built-in profiles. Use '--agent all' alone.");
        stdout.WriteLine("  grill           [--workspace <dir>] [--state-dir <dir>] --id <id> --title <title> --idea <text> [--spec <rel>] [--adr <rel> | --no-adr] [--target <stack:relDir[:label]>]... [--max-rounds <n>] [--max-attempts <n>] [--actor <name>] [--max-iterations <n>] [--timeout-seconds <n>] [--force] [--stub]");
        stdout.WriteLine("                  Standalone terminal mode for direct human use without a host agent.");
        stdout.WriteLine("  revise-spec     [--workspace <dir>] [--state-dir <dir>] --id <id> --feedback <msg> [--max-rounds <n>] [--actor <name>] [--max-iterations <n>] [--timeout-seconds <n>] [--stub]");
        stdout.WriteLine("                  Standalone terminal mode for direct human use without a host agent.");
        stdout.WriteLine("  init            [--workspace <dir>] [--state-dir <dir>] --id <id> --title <title> --spec <rel> [--adr <rel>] [--target <stack:relDir[:label]>]... [--max-attempts <n>] [--actor <name>]");
        stdout.WriteLine("  approve-spec    [--workspace <dir>] [--state-dir <dir>] --id <id> [--actor <name>]");
        stdout.WriteLine("  run             [--workspace <dir>] [--state-dir <dir>] --id <id> [--stub] [--skip-review] [--no-worktree] [--protect-path <pattern>]... [--allow-protected-paths] [--max-iterations <n>] [--timeout-seconds <n>] [--verify-timeout-seconds <n>]");
        stdout.WriteLine("  status          [--workspace <dir>] [--state-dir <dir>] --id <id> [--json]");
        stdout.WriteLine("  diff            [--workspace <dir>] [--state-dir <dir>] --id <id> [--stat] [--json]");
        stdout.WriteLine("  accept          [--workspace <dir>] [--state-dir <dir>] --id <id> [--merge] [--actor <name>]");
        stdout.WriteLine("  request-changes [--workspace <dir>] [--state-dir <dir>] --id <id> --feedback <msg> [--actor <name>]");
        stdout.WriteLine("  resume          [--workspace <dir>] [--state-dir <dir>] --id <id> --guidance <msg> [--return-to-spec] [--actor <name>]");
        stdout.WriteLine("  reopen-spec     [--workspace <dir>] [--state-dir <dir>] --id <id> --reason <msg> [--discard-worktree] [--actor <name>]");
        stdout.WriteLine("  reject          [--workspace <dir>] [--state-dir <dir>] --id <id> --reason <msg> [--actor <name>]");
        stdout.WriteLine("  mcp             Start the MCP stdio server (pure JSON-RPC on stdout; logs on stderr)");
        stdout.WriteLine("  --version, -v   Print version and exit");
        stdout.WriteLine();
        stdout.WriteLine("Portable workspace & state defaults (when --workspace / --state-dir are omitted):");
        stdout.WriteLine($"  --workspace > {WorkspaceDefaultsResolver.WorkspaceEnvVar} > upward .git walk");
        stdout.WriteLine($"  --state-dir > {WorkspaceDefaultsResolver.StateDirEnvVar} > ~/.examen/states/<repo>-<hash> or %LOCALAPPDATA%\\examen\\states\\<repo>-<hash>");
        stdout.WriteLine();
        stdout.WriteLine("Environment variables (required for 'grill', 'revise-spec', and 'run' without --stub):");
        stdout.WriteLine($"  {LlmProviderOptions.ProviderEnvVar} ('azure-openai' | 'openai' | 'openai-compatible')");
        stdout.WriteLine($"  {LlmProviderOptions.ModelEnvVar}");
        stdout.WriteLine($"  {LlmProviderOptions.EndpointEnvVar} (required for 'azure-openai' and 'openai-compatible'; optional for 'openai')");
        stdout.WriteLine($"  {LlmProviderOptions.ApiKeyEnvVar} (required for 'openai'; optional for 'azure-openai' and 'openai-compatible')");
        stdout.WriteLine($"  {LlmProviderOptions.ApiModeEnvVar} (optional: 'chat' | 'responses'; default 'chat')");
        stdout.WriteLine("  Per-role overrides: EXAMEN_GRILL_LLM_*, EXAMEN_CODING_LLM_*, EXAMEN_REVIEW_LLM_*");
        stdout.WriteLine("  Legacy compatible:  AZURE_OPENAI_ENDPOINT, AZURE_OPENAI_DEPLOYMENT_NAME, AZURE_OPENAI_API_KEY, AZURE_OPENAI_API_MODE, OPENAI_API_KEY, OPENAI_MODEL");
        stdout.WriteLine();
        stdout.WriteLine("Optional FinOps & OpenTelemetry variables:");
        stdout.WriteLine($"  {LlmPricingResolver.InputCostPer1MEnvVar}, {LlmPricingResolver.OutputCostPer1MEnvVar} (USD per 1M tokens)");
        stdout.WriteLine("  Per-role pricing:   EXAMEN_GRILL_LLM_INPUT_COST_PER_1M / OUTPUT_COST_PER_1M, EXAMEN_CODING_LLM_*, EXAMEN_REVIEW_LLM_*");
        stdout.WriteLine($"  {ExamenTelemetryHost.OtlpEndpointEnvVar} (enables OTLP traces & metrics export, e.g. Aspire Dashboard)");
        stdout.WriteLine($"  {ExamenTelemetryHost.ServiceNameEnvVar} (optional OTLP service name; default '{ExamenTelemetryHost.DefaultServiceName}')");
    }
}
