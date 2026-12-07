using Factory.Core.Domain;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Security;

namespace Factory.Cli.Commands;

internal static class WorkItemLifecycleCommandHandler
{
    public static async Task<int> ExecuteInitAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            ["workspace", "state-dir", "id", "title", "spec", "adr", "target", "max-attempts", "actor"]);

        var workspace = command.GetRequiredOption("workspace");
        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var title = command.GetRequiredOption("title");
        var spec = command.GetRequiredOption("spec");
        var adr = command.GetRequiredOption("adr");
        var maxAttempts = command.GetOptionalPositiveInt("max-attempts") ?? WorkItemContext.DefaultMaxAttempts;
        var actor = command.GetOptionalOption("actor") ?? "human";

        var planes = CliCommandSupport.ValidatePlanesAndWorkspace(workspace, stateDir);
        var workspaceGuard = new SafePathGuard(planes.WorkspaceRoot);
        _ = workspaceGuard.ResolvePath(spec);
        _ = workspaceGuard.ResolvePath(adr);

        var targets = CliCommandSupport.ParseVerificationTargets(command.GetOptionValues("target"), workspaceGuard);
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);

        if (await store.ExistsAsync(id, cancellationToken).ConfigureAwait(false))
        {
            throw new DuplicateWorkItemException($"Work item '{id}' already exists in '{planes.WorkItemsDirectory}'.");
        }

        var item = WorkItemContext.Create(id, title, maxAttempts, targets);
        item.SubmitForSpecApproval(spec, adr, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Initialized work item '{item.Id}' in state '{item.State}' (HITL 1).").ConfigureAwait(false);
        await context.Stdout.WriteLineAsync($"  Workspace (Data Plane):  {planes.WorkspaceRoot}").ConfigureAwait(false);
        await context.Stdout.WriteLineAsync($"  State Dir (Control):     {planes.WorkItemsDirectory}").ConfigureAwait(false);
        await context.Stdout.WriteLineAsync($"  Targets:                 {string.Join(", ", item.VerificationTargets.Select(t => $"{t.DisplayLabel} ({t.Stack}:{t.WorkingDirectory})"))}")
            .ConfigureAwait(false);

        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteApproveSpecAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "actor"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.ApproveSpec(actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Approved spec for '{item.Id}'. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteStatusAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        var renderer = new CliConsoleRenderer(context.Stdout, context.Stderr);
        await renderer.WriteStatusAsync(item).ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteAcceptAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "actor"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.Accept(actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Accepted work item '{item.Id}'. Final state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteRequestChangesAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "feedback", "actor"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var feedback = command.GetRequiredOption("feedback");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.RequestChanges(feedback, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Requested changes for '{item.Id}'. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteResumeAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "guidance", "actor"], ["return-to-spec"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var guidance = command.GetRequiredOption("guidance");
        var returnToSpec = command.HasFlag("return-to-spec");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.ResumeFromEscalation(guidance, returnToSpec, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Resumed '{item.Id}' from escalation. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    public static async Task<int> ExecuteRejectAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "reason", "actor"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var reason = command.GetRequiredOption("reason");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CliCommandSupport.CreateStateOnlyStore(stateDir);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.Reject(reason, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await context.Stdout.WriteLineAsync($"Rejected work item '{item.Id}'. Final state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }
}
