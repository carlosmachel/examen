using System.ComponentModel;
using System.IO.Enumeration;
using System.Text;
using Factory.Core.Domain;
using Factory.Core.Ports;
using Microsoft.Extensions.AI;

namespace Factory.Agents.Native;

/// <summary>
/// Minimal in-process ACI (4 file tools) strictly confined to the workspace via <see cref="IWorkspacePathGuard"/>.
/// Blocks .git/, bin/, and obj/ and never exposes shell, build, or test execution.
/// </summary>
public sealed class WorkspaceAciToolkit
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly HashSet<string> BlockedDirectorySegments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "bin",
        "obj"
    };

    private readonly IWorkspacePathGuard _pathGuard;
    private readonly NativeCodingAgentOptions _options;
    private readonly IProgress<string>? _progress;
    private readonly Lock _modifiedLock = new();
    private readonly HashSet<string> _modifiedFiles = new(StringComparer.OrdinalIgnoreCase);

    public WorkspaceAciToolkit(
        IWorkspacePathGuard pathGuard,
        NativeCodingAgentOptions? options = null,
        IProgress<string>? progress = null)
    {
        _pathGuard = pathGuard ?? throw new ArgumentNullException(nameof(pathGuard));
        _options = options ?? new NativeCodingAgentOptions();
        _progress = progress;
    }

    public IReadOnlyList<AIFunction> CreateReadOnlyTools() =>
    [
        AIFunctionFactory.Create(
            ListFiles,
            name: "list_files",
            description: "List files in a workspace directory (relative path, optional wildcard pattern like '*.cs'). Excludes .git, bin, and obj."),
        AIFunctionFactory.Create(
            ReadFile,
            name: "read_file",
            description: "Read a workspace text file with 1-based line numbers. Supports optional inclusive startLine and endLine range.")
    ];

    public IReadOnlyList<AIFunction> CreateTools() =>
    [
        .. CreateReadOnlyTools(),
        AIFunctionFactory.Create(
            WriteFile,
            name: "write_file",
            description: "Create or overwrite a workspace text file within configured size limits."),
        AIFunctionFactory.Create(
            EditFile,
            name: "edit_file",
            description: "Replace a single exact occurrence of oldText with newText in an existing workspace text file."),
        AIFunctionFactory.Create(
            DeleteFile,
            name: "delete_file",
            description: "Delete a single existing file inside the workspace (blocks .git, bin, obj, directories, and paths outside workspace).")
    ];

    public IReadOnlyList<string> GetModifiedFiles()
    {
        lock (_modifiedLock)
        {
            return _modifiedFiles
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public string ListFiles(
        [Description("Directory path relative to workspace root (use '.' for root).")]
        string relativePath,
        [Description("Optional wildcard file name pattern, e.g. '*.cs'.")]
        string? pattern = null)
    {
        var input = string.IsNullOrWhiteSpace(relativePath) ? "." : relativePath.Trim();
        _progress?.Report($"Listing {input}...");

        string resolvedDir;
        try
        {
            if (Path.IsPathRooted(input) || Path.IsPathFullyQualified(input))
            {
                return $"ERROR [PATH_VIOLATION]: Absolute or rooted path '{relativePath}' is not allowed. Use a workspace-relative path.";
            }

            resolvedDir = _pathGuard.ResolveDirectory(input);
        }
        catch (Exception ex) when (ex is WorkspacePathViolationException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"ERROR [PATH_VIOLATION]: {ex.Message}";
        }

        if (ContainsBlockedSegment(resolvedDir))
        {
            return $"ERROR [BLOCKED_PATH]: Access to '.git', 'bin', and 'obj' directories is forbidden ('{relativePath}').";
        }

        if (!Directory.Exists(resolvedDir))
        {
            return $"ERROR [NOT_FOUND]: Directory '{relativePath}' does not exist.";
        }

        var normalizedPattern = string.IsNullOrWhiteSpace(pattern) ? null : pattern.Trim();
        var results = new List<string>(Math.Min(_options.MaxListEntries, 64));
        var truncated = false;

        var pendingDirs = new Queue<string>();
        pendingDirs.Enqueue(resolvedDir);

        while (pendingDirs.Count > 0 && !truncated)
        {
            var currentDir = pendingDirs.Dequeue();

            string[] subDirs;
            string[] files;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
                files = Directory.GetFiles(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            foreach (var file in files)
            {
                if (ContainsBlockedSegment(file) || !IsSafeExistingEntry(file))
                {
                    continue;
                }

                var fileName = Path.GetFileName(file);
                if (normalizedPattern is not null
                    && !FileSystemName.MatchesSimpleExpression(normalizedPattern, fileName, ignoreCase: true))
                {
                    continue;
                }

                if (results.Count >= _options.MaxListEntries)
                {
                    truncated = true;
                    break;
                }

                results.Add(ToWorkspaceRelativePath(file));
            }

            if (truncated)
            {
                break;
            }

            foreach (var subDir in subDirs)
            {
                var segment = Path.GetFileName(subDir);
                if (BlockedDirectorySegments.Contains(segment))
                {
                    continue;
                }

                if (!IsSafeExistingEntry(subDir))
                {
                    continue;
                }

                pendingDirs.Enqueue(subDir);
            }
        }

        if (results.Count == 0)
        {
            return $"No files found in '{input}'" + (normalizedPattern is not null ? $" matching '{normalizedPattern}'." : ".");
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        var builder = new StringBuilder();
        foreach (var entry in results)
        {
            builder.AppendLine(entry);
        }

        if (truncated)
        {
            builder.Append($"[TRUNCATED: Returned maximum of {_options.MaxListEntries} entries. Narrow 'relativePath' or specify 'pattern'.]");
        }

        return builder.ToString().TrimEnd('\r', '\n');
    }

    public string ReadFile(
        [Description("File path relative to workspace root.")]
        string relativePath,
        [Description("Optional 1-based inclusive start line.")]
        int? startLine = null,
        [Description("Optional 1-based inclusive end line.")]
        int? endLine = null)
    {
        _progress?.Report($"Reading {relativePath?.Trim()}...");

        if (!TryResolveSafeFilePath(relativePath, out var fullPath, out var error))
        {
            return error!;
        }

        if (!File.Exists(fullPath))
        {
            return $"ERROR [NOT_FOUND]: File '{relativePath}' does not exist.";
        }

        var effectiveStart = startLine ?? 1;
        if (effectiveStart < 1)
        {
            return "ERROR [INVALID_ARGUMENT]: 'startLine' must be at least 1.";
        }

        if (endLine.HasValue && endLine.Value < effectiveStart)
        {
            return "ERROR [INVALID_ARGUMENT]: 'endLine' must be greater than or equal to 'startLine'.";
        }

        var builder = new StringBuilder();
        var currentLine = 0;
        var returnedLines = 0;
        var accumulatedBytes = 0;
        var firstReturnedLine = 0;
        var lastReturnedLine = 0;
        var truncatedByLineLimit = false;
        var truncatedByByteLimit = false;
        var hasMoreLinesAfterRange = false;

        try
        {
            using var reader = new StreamReader(fullPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                currentLine++;
                if (currentLine < effectiveStart)
                {
                    continue;
                }

                if (endLine.HasValue && currentLine > endLine.Value)
                {
                    hasMoreLinesAfterRange = true;
                    break;
                }

                if (returnedLines >= _options.MaxReadLines)
                {
                    truncatedByLineLimit = true;
                    break;
                }

                var formatted = $"{currentLine}: {line}";
                var lineBytes = Encoding.UTF8.GetByteCount(formatted) + 1;

                if (accumulatedBytes + lineBytes > _options.MaxReadBytes)
                {
                    if (returnedLines == 0)
                    {
                        var maxChars = Math.Max(32, _options.MaxReadBytes - 32);
                        var clipped = formatted.Length > maxChars ? formatted[..maxChars] : formatted;
                        builder.AppendLine(clipped);
                        firstReturnedLine = currentLine;
                        lastReturnedLine = currentLine;
                        returnedLines = 1;
                    }

                    truncatedByByteLimit = true;
                    break;
                }

                builder.AppendLine(formatted);
                accumulatedBytes += lineBytes;
                returnedLines++;

                if (firstReturnedLine == 0)
                {
                    firstReturnedLine = currentLine;
                }

                lastReturnedLine = currentLine;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"ERROR [IO_ERROR]: Could not read '{relativePath}': {ex.Message}";
        }

        if (returnedLines == 0)
        {
            if (currentLine == 0)
            {
                return $"[EMPTY FILE: '{ToWorkspaceRelativePath(fullPath)}' has 0 lines.]";
            }

            return $"ERROR [RANGE_OUT_OF_BOUNDS]: Requested startLine {effectiveStart} exceeds file length ({currentLine} lines).";
        }

        if (truncatedByLineLimit)
        {
            builder.Append($"[TRUNCATED: Reached line limit ({_options.MaxReadLines} lines). Showing lines {firstReturnedLine}-{lastReturnedLine}. Pass startLine={lastReturnedLine + 1} to continue.]");
        }
        else if (truncatedByByteLimit)
        {
            builder.Append($"[TRUNCATED: Reached byte limit ({_options.MaxReadBytes} bytes). Showing lines {firstReturnedLine}-{lastReturnedLine}. Pass startLine/endLine to read another slice.]");
        }
        else if (hasMoreLinesAfterRange)
        {
            builder.Append($"[TRUNCATED: Stopped at requested endLine={endLine!.Value} (more lines remain). Pass startLine={lastReturnedLine + 1} to continue.]");
        }

        return builder.ToString().TrimEnd('\r', '\n');
    }

    public string WriteFile(
        [Description("File path relative to workspace root.")]
        string relativePath,
        [Description("Full text content to write to the file.")]
        string content)
    {
        if (content is null)
        {
            return "ERROR [INVALID_ARGUMENT]: 'content' must not be null.";
        }

        _progress?.Report($"Writing {relativePath?.Trim()}...");

        if (!TryResolveSafeFilePath(relativePath, out var fullPath, out var error))
        {
            return error!;
        }

        var contentBytes = Encoding.UTF8.GetByteCount(content);
        if (contentBytes > _options.MaxWriteBytes)
        {
            return $"ERROR [SIZE_LIMIT_EXCEEDED]: Content size ({contentBytes} bytes) exceeds maximum allowed write limit ({_options.MaxWriteBytes} bytes).";
        }

        try
        {
            var parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                _ = _pathGuard.ResolveDirectory(parentDir);
                Directory.CreateDirectory(parentDir);
            }

            File.WriteAllText(fullPath, content, Utf8NoBom);
        }
        catch (Exception ex) when (ex is WorkspacePathViolationException)
        {
            return $"ERROR [PATH_VIOLATION]: {ex.Message}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"ERROR [IO_ERROR]: Could not write '{relativePath}': {ex.Message}";
        }

        var normalizedRelative = ToWorkspaceRelativePath(fullPath);
        RecordModifiedFile(normalizedRelative);
        return $"OK: Wrote {contentBytes} bytes to '{normalizedRelative}'.";
    }

    public string EditFile(
        [Description("File path relative to workspace root.")]
        string relativePath,
        [Description("Exact existing text block to replace (must match uniquely).")]
        string oldText,
        [Description("Replacement text block.")]
        string newText)
    {
        if (string.IsNullOrEmpty(oldText))
        {
            return "ERROR [INVALID_ARGUMENT]: 'oldText' must not be empty. Provide an exact target block or use write_file.";
        }

        if (newText is null)
        {
            return "ERROR [INVALID_ARGUMENT]: 'newText' must not be null.";
        }

        _progress?.Report($"Editing {relativePath?.Trim()}...");

        if (!TryResolveSafeFilePath(relativePath, out var fullPath, out var error))
        {
            return error!;
        }

        if (!File.Exists(fullPath))
        {
            return $"ERROR [NOT_FOUND]: File '{relativePath}' does not exist.";
        }

        var normalizedRelative = ToWorkspaceRelativePath(fullPath);

        string existingContent;
        try
        {
            var fileInfo = new FileInfo(fullPath);
            if (fileInfo.Length > _options.MaxWriteBytes)
            {
                return $"ERROR [SIZE_LIMIT_EXCEEDED]: File '{normalizedRelative}' ({fileInfo.Length} bytes) exceeds maximum editable size ({_options.MaxWriteBytes} bytes).";
            }

            existingContent = File.ReadAllText(fullPath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"ERROR [IO_ERROR]: Could not read '{normalizedRelative}': {ex.Message}";
        }

        var matchOffsets = FindAllExactOccurrences(existingContent, oldText);
        if (matchOffsets.Count == 0)
        {
            return $"ERROR [OLD_TEXT_NOT_FOUND]: 'oldText' was not found in '{normalizedRelative}'. Call read_file to verify exact content, indentation, and line endings before retrying.";
        }

        if (matchOffsets.Count > 1)
        {
            var lineNumbers = matchOffsets.Select(offset => GetLineNumber(existingContent, offset));
            return $"ERROR [AMBIGUOUS_MATCH]: 'oldText' matched {matchOffsets.Count} times in '{normalizedRelative}' (at lines {string.Join(", ", lineNumbers)}). Provide more surrounding lines in 'oldText' to uniquely match a single block.";
        }

        var matchIndex = matchOffsets[0];
        var updatedContent = string.Concat(
            existingContent.AsSpan(0, matchIndex),
            newText,
            existingContent.AsSpan(matchIndex + oldText.Length));

        var updatedBytes = Encoding.UTF8.GetByteCount(updatedContent);
        if (updatedBytes > _options.MaxWriteBytes)
        {
            return $"ERROR [SIZE_LIMIT_EXCEEDED]: Resulting file size ({updatedBytes} bytes) exceeds maximum allowed write limit ({_options.MaxWriteBytes} bytes).";
        }

        try
        {
            File.WriteAllText(fullPath, updatedContent, Utf8NoBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"ERROR [IO_ERROR]: Could not write '{normalizedRelative}': {ex.Message}";
        }

        RecordModifiedFile(normalizedRelative);
        var lineNumber = GetLineNumber(existingContent, matchIndex);
        return $"OK: Replaced 1 occurrence in '{normalizedRelative}' (line {lineNumber}).";
    }

    public string DeleteFile(
        [Description("File path relative to workspace root to delete.")]
        string relativePath)
    {
        _progress?.Report($"Deleting {relativePath?.Trim()}...");

        if (!TryResolveSafeFilePath(relativePath, out var fullPath, out var error))
        {
            return error!;
        }

        if (Directory.Exists(fullPath))
        {
            return $"ERROR [IS_DIRECTORY]: '{relativePath}' is a directory. 'delete_file' can only delete individual files.";
        }

        if (!File.Exists(fullPath))
        {
            return $"ERROR [NOT_FOUND]: File '{relativePath}' does not exist.";
        }

        var normalizedRelative = ToWorkspaceRelativePath(fullPath);
        try
        {
            File.Delete(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"ERROR [IO_ERROR]: Could not delete '{normalizedRelative}': {ex.Message}";
        }

        RecordModifiedFile(normalizedRelative);
        return $"OK: Deleted '{normalizedRelative}'.";
    }

    private bool TryResolveSafeFilePath(string? relativePath, out string fullPath, out string? error)
    {
        fullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "ERROR [INVALID_ARGUMENT]: 'relativePath' must not be empty.";
            return false;
        }

        try
        {
            var resolved = _pathGuard.ResolvePath(relativePath.Trim());
            // Also run ResolveWithinRoot to enforce symlink escape checks on the target and its ancestors.
            fullPath = _pathGuard.ResolveWithinRoot(_pathGuard.RootDirectory, resolved);
        }
        catch (Exception ex) when (ex is WorkspacePathViolationException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"ERROR [PATH_VIOLATION]: {ex.Message}";
            return false;
        }

        if (ContainsBlockedSegment(fullPath))
        {
            error = $"ERROR [BLOCKED_PATH]: Access to '.git', 'bin', and 'obj' paths is forbidden ('{relativePath}').";
            return false;
        }

        return true;
    }

    private bool ContainsBlockedSegment(string fullPath)
    {
        var relative = Path.GetRelativePath(_pathGuard.RootDirectory, fullPath);
        if (string.Equals(relative, ".", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        return segments.Any(segment => BlockedDirectorySegments.Contains(segment));
    }

    private bool IsSafeExistingEntry(string fullPath)
    {
        try
        {
            _ = _pathGuard.ResolveWithinRoot(_pathGuard.RootDirectory, fullPath);
            return true;
        }
        catch (WorkspacePathViolationException)
        {
            return false;
        }
    }

    private string ToWorkspaceRelativePath(string fullPath) =>
        Path.GetRelativePath(_pathGuard.RootDirectory, fullPath).Replace('\\', '/');

    private void RecordModifiedFile(string normalizedRelativePath)
    {
        lock (_modifiedLock)
        {
            _modifiedFiles.Add(normalizedRelativePath);
        }
    }

    private static List<int> FindAllExactOccurrences(string content, string needle)
    {
        var matches = new List<int>();
        var index = 0;

        while (index <= content.Length - needle.Length)
        {
            var found = content.IndexOf(needle, index, StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            matches.Add(found);
            index = found + needle.Length;
        }

        return matches;
    }

    private static int GetLineNumber(string content, int charIndex)
    {
        var line = 1;
        for (var i = 0; i < charIndex && i < content.Length; i++)
        {
            if (content[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }
}
