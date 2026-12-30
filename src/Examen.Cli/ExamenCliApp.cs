using System.Reflection;
using Examen.Agents.Providers;
using Examen.Cli.Commands;
using Examen.Core.Domain;
using Examen.Orchestrator.Application;
using Microsoft.Extensions.AI;

namespace Examen.Cli;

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

public sealed class ExamenCliApp
{
    public const int DefaultMaxGrillRounds = 8;
    public static readonly TimeSpan DefaultProgressInterval = TimeSpan.FromSeconds(3);

    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<LlmProviderOptions, IChatClient> _chatClientFactory;
    private readonly TimeSpan _progressInterval;
    private readonly Func<string> _getCurrentDirectory;

    public ExamenCliApp(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<LlmProviderOptions, IChatClient>? chatClientFactory = null,
        TimeSpan? progressInterval = null,
        Func<string>? getCurrentDirectory = null)
    {
        var effectiveInterval = progressInterval ?? DefaultProgressInterval;
        if (effectiveInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(progressInterval), "Progress interval must be greater than zero.");
        }

        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _chatClientFactory = chatClientFactory ?? LlmChatClientRegistry.CreateDefault().Create;
        _progressInterval = effectiveInterval;
        _getCurrentDirectory = getCurrentDirectory ?? Directory.GetCurrentDirectory;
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

        var commandContext = new CliCommandContext(
            stdout,
            stderr,
            stdin,
            _getEnvironmentVariable,
            _chatClientFactory,
            _progressInterval,
            _getCurrentDirectory);

        try
        {
            return await ExecuteCoreAsync(args, commandContext, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CliUsageException or ExamenInputValidationException)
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
        catch (Exception ex) when (ex is LlmConfigurationException or ProviderConfigurationException)
        {
            await stderr.WriteLineAsync($"[CONFIGURATION ERROR] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.ConfigurationError;
        }
        catch (WorkspaceIsolationException ex)
        {
            await stderr.WriteLineAsync($"[WORKSPACE ISOLATION ERROR] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.DomainStateError;
        }
        catch (WorkItemConcurrencyException ex)
        {
            await stderr.WriteLineAsync($"[CONCURRENCY ERROR] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.DomainStateError;
        }
        catch (Exception ex) when (ex is InvalidStateTransitionException
            or KeyNotFoundException
            or ArgumentException
            or DuplicateWorkItemException
            or ArtifactAlreadyExistsException)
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

    private async Task<int> ExecuteCoreAsync(
        string[] args,
        CliCommandContext commandContext,
        CancellationToken cancellationToken)
    {
        var command = CliArgumentParser.Parse(args);
        if (command.Name == "help" || command.HasFlag("help"))
        {
            CliHelpWriter.Write(commandContext.Stdout);
            return CliExitCodes.Success;
        }

        if (command.Name == "version" || command.HasFlag("version"))
        {
            await commandContext.Stdout.WriteLineAsync(ResolveVersionString()).ConfigureAwait(false);
            return CliExitCodes.Success;
        }

        using var telemetryHost = ExamenTelemetryHost.StartIfConfigured(_getEnvironmentVariable);
        return await DispatchCommandAsync(command, commandContext, cancellationToken).ConfigureAwait(false);
    }

    private static Task<int> DispatchCommandAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken) =>
        command.Name switch
        {
            "setup" => SetupCommandHandler.ExecuteSetupAsync(command, context, cancellationToken),
            "grill" => GrillCommandHandler.ExecuteGrillAsync(command, context, cancellationToken),
            "revise-spec" => GrillCommandHandler.ExecuteReviseSpecAsync(command, context, cancellationToken),
            "init" => WorkItemLifecycleCommandHandler.ExecuteInitAsync(command, context, cancellationToken),
            "approve-spec" => WorkItemLifecycleCommandHandler.ExecuteApproveSpecAsync(command, context, cancellationToken),
            "run" => RunCommandHandler.ExecuteRunAsync(command, context, cancellationToken),
            "status" => WorkItemLifecycleCommandHandler.ExecuteStatusAsync(command, context, cancellationToken),
            "diff" => WorkItemLifecycleCommandHandler.ExecuteDiffAsync(command, context, cancellationToken),
            "accept" => WorkItemLifecycleCommandHandler.ExecuteAcceptAsync(command, context, cancellationToken),
            "request-changes" => WorkItemLifecycleCommandHandler.ExecuteRequestChangesAsync(command, context, cancellationToken),
            "resume" => WorkItemLifecycleCommandHandler.ExecuteResumeAsync(command, context, cancellationToken),
            "reopen-spec" => WorkItemLifecycleCommandHandler.ExecuteReopenSpecAsync(command, context, cancellationToken),
            "reject" => WorkItemLifecycleCommandHandler.ExecuteRejectAsync(command, context, cancellationToken),
            _ => throw new CliUsageException($"Unknown command '{command.Name}'. Run with '--help' for usage.")
        };

    private static string ResolveVersionString()
    {
        var assembly = typeof(ExamenCliApp).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational;
        }

        return assembly.GetName().Version?.ToString() ?? "0.0.0";
    }
}
