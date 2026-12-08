namespace Factory.Core.Domain;

public sealed class WorkspaceIsolationException : InvalidOperationException
{
    public WorkspaceIsolationException(string message)
        : base(message)
    {
    }

    public WorkspaceIsolationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
