namespace Factory.Core.Domain;

public sealed class ProtectedPathPolicy
{
    public static readonly IReadOnlyList<string> DefaultPatterns =
    [
        ".editorconfig",
        "Directory.Build.props",
        "Directory.Packages.props",
        "global.json",
        ".github/workflows/**",
        "AGENTS.md",
        "docs/CODING-STANDARDS.md",
        "**/*Architecture*Tests.cs"
    ];

    public static ProtectedPathPolicy Disabled { get; } = new([], isDisabled: true);

    private readonly string[][] _compiledPatterns;

    private ProtectedPathPolicy(IReadOnlyList<string> patterns, bool isDisabled)
    {
        IsDisabled = isDisabled;
        Patterns = patterns;
        _compiledPatterns = patterns
            .Select(static pattern => pattern.Split('/', StringSplitOptions.RemoveEmptyEntries))
            .ToArray();
    }

    public bool IsDisabled { get; }

    public IReadOnlyList<string> Patterns { get; }

    public static ProtectedPathPolicy CreateDefault(IEnumerable<string>? additionalPatterns = null)
    {
        var collected = new List<string>(DefaultPatterns);
        AppendPatterns(collected, additionalPatterns);
        return CreateFromPatterns(collected);
    }

    public static ProtectedPathPolicy ForWorkItem(
        WorkItemContext context,
        IEnumerable<string>? additionalPatterns = null,
        bool allowProtectedPaths = false)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (allowProtectedPaths)
        {
            return Disabled;
        }

        var collected = new List<string>(DefaultPatterns);

        if (!string.IsNullOrWhiteSpace(context.SpecPath))
        {
            collected.Add(context.SpecPath);
        }

        if (!string.IsNullOrWhiteSpace(context.AdrPath))
        {
            collected.Add(context.AdrPath);
        }

        AppendPatterns(collected, additionalPatterns);
        return CreateFromPatterns(collected);
    }

    public bool IsProtected(string relativePath)
    {
        if (IsDisabled || string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var normalized = NormalizeRelativePath(relativePath);
        if (normalized.Length == 0)
        {
            return false;
        }

        var pathSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return _compiledPatterns.Any(patternSegments => MatchesSegments(patternSegments, pathSegments));
    }

    public static string NormalizeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        normalized = normalized.TrimStart('/').TrimEnd('/');
        return normalized == "." ? string.Empty : normalized;
    }

    private static void AppendPatterns(List<string> destination, IEnumerable<string>? patterns)
    {
        if (patterns is null)
        {
            return;
        }

        destination.AddRange(patterns.Where(static pattern => !string.IsNullOrWhiteSpace(pattern)));
    }

    private static ProtectedPathPolicy CreateFromPatterns(IEnumerable<string> rawPatterns)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalizedList = new List<string>();

        foreach (var raw in rawPatterns)
        {
            var normalized = NormalizeRelativePath(raw);
            if (normalized.Length > 0 && seen.Add(normalized))
            {
                normalizedList.Add(normalized);
            }
        }

        return new ProtectedPathPolicy(normalizedList.AsReadOnly(), isDisabled: false);
    }

    private static bool MatchesSegments(string[] patternSegments, string[] pathSegments)
    {
        var patternIndex = 0;
        var pathIndex = 0;
        var lastDoubleStarPatternIndex = -1;
        var lastDoubleStarPathIndex = -1;

        while (pathIndex < pathSegments.Length)
        {
            if (TryConsumeDoubleStar(
                patternSegments,
                ref patternIndex,
                pathIndex,
                ref lastDoubleStarPatternIndex,
                ref lastDoubleStarPathIndex))
            {
                continue;
            }

            if (patternIndex < patternSegments.Length
                && MatchesSingleSegment(patternSegments[patternIndex], pathSegments[pathIndex]))
            {
                patternIndex++;
                pathIndex++;
                continue;
            }

            if (lastDoubleStarPatternIndex < 0)
            {
                return false;
            }

            lastDoubleStarPathIndex++;
            pathIndex = lastDoubleStarPathIndex;
            patternIndex = lastDoubleStarPatternIndex + 1;
        }

        while (patternIndex < patternSegments.Length
            && string.Equals(patternSegments[patternIndex], "**", StringComparison.Ordinal))
        {
            patternIndex++;
        }

        return patternIndex == patternSegments.Length;
    }

    private static bool TryConsumeDoubleStar(
        string[] patternSegments,
        ref int patternIndex,
        int pathIndex,
        ref int lastDoubleStarPatternIndex,
        ref int lastDoubleStarPathIndex)
    {
        if (patternIndex >= patternSegments.Length
            || !string.Equals(patternSegments[patternIndex], "**", StringComparison.Ordinal))
        {
            return false;
        }

        lastDoubleStarPatternIndex = patternIndex;
        lastDoubleStarPathIndex = pathIndex;
        patternIndex++;
        return true;
    }

    private static bool MatchesSingleSegment(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        var patternIndex = 0;
        var textIndex = 0;
        var starPatternIndex = -1;
        var starTextIndex = -1;

        while (textIndex < text.Length)
        {
            if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starPatternIndex = patternIndex++;
                starTextIndex = textIndex;
                continue;
            }

            if (patternIndex < pattern.Length && CharsMatch(pattern[patternIndex], text[textIndex]))
            {
                patternIndex++;
                textIndex++;
                continue;
            }

            if (starPatternIndex < 0)
            {
                return false;
            }

            starTextIndex++;
            textIndex = starTextIndex;
            patternIndex = starPatternIndex + 1;
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }

    private static bool CharsMatch(char patternChar, char textChar) =>
        patternChar == '?' || char.ToUpperInvariant(patternChar) == char.ToUpperInvariant(textChar);
}
