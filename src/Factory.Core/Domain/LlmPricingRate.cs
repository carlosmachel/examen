namespace Factory.Core.Domain;

public sealed record LlmPricingRate
{
    private readonly decimal _inputCostPer1MTokens;
    private readonly decimal _outputCostPer1MTokens;

    public LlmPricingRate(decimal inputCostPer1MTokens, decimal outputCostPer1MTokens)
    {
        InputCostPer1MTokens = inputCostPer1MTokens;
        OutputCostPer1MTokens = outputCostPer1MTokens;
    }

    public decimal InputCostPer1MTokens
    {
        get => _inputCostPer1MTokens;
        init
        {
            if (value < 0m)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(InputCostPer1MTokens),
                    "Input cost per 1M tokens must not be negative.");
            }

            _inputCostPer1MTokens = value;
        }
    }

    public decimal OutputCostPer1MTokens
    {
        get => _outputCostPer1MTokens;
        init
        {
            if (value < 0m)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(OutputCostPer1MTokens),
                    "Output cost per 1M tokens must not be negative.");
            }

            _outputCostPer1MTokens = value;
        }
    }

    public decimal? CalculateUsd(AgentTokenUsage? usage)
    {
        if (usage is null)
        {
            return null;
        }

        var inputTokens = Math.Max(0L, usage.InputTokens ?? 0L);
        var outputTokens = Math.Max(0L, usage.OutputTokens ?? 0L);
        var rawUsd = ((inputTokens * _inputCostPer1MTokens) + (outputTokens * _outputCostPer1MTokens)) / 1_000_000m;
        return Math.Round(rawUsd, 6, MidpointRounding.AwayFromZero);
    }
}
