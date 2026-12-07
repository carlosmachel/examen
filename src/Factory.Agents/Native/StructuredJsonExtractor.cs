using System.Text.Json;

namespace Factory.Agents.Native;

internal static class StructuredJsonExtractor
{
    public static string? ExtractJsonObject(string rawText)
    {
        var trimmed = rawText.Trim();
        var fenced = TryExtractFencedJson(trimmed);
        if (fenced is not null)
        {
            return fenced;
        }

        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            return trimmed;
        }

        var firstBrace = trimmed.IndexOf('{');
        var lastBrace = trimmed.LastIndexOf('}');
        return firstBrace >= 0 && lastBrace > firstBrace
            ? trimmed[firstBrace..(lastBrace + 1)]
            : null;
    }

    public static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        var match = obj.EnumerateObject()
            .Cast<JsonProperty?>()
            .FirstOrDefault(property => string.Equals(property!.Value.Name, name, StringComparison.OrdinalIgnoreCase));

        if (match.HasValue)
        {
            value = match.Value.Value;
            return true;
        }

        value = default;
        return false;
    }

    public static string? TryGetString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(obj, name, out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }

        return null;
    }

    public static List<string> TryGetStringArray(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var arrayElement)
            || arrayElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var items = new List<string>();
        foreach (var element in arrayElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = element.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                items.Add(text);
            }
        }

        return items;
    }

    private static string? TryExtractFencedJson(string trimmed)
    {
        var fenceStart = trimmed.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart < 0)
        {
            return null;
        }

        var lineEnd = trimmed.IndexOf('\n', fenceStart + 3);
        if (lineEnd <= fenceStart)
        {
            return null;
        }

        // Use LastIndexOf so internal fenced blocks inside JSON string values do not truncate the outer fence early.
        var fenceEnd = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (fenceEnd <= lineEnd)
        {
            return null;
        }

        var fenced = trimmed[(lineEnd + 1)..fenceEnd].Trim();
        return fenced.StartsWith('{') && fenced.EndsWith('}') ? fenced : null;
    }
}
