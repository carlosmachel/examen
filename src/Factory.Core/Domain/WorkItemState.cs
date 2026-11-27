namespace Factory.Core.Domain;

public enum WorkItemState
{
    Draft,
    AwaitingSpecApproval,
    Implementing,
    Verifying,
    EscalatedToHuman,
    AwaitingAcceptance,
    Accepted,
    Rejected
}
