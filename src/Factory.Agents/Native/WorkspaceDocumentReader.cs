using System.Globalization;
using System.Text;
using Factory.Core.Domain;
using Factory.Core.Ports;

namespace Factory.Agents.Native;

internal static class WorkspaceDocumentReader
{
    public static string? TryReadBoundedText(
        IWorkspacePathGuard pathGuard,
        string? relativePath,
        int maxReadBytes)
    {
        ArgumentNullException.ThrowIfNull(pathGuard);

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        try
        {
            var resolved = pathGuard.ResolvePath(relativePath.Trim());
            var safeFullPath = pathGuard.ResolveWithinRoot(pathGuard.RootDirectory, resolved);
            if (!File.Exists(safeFullPath))
            {
                return null;
            }

            return ReadBoundedFile(safeFullPath, maxReadBytes);
        }
        catch (Exception ex) when (ex is WorkspacePathViolationException
            or ArgumentException
            or IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or PathTooLongException)
        {
            return null;
        }
    }

    private static string ReadBoundedFile(string safeFullPath, int maxReadBytes)
    {
        var buffer = new StringBuilder();
        var bytesRead = 0;
        var truncated = false;

        using var reader = new StreamReader(safeFullPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var lineBytes = Encoding.UTF8.GetByteCount(line) + 1;
            if (bytesRead + lineBytes > maxReadBytes)
            {
                AppendClippedFirstLine(buffer, bytesRead, line, maxReadBytes);
                truncated = true;
                break;
            }

            buffer.AppendLine(line);
            bytesRead += lineBytes;
        }

        if (truncated)
        {
            buffer.Append(
                CultureInfo.InvariantCulture,
                $"[TRUNCATED: Document exceeded {maxReadBytes} bytes; use read_file with startLine/endLine for remaining sections.]");
        }

        return buffer.ToString().TrimEnd('\r', '\n');
    }

    private static void AppendClippedFirstLine(StringBuilder buffer, int bytesRead, string line, int maxReadBytes)
    {
        if (bytesRead > 0)
        {
            return;
        }

        var maxChars = Math.Max(32, maxReadBytes - 32);
        buffer.AppendLine(line.Length > maxChars ? line[..maxChars] : line);
    }
}
