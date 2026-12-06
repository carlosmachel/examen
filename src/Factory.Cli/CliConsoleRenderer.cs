using Factory.Core.Domain;
using Spectre.Console;

namespace Factory.Cli;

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
        string adrFullPath,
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
            table.AddRow("[grey]ADR[/]", Markup.Escape(adrFullPath));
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
        await _stdout.WriteLineAsync($"  ADR:      {adrFullPath}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  StateDir: {planes.WorkItemsDirectory}").ConfigureAwait(false);
        await _stdout.WriteLineAsync(nextStepMessage).ConfigureAwait(false);
    }

    public async Task WriteRunSummaryAsync(WorkItemContext result, bool useStub)
    {
        if (_ansiConsole is not null)
        {
            var stateColor = result.State == WorkItemState.AwaitingAcceptance ? "green" : "yellow";
            var table = new Table().NoBorder().HideHeaders();
            table.AddColumn("Key");
            table.AddColumn("Value");
            table.AddRow("[grey]WorkItem[/]", $"[bold]{Markup.Escape(result.Id)}[/]");
            table.AddRow("[grey]Mode[/]", useStub ? "stub" : "native-llm");
            table.AddRow("[grey]State[/]", $"[bold {stateColor}]{result.State}[/]");
            table.AddRow("[grey]Attempts[/]", $"{result.AttemptCount}/{result.MaxAttempts}");

            if (result.Evidence is not null)
            {
                table.AddRow(
                    "[grey]Evidence[/]",
                    $"Build={result.Evidence.BuildSucceeded}, Tests={result.Evidence.TestsSucceeded}, Sufficient={result.Evidence.IsSufficientForAcceptance}");
                table.AddRow("[grey]DiffSummary[/]", Markup.Escape(result.Evidence.DiffSummary));
                if (result.Evidence.VerificationSteps is { Count: > 0 })
                {
                    foreach (var step in result.Evidence.VerificationSteps)
                    {
                        table.AddRow(
                            $"[grey]Step [[{Markup.Escape(step.StepName)}]][/]",
                            $"Succeeded={step.Succeeded}, ExitCode={step.ExitCode}, Duration={step.Duration.TotalSeconds:0.00}s, Log={Markup.Escape(step.LogFilePath ?? "(none)")}");
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(result.LastFailureReason))
            {
                table.AddRow("[grey]LastFailure[/]", $"[red]{Markup.Escape(result.LastFailureReason)}[/]");
            }

            var panel = new Panel(table)
            {
                Header = new PanelHeader($"[bold cyan] Run Summary ({Markup.Escape(result.Id)}) [/]"),
                Border = BoxBorder.Rounded,
                Expand = true
            };

            _ansiConsole.WriteLine();
            _ansiConsole.Write(panel);
            return;
        }

        await _stdout.WriteLineAsync($"Run finished for '{result.Id}'.").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  Mode:     {(useStub ? "stub" : "native-llm")}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  State:    {result.State}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"  Attempts: {result.AttemptCount}/{result.MaxAttempts}").ConfigureAwait(false);

        if (result.Evidence is not null)
        {
            await _stdout.WriteLineAsync($"  Evidence: Build={result.Evidence.BuildSucceeded}, Tests={result.Evidence.TestsSucceeded}, Sufficient={result.Evidence.IsSufficientForAcceptance}")
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result.Evidence.DiffSummary))
            {
                await _stdout.WriteLineAsync($"  DiffSummary: {result.Evidence.DiffSummary}").ConfigureAwait(false);
            }

            if (result.Evidence.VerificationSteps is { Count: > 0 })
            {
                foreach (var step in result.Evidence.VerificationSteps)
                {
                    await _stdout.WriteLineAsync($"    - [{step.StepName}] Succeeded={step.Succeeded}, ExitCode={step.ExitCode}, Duration={step.Duration.TotalSeconds:0.00}s, Log={step.LogFilePath ?? "(none)"}")
                        .ConfigureAwait(false);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(result.LastFailureReason))
        {
            await _stdout.WriteLineAsync($"  LastFailureReason: {result.LastFailureReason}").ConfigureAwait(false);
        }
    }

    public async Task WriteStatusAsync(WorkItemContext item)
    {
        var targetsSummary = item.VerificationTargets.Count == 0
            ? "(default)"
            : string.Join(", ", item.VerificationTargets.Select(t => $"{t.DisplayLabel} ({t.Stack}:{t.WorkingDirectory})"));

        if (_ansiConsole is not null)
        {
            var table = new Table().NoBorder().HideHeaders();
            table.AddColumn("Key");
            table.AddColumn("Value");
            table.AddRow("[grey]WorkItem[/]", $"[bold]{Markup.Escape(item.Id)}[/] — {Markup.Escape(item.Title)}");
            table.AddRow("[grey]State[/]", $"[bold cyan]{item.State}[/]");
            table.AddRow("[grey]Attempts[/]", $"{item.AttemptCount}/{item.MaxAttempts}");
            table.AddRow("[grey]SpecPath[/]", Markup.Escape(item.SpecPath ?? "(none)"));
            table.AddRow("[grey]AdrPath[/]", Markup.Escape(item.AdrPath ?? "(none)"));
            table.AddRow("[grey]Targets[/]", Markup.Escape(targetsSummary));

            if (!string.IsNullOrWhiteSpace(item.LastFailureReason))
            {
                table.AddRow("[grey]LastFailure[/]", $"[yellow]{Markup.Escape(item.LastFailureReason)}[/]");
            }

            if (item.Evidence is not null)
            {
                table.AddRow(
                    "[grey]Evidence[/]",
                    $"Build={item.Evidence.BuildSucceeded}, Tests={item.Evidence.TestsSucceeded} (Collected {item.Evidence.CollectedAtUtc:O})");
                table.AddRow("[grey]DiffSummary[/]", Markup.Escape(item.Evidence.DiffSummary));
                table.AddRow("[grey]ExecOutput[/]", Markup.Escape(item.Evidence.ExecutionOutput));

                if (item.Evidence.VerificationSteps is { Count: > 0 })
                {
                    foreach (var step in item.Evidence.VerificationSteps)
                    {
                        table.AddRow(
                            $"[grey]Step [[{Markup.Escape(step.StepName)}]][/]",
                            $"Succeeded={step.Succeeded}, ExitCode={step.ExitCode}, TimedOut={step.TimedOut}, Log={Markup.Escape(step.LogFilePath ?? "(none)")}");
                    }
                }
            }

            var panel = new Panel(table)
            {
                Header = new PanelHeader($"[bold cyan] WorkItem Status: {Markup.Escape(item.Id)} [/]"),
                Border = BoxBorder.Rounded,
                Expand = true
            };

            _ansiConsole.Write(panel);
            return;
        }

        await _stdout.WriteLineAsync($"WorkItem: {item.Id} - {item.Title}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"State:    {item.State}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Attempts: {item.AttemptCount}/{item.MaxAttempts}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"SpecPath: {item.SpecPath ?? "(none)"}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"AdrPath:  {item.AdrPath ?? "(none)"}").ConfigureAwait(false);
        await _stdout.WriteLineAsync($"Targets:  {targetsSummary}").ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(item.LastFailureReason))
        {
            await _stdout.WriteLineAsync($"LastFailureReason: {item.LastFailureReason}").ConfigureAwait(false);
        }

        if (item.Evidence is not null)
        {
            await _stdout.WriteLineAsync($"AcceptanceEvidence (CollectedAtUtc={item.Evidence.CollectedAtUtc:O}):").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  BuildSucceeded: {item.Evidence.BuildSucceeded}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  TestsSucceeded: {item.Evidence.TestsSucceeded}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  DiffSummary:    {item.Evidence.DiffSummary}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  ExecutionOutput: {item.Evidence.ExecutionOutput}").ConfigureAwait(false);
            if (item.Evidence.VerificationSteps is { Count: > 0 })
            {
                await _stdout.WriteLineAsync("  VerificationSteps:").ConfigureAwait(false);
                foreach (var step in item.Evidence.VerificationSteps)
                {
                    await _stdout.WriteLineAsync($"    - {step.StepName}: Succeeded={step.Succeeded}, ExitCode={step.ExitCode}, TimedOut={step.TimedOut}, Log={step.LogFilePath ?? "(none)"}")
                        .ConfigureAwait(false);
                }
            }
        }
    }
}
