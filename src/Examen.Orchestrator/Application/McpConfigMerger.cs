using System.Text;
using System.Text.Json;

namespace Examen.Orchestrator.Application;

internal static class McpConfigMerger
{
    private static readonly byte[] Utf8Bom = Encoding.UTF8.GetPreamble();

    public static (byte[]? Content, ProjectSetupIssue? Issue) Merge(
        byte[] original,
        McpConfigMergeStrategy strategy,
        bool force)
    {
        var hasBom = original.AsSpan().StartsWith(Utf8Bom);
        var json = hasBom ? original[Utf8Bom.Length..] : original;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = strategy.AllowJsonc,
                CommentHandling = strategy.AllowJsonc ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow
            });
            return MergeDocument(document.RootElement, json, hasBom, strategy, force);
        }
        catch (JsonException)
        {
            return Invalid(strategy.Path, "Invalid JSON. Fix the JSON syntax and rerun setup.");
        }
    }

    private static (byte[]? Content, ProjectSetupIssue? Issue) MergeDocument(
        JsonElement root,
        byte[] json,
        bool hasBom,
        McpConfigMergeStrategy strategy,
        bool force)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Invalid(strategy.Path, "The JSON root must be an object. Fix the config and rerun setup.");
        }

        var container = FindContainer(root, json, hasBom, strategy);
        if (container.Issue is not null || container.Content is not null)
        {
            return (container.Content, container.Issue);
        }

        return MergeEntry(container.Value, json, hasBom, strategy, force);
    }

    private static (JsonElement Value, byte[]? Content, ProjectSetupIssue? Issue) FindContainer(
        JsonElement root,
        byte[] json,
        bool hasBom,
        McpConfigMergeStrategy strategy)
    {
        var current = root;
        for (var index = 0; index < strategy.ContainerPath.Count; index++)
        {
            var segment = strategy.ContainerPath[index];
            var properties = current.EnumerateObject().Where(property => property.NameEquals(segment)).ToArray();
            if (properties.Length > 1)
            {
                return (default, null, new ProjectSetupIssue(strategy.Path, "invalidConfig",
                    "Duplicate MCP configuration properties are ambiguous. Fix the config and rerun setup."));
            }

            if (properties.Length == 0)
            {
                if (HasUnwrappedRootServers(root, index, strategy))
                {
                    return (default, null, new ProjectSetupIssue(strategy.Path, "invalidConfig",
                        "Unwrapped server entries are not supported. Move them into the MCP server object and rerun setup."));
                }

                var parentRange = FindRange(json, strategy.ContainerPath.Take(index).ToArray(), strategy.AllowJsonc);
                var addition = BuildMissingContainer(strategy, index);
                return (default, Insert(
                    json,
                    hasBom,
                    parentRange,
                    addition,
                    strategy.AllowJsonc,
                    current.EnumerateObject().Any()), null);
            }

            current = properties[0].Value;
            if (current.ValueKind != JsonValueKind.Object)
            {
                return (default, null, new ProjectSetupIssue(strategy.Path, "invalidConfig",
                    "The MCP server container must be an object. Fix the config and rerun setup."));
            }
        }

        return (current, null, null);
    }

    private static bool HasUnwrappedRootServers(
        JsonElement root,
        int pathIndex,
        McpConfigMergeStrategy strategy) =>
        pathIndex == 0
        && strategy.IsStandardMcpServers
        && root.EnumerateObject().Any(IsUnwrappedServer);

    private static (byte[]? Content, ProjectSetupIssue? Issue) MergeEntry(
        JsonElement container,
        byte[] json,
        bool hasBom,
        McpConfigMergeStrategy strategy,
        bool force)
    {
        var entries = container.EnumerateObject()
            .Where(property => property.NameEquals(McpConfigMergeStrategy.ServerEntryName))
            .ToArray();
        if (entries.Length > 1)
        {
            return Invalid(strategy.Path, "Duplicate Examen server entries are ambiguous. Fix the config and rerun setup.");
        }

        if (entries.Length == 0)
        {
            var containerRange = FindRange(json, strategy.ContainerPath.ToArray(), strategy.AllowJsonc);
            return (Insert(
                json,
                hasBom,
                containerRange,
                BuildEntryProperty(strategy),
                strategy.AllowJsonc,
                container.EnumerateObject().Any()), null);
        }

        if (MatchesEntry(entries[0].Value, strategy.EntryJson))
        {
            return (null, null);
        }

        if (!force)
        {
            return (null, new ProjectSetupIssue(strategy.Path, "conflict",
                "The existing examen entry differs. Review it and rerun setup with --force to replace only that entry."));
        }

        var entryRange = FindRange(
            json,
            [.. strategy.ContainerPath, McpConfigMergeStrategy.ServerEntryName],
            strategy.AllowJsonc);
        return (Replace(json, hasBom, entryRange.Start, entryRange.End, strategy.EntryJson), null);
    }

    private static bool IsUnwrappedServer(JsonProperty property) =>
        property.Value.ValueKind == JsonValueKind.Object
        && property.Value.EnumerateObject().Any(candidate =>
            (candidate.NameEquals("command") || candidate.NameEquals("url"))
            && candidate.Value.ValueKind == JsonValueKind.String);

    private static string BuildMissingContainer(McpConfigMergeStrategy strategy, int startIndex)
    {
        var nested = new StringBuilder(BuildEntryProperty(strategy));
        for (var index = strategy.ContainerPath.Count - 1; index >= startIndex; index--)
        {
            nested.Insert(0, JsonSerializer.Serialize(strategy.ContainerPath[index]) + ":{");
            nested.Append('}');
        }

        return nested.ToString();
    }

    private static string BuildEntryProperty(McpConfigMergeStrategy strategy) =>
        JsonSerializer.Serialize(McpConfigMergeStrategy.ServerEntryName) + ":" + strategy.EntryJson;

    private static bool MatchesEntry(JsonElement entry, string expectedJson)
    {
        using var expectedDocument = JsonDocument.Parse(expectedJson);
        return JsonMatches(entry, expectedDocument.RootElement);
    }

    private static bool JsonMatches(JsonElement actual, JsonElement expected)
    {
        if (actual.ValueKind != expected.ValueKind)
        {
            return false;
        }

        return actual.ValueKind switch
        {
            JsonValueKind.Object => ObjectsMatch(actual, expected),
            JsonValueKind.Array => ArraysMatch(actual, expected),
            JsonValueKind.String => actual.GetString() == expected.GetString(),
            JsonValueKind.Number => actual.GetRawText() == expected.GetRawText(),
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => true,
            _ => false
        };
    }

    private static bool ObjectsMatch(JsonElement actual, JsonElement expected)
    {
        var actualProperties = actual.EnumerateObject().ToArray();
        var expectedProperties = expected.EnumerateObject().ToArray();
        if (actualProperties.Length != expectedProperties.Length)
        {
            return false;
        }

        foreach (var expectedProperty in expectedProperties)
        {
            var matches = actualProperties.Where(property => property.NameEquals(expectedProperty.Name)).ToArray();
            if (matches.Length != 1 || !JsonMatches(matches[0].Value, expectedProperty.Value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ArraysMatch(JsonElement actual, JsonElement expected)
    {
        var actualItems = actual.EnumerateArray().ToArray();
        var expectedItems = expected.EnumerateArray().ToArray();
        return actualItems.Length == expectedItems.Length
            && actualItems.Zip(expectedItems).All(pair => JsonMatches(pair.First, pair.Second));
    }

    private static (byte[]? Content, ProjectSetupIssue? Issue) Invalid(string path, string message) =>
        (null, new ProjectSetupIssue(path, "invalidConfig", message));

    private static JsonReaderOptions CreateReaderOptions(bool allowJsonc) =>
        new()
        {
            AllowTrailingCommas = allowJsonc,
            CommentHandling = allowJsonc ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow
        };

    private static (int Start, int End) FindRange(byte[] json, string[] properties, bool allowJsonc)
    {
        var reader = new Utf8JsonReader(json, CreateReaderOptions(allowJsonc));
        reader.Read();
        return FindRange(ref reader, properties, 0);
    }

    private static (int Start, int End) FindRange(ref Utf8JsonReader reader, string[] properties, int index)
    {
        if (index == properties.Length)
        {
            var start = checked((int)reader.TokenStartIndex);
            reader.Skip();
            return (start, checked((int)reader.BytesConsumed));
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var matches = reader.ValueTextEquals(properties[index]);
            reader.Read();
            if (matches)
            {
                return FindRange(ref reader, properties, index + 1);
            }

            reader.Skip();
        }

        throw new InvalidOperationException("Validated MCP configuration property was not found.");
    }

    private static byte[] Insert(
        byte[] json,
        bool hasBom,
        (int Start, int End) range,
        string property,
        bool allowJsonc,
        bool hasProperties)
    {
        return allowJsonc
            ? InsertJsonc(json, hasBom, range, property, hasProperties)
            : InsertStrictJson(json, hasBom, range, property);
    }

    private static byte[] InsertJsonc(
        byte[] json,
        bool hasBom,
        (int Start, int End) range,
        string property,
        bool hasProperties)
    {
        var close = range.End - 1;
        var hasTrailingComma = hasProperties && HasTrailingComma(json, range);
        var separator = hasProperties && !hasTrailingComma ? "," : string.Empty;
        return Replace(json, hasBom, close, close, separator + property);
    }

    private static bool HasTrailingComma(byte[] json, (int Start, int End) range)
    {
        var content = json.AsSpan(range.Start, range.End - range.Start);
        var reader = new Utf8JsonReader(content, CreateReaderOptions(allowJsonc: true));
        reader.Read();
        var lastTokenEnd = checked((int)reader.BytesConsumed);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0)
            {
                var close = checked((int)reader.TokenStartIndex);
                return ContainsCommaOutsideComments(content, lastTokenEnd, close);
            }

            lastTokenEnd = checked((int)reader.BytesConsumed);
        }

        return false;
    }

    private static bool ContainsCommaOutsideComments(ReadOnlySpan<byte> content, int start, int end)
    {
        var index = start;
        while (index < end)
        {
            if (IsWhitespace(content[index]))
            {
                index++;
                continue;
            }

            if (content[index] == '/' && index + 1 < end && content[index + 1] == '/')
            {
                index = FindLineCommentEnd(content, index + 2, end);
                continue;
            }

            if (content[index] == '/' && index + 1 < end && content[index + 1] == '*')
            {
                index = FindBlockCommentEnd(content, index + 2, end);
                continue;
            }

            return content[index] == ',';
        }

        return false;
    }

    private static int FindLineCommentEnd(ReadOnlySpan<byte> content, int start, int end)
    {
        var index = start;
        while (index < end && content[index] is not ((byte)'\r') and not ((byte)'\n'))
        {
            index++;
        }

        return index;
    }

    private static int FindBlockCommentEnd(ReadOnlySpan<byte> content, int start, int end)
    {
        var index = start;
        while (index + 1 < end && (content[index] != '*' || content[index + 1] != '/'))
        {
            index++;
        }

        return Math.Min(index + 2, end);
    }

    private static byte[] InsertStrictJson(byte[] json, bool hasBom, (int Start, int End) range, string property)
    {
        var close = range.End - 1;
        var insertion = close;
        while (insertion > range.Start + 1 && IsWhitespace(json[insertion - 1]))
        {
            insertion--;
        }

        var hasProperties = insertion > range.Start + 1;
        var trailing = Encoding.UTF8.GetString(json, insertion, close - insertion);
        var separator = hasProperties ? "," : string.Empty;
        if (trailing.Contains('\n', StringComparison.Ordinal))
        {
            var newline = trailing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var indent = trailing[(trailing.LastIndexOf('\n') + 1)..];
            separator += newline + indent + "  ";
        }
        else if (hasProperties)
        {
            separator += " ";
        }

        return Replace(json, hasBom, insertion, insertion, separator + property);
    }

    private static bool IsWhitespace(byte value) => value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static byte[] Replace(byte[] json, bool hasBom, int start, int end, string replacement)
    {
        using var output = new MemoryStream();
        if (hasBom)
        {
            output.Write(Utf8Bom);
        }

        output.Write(json.AsSpan(0, start));
        output.Write(Encoding.UTF8.GetBytes(replacement));
        output.Write(json.AsSpan(end));
        return output.ToArray();
    }
}
