using Examen.Orchestrator.Application;

namespace Examen.Cli.Commands;

internal static class RunCommandHandler
{
    public static async Task<int> ExecuteRunAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            [
                "workspace", "state-dir", "id", "max-iterations",
                "timeout-seconds", "verify-timeout-seconds", "protect-path"
            ],
            ["stub", "skip-review", "no-worktree", "allow-protected-paths"]);

        var useStub = command.HasFlag("stub");
        var planes = CliCommandSupport.ResolvePlanes(command, context);
        var request = new RunWorkItemRequest
        {
            WorkspacePath = planes.WorkspaceRoot,
            StateDir = planes.StateRoot,
            WorkItemId = command.GetRequiredOption("id"),
            UseStub = useStub,
            SkipReview = command.HasFlag("skip-review"),
            NoWorktree = command.HasFlag("no-worktree"),
            AllowProtectedPaths = command.HasFlag("allow-protected-paths"),
            ProtectPaths = command.GetOptionValues("protect-path"),
            MaxIterations = command.GetOptionalPositiveInt("max-iterations"),
            AgentTimeoutSeconds = command.GetOptionalPositiveInt("timeout-seconds"),
            VerifyTimeoutSeconds = command.GetOptionalPositiveInt("verify-timeout-seconds")
        };

        var renderer = new CliConsoleRenderer(context.Stdout, context.Stderr);
        var runService = new ExamenRunApplicationService(context.GetEnvironmentVariable, context.ChatClientFactory);

        var result = await runService.RunAsync(
            request,
            progressRunner: runAction => CliProgressIndicator.RunAsync(
                context.Stderr,
                "Waiting for model...",
                context.ProgressInterval,
                renderer.IsInteractive,
                runAction,
                cancellationToken),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await renderer.WriteRunSummaryAsync(result, useStub).ConfigureAwait(false);
        return CliExitCodes.Success;
    }
}
