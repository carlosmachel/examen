using System.Collections.Concurrent;

namespace Factory.Mcp.Resources;

internal static class EmbeddedGuideReader
{
    private const string ResourcePrefix = "Factory.Mcp.Guides.";
    private const string ResourceExtension = ".md";

    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    public static string Read(string guideName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guideName);
        return Cache.GetOrAdd(guideName, LoadFromManifest);
    }

    private static string LoadFromManifest(string guideName)
    {
        var resourceName = ResourcePrefix + guideName + ResourceExtension;
        using var stream = typeof(EmbeddedGuideReader).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded MCP guide '{resourceName}' was not found in the Factory.Mcp assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
