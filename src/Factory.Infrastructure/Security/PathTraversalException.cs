namespace Factory.Infrastructure.Security;

public sealed class PathTraversalException : UnauthorizedAccessException
{
    public string AttemptedPath { get; }

    public PathTraversalException(string attemptedPath, string message)
        : base(message)
    {
        AttemptedPath = attemptedPath;
    }
}
