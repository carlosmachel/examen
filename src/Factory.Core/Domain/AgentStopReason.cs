namespace Factory.Core.Domain;

public enum AgentStopReason
{
    Completed,
    MaxIterationsReached,
    TimedOut,
    Cancelled,
    Failed
}
