using System.Globalization;
using Examen.Core.Domain;
using Examen.Orchestrator.Application;
using Spectre.Console;

namespace Examen.Cli;

/// <summary>
/// Renders readable Spectre.Console panels/headers with terminal word-wrap on real interactive consoles,
/// and deterministic ANSI-free plain text when output is redirected or injected (e.g., xUnit tests).
/// </summary>
internal sealed class CliConsoleRenderer
{
    private readonly TextWriter _stdout;
    private readonly IAnsiConsole? _ansiConsole;

    public CliConsoleRenderer(TextWriter stdout, TextWriter stderr)
        : this(stdout, stderr, ansiConsole: null)
    {
        IsInteractive = ReferenceEquals(stdout, Console.Out)
            && ReferenceEquals(stderr, Console.Error)
            && !Console.IsOutputRedirected
            && !Console.IsErrorRedirected;

        if (IsInteractive)
        {
            _ansiConsole = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.Detect,
                ColorSystem = ColorSystemSupport.Detect,
                Interactive = InteractionSupport.Yes,
                Out = new AnsiConsoleOutput(stdout)
            });
        }
    }

    internal CliConsoleRenderer(TextWriter stdout, TextWriter stderr, IAnsiConsole? ansiConsole)
    {
        _stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
        ArgumentNullException.ThrowIfNull(stderr);
        _ansiConsole = ansiConsole;
        IsInteractive = ansiConsole is not null;
    }

    public bool IsInteractive { get; }

    public async Task WriteGrillSessionHeaderAsync(
        string operationTitle,
        string workItemId,
        string title,
        bool useStub,
        int maxRounds)
    {
        if (_ansiConsole is not null)
        {
            var rule = new Rule($"[bold cyan]{Markup.Escape(operationTitle)}[/]").LeftJustified();
            _ansiConsole.Write(rule);
            _ansiConsole.MarkupLine($"[grey]WorkItem:[/] [bold]{Markup.Escape(workItemId)}[/] — {Markup.Escape(title)}");
            _ansiConsole.MarkupLine($"[grey]Mode:[/] {(useStub ? "stub" : "native-llm")}  [grey]|  MaxRounds:[/] {maxRounds}");
            return;
        }

        await _stdout.WriteLineAsync($"Starting interactive {operationTitle.ToLowerInvariant()} for '{workItemId}' ({title}).").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  Mode: {(useStub ? "stub" : "native-llm")} | MaxRounds: {maxRounds}").ConfigureAwait(false);
    }

    public async Task WriteGrillRoundQuestionsAsync(int round, int maxRounds, IReadOnlyList<string> questions)
    {
        if (_ansiConsole is not null)
        {
            var body = string.Join(
                Environment.NewLine + Environment.NewLine,
                questions.Select((q, idx) => $"[bold yellow]{idx + 1}.[/] {Markup.Escape(q)}"));

            var panel = new Panel(new Markup(body))
            {
                Header = new PanelHeader($"[bold cyan] Grill Round {round}/{maxRounds} [/]"),
                Border = BoxBorder.Rounded,
                Padding = new Padding(1, 0, 1, 0),
                Expand = true
            };

            _ansiConsole.WriteLine();
            _ansiConsole.Write(panel);
            _ansiConsole.Markup("[bold green]>[/] [grey]Answer (or '/done' to finalize, '/cancel' to abort):[/] ");
            return;
        }

        await _stdout.WriteLineAsync().ConfigureAwait(false);
        await _stdout.WriteLineAsync($"--- Grill Round {round}/{maxRounds} ---").ConfigureAwait(false);
        for (var i = 0; i < questions.Count; i++)
        {
            await _stdout.WriteLineAsync($"  {i + 1}. {questions[i]}").ConfigureAwait(false);
        }

        await _stdout.WriteLineAsync("Answer (or '/done' to finalize now, '/cancel' to abort):").ConfigureAwait(false);
    }

    public async Task WriteGrillCompletionAsync(
        string heading,
        WorkItemContext item,
        string summary,
        string specFullPath,
        string? adrFullPath,
        ControlDataPlanePaths planes,
        string nextStepMessage)
    {
        if (_ansiConsole is not null)
        {
            var table = new Table().NoBorder().HideHeaders();
            table.AddColumn("Key");
            table.AddColumn("Value");
            table.AddRow("[grey]WorkItem[/]", $"[bold]{Markup.Escape(item.Id)}[/] -> [bold green]{item.State}[/] (HITL 1)");
            table.AddRow("[grey]Summary[/]", Markup.Escape(summary));
            table.AddRow("[grey]Spec[/]", Markup.Escape(specFullPath));
            table.AddRow("[grey]ADR[/]", Markup.Escape(adrFullPath ?? "(none)"));
            table.AddRow("[grey]StateDir[/]", Markup.Escape(planes.WorkItemsDirectory));

            var panel = new Panel(table)
            {
                Header = new PanelHeader($"[bold green] {Markup.Escape(heading)} [/]"),
                Border = BoxBorder.Rounded,
                Expand = true
            };

            _ansiConsole.WriteLine();
            _ansiConsole.Write(panel);
            _ansiConsole.MarkupLine($"[cyan]{Markup.Escape(nextStepMessage)}[/]");
            return;
        }

        await _stdout.WriteLineAsync().ConfigureAwait(false);
        await _stdout.WriteLineAsync($"{heading} for '{item.Id}' -> State: '{item.State}' (HITL 1).").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  Summary:  {summary}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  Spec:     {specFullPath}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  ADR:      {adrFullPath ?? "(none)"}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  StateDir: {planes.WorkItemsDirectory}").ConfigureAwait(false);
        await _stdout.WriteLineAsync(nextStepMessage).ConfigureAwait(false);
    }

    public Task WriteRunSummaryAsync(WorkItemContext result, bool useStub)
    {
        if (_ansiConsole is not null)
        {
            WriteRunSummaryAnsi(_ansiConsole, result, useStub);
            return Task.CompletedTask;
        }

        return WriteRunSummaryPlainAsync(result, useStub);
    }

    public Task WriteStatusAsync(WorkItemContext item)
    {
        var targetsSummary = item.VerificationTargets.Count == 0
            ? "(default)"
            : string.Join(", ", item.VerificationTargets.Select(t => $"{t.DisplayLabel} ({t.Stack}:{t.WorkingDirectory})"));

        if (_ansiConsole is not null)
        {
            WriteStatusAnsi(_ansiConsole, item, targetsSummary);
            return Task.CompletedTask;
        }

        return WriteStatusPlainAsync(item, targetsSummary);
    }

    private static void WriteRunSummaryAnsi(IAnsiConsole ansiConsole, WorkItemContext result, bool useStub)
    {
        var stateColor = result.State == WorkItemState.AwaitingAcceptance ? "green" : "yellow";
        var table = CreateKeyValueTable();
        table.AddRow("[grey]WorkItem[/]", $"[bold]{Markup.Escape(result.Id)}[/]");
        table.AddRow("[grey]Mode[/]", useStub ? "stub" : "native-llm");
        table.AddRow("[grey]State[/]", $"[bold {stateColor}]{result.State}[/]");
        table.AddRow("[grey]Failed attempts[/]", $"{result.FailedAttemptCount}/{result.MaxAttempts}");
        AddAnsiIsolationRows(table, result.WorkspaceIsolation);

        if (result.Evidence is not null)
        {
            AddAnsiRunEvidenceRows(table, result.Evidence);
        }
        else if (!string.IsNullOrWhiteSpace(result.LastFailureReason))
        {
            table.AddRow("[grey]LastFailure[/]", $"[red]{Markup.Escape(result.LastFailureReason)}[/]");
        }

        AddAnsiFinOpsRows(table, result);

        var panel = new Panel(table)
        {
            Header = new PanelHeader($"[bold cyan] Run Summary ({Markup.Escape(result.Id)}) [/]"),
            Border = BoxBorder.Rounded,
            Expand = true
        };

        ansiConsole.WriteLine();
        ansiConsole.Write(panel);
    }

    private async Task WriteRunSummaryPlainAsync(WorkItemContext result, bool useStub)
    {
        await _stdout.WriteLineAsync($"Run finished for '{result.Id}'.").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  Mode:     {(useStub ? "stub" : "native-llm")}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  State:    {result.State}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  Failed attempts: {result.FailedAttemptCount}/{result.MaxAttempts}").ConfigureAwait(false);
        await WritePlainIsolationAsync(result.WorkspaceIsolation, indent: "  ").ConfigureAwait(false);

        if (result.Evidence is not null)
        {
            await WritePlainRunEvidenceAsync(result.Evidence).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(result.LastFailureReason))
        {
            await _stdout.WriteLineAsync($"  LastFailureReason: {result.LastFailureReason}").ConfigureAwait(false);
        }

        await WritePlainFinOpsAsync(result, indent: "  ").ConfigureAwait(false);
    }

    private static void WriteStatusAnsi(IAnsiConsole ansiConsole, WorkItemContext item, string targetsSummary)
    {
        var table = CreateKeyValueTable();
        table.AddRow("[grey]WorkItem[/]", $"[bold]{Markup.Escape(item.Id)}[/] — {Markup.Escape(item.Title)}");
        table.AddRow("[grey]State[/]", $"[bold cyan]{item.State}[/]");
        table.AddRow("[grey]Failed attempts[/]", $"{item.FailedAttemptCount}/{item.MaxAttempts}");
        table.AddRow("[grey]SpecPath[/]", Markup.Escape(item.SpecPath ?? "(none)"));
        table.AddRow("[grey]AdrPath[/]", Markup.Escape(item.AdrPath ?? "(none)"));
        table.AddRow("[grey]Targets[/]", Markup.Escape(targetsSummary));
        AddAnsiIsolationRows(table, item.WorkspaceIsolation);

        if (!string.IsNullOrWhiteSpace(item.LastFailureReason))
        {
            table.AddRow("[grey]LastFailure[/]", $"[yellow]{Markup.Escape(item.LastFailureReason)}[/]");
        }

        if (item.Evidence is not null)
        {
            AddAnsiStatusEvidenceRows(table, item.Evidence);
        }

        AddAnsiFinOpsRows(table, item);

        var panel = new Panel(table)
        {
            Header = new PanelHeader($"[bold cyan] WorkItem Status: {Markup.Escape(item.Id)} [/]"),
            Border = BoxBorder.Rounded,
            Expand = true
        };

        ansiConsole.Write(panel);
    }

    private async Task WriteStatusPlainAsync(WorkItemContext item, string targetsSummary)
    {
        await _stdout.WriteLineAsync($"WorkItem: {item.Id} - {item.Title}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"State:    {item.State}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Failed attempts: {item.FailedAttemptCount}/{item.MaxAttempts}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"SpecPath: {item.SpecPath ?? "(none)"}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"AdrPath:  {item.AdrPath ?? "(none)"}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Targets:  {targetsSummary}").ConfigureAwait(false);
        await WritePlainIsolationAsync(item.WorkspaceIsolation, indent: string.Empty).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(item.LastFailureReason))
        {
            await _stdout.WriteLineAsync($"LastFailureReason: {item.LastFailureReason}").ConfigureAwait(false);
        }

        if (item.Evidence is not null)
        {
            await WritePlainStatusEvidenceAsync(item.Evidence).ConfigureAwait(false);
        }

        await WritePlainFinOpsAsync(item, indent: string.Empty).ConfigureAwait(false);
    }

    private static Table CreateKeyValueTable()
    {
        var table = new Table().NoBorder().HideHeaders();
        table.AddColumn("Key");
        table.AddColumn("Value");
        return table;
    }

    private static void AddAnsiIsolationRows(Table table, WorkspaceIsolationInfo? isolation)
    {
        if (isolation is null)
        {
            return;
        }

        var status = isolation.IsActive ? "active" : "finalized";
        var summary = string.IsNullOrWhiteSpace(isolation.AcceptedCommitSha)
            ? $"{isolation.BranchName} ({status})"
            : $"{isolation.BranchName} ({status}, commit={isolation.AcceptedCommitSha})";
        table.AddRow("[grey]Worktree[/]", Markup.Escape(summary));

        if (isolation.IsActive)
        {
            table.AddRow("[grey]WorktreePath[/]", Markup.Escape(isolation.WorktreePath));
        }
    }

    private async Task WritePlainIsolationAsync(WorkspaceIsolationInfo? isolation, string indent)
    {
        if (isolation is null)
        {
            return;
        }

        var status = isolation.IsActive ? "active" : "finalized";
        var commitPart = string.IsNullOrWhiteSpace(isolation.AcceptedCommitSha)
            ? string.Empty
            : $", commit={isolation.AcceptedCommitSha}";
        await _stdout.WriteLineAsync($"{indent}Worktree: {isolation.BranchName} ({status}{commitPart})").ConfigureAwait(false);

        if (isolation.IsActive)
        {
            await _stdout.WriteLineAsync($"{indent}WorktreePath: {isolation.WorktreePath}").ConfigureAwait(false);
        }
    }

    private static void AddAnsiRunEvidenceRows(Table table, AcceptanceEvidence evidence)
    {
        table.AddRow(
            "[grey]Evidence[/]",
            $"Build={evidence.BuildSucceeded}, Tests={evidence.TestsSucceeded}, Sufficient={evidence.IsSufficientForAcceptance}");
        table.AddRow("[grey]DiffSummary[/]", Markup.Escape(evidence.DiffSummary));

        if (!string.IsNullOrWhiteSpace(evidence.ReviewSummary))
        {
            table.AddRow("[grey]ReviewSummary[/]", Markup.Escape(evidence.ReviewSummary));
        }

        if (evidence.VerificationSteps is not { Count: > 0 })
        {
            return;
        }

        foreach (var step in evidence.VerificationSteps)
        {
            table.AddRow(
                $"[grey]Step [[{Markup.Escape(step.StepName)}]][/]",
                $"Succeeded={step.Succeeded}, ExitCode={step.ExitCode}, Duration={step.Duration.TotalSeconds:0.00}s, Log={Markup.Escape(step.LogFilePath ?? "(none)")}");
        }
    }

    private async Task WritePlainRunEvidenceAsync(AcceptanceEvidence evidence)
    {
        await _stdout.WriteLineAsync($"  Evidence: Build={evidence.BuildSucceeded}, Tests={evidence.TestsSucceeded}, Sufficient={evidence.IsSufficientForAcceptance}")
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(evidence.DiffSummary))
        {
            await _stdout.WriteLineAsync($"  DiffSummary: {evidence.DiffSummary}").ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(evidence.ReviewSummary))
        {
            await _stdout.WriteLineAsync($"  ReviewSummary: {evidence.ReviewSummary}").ConfigureAwait(false);
        }

        if (evidence.VerificationSteps is not { Count: > 0 })
        {
            return;
        }

        foreach (var step in evidence.VerificationSteps)
        {
            await _stdout.WriteLineAsync($"    - [{step.StepName}] Succeeded={step.Succeeded}, ExitCode={step.ExitCode}, Duration={step.Duration.TotalSeconds:0.00}s, Log={step.LogFilePath ?? "(none)"}")
                .ConfigureAwait(false);
        }
    }

    private static void AddAnsiStatusEvidenceRows(Table table, AcceptanceEvidence evidence)
    {
        table.AddRow(
            "[grey]Evidence[/]",
            $"Build={evidence.BuildSucceeded}, Tests={evidence.TestsSucceeded} (Collected {evidence.CollectedAtUtc:O})");
        table.AddRow("[grey]DiffSummary[/]", Markup.Escape(evidence.DiffSummary));

        if (!string.IsNullOrWhiteSpace(evidence.ReviewSummary))
        {
            table.AddRow("[grey]ReviewSummary[/]", Markup.Escape(evidence.ReviewSummary));
        }

        table.AddRow("[grey]ExecOutput[/]", Markup.Escape(evidence.ExecutionOutput));

        if (evidence.VerificationSteps is not { Count: > 0 })
        {
            return;
        }

        foreach (var step in evidence.VerificationSteps)
        {
            table.AddRow(
                $"[grey]Step [[{Markup.Escape(step.StepName)}]][/]",
                $"Succeeded={step.Succeeded}, ExitCode={step.ExitCode}, TimedOut={step.TimedOut}, Log={Markup.Escape(step.LogFilePath ?? "(none)")}");
        }
    }

    private async Task WritePlainStatusEvidenceAsync(AcceptanceEvidence evidence)
    {
        await _stdout.WriteLineAsync($"AcceptanceEvidence (CollectedAtUtc={evidence.CollectedAtUtc:O}):").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  BuildSucceeded: {evidence.BuildSucceeded}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  TestsSucceeded: {evidence.TestsSucceeded}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  DiffSummary:    {evidence.DiffSummary}").ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(evidence.ReviewSummary))
        {
            await _stdout.WriteLineAsync($"  ReviewSummary:  {evidence.ReviewSummary}").ConfigureAwait(false);
        }

        await _stdout.WriteLineAsync($"  ExecutionOutput: {evidence.ExecutionOutput}").ConfigureAwait(false);

        if (evidence.VerificationSteps is not { Count: > 0 })
        {
            return;
        }

        await _stdout.WriteLineAsync("  VerificationSteps:").ConfigureAwait(false);
        foreach (var step in evidence.VerificationSteps)
        {
            await _stdout.WriteLineAsync($"    - {step.StepName}: Succeeded={step.Succeeded}, ExitCode={step.ExitCode}, TimedOut={step.TimedOut}, Log={step.LogFilePath ?? "(none)"}")
                .ConfigureAwait(false);
        }
    }

    private static void AddAnsiFinOpsRows(Table table, WorkItemContext item)
    {
        if (item.ExecutionHistory.Count == 0)
        {
            return;
        }

        table.AddRow("[grey]Telemetry[/]", Markup.Escape(FormatFinOpsSummary(item)));
        table.AddRow("[grey]Stages[/]", Markup.Escape(FormatStageBreakdown(item.ExecutionHistory)));

        var attempts = FormatImplementingAttempts(item.ExecutionHistory);
        if (attempts.Length > 0)
        {
            table.AddRow("[grey]Attempts[/]", Markup.Escape(attempts));
        }
    }

    private async Task WritePlainFinOpsAsync(WorkItemContext item, string indent)
    {
        if (item.ExecutionHistory.Count == 0)
        {
            return;
        }

        await _stdout.WriteLineAsync($"{indent}Telemetry: {FormatFinOpsSummary(item)}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"{indent}Stages:    {FormatStageBreakdown(item.ExecutionHistory)}").ConfigureAwait(false);

        var attempts = FormatImplementingAttempts(item.ExecutionHistory);
        if (attempts.Length > 0)
        {
            await _stdout.WriteLineAsync($"{indent}Attempts:  {attempts}").ConfigureAwait(false);
        }
    }

    // ADR-015: a budget-stopped attempt can still pass the gates, so the coding agent's real stop reason is shown
    // per attempt for the human at HITL 2.
    private static string FormatImplementingAttempts(IReadOnlyList<ExecutionTelemetryRecord> history)
    {
        var attempts = history
            .Where(static entry => entry.Stage == ExecutionStage.Implementing && entry.StopReason.HasValue)
            .Select(static entry => string.Create(
                CultureInfo.InvariantCulture,
                $"#{entry.AttemptNumber} Implementing={entry.StopReason}"))
            .ToArray();

        return string.Join(", ", attempts);
    }

    private static string FormatFinOpsSummary(WorkItemContext item)
    {
        var parts = new List<string>(3)
        {
            string.Create(CultureInfo.InvariantCulture, $"Duration={item.TotalDurationMs / 1000.0:0.00}s")
        };

        if (item.TotalTokenUsage is { } usage)
        {
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Tokens={usage.InputTokens ?? 0} in / {usage.OutputTokens ?? 0} out / {usage.TotalTokens ?? 0} total"));
        }

        if (item.TotalEstimatedCostUsd.HasValue)
        {
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"EstCost=${item.TotalEstimatedCostUsd.Value:0.0000##}"));
        }

        return string.Join(" | ", parts);
    }

    private static string FormatStageBreakdown(IReadOnlyList<ExecutionTelemetryRecord> history)
    {
        var summaries = history
            .GroupBy(static entry => entry.Stage)
            .Select(static group => FormatStageGroup(group.Key, group))
            .ToArray();

        return string.Join(", ", summaries);
    }

    private static string FormatStageGroup(ExecutionStage stage, IEnumerable<ExecutionTelemetryRecord> entries)
    {
        var list = entries.ToArray();
        var durationSeconds = list.Sum(static entry => entry.DurationMs) / 1000.0;
        var modelLabel = FormatStageModelLabel(list[^1]);

        return string.IsNullOrEmpty(modelLabel)
            ? string.Create(CultureInfo.InvariantCulture, $"{stage}({list.Length}): {durationSeconds:0.00}s")
            : string.Create(CultureInfo.InvariantCulture, $"{stage}({list.Length}, {modelLabel}): {durationSeconds:0.00}s");
    }

    private static string FormatStageModelLabel(ExecutionTelemetryRecord entry)
    {
        var hasProvider = !string.IsNullOrWhiteSpace(entry.Provider);
        var hasModel = !string.IsNullOrWhiteSpace(entry.Model);

        if (hasProvider && hasModel)
        {
            return $"{entry.Provider!.Trim()}/{entry.Model!.Trim()}";
        }

        return hasProvider
            ? entry.Provider!.Trim()
            : entry.Model?.Trim() ?? string.Empty;
    }
}
