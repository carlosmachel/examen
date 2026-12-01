namespace Factory.Core.Domain;

public class WorkspacePathViolationException : UnauthorizedAccessException
{
    public string AttemptedPath { get; }

    public WorkspacePathViolationException(string attemptedPath, string message)
        : base(message)
    {
        AttemptedPath = attemptedPath;
    }
}
