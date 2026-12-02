namespace Factory.Core.Domain;

public sealed record GrillExchange(
    int RoundNumber,
    IReadOnlyList<string> Questions,
    string HumanAnswer);
