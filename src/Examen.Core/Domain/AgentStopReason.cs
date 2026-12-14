namespace Examen.Core.Domain;

public enum AgentStopReason
{
    Completed,
    MaxIterationsReached,
    TimedOut,
    Cancelled,
    Failed
}
