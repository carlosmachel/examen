using Factory.Core.Ports;

namespace Factory.Infrastructure.Security;

public sealed class SafePathGuard : IWorkspacePathGuard
{
    private readonly string _normalizedRoot;
    private readonly string _normalizedRootWithSeparator;
    private readonly StringComparison _pathComparison;

    public SafePathGuard(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("Root directory must not be empty.", nameof(rootDirectory));
        }

        _normalizedRoot = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _normalizedRootWithSeparator = _normalizedRoot + Path.DirectorySeparatorChar;
        _pathComparison = OperatingSystem.IsLinux()
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
    }

    public string RootDirectory => _normalizedRoot;

    public string ResolvePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("Relative path must not be empty.", nameof(relativePath));
        }

        if (relativePath.Contains('\0'))
        {
            throw new PathTraversalException(relativePath, "Path contains null characters.");
        }

        if (Path.IsPathRooted(relativePath) || Path.IsPathFullyQualified(relativePath))
        {
            throw new PathTraversalException(
                relativePath,
                $"Absolute or rooted path '{relativePath}' is not allowed outside '{_normalizedRoot}'.");
        }

        var combined = Path.Combine(_normalizedRoot, relativePath);
        var fullPath = Path.GetFullPath(combined);

        if (!fullPath.StartsWith(_normalizedRootWithSeparator, _pathComparison))
        {
            throw new PathTraversalException(
                relativePath,
                $"Path traversal detected: '{relativePath}' resolves outside root '{_normalizedRoot}'.");
        }

        return fullPath;
    }

    public string ResolveSafeFileName(string identifier, string extension)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("Identifier must not be empty.", nameof(identifier));
        }

        if (identifier.Contains('/')
            || identifier.Contains('\\')
            || identifier.Contains("..", StringComparison.Ordinal)
            || identifier.Contains('\0')
            || identifier.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new PathTraversalException(
                identifier,
                $"Invalid identifier '{identifier}': path separators, traversal tokens, or invalid filename characters are forbidden.");
        }

        var normalizedExtension = string.IsNullOrEmpty(extension)
            ? string.Empty
            : extension.StartsWith('.') ? extension : "." + extension;

        return ResolvePath(identifier + normalizedExtension);
    }

    public string ResolveDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new ArgumentException("Directory path must not be empty.", nameof(directoryPath));
        }

        if (directoryPath.Contains('\0'))
        {
            throw new PathTraversalException(directoryPath, "Directory path contains null characters.");
        }

        var candidate = Path.IsPathRooted(directoryPath) || Path.IsPathFullyQualified(directoryPath)
            ? directoryPath
            : Path.Combine(_normalizedRoot, directoryPath);

        var fullPath = Path.GetFullPath(candidate)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!IsWithinRoot(fullPath))
        {
            throw new PathTraversalException(
                directoryPath,
                $"Path traversal detected: '{directoryPath}' resolves outside root '{_normalizedRoot}'.");
        }

        EnsureNoSymlinkEscape(fullPath, directoryPath);
        return fullPath;
    }

    public string ResolveWithinRoot(string baseDirectory, string relativeOrSubPath)
    {
        if (string.IsNullOrWhiteSpace(relativeOrSubPath))
        {
            throw new ArgumentException("Path must not be empty.", nameof(relativeOrSubPath));
        }

        if (relativeOrSubPath.Contains('\0'))
        {
            throw new PathTraversalException(relativeOrSubPath, "Path contains null characters.");
        }

        var normalizedBase = ResolveDirectory(baseDirectory);

        var candidate = Path.IsPathRooted(relativeOrSubPath) || Path.IsPathFullyQualified(relativeOrSubPath)
            ? relativeOrSubPath
            : Path.Combine(normalizedBase, relativeOrSubPath);

        var fullPath = Path.GetFullPath(candidate)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!IsWithinRoot(fullPath))
        {
            throw new PathTraversalException(
                relativeOrSubPath,
                $"Path traversal detected: '{relativeOrSubPath}' resolves outside root '{_normalizedRoot}'.");
        }

        EnsureNoSymlinkEscape(fullPath, relativeOrSubPath);
        return fullPath;
    }

    private bool IsWithinRoot(string normalizedFullPath) =>
        string.Equals(normalizedFullPath, _normalizedRoot, _pathComparison)
        || normalizedFullPath.StartsWith(_normalizedRootWithSeparator, _pathComparison);

    private void EnsureNoSymlinkEscape(string normalizedFullPath, string originalInput)
    {
        var current = normalizedFullPath;
        while (!string.IsNullOrEmpty(current) && IsWithinRoot(current))
        {
            if (Directory.Exists(current))
            {
                var linkTarget = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
                if (linkTarget is not null)
                {
                    var resolvedLink = Path.GetFullPath(linkTarget.FullName)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (!IsWithinRoot(resolvedLink))
                    {
                        throw new PathTraversalException(
                            originalInput,
                            $"Symlink escape detected: '{originalInput}' resolves outside root '{_normalizedRoot}'.");
                    }
                }
            }
            else if (File.Exists(current))
            {
                var linkTarget = File.ResolveLinkTarget(current, returnFinalTarget: true);
                if (linkTarget is not null)
                {
                    var resolvedLink = Path.GetFullPath(linkTarget.FullName)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (!IsWithinRoot(resolvedLink))
                    {
                        throw new PathTraversalException(
                            originalInput,
                            $"Symlink escape detected: '{originalInput}' resolves outside root '{_normalizedRoot}'.");
                    }
                }
            }

            if (string.Equals(current, _normalizedRoot, _pathComparison))
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }
    }
}
