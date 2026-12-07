namespace Factory.Core.Domain;

public enum WorkItemState
{
    Draft,
    AwaitingSpecApproval,
    Implementing,
    Verifying,
    Reviewing,
    EscalatedToHuman,
    AwaitingAcceptance,
    Accepted,
    Rejected
}
