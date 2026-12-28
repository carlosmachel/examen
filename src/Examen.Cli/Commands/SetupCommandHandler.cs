using Examen.Orchestrator.Application;

namespace Examen.Cli.Commands;

internal static class SetupCommandHandler
{
    public static async Task<int> ExecuteSetupAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            ["workspace", "agent", "stack"],
            ["with-mcp", "force", "json"]);

        var workspace = command.GetOptionalOption("workspace") ?? context.GetCurrentDirectory();
        var agentTargets = command.GetOptionValues("agent");
        var stack = command.GetOptionalOption("stack");

        var request = new ProjectSetupRequest
        {
            WorkspacePath = workspace,
            AgentTargets = agentTargets.Count == 0 ? ["all"] : agentTargets,
            ExplicitStack = stack,
            WithMcp = command.HasFlag("with-mcp"),
            Force = command.HasFlag("force")
        };

        var service = new ProjectSetupService(context.GetEnvironmentVariable);
        var outcome = await service.SetupAsync(request, cancellationToken).ConfigureAwait(false);
        var exitCode = outcome.McpIssues.Count == 0 ? CliExitCodes.Success : CliExitCodes.ConfigurationError;

        if (command.HasFlag("json"))
        {
            await CliJsonOutput.WriteSetupJsonAsync(context.Stdout, outcome).ConfigureAwait(false);
            return exitCode;
        }

        await WriteSetupSummaryAsync(context.Stdout, outcome).ConfigureAwait(false);
        return exitCode;
    }

    private static async Task WriteSetupSummaryAsync(TextWriter stdout, ProjectSetupOutcome outcome)
    {
        var status = outcome.McpIssues.Count == 0 ? "completed" : "completed with MCP configuration issues";
        await stdout.WriteLineAsync($"Examen setup {status} ({outcome.Mode} mode).").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Workspace:      {outcome.WorkspaceRoot}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Default State:  {outcome.DefaultStateDir}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Git actions by this setup: initialized={outcome.GitInitializedBySetup}, initial commit created={outcome.InitialCommitCreatedBySetup}")
            .ConfigureAwait(false);
        var toolchainSummary = outcome.StackToolchainAvailable
            ? $"{outcome.ToolchainBinary} (available)"
            : "not detected on PATH";
        await stdout.WriteLineAsync($"  Stack:          {outcome.DetectedStack} | Toolchain: {toolchainSummary}")
            .ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Verification:   {outcome.VerificationNote}").ConfigureAwait(false);

        await WriteFileGroupAsync(stdout, "Created", outcome.CreatedFiles).ConfigureAwait(false);
        await WriteFileGroupAsync(stdout, "Updated", outcome.UpdatedFiles).ConfigureAwait(false);
        await WriteFileGroupAsync(stdout, "Skipped", outcome.SkippedFiles).ConfigureAwait(false);

        foreach (var issue in outcome.McpIssues)
        {
            await stdout.WriteLineAsync($"  MCP {issue.Code}: {issue.Path}: {issue.Message}").ConfigureAwait(false);
        }

        await stdout.WriteLineAsync(
            $"  LLM Preflight:  provider={outcome.LlmPreflight.Provider}, model={outcome.LlmPreflight.Model}, auth={outcome.LlmPreflight.Auth}")
            .ConfigureAwait(false);
        await stdout.WriteLineAsync($"  {outcome.LlmPreflight.Summary}").ConfigureAwait(false);
    }

    private static async Task WriteFileGroupAsync(TextWriter stdout, string label, IReadOnlyList<string> files)
    {
        if (files.Count == 0)
        {
            return;
        }

        await stdout.WriteLineAsync($"  {label} files:  {string.Join(", ", files)}").ConfigureAwait(false);
    }
}
