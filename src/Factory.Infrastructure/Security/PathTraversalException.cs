using Factory.Core.Domain;

namespace Factory.Infrastructure.Security;

public sealed class PathTraversalException : WorkspacePathViolationException
{
    public PathTraversalException(string attemptedPath, string message)
        : base(attemptedPath, message)
    {
    }
}
