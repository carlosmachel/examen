namespace Examen.Core.Domain;

public enum AgentStopReason
{
    Completed,
    MaxIterationsReached,
    TimedOut,
    Cancelled,
    Failed,

    // ADR-017: a deterministic provider authentication/authorization/configuration failure. It is a property of
    // the invocation environment, not of the work item, so it must never consume an attempt.
    ConfigurationError
}
