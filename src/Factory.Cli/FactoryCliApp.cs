using Factory.Agents.Native;
using Factory.Agents.Providers;
using Factory.Agents.Stubs;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Security;
using Factory.Infrastructure.Verification;
using Factory.Orchestrator.Engine;
using Microsoft.Extensions.AI;

namespace Factory.Cli;

public static class CliExitCodes
{
    public const int Success = 0;
    public const int UnexpectedError = 1;
    public const int UsageError = 2;
    public const int PlaneOrPathViolation = 3;
    public const int ConfigurationError = 4;
    public const int DomainStateError = 5;
}

public sealed class FactoryCliApp
{
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<AzureOpenAiOptions, IChatClient> _chatClientFactory;

    public FactoryCliApp(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<AzureOpenAiOptions, IChatClient>? chatClientFactory = null)
    {
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _chatClientFactory = chatClientFactory ?? AzureOpenAiChatClientFactory.Create;
    }

    public async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        try
        {
            var command = CliArgumentParser.Parse(args);
            if (command.Name == "help" || command.HasFlag("help"))
            {
                WriteHelp(stdout);
                return CliExitCodes.Success;
            }

            return command.Name switch
            {
                "init" => await ExecuteInitAsync(command, stdout, cancellationToken).ConfigureAwait(false),
                "approve-spec" => await ExecuteApproveSpecAsync(command, stdout, cancellationToken).ConfigureAwait(false),
                "run" => await ExecuteRunAsync(command, stdout, cancellationToken).ConfigureAwait(false),
                "status" => await ExecuteStatusAsync(command, stdout, cancellationToken).ConfigureAwait(false),
                "accept" => await ExecuteAcceptAsync(command, stdout, cancellationToken).ConfigureAwait(false),
                "request-changes" => await ExecuteRequestChangesAsync(command, stdout, cancellationToken).ConfigureAwait(false),
                "resume" => await ExecuteResumeAsync(command, stdout, cancellationToken).ConfigureAwait(false),
                "reject" => await ExecuteRejectAsync(command, stdout, cancellationToken).ConfigureAwait(false),
                _ => throw new CliUsageException($"Unknown command '{command.Name}'. Run with '--help' for usage.")
            };
        }
        catch (CliUsageException ex)
        {
            await stderr.WriteLineAsync($"[USAGE ERROR] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.UsageError;
        }
        catch (ControlDataPlaneViolationException ex)
        {
            await stderr.WriteLineAsync($"[CONTROL/DATA PLANE VIOLATION] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.PlaneOrPathViolation;
        }
        catch (WorkspacePathViolationException ex)
        {
            await stderr.WriteLineAsync($"[PATH VIOLATION] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.PlaneOrPathViolation;
        }
        catch (AzureOpenAiConfigurationException ex)
        {
            await stderr.WriteLineAsync($"[CONFIGURATION ERROR] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.ConfigurationError;
        }
        catch (Exception ex) when (ex is InvalidStateTransitionException or KeyNotFoundException or ArgumentException or DuplicateWorkItemException)
        {
            await stderr.WriteLineAsync($"[STATE ERROR] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.DomainStateError;
        }
        catch (OperationCanceledException)
        {
            await stderr.WriteLineAsync("[CANCELLED] Operation cancelled.").ConfigureAwait(false);
            return CliExitCodes.UnexpectedError;
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"[ERROR] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.UnexpectedError;
        }
    }

    private async Task<int> ExecuteInitAsync(
        ParsedCommand command,
        TextWriter stdout,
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

        var planes = ControlDataPlaneGuard.ValidateAndResolve(workspace, stateDir);
        if (!Directory.Exists(planes.WorkspaceRoot))
        {
            throw new CliUsageException($"Workspace directory does not exist: '{planes.WorkspaceRoot}'.");
        }

        var workspaceGuard = new SafePathGuard(planes.WorkspaceRoot);
        _ = workspaceGuard.ResolvePath(spec);
        _ = workspaceGuard.ResolvePath(adr);

        var targets = ParseVerificationTargets(command.GetOptionValues("target"), workspaceGuard);
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);

        if (await store.ExistsAsync(id, cancellationToken).ConfigureAwait(false))
        {
            throw new DuplicateWorkItemException($"Work item '{id}' already exists in '{planes.WorkItemsDirectory}'.");
        }

        var item = WorkItemContext.Create(id, title, maxAttempts, targets);
        item.SubmitForSpecApproval(spec, adr, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync($"Initialized work item '{item.Id}' in state '{item.State}' (HITL 1).").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Workspace (Data Plane):  {planes.WorkspaceRoot}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  State Dir (Control):     {planes.WorkItemsDirectory}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Targets:                 {string.Join(", ", item.VerificationTargets.Select(t => $"{t.DisplayLabel} ({t.Stack}:{t.WorkingDirectory})"))}")
            .ConfigureAwait(false);

        return CliExitCodes.Success;
    }

    private async Task<int> ExecuteApproveSpecAsync(
        ParsedCommand command,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "actor"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CreateStateOnlyStore(stateDir);
        var item = await LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.ApproveSpec(actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync($"Approved spec for '{item.Id}'. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    private async Task<int> ExecuteRunAsync(
        ParsedCommand command,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            ["workspace", "state-dir", "id", "max-iterations", "timeout-seconds", "verify-timeout-seconds"],
            ["stub"]);

        var workspace = command.GetRequiredOption("workspace");
        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var useStub = command.HasFlag("stub");
        var maxIterations = command.GetOptionalPositiveInt("max-iterations");
        var agentTimeoutSeconds = command.GetOptionalPositiveInt("timeout-seconds");
        var verifyTimeoutSeconds = command.GetOptionalPositiveInt("verify-timeout-seconds");

        var planes = ControlDataPlaneGuard.ValidateAndResolve(workspace, stateDir);
        if (!Directory.Exists(planes.WorkspaceRoot))
        {
            throw new CliUsageException($"Workspace directory does not exist: '{planes.WorkspaceRoot}'.");
        }

        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);
        _ = await LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        IChatClient? ownedChatClient = null;
        try
        {
            ICodingAgent codingAgent;
            if (useStub)
            {
                codingAgent = new StubCodingAgent();
            }
            else
            {
                AzureOpenAiOptions azureOptions;
                try
                {
                    azureOptions = AzureOpenAiOptions.FromEnvironment(_getEnvironmentVariable);
                }
                catch (InvalidOperationException ex)
                {
                    throw new AzureOpenAiConfigurationException(ex.Message, ex);
                }

                ownedChatClient = _chatClientFactory(azureOptions);

                var agentOptions = new NativeCodingAgentOptions(
                    maxIterationsPerRequest: maxIterations ?? 12,
                    executionTimeout: agentTimeoutSeconds.HasValue
                        ? TimeSpan.FromSeconds(agentTimeoutSeconds.Value)
                        : null);

                codingAgent = new NativeLlmCodingAgent(
                    ownedChatClient,
                    new SafePathGuard(planes.WorkspaceRoot),
                    agentOptions);
            }

            var verificationOptions = new ProcessVerificationOptions(
                workspaceRoot: planes.WorkspaceRoot,
                logDirectory: planes.LogsDirectory,
                defaultTimeout: verifyTimeoutSeconds.HasValue
                    ? TimeSpan.FromSeconds(verifyTimeoutSeconds.Value)
                    : null);

            var verifier = new ProcessBuildVerifier(
                verificationOptions,
                defaultTarget: new VerificationTarget(DotNetVerificationAdapter.StackId, "."));

            var engine = new WorkflowEngine(store, codingAgent, verifier);
            var result = await engine.RunAutonomousLoopAsync(id, cancellationToken).ConfigureAwait(false);

            await stdout.WriteLineAsync($"Run finished for '{result.Id}'.").ConfigureAwait(false);
            await stdout.WriteLineAsync($"  Mode:     {(useStub ? "stub" : "native-llm")}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"  State:    {result.State}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"  Attempts: {result.AttemptCount}/{result.MaxAttempts}").ConfigureAwait(false);

            if (result.Evidence is not null)
            {
                await stdout.WriteLineAsync($"  Evidence: Build={result.Evidence.BuildSucceeded}, Tests={result.Evidence.TestsSucceeded}, Sufficient={result.Evidence.IsSufficientForAcceptance}")
                    .ConfigureAwait(false);
                if (result.Evidence.VerificationSteps is { Count: > 0 })
                {
                    foreach (var step in result.Evidence.VerificationSteps)
                    {
                        await stdout.WriteLineAsync($"    - [{step.StepName}] Succeeded={step.Succeeded}, ExitCode={step.ExitCode}, Duration={step.Duration.TotalSeconds:0.00}s, Log={step.LogFilePath ?? "(none)"}")
                            .ConfigureAwait(false);
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(result.LastFailureReason))
            {
                await stdout.WriteLineAsync($"  LastFailureReason: {result.LastFailureReason}").ConfigureAwait(false);
            }

            return CliExitCodes.Success;
        }
        finally
        {
            ownedChatClient?.Dispose();
        }
    }

    private async Task<int> ExecuteStatusAsync(
        ParsedCommand command,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");

        var store = CreateStateOnlyStore(stateDir);
        var item = await LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync($"WorkItem: {item.Id} - {item.Title}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"State:    {item.State}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Attempts: {item.AttemptCount}/{item.MaxAttempts}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"SpecPath: {item.SpecPath ?? "(none)"}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"AdrPath:  {item.AdrPath ?? "(none)"}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Targets:  {(item.VerificationTargets.Count == 0 ? "(default)" : string.Join(", ", item.VerificationTargets.Select(t => $"{t.DisplayLabel} ({t.Stack}:{t.WorkingDirectory})")))}")
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(item.LastFailureReason))
        {
            await stdout.WriteLineAsync($"LastFailureReason: {item.LastFailureReason}").ConfigureAwait(false);
        }

        if (item.Evidence is not null)
        {
            await stdout.WriteLineAsync($"AcceptanceEvidence (CollectedAtUtc={item.Evidence.CollectedAtUtc:O}):").ConfigureAwait(false);
            await stdout.WriteLineAsync($"  BuildSucceeded: {item.Evidence.BuildSucceeded}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"  TestsSucceeded: {item.Evidence.TestsSucceeded}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"  DiffSummary:    {item.Evidence.DiffSummary}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"  ExecutionOutput: {item.Evidence.ExecutionOutput}").ConfigureAwait(false);
            if (item.Evidence.VerificationSteps is { Count: > 0 })
            {
                await stdout.WriteLineAsync("  VerificationSteps:").ConfigureAwait(false);
                foreach (var step in item.Evidence.VerificationSteps)
                {
                    await stdout.WriteLineAsync($"    - {step.StepName}: Succeeded={step.Succeeded}, ExitCode={step.ExitCode}, TimedOut={step.TimedOut}, Log={step.LogFilePath ?? "(none)"}")
                        .ConfigureAwait(false);
                }
            }
        }

        return CliExitCodes.Success;
    }

    private async Task<int> ExecuteAcceptAsync(
        ParsedCommand command,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "actor"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CreateStateOnlyStore(stateDir);
        var item = await LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.Accept(actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync($"Accepted work item '{item.Id}'. Final state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    private async Task<int> ExecuteRequestChangesAsync(
        ParsedCommand command,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "feedback", "actor"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var feedback = command.GetRequiredOption("feedback");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CreateStateOnlyStore(stateDir);
        var item = await LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.RequestChanges(feedback, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync($"Requested changes for '{item.Id}'. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    private async Task<int> ExecuteResumeAsync(
        ParsedCommand command,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "guidance", "actor"], ["return-to-spec"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var guidance = command.GetRequiredOption("guidance");
        var returnToSpec = command.HasFlag("return-to-spec");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CreateStateOnlyStore(stateDir);
        var item = await LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.ResumeFromEscalation(guidance, returnToSpec, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync($"Resumed '{item.Id}' from escalation. New state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    private async Task<int> ExecuteRejectAsync(
        ParsedCommand command,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id", "reason", "actor"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var reason = command.GetRequiredOption("reason");
        var actor = command.GetOptionalOption("actor") ?? "human";

        var store = CreateStateOnlyStore(stateDir);
        var item = await LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        item.Reject(reason, actor);
        await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync($"Rejected work item '{item.Id}'. Final state: '{item.State}'.").ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    private static JsonFileWorkItemStore CreateStateOnlyStore(string stateDir)
    {
        var paths = ControlDataPlaneGuard.ResolveStateOnlyPaths(stateDir);
        return new JsonFileWorkItemStore(paths.WorkItemsDirectory);
    }

    private static async Task<WorkItemContext> LoadRequiredAsync(
        IWorkItemStore store,
        string workItemId,
        CancellationToken cancellationToken)
    {
        return await store.LoadAsync(workItemId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Work item '{workItemId}' was not found.");
    }

    private static IReadOnlyList<VerificationTarget> ParseVerificationTargets(
        IReadOnlyList<string> rawTargets,
        SafePathGuard workspaceGuard)
    {
        if (rawTargets.Count == 0)
        {
            return [new VerificationTarget(DotNetVerificationAdapter.StackId, ".")];
        }

        var targets = new List<VerificationTarget>(rawTargets.Count);
        foreach (var raw in rawTargets)
        {
            var parts = raw.Split(':', StringSplitOptions.None);
            if (parts.Length is < 2 or > 3
                || string.IsNullOrWhiteSpace(parts[0])
                || string.IsNullOrWhiteSpace(parts[1]))
            {
                throw new CliUsageException(
                    $"Invalid --target format '{raw}'. Expected '<stack>:<relativeDir>' or '<stack>:<relativeDir>:<label>' (e.g. 'dotnet:.').");
            }

            var stack = parts[0].Trim();
            var relDir = parts[1].Trim();
            var label = parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2].Trim() : null;

            _ = workspaceGuard.ResolveDirectory(relDir);
            targets.Add(new VerificationTarget(stack, relDir, Label: label));
        }

        return targets;
    }

    private static void WriteHelp(TextWriter stdout)
    {
        stdout.WriteLine("SoftwareFactory CLI (ADR-004 Composition Root)");
        stdout.WriteLine();
        stdout.WriteLine("Commands:");
        stdout.WriteLine("  init            --workspace <dir> --state-dir <dir> --id <id> --title <title> --spec <rel> --adr <rel> [--target <stack:relDir[:label]>]... [--max-attempts <n>] [--actor <name>]");
        stdout.WriteLine("  approve-spec    --state-dir <dir> --id <id> [--actor <name>]");
        stdout.WriteLine("  run             --workspace <dir> --state-dir <dir> --id <id> [--stub] [--max-iterations <n>] [--timeout-seconds <n>] [--verify-timeout-seconds <n>]");
        stdout.WriteLine("  status          --state-dir <dir> --id <id>");
        stdout.WriteLine("  accept          --state-dir <dir> --id <id> [--actor <name>]");
        stdout.WriteLine("  request-changes --state-dir <dir> --id <id> --feedback <msg> [--actor <name>]");
        stdout.WriteLine("  resume          --state-dir <dir> --id <id> --guidance <msg> [--return-to-spec] [--actor <name>]");
        stdout.WriteLine("  reject          --state-dir <dir> --id <id> --reason <msg> [--actor <name>]");
        stdout.WriteLine();
        stdout.WriteLine("Environment variables (required for 'run' without --stub):");
        stdout.WriteLine($"  {AzureOpenAiOptions.EndpointEnvVar}");
        stdout.WriteLine($"  {AzureOpenAiOptions.DeploymentNameEnvVar}");
        stdout.WriteLine($"  {AzureOpenAiOptions.ApiKeyEnvVar} (optional; defaults to DefaultAzureCredential)");
    }

    private sealed class AzureOpenAiConfigurationException : InvalidOperationException
    {
        public AzureOpenAiConfigurationException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private sealed class DuplicateWorkItemException : InvalidOperationException
    {
        public DuplicateWorkItemException(string message)
            : base(message)
        {
        }
    }
}
