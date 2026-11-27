namespace Factory.Core.Domain;

public sealed record StateTransition(
    WorkItemState From,
    WorkItemState To,
    string Reason,
    string Actor,
    DateTimeOffset OccurredAtUtc);
