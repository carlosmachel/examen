namespace Factory.Core.Domain;

public sealed class InvalidStateTransitionException : InvalidOperationException
{
    public WorkItemState CurrentState { get; }
    public WorkItemState? AttemptedState { get; }

    public InvalidStateTransitionException(
        WorkItemState currentState,
        string message,
        WorkItemState? attemptedState = null)
        : base(message)
    {
        CurrentState = currentState;
        AttemptedState = attemptedState;
    }
}
