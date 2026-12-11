using System.Diagnostics;
using System.Text;
using Factory.Agents.Native;
using Factory.Agents.Providers;
using Factory.Agents.Stubs;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Factory.Core.Telemetry;
using Factory.Infrastructure.Persistence;
using Factory.Infrastructure.Security;
using Factory.Orchestrator.Application;
using Microsoft.Extensions.AI;

namespace Factory.Cli.Commands;

internal static class GrillCommandHandler
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<int> ExecuteGrillAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            [
                "workspace", "state-dir", "id", "title", "idea", "spec", "adr",
                "target", "max-rounds", "max-attempts", "actor", "max-iterations", "timeout-seconds"
            ],
            ["force", "stub"]);

        var id = command.GetRequiredOption("id");
        var title = command.GetRequiredOption("title");
        var idea = command.GetRequiredOption("idea");
        var maxRounds = command.GetOptionalPositiveInt("max-rounds") ?? FactoryCliApp.DefaultMaxGrillRounds;
        var maxAttempts = command.GetOptionalPositiveInt("max-attempts") ?? WorkItemContext.DefaultMaxAttempts;
        var actor = command.GetOptionalOption("actor") ?? "human";
        var force = command.HasFlag("force");
        var useStub = command.HasFlag("stub");

        var planes = CliCommandSupport.ValidatePlanesAndWorkspace(
            command.GetRequiredOption("workspace"),
            command.GetRequiredOption("state-dir"));
        var workspaceGuard = new SafePathGuard(planes.WorkspaceRoot);
        var artifacts = ResolveNewArtifactPaths(command, id, planes.WorkspaceRoot, workspaceGuard);
        var targets = CliCommandSupport.ParseVerificationTargets(command.GetOptionValues("target"), workspaceGuard);
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);

        if (await store.ExistsAsync(id, cancellationToken).ConfigureAwait(false))
        {
            throw new DuplicateWorkItemException($"Work item '{id}' already exists in '{planes.WorkItemsDirectory}'.");
        }

        EnsureArtifactsCanBeWritten(artifacts, force);

        var renderer = new CliConsoleRenderer(context.Stdout, context.Stderr);
        var (agentFactory, ownedChatClient, grillMetadata) = CreateGrillAgentFactory(
            context,
            useStub,
            workspaceGuard,
            command.GetOptionalPositiveInt("max-iterations"),
            command.GetOptionalPositiveInt("timeout-seconds"));

        try
        {
            await renderer.WriteGrillSessionHeaderAsync("Grill Session", id, title, useStub, maxRounds).ConfigureAwait(false);

            var loopRequest = new GrillLoopParameters(
                Id: id,
                Title: title,
                InitialIdea: idea,
                MaxRounds: maxRounds,
                UseStub: useStub);

            var (outcome, telemetryRecord) = await RunTrackedGrillSessionAsync(
                agentFactory,
                renderer,
                loopRequest,
                attemptNumber: 1,
                grillMetadata,
                context,
                cancellationToken).ConfigureAwait(false);
            if (outcome.ExitCode != CliExitCodes.Success || outcome.Draft is null)
            {
                return outcome.ExitCode;
            }

            EnsureArtifactsCanBeWritten(artifacts, force);
            WriteWorkspaceArtifactsAtomically(workspaceGuard, artifacts, outcome.Draft);

            var item = WorkItemContext.Create(id, title, maxAttempts, targets);
            item.RecordExecutionTelemetry(telemetryRecord);
            item.SubmitForSpecApproval(artifacts.NormalizedSpecRel, artifacts.NormalizedAdrRel, actor);
            await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

            await renderer.WriteGrillCompletionAsync(
                "Grill completed",
                item,
                outcome.Draft.Summary,
                artifacts.SpecFullPath,
                artifacts.AdrFullPath,
                planes,
                $"Next step: review Spec/ADR and run 'approve-spec --state-dir \"{planes.StateRoot}\" --id \"{item.Id}\"'.").ConfigureAwait(false);

            return CliExitCodes.Success;
        }
        finally
        {
            ownedChatClient?.Dispose();
        }
    }

    public static async Task<int> ExecuteReviseSpecAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        command.EnsureOnlyAllowed(
            ["workspace", "state-dir", "id", "feedback", "max-rounds", "actor", "max-iterations", "timeout-seconds"],
            ["stub"]);

        var id = command.GetRequiredOption("id");
        var feedback = command.GetRequiredOption("feedback");
        var maxRounds = command.GetOptionalPositiveInt("max-rounds") ?? FactoryCliApp.DefaultMaxGrillRounds;
        var actor = command.GetOptionalOption("actor") ?? "human";
        var useStub = command.HasFlag("stub");

        var planes = CliCommandSupport.ValidatePlanesAndWorkspace(
            command.GetRequiredOption("workspace"),
            command.GetRequiredOption("state-dir"));
        var store = new JsonFileWorkItemStore(planes.WorkItemsDirectory);
        var item = await CliCommandSupport.LoadRequiredAsync(store, id, cancellationToken).ConfigureAwait(false);

        EnsureReadyForSpecRevision(item);

        var workspaceGuard = new SafePathGuard(planes.WorkspaceRoot);
        var artifacts = ResolveExistingArtifactPaths(item, planes.WorkspaceRoot, workspaceGuard);
        var existingSpec = await File.ReadAllTextAsync(artifacts.SpecFullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var existingAdr = await File.ReadAllTextAsync(artifacts.AdrFullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        var renderer = new CliConsoleRenderer(context.Stdout, context.Stderr);
        var (agentFactory, ownedChatClient, grillMetadata) = CreateGrillAgentFactory(
            context,
            useStub,
            workspaceGuard,
            command.GetOptionalPositiveInt("max-iterations"),
            command.GetOptionalPositiveInt("timeout-seconds"));

        try
        {
            await renderer.WriteGrillSessionHeaderAsync("Spec Revision", item.Id, item.Title, useStub, maxRounds).ConfigureAwait(false);

            var loopRequest = new GrillLoopParameters(
                Id: item.Id,
                Title: item.Title,
                InitialIdea: item.Title,
                MaxRounds: maxRounds,
                UseStub: useStub,
                ExistingSpecMarkdown: existingSpec,
                ExistingAdrMarkdown: existingAdr,
                RevisionFeedback: feedback);

            var grillAttemptNumber = item.ExecutionHistory.Count(static entry => entry.Stage == ExecutionStage.Grill) + 1;
            var (outcome, telemetryRecord) = await RunTrackedGrillSessionAsync(
                agentFactory,
                renderer,
                loopRequest,
                grillAttemptNumber,
                grillMetadata,
                context,
                cancellationToken).ConfigureAwait(false);
            if (outcome.ExitCode != CliExitCodes.Success || outcome.Draft is null)
            {
                return outcome.ExitCode;
            }

            // Atomic HITL 1 revision: AwaitingSpecApproval -> Draft -> write artifacts -> AwaitingSpecApproval -> save.
            item.RequestSpecRevision(feedback, actor);
            WriteWorkspaceArtifactsAtomically(workspaceGuard, artifacts, outcome.Draft);
            item.RecordExecutionTelemetry(telemetryRecord);
            item.SubmitForSpecApproval(artifacts.NormalizedSpecRel, artifacts.NormalizedAdrRel, actor);
            await store.SaveAsync(item, cancellationToken).ConfigureAwait(false);

            await renderer.WriteGrillCompletionAsync(
                "Spec revision completed",
                item,
                outcome.Draft.Summary,
                artifacts.SpecFullPath,
                artifacts.AdrFullPath,
                planes,
                $"Next step: review revised Spec/ADR and run 'approve-spec --state-dir \"{planes.StateRoot}\" --id \"{item.Id}\"'.").ConfigureAwait(false);

            return CliExitCodes.Success;
        }
        finally
        {
            ownedChatClient?.Dispose();
        }
    }

    private static (Func<IProgress<string>?, IGrillAgent> AgentFactory, IChatClient? OwnedChatClient, StageExecutionMetadata Metadata) CreateGrillAgentFactory(
        CliCommandContext context,
        bool useStub,
        SafePathGuard workspaceGuard,
        int? maxIterations,
        int? timeoutSeconds)
    {
        if (useStub)
        {
            return (_ => new StubGrillAgent(), null, new StageExecutionMetadata("stub", "stub"));
        }

        var llmOptions = LlmProviderOptions.FromEnvironment(FactoryAgentRole.Grill, context.GetEnvironmentVariable);
        var pricingRate = LlmPricingResolver.ResolveFromEnvironment(FactoryAgentRole.Grill, context.GetEnvironmentVariable);
        var chatClient = context.ChatClientFactory(llmOptions);
        var grillOptions = new NativeGrillAgentOptions(
            maxIterationsPerRequest: maxIterations ?? 8,
            executionTimeout: timeoutSeconds.HasValue
                ? TimeSpan.FromSeconds(timeoutSeconds.Value)
                : null);

        return (
            progress => new NativeGrillAgent(chatClient, workspaceGuard, grillOptions, progress),
            chatClient,
            new StageExecutionMetadata(llmOptions.Provider, llmOptions.Model, pricingRate));
    }

    private static async Task<(GrillLoopOutcome Outcome, ExecutionTelemetryRecord Telemetry)> RunTrackedGrillSessionAsync(
        Func<IProgress<string>?, IGrillAgent> agentFactory,
        CliConsoleRenderer renderer,
        GrillLoopParameters parameters,
        int attemptNumber,
        StageExecutionMetadata metadata,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        var startedAtUtc = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        using var activity = FactoryTelemetry.ActivitySource.StartActivity("factory.grill");
        activity?.SetTag(FactoryTelemetry.WorkItemId, parameters.Id);
        activity?.SetTag(FactoryTelemetry.Attempt, attemptNumber);
        activity?.SetTag(FactoryTelemetry.Role, "grill");

        var outcome = await RunInteractiveGrillLoopAsync(agentFactory, renderer, parameters, context, cancellationToken)
            .ConfigureAwait(false);
        stopwatch.Stop();

        var succeeded = outcome.ExitCode == CliExitCodes.Success && outcome.Draft is not null;
        var record = new ExecutionTelemetryRecord(
            Stage: ExecutionStage.Grill,
            AttemptNumber: attemptNumber,
            StartedAtUtc: startedAtUtc,
            DurationMs: stopwatch.ElapsedMilliseconds,
            Succeeded: succeeded,
            StopReason: outcome.StopReason,
            Provider: metadata.Provider,
            Model: metadata.Model,
            IterationsUsed: outcome.IterationsUsed,
            TokenUsage: outcome.TokenUsage,
            EstimatedCostUsd: metadata.PricingRate?.CalculateUsd(outcome.TokenUsage),
            Summary: outcome.Draft?.Summary);

        FactoryTelemetry.ApplyStageTags(activity, record);
        FactoryTelemetry.RecordStageMetrics(record);

        return (outcome, record);
    }

    private static async Task<GrillLoopOutcome> RunInteractiveGrillLoopAsync(
        Func<IProgress<string>?, IGrillAgent> agentFactory,
        CliConsoleRenderer renderer,
        GrillLoopParameters parameters,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        var inputReader = context.Stdin ?? TextReader.Null;
        var history = new List<GrillExchange>();
        var tokenAccumulator = new TokenUsageAccumulator();
        var totalIterations = 0;
        var forceFinalize = false;
        var round = 1;

        while (true)
        {
            var request = new GrillSessionRequest(
                WorkItemId: parameters.Id,
                Title: parameters.Title,
                InitialIdea: parameters.InitialIdea,
                History: history,
                RoundNumber: round,
                MaxRounds: parameters.MaxRounds,
                ForceFinalize: forceFinalize || round >= parameters.MaxRounds,
                ExistingSpecMarkdown: parameters.ExistingSpecMarkdown,
                ExistingAdrMarkdown: parameters.ExistingAdrMarkdown,
                RevisionFeedback: parameters.RevisionFeedback);

            var turn = await RunGrillTurnWithProgressAsync(agentFactory, renderer, parameters.UseStub, request, context, cancellationToken)
                .ConfigureAwait(false);

            totalIterations += turn.IterationsUsed;
            tokenAccumulator.Add(turn.TokenUsage);

            var terminalResult = await TryResolveTerminalTurnAsync(turn, request, context.Stderr).ConfigureAwait(false);
            if (terminalResult.HasValue)
            {
                return new GrillLoopOutcome(
                    terminalResult.Value.ExitCode,
                    terminalResult.Value.Draft,
                    totalIterations,
                    tokenAccumulator.ToUsage(),
                    terminalResult.Value.StopReason);
            }

            await renderer.WriteGrillRoundQuestionsAsync(round, parameters.MaxRounds, turn.Questions).ConfigureAwait(false);
            var answer = await inputReader.ReadLineAsync(cancellationToken).ConfigureAwait(false);

            if (IsCancelInput(answer))
            {
                await context.Stdout.WriteLineAsync("Grill session cancelled. No files or state were written.").ConfigureAwait(false);
                return new GrillLoopOutcome(
                    CliExitCodes.Cancelled,
                    Draft: null,
                    totalIterations,
                    tokenAccumulator.ToUsage(),
                    AgentStopReason.Cancelled);
            }

            var trimmed = answer!.Trim();
            if (string.Equals(trimmed, "/done", StringComparison.OrdinalIgnoreCase))
            {
                forceFinalize = true;
                round++;
                continue;
            }

            history.Add(new GrillExchange(round, turn.Questions, string.IsNullOrWhiteSpace(trimmed) ? "(no additional input)" : trimmed));
            round++;
        }
    }

    private static Task<GrillTurnResult> RunGrillTurnWithProgressAsync(
        Func<IProgress<string>?, IGrillAgent> agentFactory,
        CliConsoleRenderer renderer,
        bool useStub,
        GrillSessionRequest request,
        CliCommandContext context,
        CancellationToken cancellationToken)
    {
        if (useStub)
        {
            return agentFactory(null).RunTurnAsync(request, cancellationToken);
        }

        return CliProgressIndicator.RunAsync(
            context.Stderr,
            "Waiting for model...",
            context.ProgressInterval,
            renderer.IsInteractive,
            progress => agentFactory(progress).RunTurnAsync(request, cancellationToken),
            cancellationToken);
    }

    private static async Task<(int ExitCode, GrillDraft? Draft, AgentStopReason StopReason)?> TryResolveTerminalTurnAsync(
        GrillTurnResult turn,
        GrillSessionRequest request,
        TextWriter stderr)
    {
        if (turn.Status == GrillTurnStatus.Cancelled)
        {
            await stderr.WriteLineAsync($"[CANCELLED] {turn.ErrorMessage ?? "Grill session cancelled."}").ConfigureAwait(false);
            return (CliExitCodes.Cancelled, null, AgentStopReason.Cancelled);
        }

        if (turn.Status is GrillTurnStatus.TimedOut or GrillTurnStatus.Failed)
        {
            await stderr.WriteLineAsync($"[GRILL ERROR] ({turn.Status}) {turn.ErrorMessage ?? "Grill turn failed."}").ConfigureAwait(false);
            var stopReason = turn.Status == GrillTurnStatus.TimedOut
                ? AgentStopReason.TimedOut
                : AgentStopReason.Failed;
            return (CliExitCodes.UnexpectedError, null, stopReason);
        }

        if (turn.Status == GrillTurnStatus.ReadyToDraft)
        {
            if (turn.Draft is null)
            {
                await stderr.WriteLineAsync("[GRILL ERROR] Grill agent returned ReadyToDraft without draft content.").ConfigureAwait(false);
                return (CliExitCodes.UnexpectedError, null, AgentStopReason.Failed);
            }

            return (CliExitCodes.Success, turn.Draft, AgentStopReason.Completed);
        }

        if (request.ForceFinalize)
        {
            await stderr.WriteLineAsync(
                $"[GRILL ERROR] Grill agent returned '{turn.Status}' on round {request.RoundNumber}/{request.MaxRounds} even though ForceFinalize was required.")
                .ConfigureAwait(false);
            return (CliExitCodes.UnexpectedError, null, AgentStopReason.Failed);
        }

        return null;
    }

    private static bool IsCancelInput(string? answer) =>
        answer is null || string.Equals(answer.Trim(), "/cancel", StringComparison.OrdinalIgnoreCase);

    private static void EnsureReadyForSpecRevision(WorkItemContext item)
    {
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
    }

    private static GrillArtifactPaths ResolveNewArtifactPaths(
        ParsedCommand command,
        string id,
        string workspaceRoot,
        SafePathGuard workspaceGuard)
    {
        var safeSlug = SanitizeFileSlug(id);
        var specRel = (command.GetOptionalOption("spec") ?? $"docs/specs/{safeSlug}.md").Trim();
        var adrRel = (command.GetOptionalOption("adr") ?? $"docs/adr/{safeSlug}.md").Trim();

        var specFull = workspaceGuard.ResolveWithinRoot(workspaceRoot, workspaceGuard.ResolvePath(specRel));
        var adrFull = workspaceGuard.ResolveWithinRoot(workspaceRoot, workspaceGuard.ResolvePath(adrRel));

        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (string.Equals(specFull, adrFull, comparison))
        {
            throw new CliUsageException("Options '--spec' and '--adr' must point to distinct files.");
        }

        return new GrillArtifactPaths(
            specRel,
            adrRel,
            specFull,
            adrFull,
            Path.GetRelativePath(workspaceRoot, specFull).Replace('\\', '/'),
            Path.GetRelativePath(workspaceRoot, adrFull).Replace('\\', '/'));
    }

    private static GrillArtifactPaths ResolveExistingArtifactPaths(
        WorkItemContext item,
        string workspaceRoot,
        SafePathGuard workspaceGuard)
    {
        var specFull = workspaceGuard.ResolveWithinRoot(workspaceRoot, workspaceGuard.ResolvePath(item.SpecPath!));
        var adrFull = workspaceGuard.ResolveWithinRoot(workspaceRoot, workspaceGuard.ResolvePath(item.AdrPath!));

        if (!File.Exists(specFull))
        {
            throw new KeyNotFoundException($"Existing spec file '{item.SpecPath}' was not found in workspace '{workspaceRoot}'.");
        }

        if (!File.Exists(adrFull))
        {
            throw new KeyNotFoundException($"Existing ADR file '{item.AdrPath}' was not found in workspace '{workspaceRoot}'.");
        }

        return new GrillArtifactPaths(
            item.SpecPath!,
            item.AdrPath!,
            specFull,
            adrFull,
            Path.GetRelativePath(workspaceRoot, specFull).Replace('\\', '/'),
            Path.GetRelativePath(workspaceRoot, adrFull).Replace('\\', '/'));
    }

    private static void EnsureArtifactsCanBeWritten(GrillArtifactPaths artifacts, bool force)
    {
        if (force)
        {
            return;
        }

        if (File.Exists(artifacts.SpecFullPath))
        {
            throw new ArtifactAlreadyExistsException(
                $"Spec file '{artifacts.SpecRelPath}' already exists in workspace. Pass --force to overwrite or specify a different --spec path.");
        }

        if (File.Exists(artifacts.AdrFullPath))
        {
            throw new ArtifactAlreadyExistsException(
                $"ADR file '{artifacts.AdrRelPath}' already exists in workspace. Pass --force to overwrite or specify a different --adr path.");
        }
    }

    private static void WriteWorkspaceArtifactsAtomically(
        SafePathGuard workspaceGuard,
        GrillArtifactPaths artifacts,
        GrillDraft draft)
    {
        var specTempPath = PrepareTempArtifact(workspaceGuard, artifacts.SpecFullPath, draft.SpecMarkdown);
        string? adrTempPath = null;

        try
        {
            adrTempPath = PrepareTempArtifact(workspaceGuard, artifacts.AdrFullPath, draft.AdrMarkdown);

            File.Move(specTempPath, artifacts.SpecFullPath, overwrite: true);
            specTempPath = null;

            File.Move(adrTempPath, artifacts.AdrFullPath, overwrite: true);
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
        catch (IOException)
        {
            // Best-effort cleanup of temp file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp file.
        }
    }

    private static string SanitizeFileSlug(string id)
    {
        var builder = new StringBuilder(id.Length);
        foreach (var ch in id.Trim())
        {
            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'
                ? char.ToLowerInvariant(ch)
                : '-');
        }

        var slug = builder.ToString().Trim('-');
        if (string.IsNullOrWhiteSpace(slug))
        {
            throw new CliUsageException($"Invalid work item ID '{id}': cannot derive safe file slug.");
        }

        return slug;
    }

    private sealed record GrillLoopParameters(
        string Id,
        string Title,
        string InitialIdea,
        int MaxRounds,
        bool UseStub,
        string? ExistingSpecMarkdown = null,
        string? ExistingAdrMarkdown = null,
        string? RevisionFeedback = null);

    private sealed record GrillLoopOutcome(
        int ExitCode,
        GrillDraft? Draft,
        int IterationsUsed,
        AgentTokenUsage? TokenUsage,
        AgentStopReason StopReason);

    private sealed class TokenUsageAccumulator
    {
        private bool _hasUsage;
        private long _inputTokens;
        private long _outputTokens;
        private long _totalTokens;

        public void Add(AgentTokenUsage? usage)
        {
            if (usage is null)
            {
                return;
            }

            _hasUsage = true;
            var input = usage.InputTokens ?? 0L;
            var output = usage.OutputTokens ?? 0L;
            _inputTokens += input;
            _outputTokens += output;
            _totalTokens += usage.TotalTokens ?? (input + output);
        }

        public AgentTokenUsage? ToUsage() =>
            _hasUsage ? new AgentTokenUsage(_inputTokens, _outputTokens, _totalTokens) : null;
    }

    private sealed record GrillArtifactPaths(
        string SpecRelPath,
        string AdrRelPath,
        string SpecFullPath,
        string AdrFullPath,
        string NormalizedSpecRel,
        string NormalizedAdrRel);
}
