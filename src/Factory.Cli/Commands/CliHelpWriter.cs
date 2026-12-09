using Factory.Agents.Providers;

namespace Factory.Cli.Commands;

internal static class CliHelpWriter
{
    public static void Write(TextWriter stdout)
    {
        stdout.WriteLine("SoftwareFactory CLI (ADR-004 Composition Root)");
        stdout.WriteLine();
        stdout.WriteLine("Commands:");
        stdout.WriteLine("  grill           --workspace <dir> --state-dir <dir> --id <id> --title <title> --idea <text> [--spec <rel>] [--adr <rel>] [--target <stack:relDir[:label]>]... [--max-rounds <n>] [--max-attempts <n>] [--actor <name>] [--max-iterations <n>] [--timeout-seconds <n>] [--force] [--stub]");
        stdout.WriteLine("  revise-spec     --workspace <dir> --state-dir <dir> --id <id> --feedback <msg> [--max-rounds <n>] [--actor <name>] [--max-iterations <n>] [--timeout-seconds <n>] [--stub]");
        stdout.WriteLine("  init            --workspace <dir> --state-dir <dir> --id <id> --title <title> --spec <rel> --adr <rel> [--target <stack:relDir[:label]>]... [--max-attempts <n>] [--actor <name>]");
        stdout.WriteLine("  approve-spec    --state-dir <dir> --id <id> [--actor <name>]");
        stdout.WriteLine("  run             --workspace <dir> --state-dir <dir> --id <id> [--stub] [--skip-review] [--no-worktree] [--protect-path <pattern>]... [--allow-protected-paths] [--max-iterations <n>] [--timeout-seconds <n>] [--verify-timeout-seconds <n>]");
        stdout.WriteLine("  status          --state-dir <dir> --id <id>");
        stdout.WriteLine("  diff            --state-dir <dir> --id <id> [--stat]");
        stdout.WriteLine("  accept          --state-dir <dir> --id <id> [--merge] [--actor <name>]");
        stdout.WriteLine("  request-changes --state-dir <dir> --id <id> --feedback <msg> [--actor <name>]");
        stdout.WriteLine("  resume          --state-dir <dir> --id <id> --guidance <msg> [--return-to-spec] [--actor <name>]");
        stdout.WriteLine("  reject          --state-dir <dir> --id <id> --reason <msg> [--actor <name>]");
        stdout.WriteLine();
        stdout.WriteLine("Environment variables (required for 'grill', 'revise-spec', and 'run' without --stub):");
        stdout.WriteLine($"  {LlmProviderOptions.ProviderEnvVar} ('azure-openai' | 'openai' | 'openai-compatible')");
        stdout.WriteLine($"  {LlmProviderOptions.ModelEnvVar}");
        stdout.WriteLine($"  {LlmProviderOptions.EndpointEnvVar} (required for 'azure-openai' and 'openai-compatible'; optional for 'openai')");
        stdout.WriteLine($"  {LlmProviderOptions.ApiKeyEnvVar} (required for 'openai'; optional for 'azure-openai' and 'openai-compatible')");
        stdout.WriteLine($"  {LlmProviderOptions.ApiModeEnvVar} (optional: 'chat' | 'responses'; default 'chat')");
        stdout.WriteLine("  Per-role overrides: FACTORY_GRILL_LLM_*, FACTORY_CODING_LLM_*, FACTORY_REVIEW_LLM_*");
        stdout.WriteLine("  Legacy compatible:  AZURE_OPENAI_ENDPOINT, AZURE_OPENAI_DEPLOYMENT_NAME, AZURE_OPENAI_API_KEY, AZURE_OPENAI_API_MODE, OPENAI_API_KEY, OPENAI_MODEL");
        stdout.WriteLine();
        stdout.WriteLine("Optional FinOps & OpenTelemetry variables:");
        stdout.WriteLine($"  {LlmPricingResolver.InputCostPer1MEnvVar}, {LlmPricingResolver.OutputCostPer1MEnvVar} (USD per 1M tokens)");
        stdout.WriteLine("  Per-role pricing:   FACTORY_GRILL_LLM_INPUT_COST_PER_1M / OUTPUT_COST_PER_1M, FACTORY_CODING_LLM_*, FACTORY_REVIEW_LLM_*");
        stdout.WriteLine($"  {FactoryTelemetryHost.OtlpEndpointEnvVar} (enables OTLP traces & metrics export, e.g. Aspire Dashboard)");
        stdout.WriteLine($"  {FactoryTelemetryHost.ServiceNameEnvVar} (optional OTLP service name; default '{FactoryTelemetryHost.DefaultServiceName}')");
    }
}
