using Examen.Core.Domain;

namespace Examen.Infrastructure.Security;

public sealed class PathTraversalException : WorkspacePathViolationException
{
    public PathTraversalException(string attemptedPath, string message)
        : base(attemptedPath, message)
    {
    }
}
