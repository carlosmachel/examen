using Factory.Core.Domain;
using Microsoft.Extensions.AI;

namespace Factory.Agents.Native;

internal sealed class AgentInvocationTrackingChatClient : DelegatingChatClient
{
    private readonly int _maxIterations;
    private readonly IProgress<string>? _progress;
    private readonly string _progressVerb;
    private readonly string _scopeLabel;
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
        string scopeLabel)
        : base(innerClient)
    {
        _maxIterations = maxIterations;
        _progress = progress;
        _progressVerb = progressVerb;
        _scopeLabel = scopeLabel;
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
        }

        _progress?.Report($"{_progressVerb} ({_scopeLabel}, turn {currentIteration}/{_maxIterations})...");

        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);

        var hasToolCalls = response.Messages.Any(message =>
            message.Contents.OfType<FunctionCallContent>().Any());

        lock (_sync)
        {
            _previousTurnRequestedTools = hasToolCalls;
            RecordUsage(response.Usage);
        }

        return response;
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
