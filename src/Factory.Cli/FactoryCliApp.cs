using Factory.Agents.Providers;
using Factory.Cli.Commands;
using Factory.Core.Domain;
using Factory.Orchestrator.Application;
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

    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<LlmProviderOptions, IChatClient> _chatClientFactory;
    private readonly TimeSpan _progressInterval;

    public FactoryCliApp(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<LlmProviderOptions, IChatClient>? chatClientFactory = null,
        TimeSpan? progressInterval = null)
    {
        var effectiveInterval = progressInterval ?? DefaultProgressInterval;
        if (effectiveInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(progressInterval), "Progress interval must be greater than zero.");
        }

        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _chatClientFactory = chatClientFactory ?? LlmChatClientRegistry.CreateDefault().Create;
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

        var commandContext = new CliCommandContext(
            stdout,
            stderr,
            stdin,
            _getEnvironmentVariable,
            _chatClientFactory,
            _progressInterval);

        try
        {
            var command = CliArgumentParser.Parse(args);
            if (command.Name == "help" || command.HasFlag("help"))
            {
                CliHelpWriter.Write(stdout);
                return CliExitCodes.Success;
            }

            using var telemetryHost = FactoryTelemetryHost.StartIfConfigured(_getEnvironmentVariable);
            return await DispatchCommandAsync(command, commandContext, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CliUsageException or FactoryInputValidationException)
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
        catch (LlmConfigurationException ex)
        {
            await stderr.WriteLineAsync($"[CONFIGURATION ERROR] {ex.Message}").ConfigureAwait(false);
            return CliExitCodes.ConfigurationError;
        }
        catch (WorkspaceIsolationException ex)
        {
            await stderr.WriteLineAsync($"[WORKSPACE ISOLATION ERROR] {ex.Message}").ConfigureAwait(false);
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

    private static Task<int> DispatchCommandAsync(
        ParsedCommand command,
        CliCommandContext context,
        CancellationToken cancellationToken) =>
        command.Name switch
        {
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
            "reject" => WorkItemLifecycleCommandHandler.ExecuteRejectAsync(command, context, cancellationToken),
            _ => throw new CliUsageException($"Unknown command '{command.Name}'. Run with '--help' for usage.")
        };
}
