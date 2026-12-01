namespace Factory.Core.Ports;

public interface IWorkspacePathGuard
{
    string RootDirectory { get; }
    string ResolvePath(string relativePath);
    string ResolveDirectory(string directoryPath);
    string ResolveWithinRoot(string baseDirectory, string relativeOrSubPath);
    string ResolveSafeFileName(string identifier, string extension);
}
