using System.Text;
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
    public const int Cancelled = 6;
}

public sealed class FactoryCliApp
{
    public const int DefaultMaxGrillRounds = 8;
    public static readonly TimeSpan DefaultProgressInterval = TimeSpan.FromSeconds(3);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<AzureOpenAiOptions, IChatClient> _chatClientFactory;
    private readonly TimeSpan _progressInterval;

    public FactoryCliApp(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<AzureOpenAiOptions, IChatClient>? chatClientFactory = null,
        TimeSpan? progressInterval = null)
    {
        var effectiveInterval = progressInterval ?? DefaultProgressInterval;
        if (effectiveInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(progressInterval), "Progress interval must be greater than zero.");
        }

        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _chatClientFactory = chatClientFactory ?? AzureOpenAiChatClientFactory.Create;
        _progressInterval = effectiveInterval;
    }

    public Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default) =>
        RunAsync(args, stdout, stderr, stdin: null, cancellationToken);

    public async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        TextReader? stdin,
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
                "grill" => await ExecuteGrillAsync(command, stdout, stderr, stdin, cancellationToken).ConfigureAwait(false),
                "revise-spec" => await ExecuteReviseSpecAsync(command, stdout, stderr, stdin, cancellationToken).ConfigureAwait(false),
                "init" => await ExecuteInitAsync(command, stdout, cancellationToken).ConfigureAwait(false),
                "approve-spec" => await ExecuteApproveSpecAsync(command, stdout, cancellationToken).ConfigureAwait(false),
                "run" => await ExecuteRunAsync(command, stdout, stderr, cancellationToken).ConfigureAwait(false),
                "status" => await ExecuteStatusAsync(command, stdout, stderr, cancellationToken).ConfigureAwait(false),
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
        catch (Exception ex) when (ex is InvalidStateTransitionException or KeyNotFoundException or ArgumentException or DuplicateWorkItemException or ArtifactAlreadyExistsException)
        {
            await stderr.WriteLineAsync($"[STATE ERROR] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.DomainStateError;
        }
        catch (OperationCanceledException)
        {
            await stderr.WriteLineAsync("[CANCELLED] Operation cancelled.").ConfigureAwait(false);
            return CliExitCodes.Cancelled;
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"[ERROR] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.UnexpectedError;
        }
    }

    private async Task<int> ExecuteGrillAsync(
        ParsedCommand command,
        TextWriter stdout,
        TextWriter stderr,
        TextReader? stdin,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            [
                "workspace", "state-dir", "id", "title", "idea", "spec", "adr",
                "target", "max-rounds", "max-attempts", "actor", "max-iterations", "timeout-seconds"
            ],
            ["force", "stub"]);

        var workspace = command.GetRequiredOption("workspace");
        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var title = command.GetRequiredOption("title");
        var idea = command.GetRequiredOption("idea");
        var maxRounds = command.GetOptionalPositiveInt("max-rounds") ?? DefaultMaxGrillRounds;
        var maxAttempts = command.GetOptionalPositiveInt("max-attempts") ?? WorkItemContext.DefaultMaxAttempts;
        var actor = command.GetOptionalOption("actor") ?? "human";
        var maxIterations = command.GetOptionalPositiveInt("max-iterations");
        var timeoutSeconds = command.GetOptionalPositiveInt("timeout-seconds");
        var force = command.HasFlag("force");
        var useStub = command.HasFlag("stub");

        var planes = ControlDataPlaneGuard.ValidateAndResolve(workspace, stateDir);
        if (!Directory.Exists(planes.WorkspaceRoot))
        {
            throw new CliUsageException($"Workspace directory does not exist: '{planes.WorkspaceRoot}'.");
        }

        var workspaceGuard = new SafePathGuard(planes.WorkspaceRoot);
        var safeSlug = SanitizeFileSlug(id);
        var specRelPath = (command.GetOptionalOption("spec") ?? $"docs/specs/{safeSlug}.md").Trim();
        var adrRelPath = (command.GetOptionalOption("adr") ?? $"docs/adr/{safeSlug}.md").Trim();

        var specFullPath = workspaceGuard.ResolveWithinRoot(planes.WorkspaceRoot, workspaceGuard.ResolvePath(specRelPath));
        var adrFullPath = workspaceGuard.ResolveWithinRoot(planes.WorkspaceRoot, workspaceGuard.ResolvePath(adrRelPath));

        if (string.Equals(specFullPath, adrFullPath, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
        {
            throw new CliUsageException("Options '--spec' and '--adr' must point to distinct files.");
        }

        var targets = ParseVerificationTargets(command.GetOptionValues("target"), workspaceGuard);
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);

        if (await store.ExistsAsync(id, cancellationToken).ConfigureAwait(false))
        {
            throw new DuplicateWorkItemException($"Work item '{id}' already exists in '{planes.WorkItemsDirectory}'.");
        }

        EnsureArtifactsCanBeWritten(specFullPath, specRelPath, adrFullPath, adrRelPath, force);

        var renderer = new CliConsoleRenderer(stdout, stderr);
        var (grillAgentFactory, ownedChatClient) = CreateGrillAgentFactory(useStub, workspaceGuard, maxIterations, timeoutSeconds);
        try
        {
            await renderer.WriteGrillSessionHeaderAsync("Grill Session", id, title, useStub, maxRounds).ConfigureAwait(false);

            var loopOutcome = await RunInteractiveGrillLoopAsync(
                grillAgentFactory,
                renderer,
                id,
                title,
                idea,
                maxRounds,
                useStub,
                existingSpecMarkdown: null,
                existingAdrMarkdown: null,
                revisionFeedback: null,
                stdout,
                stderr,
                stdin,
                cancellationToken).ConfigureAwait(false);

            if (loopOutcome.ExitCode != CliExitCodes.Success || loopOutcome.Draft is null)
            {
                return loopOutcome.ExitCode;
            }

            var finalDraft = loopOutcome.Draft;

            // Re-validate overwrite guard right before writing artifacts to workspace.
            EnsureArtifactsCanBeWritten(specFullPath, specRelPath, adrFullPath, adrRelPath, force);

            WriteWorkspaceArtifactsAtomically(
                workspaceGuard,
                specFullPath,
                finalDraft.SpecMarkdown,
                adrFullPath,
                finalDraft.AdrMarkdown);

            var normalizedSpecRel = Path.GetRelativePath(planes.WorkspaceRoot, specFullPath).Replace('\\', '/');
            var normalizedAdrRel = Path.GetRelativePath(planes.WorkspaceRoot, adrFullPath).Replace('\\', '/');

            var item = WorkItemContext.Create(id, title, maxAttempts, targets);
            item.SubmitForSpecApproval(normalizedSpecRel, normalizedAdrRel, actor);
            await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

            await renderer.WriteGrillCompletionAsync(
                "Grill completed",
                item,
                finalDraft.Summary,
                specFullPath,
                adrFullPath,
                planes,
                $"Next step: review Spec/ADR and run 'approve-spec --state-dir \"{planes.StateRoot}\" --id \"{item.Id}\"'.").ConfigureAwait(false);

            return CliExitCodes.Success;
        }
        finally
        {
            ownedChatClient?.Dispose();
        }
    }

    private async Task<int> ExecuteReviseSpecAsync(
        ParsedCommand command,
        TextWriter stdout,
        TextWriter stderr,
        TextReader? stdin,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            ["workspace", "state-dir", "id", "feedback", "max-rounds", "actor", "max-iterations", "timeout-seconds"],
            ["stub"]);

        var workspace = command.GetRequiredOption("workspace");
        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");
        var feedback = command.GetRequiredOption("feedback");
        var maxRounds = command.GetOptionalPositiveInt("max-rounds") ?? DefaultMaxGrillRounds;
        var actor = command.GetOptionalOption("actor") ?? "human";
        var maxIterations = command.GetOptionalPositiveInt("max-iterations");
        var timeoutSeconds = command.GetOptionalPositiveInt("timeout-seconds");
        var useStub = command.HasFlag("stub");

        var planes = ControlDataPlaneGuard.ValidateAndResolve(workspace, stateDir);
        if (!Directory.Exists(planes.WorkspaceRoot))
        {
            throw new CliUsageException($"Workspace directory does not exist: '{planes.WorkspaceRoot}'.");
        }

        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);
        var item = await LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        if (item.State != WorkItemState.AwaitingSpecApproval)
        {
            throw new InvalidStateTransitionException(
                item.State,
                $"Cannot revise spec from state '{item.State}'. Work item must be in '{WorkItemState.AwaitingSpecApproval}'.",
                WorkItemState.Draft);
        }

        if (string.IsNullOrWhiteSpace(item.SpecPath) || string.IsNullOrWhiteSpace(item.AdrPath))
        {
            throw new ArgumentException($"Work item '{item.Id}' is missing SpecPath or AdrPath.");
        }

        var workspaceGuard = new SafePathGuard(planes.WorkspaceRoot);
        var specFullPath = workspaceGuard.ResolveWithinRoot(planes.WorkspaceRoot, workspaceGuard.ResolvePath(item.SpecPath));
        var adrFullPath = workspaceGuard.ResolveWithinRoot(planes.WorkspaceRoot, workspaceGuard.ResolvePath(item.AdrPath));

        if (!File.Exists(specFullPath))
        {
            throw new KeyNotFoundException($"Existing spec file '{item.SpecPath}' was not found in workspace '{planes.WorkspaceRoot}'.");
        }

        if (!File.Exists(adrFullPath))
        {
            throw new KeyNotFoundException($"Existing ADR file '{item.AdrPath}' was not found in workspace '{planes.WorkspaceRoot}'.");
        }

        var existingSpecMarkdown = await File.ReadAllTextAsync(specFullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var existingAdrMarkdown = await File.ReadAllTextAsync(adrFullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        var renderer = new CliConsoleRenderer(stdout, stderr);
        var (grillAgentFactory, ownedChatClient) = CreateGrillAgentFactory(useStub, workspaceGuard, maxIterations, timeoutSeconds);
        try
        {
            await renderer.WriteGrillSessionHeaderAsync("Spec Revision", item.Id, item.Title, useStub, maxRounds).ConfigureAwait(false);

            var loopOutcome = await RunInteractiveGrillLoopAsync(
                grillAgentFactory,
                renderer,
                item.Id,
                item.Title,
                initialIdea: item.Title,
                maxRounds,
                useStub,
                existingSpecMarkdown,
                existingAdrMarkdown,
                revisionFeedback: feedback,
                stdout,
                stderr,
                stdin,
                cancellationToken).ConfigureAwait(false);

            if (loopOutcome.ExitCode != CliExitCodes.Success || loopOutcome.Draft is null)
            {
                return loopOutcome.ExitCode;
            }

            var finalDraft = loopOutcome.Draft;
            var normalizedSpecRel = Path.GetRelativePath(planes.WorkspaceRoot, specFullPath).Replace('\\', '/');
            var normalizedAdrRel = Path.GetRelativePath(planes.WorkspaceRoot, adrFullPath).Replace('\\', '/');

            // Atomic HITL 1 revision: AwaitingSpecApproval -> Draft -> write artifacts -> AwaitingSpecApproval -> save.
            item.RequestSpecRevision(feedback, actor);

            WriteWorkspaceArtifactsAtomically(
                workspaceGuard,
                specFullPath,
                finalDraft.SpecMarkdown,
                adrFullPath,
                finalDraft.AdrMarkdown);

            item.SubmitForSpecApproval(normalizedSpecRel, normalizedAdrRel, actor);
            await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

            await renderer.WriteGrillCompletionAsync(
                "Spec revision completed",
                item,
                finalDraft.Summary,
                specFullPath,
                adrFullPath,
                planes,
                $"Next step: review revised Spec/ADR and run 'approve-spec --state-dir \"{planes.StateRoot}\" --id \"{item.Id}\"'.").ConfigureAwait(false);

            return CliExitCodes.Success;
        }
        finally
        {
            ownedChatClient?.Dispose();
        }
    }

    private (Func<IProgress<string>?, IGrillAgent> AgentFactory, IChatClient? OwnedChatClient) CreateGrillAgentFactory(
        bool useStub,
        SafePathGuard workspaceGuard,
        int? maxIterations,
        int? timeoutSeconds)
    {
        if (useStub)
        {
            return (_ => new StubGrillAgent(), null);
        }

        AzureOpenAiOptions azureOptions;
        try
        {
            azureOptions = AzureOpenAiOptions.FromEnvironment(_getEnvironmentVariable);
        }
        catch (InvalidOperationException ex)
        {
            throw new AzureOpenAiConfigurationException(ex.Message, ex);
        }

        var chatClient = _chatClientFactory(azureOptions);
        var grillOptions = new NativeGrillAgentOptions(
            maxIterationsPerRequest: maxIterations ?? 8,
            executionTimeout: timeoutSeconds.HasValue
                ? TimeSpan.FromSeconds(timeoutSeconds.Value)
                : null);

        return (progress => new NativeGrillAgent(chatClient, workspaceGuard, grillOptions, progress), chatClient);
    }

    private async Task<(int ExitCode, GrillDraft? Draft)> RunInteractiveGrillLoopAsync(
        Func<IProgress<string>?, IGrillAgent> grillAgentFactory,
        CliConsoleRenderer renderer,
        string id,
        string title,
        string initialIdea,
        int maxRounds,
        bool useStub,
        string? existingSpecMarkdown,
        string? existingAdrMarkdown,
        string? revisionFeedback,
        TextWriter stdout,
        TextWriter stderr,
        TextReader? stdin,
        CancellationToken cancellationToken)
    {
        var inputReader = stdin ?? TextReader.Null;
        var history = new List<GrillExchange>();
        var forceFinalize = false;
        var round = 1;

        while (true)
        {
            var isFinalRound = round >= maxRounds;
            var request = new GrillSessionRequest(
                WorkItemId: id,
                Title: title,
                InitialIdea: initialIdea,
                History: history,
                RoundNumber: round,
                MaxRounds: maxRounds,
                ForceFinalize: forceFinalize || isFinalRound,
                ExistingSpecMarkdown: existingSpecMarkdown,
                ExistingAdrMarkdown: existingAdrMarkdown,
                RevisionFeedback: revisionFeedback);

            GrillTurnResult turn;
            if (useStub)
            {
                var stubAgent = grillAgentFactory(null);
                turn = await stubAgent.RunTurnAsync(request, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                turn = await CliProgressIndicator.RunAsync(
                    stderr,
                    "Waiting for model...",
                    _progressInterval,
                    renderer.IsInteractive,
                    progress => grillAgentFactory(progress).RunTurnAsync(request, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }

            if (turn.Status == GrillTurnStatus.Cancelled)
            {
                await stderr.WriteLineAsync($"[CANCELLED] {turn.ErrorMessage ?? "Grill session cancelled."}").ConfigureAwait(false);
                return (CliExitCodes.Cancelled, null);
            }

            if (turn.Status is GrillTurnStatus.TimedOut or GrillTurnStatus.Failed)
            {
                await stderr.WriteLineAsync($"[GRILL ERROR] ({turn.Status}) {turn.ErrorMessage ?? "Grill turn failed."}").ConfigureAwait(false);
                return (CliExitCodes.UnexpectedError, null);
            }

            if (turn.Status == GrillTurnStatus.ReadyToDraft)
            {
                if (turn.Draft is null)
                {
                    await stderr.WriteLineAsync("[GRILL ERROR] Grill agent returned ReadyToDraft without draft content.").ConfigureAwait(false);
                    return (CliExitCodes.UnexpectedError, null);
                }

                return (CliExitCodes.Success, turn.Draft);
            }

            if (request.ForceFinalize)
            {
                await stderr.WriteLineAsync(
                    $"[GRILL ERROR] Grill agent returned '{turn.Status}' on round {round}/{maxRounds} even though ForceFinalize was required.")
                    .ConfigureAwait(false);
                return (CliExitCodes.UnexpectedError, null);
            }

            await renderer.WriteGrillRoundQuestionsAsync(round, maxRounds, turn.Questions).ConfigureAwait(false);
            var answer = await inputReader.ReadLineAsync(cancellationToken).ConfigureAwait(false);

            if (answer is null || string.Equals(answer.Trim(), "/cancel", StringComparison.OrdinalIgnoreCase))
            {
                await stdout.WriteLineAsync("Grill session cancelled. No files or state were written.").ConfigureAwait(false);
                return (CliExitCodes.Cancelled, null);
            }

            var trimmedAnswer = answer.Trim();
            if (string.Equals(trimmedAnswer, "/done", StringComparison.OrdinalIgnoreCase))
            {
                forceFinalize = true;
                round++;
                continue;
            }

            var recordedAnswer = string.IsNullOrWhiteSpace(trimmedAnswer)
                ? "(no additional input)"
                : trimmedAnswer;

            history.Add(new GrillExchange(round, turn.Questions, recordedAnswer));
            round++;
        }
    }

    private static void WriteWorkspaceArtifactsAtomically(
        SafePathGuard workspaceGuard,
        string specFullPath,
        string specMarkdown,
        string adrFullPath,
        string adrMarkdown)
    {
        var specTempPath = PrepareTempArtifact(workspaceGuard, specFullPath, specMarkdown);
        string? adrTempPath = null;

        try
        {
            adrTempPath = PrepareTempArtifact(workspaceGuard, adrFullPath, adrMarkdown);

            File.Move(specTempPath, specFullPath, overwrite: true);
            specTempPath = null;

            File.Move(adrTempPath, adrFullPath, overwrite: true);
            adrTempPath = null;
        }
        finally
        {
            CleanupTempFile(specTempPath);
            CleanupTempFile(adrTempPath);
        }
    }

    private static string PrepareTempArtifact(SafePathGuard workspaceGuard, string fullPath, string markdown)
    {
        var parentDir = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException($"Could not determine parent directory for '{fullPath}'.");

        _ = workspaceGuard.ResolveDirectory(parentDir);
        Directory.CreateDirectory(parentDir);

        var fileName = Path.GetFileName(fullPath);
        var tempPath = Path.Combine(parentDir, $".{fileName}.{Guid.NewGuid():N}.tmp");
        var contentWithTrailingNewline = markdown.EndsWith('\n') ? markdown : markdown + Environment.NewLine;

        File.WriteAllText(tempPath, contentWithTrailingNewline, Utf8NoBom);
        return tempPath;
    }

    private static void CleanupTempFile(string? tempPath)
    {
        if (string.IsNullOrEmpty(tempPath) || !File.Exists(tempPath))
        {
            return;
        }

        try
        {
            File.Delete(tempPath);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static void EnsureArtifactsCanBeWritten(
        string specFullPath,
        string specRelPath,
        string adrFullPath,
        string adrRelPath,
        bool force)
    {
        if (force)
        {
            return;
        }

        if (File.Exists(specFullPath))
        {
            throw new ArtifactAlreadyExistsException(
                $"Spec file '{specRelPath}' already exists in workspace. Pass --force to overwrite or specify a different --spec path.");
        }

        if (File.Exists(adrFullPath))
        {
            throw new ArtifactAlreadyExistsException(
                $"ADR file '{adrRelPath}' already exists in workspace. Pass --force to overwrite or specify a different --adr path.");
        }
    }

    private static string SanitizeFileSlug(string id)
    {
        var builder = new StringBuilder(id.Length);
        foreach (var ch in id.Trim())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        if (string.IsNullOrWhiteSpace(slug))
        {
            throw new CliUsageException($"Invalid work item ID '{id}': cannot derive safe file slug.");
        }

        return slug;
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
        TextWriter stderr,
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

        var renderer = new CliConsoleRenderer(stdout, stderr);
        IChatClient? ownedChatClient = null;
        try
        {
            var verificationOptions = new ProcessVerificationOptions(
                workspaceRoot: planes.WorkspaceRoot,
                logDirectory: planes.LogsDirectory,
                defaultTimeout: verifyTimeoutSeconds.HasValue
                    ? TimeSpan.FromSeconds(verifyTimeoutSeconds.Value)
                    : null);

            var verifier = new ProcessBuildVerifier(
                verificationOptions,
                defaultTarget: new VerificationTarget(DotNetVerificationAdapter.StackId, "."));

            WorkItemContext result;
            if (useStub)
            {
                var engine = new WorkflowEngine(store, new StubCodingAgent(), verifier);
                result = await engine.RunAutonomousLoopAsync(id, cancellationToken).ConfigureAwait(false);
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

                var workspaceGuard = new SafePathGuard(planes.WorkspaceRoot);

                result = await CliProgressIndicator.RunAsync(
                    stderr,
                    "Waiting for model...",
                    _progressInterval,
                    renderer.IsInteractive,
                    progress =>
                    {
                        var codingAgent = new NativeLlmCodingAgent(
                            ownedChatClient,
                            workspaceGuard,
                            agentOptions,
                            progress);
                        var engine = new WorkflowEngine(store, codingAgent, verifier);
                        return engine.RunAutonomousLoopAsync(id, cancellationToken);
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            await renderer.WriteRunSummaryAsync(result, useStub).ConfigureAwait(false);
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
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(["state-dir", "id"]);

        var stateDir = command.GetRequiredOption("state-dir");
        var id = command.GetRequiredOption("id");

        var store = CreateStateOnlyStore(stateDir);
        var item = await LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        var renderer = new CliConsoleRenderer(stdout, stderr);
        await renderer.WriteStatusAsync(item).ConfigureAwait(false);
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
        stdout.WriteLine("  grill           --workspace <dir> --state-dir <dir> --id <id> --title <title> --idea <text> [--spec <rel>] [--adr <rel>] [--target <stack:relDir[:label]>]... [--max-rounds <n>] [--max-attempts <n>] [--actor <name>] [--max-iterations <n>] [--timeout-seconds <n>] [--force] [--stub]");
        stdout.WriteLine("  revise-spec     --workspace <dir> --state-dir <dir> --id <id> --feedback <msg> [--max-rounds <n>] [--actor <name>] [--max-iterations <n>] [--timeout-seconds <n>] [--stub]");
        stdout.WriteLine("  init            --workspace <dir> --state-dir <dir> --id <id> --title <title> --spec <rel> --adr <rel> [--target <stack:relDir[:label]>]... [--max-attempts <n>] [--actor <name>]");
        stdout.WriteLine("  approve-spec    --state-dir <dir> --id <id> [--actor <name>]");
        stdout.WriteLine("  run             --workspace <dir> --state-dir <dir> --id <id> [--stub] [--max-iterations <n>] [--timeout-seconds <n>] [--verify-timeout-seconds <n>]");
        stdout.WriteLine("  status          --state-dir <dir> --id <id>");
        stdout.WriteLine("  accept          --state-dir <dir> --id <id> [--actor <name>]");
        stdout.WriteLine("  request-changes --state-dir <dir> --id <id> --feedback <msg> [--actor <name>]");
        stdout.WriteLine("  resume          --state-dir <dir> --id <id> --guidance <msg> [--return-to-spec] [--actor <name>]");
        stdout.WriteLine("  reject          --state-dir <dir> --id <id> --reason <msg> [--actor <name>]");
        stdout.WriteLine();
        stdout.WriteLine("Environment variables (required for 'grill', 'revise-spec', and 'run' without --stub):");
        stdout.WriteLine($"  {AzureOpenAiOptions.EndpointEnvVar}");
        stdout.WriteLine($"  {AzureOpenAiOptions.DeploymentNameEnvVar}");
        stdout.WriteLine($"  {AzureOpenAiOptions.ApiKeyEnvVar} (optional; defaults to DefaultAzureCredential)");
        stdout.WriteLine($"  {AzureOpenAiOptions.ApiModeEnvVar} (optional: 'chat' | 'responses'; default 'chat')");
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

    private sealed class ArtifactAlreadyExistsException : InvalidOperationException
    {
        public ArtifactAlreadyExistsException(string message)
            : base(message)
        {
        }
    }
}
