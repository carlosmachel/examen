namespace Factory.Infrastructure.Security;

public sealed class SafePathGuard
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
}
