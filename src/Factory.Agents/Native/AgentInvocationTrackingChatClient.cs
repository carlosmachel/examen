using System.Diagnostics;
using System.Globalization;
using Factory.Core.Domain;
using Factory.Core.Telemetry;
using Microsoft.Extensions.AI;

namespace Factory.Agents.Native;

internal sealed class AgentInvocationTrackingChatClient : DelegatingChatClient
{
    private readonly int _maxIterations;
    private readonly IProgress<string>? _progress;
    private readonly string _progressVerb;
    private readonly string _scopeLabel;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly Func<TimeSpan>? _elapsedProvider;
    private readonly Lock _sync = new();
    private int _iterationsUsed;
    private long _inputTokens;
    private long _outputTokens;
    private long _totalTokens;
    private bool _hasTokenUsage;
    private bool _previousTurnRequestedTools;
    private bool _hitIterationLimit;

    public AgentInvocationTrackingChatClient(
        IChatClient innerClient,
        int maxIterations,
        IProgress<string>? progress,
        string progressVerb,
        string scopeLabel,
        Func<TimeSpan>? elapsedProvider = null)
        : base(innerClient)
    {
        _maxIterations = maxIterations;
        _progress = progress;
        _progressVerb = progressVerb;
        _scopeLabel = scopeLabel;
        _elapsedProvider = elapsedProvider;
    }

    public int IterationsUsed
    {
        get
        {
            lock (_sync)
            {
                return _iterationsUsed;
            }
        }
    }

    public bool HitIterationLimit
    {
        get
        {
            lock (_sync)
            {
                return _hitIterationLimit;
            }
        }
    }

    public AgentTokenUsage? GetTokenUsage()
    {
        lock (_sync)
        {
            return _hasTokenUsage
                ? new AgentTokenUsage(_inputTokens, _outputTokens, _totalTokens)
                : null;
        }
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        int currentIteration;
        long accumulatedTokensBeforeTurn;
        lock (_sync)
        {
            var toolsStrippedAfterToolCall = _previousTurnRequestedTools
                && (options?.Tools is null || options.Tools.Count == 0);

            if (toolsStrippedAfterToolCall || _iterationsUsed >= _maxIterations)
            {
                _hitIterationLimit = true;
                return new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    "Stopped: maximum iterations per request reached."));
            }

            _iterationsUsed++;
            currentIteration = _iterationsUsed;
            accumulatedTokensBeforeTurn = _totalTokens;
        }

        _progress?.Report(FormatLiveProgress(currentIteration, accumulatedTokensBeforeTurn));

        ChatResponse response;
        using (var turnActivity = FactoryTelemetry.ActivitySource.StartActivity("factory.llm.turn"))
        {
            turnActivity?.SetTag(FactoryTelemetry.Turn, currentIteration);
            response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            TagTurnUsage(turnActivity, response.Usage);
        }

        var hasToolCalls = response.Messages.Any(message =>
            message.Contents.OfType<FunctionCallContent>().Any());

        long accumulatedTokensAfterTurn;
        lock (_sync)
        {
            _previousTurnRequestedTools = hasToolCalls;
            RecordUsage(response.Usage);
            accumulatedTokensAfterTurn = _totalTokens;
        }

        if (accumulatedTokensAfterTurn > accumulatedTokensBeforeTurn)
        {
            _progress?.Report(FormatLiveProgress(currentIteration, accumulatedTokensAfterTurn));
        }

        return response;
    }

    internal static string FormatTokens(long totalTokens) =>
        totalTokens < 1000
            ? totalTokens.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{totalTokens / 1000.0:0.0}k");

    private string FormatLiveProgress(int currentIteration, long totalTokens)
    {
        var elapsedSeconds = Math.Max(0.0, (_elapsedProvider?.Invoke() ?? _stopwatch.Elapsed).TotalSeconds);
        return totalTokens > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{_progressVerb} ({_scopeLabel}, turn {currentIteration}/{_maxIterations} | {FormatTokens(totalTokens)} tok | {elapsedSeconds:0.0}s)...")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{_progressVerb} ({_scopeLabel}, turn {currentIteration}/{_maxIterations} | {elapsedSeconds:0.0}s)...");
    }

    private static void TagTurnUsage(Activity? turnActivity, UsageDetails? usage)
    {
        if (turnActivity is null || usage is null)
        {
            return;
        }

        if (usage.InputTokenCount.HasValue)
        {
            turnActivity.SetTag(FactoryTelemetry.GenAiInputTokens, usage.InputTokenCount.Value);
        }

        if (usage.OutputTokenCount.HasValue)
        {
            turnActivity.SetTag(FactoryTelemetry.GenAiOutputTokens, usage.OutputTokenCount.Value);
        }
    }

    private void RecordUsage(UsageDetails? usage)
    {
        if (usage is null)
        {
            return;
        }

        _hasTokenUsage = true;
        _inputTokens += usage.InputTokenCount ?? 0;
        _outputTokens += usage.OutputTokenCount ?? 0;
        _totalTokens += usage.TotalTokenCount
            ?? ((usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0));
    }
}
