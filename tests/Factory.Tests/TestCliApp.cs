using Factory.Agents.Providers;
using Factory.Cli;
using Microsoft.Extensions.AI;

namespace Factory.Tests;

/// <summary>
/// The only place tests construct <see cref="FactoryCliApp"/>.
/// </summary>
/// <remarks>
/// With redirected output, <see cref="CliProgressIndicator"/> writes <c>[progress] ...</c> lines to stderr every
/// <see cref="FactoryCliApp.DefaultProgressInterval"/> (ADR-006). A run that crosses that interval under CPU load
/// would make assertions on stderr depend on wall-clock timing. This helper disables progress ticks by default
/// (one-hour interval) so tests stay deterministic; tests that exercise the progress indicator itself pass an
/// explicit <paramref name="progressInterval"/>. <c>ArchitectureBoundaryTests</c> guards that no other test file
/// calls the constructor directly.
/// </remarks>
internal static class TestCliApp
{
    private static readonly TimeSpan DisabledProgressInterval = TimeSpan.FromHours(1);

    public static FactoryCliApp Create(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<LlmProviderOptions, IChatClient>? chatClientFactory = null,
        TimeSpan? progressInterval = null) =>
        new FactoryCliApp(
            getEnvironmentVariable,
            chatClientFactory,
            progressInterval ?? DisabledProgressInterval);
}
