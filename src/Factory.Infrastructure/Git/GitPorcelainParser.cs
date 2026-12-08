using System.Text;
using Factory.Core.Domain;

namespace Factory.Infrastructure.Git;

internal static class GitPorcelainParser
{
    public static IReadOnlyList<string> ParsePaths(string porcelainOutput)
    {
        if (string.IsNullOrEmpty(porcelainOutput))
        {
            return [];
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = porcelainOutput.Split('\n');

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length < 4)
            {
                continue;
            }

            ExtractLinePaths(line[0], line[1], line[3..], paths);
        }

        return paths
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<string> ParseUntrackedPaths(string porcelainOutput)
    {
        if (string.IsNullOrEmpty(porcelainOutput))
        {
            return [];
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = porcelainOutput.Split('\n');

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length < 4 || !line.StartsWith("?? ", StringComparison.Ordinal))
            {
                continue;
            }

            AddNormalizedPath(line[3..], paths);
        }

        return paths
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void ExtractLinePaths(char indexStatus, char worktreeStatus, string payload, HashSet<string> destination)
    {
        if (indexStatus is 'R' or 'C' || worktreeStatus is 'R' or 'C')
        {
            var (sourcePath, targetPath) = SplitRenamePayload(payload);
            AddNormalizedPath(sourcePath, destination);
            AddNormalizedPath(targetPath, destination);
            return;
        }

        AddNormalizedPath(payload, destination);
    }

    private static void AddNormalizedPath(string? rawPath, HashSet<string> destination)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        var unquoted = UnquoteGitPath(rawPath.Trim());
        var normalized = ProtectedPathPolicy.NormalizeRelativePath(unquoted);
        if (normalized.Length > 0)
        {
            destination.Add(normalized);
        }
    }

    private static (string Source, string? Target) SplitRenamePayload(string payload)
    {
        const string separator = " -> ";
        var separatorIndex = FindUnquotedSeparator(payload, separator);
        if (separatorIndex < 0)
        {
            return (payload, null);
        }

        var source = payload[..separatorIndex];
        var target = payload[(separatorIndex + separator.Length)..];
        return (source, target);
    }

    private static int FindUnquotedSeparator(string payload, string separator)
    {
        var inQuotes = false;
        var escaped = false;

        for (var i = 0; i <= payload.Length - separator.Length; i++)
        {
            var ch = payload[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (ch == '\\' && inQuotes)
            {
                escaped = true;
                continue;
            }

            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes && payload.AsSpan(i, separator.Length).SequenceEqual(separator))
            {
                return i;
            }
        }

        return -1;
    }

    private static string UnquoteGitPath(string raw)
    {
        if (raw.Length < 2 || raw[0] != '"' || raw[^1] != '"')
        {
            return raw;
        }

        var inner = raw.AsSpan(1, raw.Length - 2);
        var builder = new StringBuilder(inner.Length);

        var index = 0;
        while (index < inner.Length)
        {
            var ch = inner[index];
            if (ch == '\\' && index + 1 < inner.Length)
            {
                builder.Append(DecodeEscapeChar(inner[index + 1]));
                index += 2;
                continue;
            }

            builder.Append(ch);
            index++;
        }

        return builder.ToString();
    }

    private static char DecodeEscapeChar(char escaped) => escaped switch
    {
        't' => '\t',
        'n' => '\n',
        'r' => '\r',
        '"' => '"',
        '\\' => '\\',
        _ => escaped
    };
}
