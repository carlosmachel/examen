namespace Factory.Core.Domain;

public sealed record StageExecutionMetadata(
    string? Provider = null,
    string? Model = null,
    LlmPricingRate? PricingRate = null);
