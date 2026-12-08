using System.ComponentModel;
using System.Globalization;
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
            this.ListFiles,
            name: "list_files",
            description: "List files in a workspace directory (relative path, optional wildcard pattern like '*.cs'). Excludes .git, bin, and obj."),
        AIFunctionFactory.Create(
            this.ReadFile,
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

        if (!TryResolveSafeDirectory(relativePath, input, out var resolvedDir, out var error))
        {
            return error!;
        }

        var normalizedPattern = string.IsNullOrWhiteSpace(pattern) ? null : pattern.Trim();
        var (results, truncated) = CollectWorkspaceFiles(resolvedDir, normalizedPattern);
        return FormatListResults(input, normalizedPattern, results, truncated);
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

        if (!TryValidateReadRange(startLine, endLine, out var effectiveStart, out var rangeError))
        {
            return rangeError!;
        }

        try
        {
            var slice = ReadBoundedFileSlice(fullPath, effectiveStart, endLine);
            return FormatReadSlice(fullPath, effectiveStart, endLine, slice);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"ERROR [IO_ERROR]: Could not read '{relativePath}': {ex.Message}";
        }
    }

    private bool TryResolveSafeDirectory(
        string originalRelativePath,
        string normalizedInput,
        out string resolvedDir,
        out string? error)
    {
        resolvedDir = string.Empty;
        error = null;

        if (Path.IsPathRooted(normalizedInput) || Path.IsPathFullyQualified(normalizedInput))
        {
            error = $"ERROR [PATH_VIOLATION]: Absolute or rooted path '{originalRelativePath}' is not allowed. Use a workspace-relative path.";
            return false;
        }

        try
        {
            resolvedDir = _pathGuard.ResolveDirectory(normalizedInput);
        }
        catch (Exception ex) when (ex is WorkspacePathViolationException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"ERROR [PATH_VIOLATION]: {ex.Message}";
            return false;
        }

        if (ContainsBlockedSegment(resolvedDir))
        {
            error = $"ERROR [BLOCKED_PATH]: Access to '.git', 'bin', and 'obj' directories is forbidden ('{originalRelativePath}').";
            return false;
        }

        if (!Directory.Exists(resolvedDir))
        {
            error = $"ERROR [NOT_FOUND]: Directory '{originalRelativePath}' does not exist.";
            return false;
        }

        return true;
    }

    private (List<string> Results, bool Truncated) CollectWorkspaceFiles(string rootDir, string? normalizedPattern)
    {
        var results = new List<string>(Math.Min(_options.MaxListEntries, 64));
        var truncated = false;

        var pendingDirs = new Queue<string>();
        pendingDirs.Enqueue(rootDir);

        while (pendingDirs.Count > 0 && !truncated)
        {
            var currentDir = pendingDirs.Dequeue();
            if (!TryReadDirectoryEntries(currentDir, out var subDirs, out var files))
            {
                continue;
            }

            truncated = CollectMatchingFiles(files, normalizedPattern, results);
            if (!truncated)
            {
                EnqueueSafeSubDirectories(subDirs, pendingDirs);
            }
        }

        return (results, truncated);
    }

    private static bool TryReadDirectoryEntries(string currentDir, out string[] subDirs, out string[] files)
    {
        try
        {
            subDirs = Directory.GetDirectories(currentDir);
            files = Directory.GetFiles(currentDir);
            Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            subDirs = [];
            files = [];
            return false;
        }
    }

    private bool CollectMatchingFiles(string[] files, string? normalizedPattern, List<string> results)
    {
        foreach (var file in files)
        {
            if (!IsIncludedFile(file, normalizedPattern))
            {
                continue;
            }

            if (results.Count >= _options.MaxListEntries)
            {
                return true;
            }

            results.Add(ToWorkspaceRelativePath(file));
        }

        return false;
    }

    private bool IsIncludedFile(string filePath, string? normalizedPattern)
    {
        if (ContainsBlockedSegment(filePath) || !IsSafeExistingEntry(filePath))
        {
            return false;
        }

        if (normalizedPattern is null)
        {
            return true;
        }

        var fileName = Path.GetFileName(filePath);
        return FileSystemName.MatchesSimpleExpression(normalizedPattern, fileName, ignoreCase: true);
    }

    private void EnqueueSafeSubDirectories(string[] subDirs, Queue<string> pendingDirs)
    {
        foreach (var subDir in subDirs)
        {
            var segment = Path.GetFileName(subDir);
            if (!BlockedDirectorySegments.Contains(segment) && IsSafeExistingEntry(subDir))
            {
                pendingDirs.Enqueue(subDir);
            }
        }
    }

    private string FormatListResults(string input, string? normalizedPattern, List<string> results, bool truncated)
    {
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
            builder.Append(
                CultureInfo.InvariantCulture,
                $"[TRUNCATED: Returned maximum of {_options.MaxListEntries} entries. Narrow 'relativePath' or specify 'pattern'.]");
        }

        return builder.ToString().TrimEnd('\r', '\n');
    }

    private static bool TryValidateReadRange(
        int? startLine,
        int? endLine,
        out int effectiveStart,
        out string? error)
    {
        effectiveStart = startLine ?? 1;
        if (effectiveStart < 1)
        {
            error = "ERROR [INVALID_ARGUMENT]: 'startLine' must be at least 1.";
            return false;
        }

        if (endLine.HasValue && endLine.Value < effectiveStart)
        {
            error = "ERROR [INVALID_ARGUMENT]: 'endLine' must be greater than or equal to 'startLine'.";
            return false;
        }

        error = null;
        return true;
    }

    private ReadSliceState ReadBoundedFileSlice(string fullPath, int effectiveStart, int? endLine)
    {
        var state = new ReadSliceState();
        using var reader = new StreamReader(fullPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            state.TotalLinesRead++;
            if (state.TotalLinesRead < effectiveStart)
            {
                continue;
            }

            if (!TryAppendReadLine(state, line, endLine))
            {
                break;
            }
        }

        return state;
    }

    private bool TryAppendReadLine(ReadSliceState state, string line, int? endLine)
    {
        if (endLine.HasValue && state.TotalLinesRead > endLine.Value)
        {
            state.HasMoreLinesAfterRange = true;
            return false;
        }

        if (state.ReturnedLines >= _options.MaxReadLines)
        {
            state.TruncatedByLineLimit = true;
            return false;
        }

        var formatted = $"{state.TotalLinesRead}: {line}";
        var lineBytes = Encoding.UTF8.GetByteCount(formatted) + 1;
        if (state.AccumulatedBytes + lineBytes > _options.MaxReadBytes)
        {
            AppendClippedFirstLineIfEmpty(state, formatted);
            state.TruncatedByByteLimit = true;
            return false;
        }

        state.Content.AppendLine(formatted);
        state.AccumulatedBytes += lineBytes;
        state.RecordReturnedLine(state.TotalLinesRead);
        return true;
    }

    private void AppendClippedFirstLineIfEmpty(ReadSliceState state, string formatted)
    {
        if (state.ReturnedLines > 0)
        {
            return;
        }

        var maxChars = Math.Max(32, _options.MaxReadBytes - 32);
        var clipped = formatted.Length > maxChars ? formatted[..maxChars] : formatted;
        state.Content.AppendLine(clipped);
        state.RecordReturnedLine(state.TotalLinesRead);
    }

    private string FormatReadSlice(string fullPath, int effectiveStart, int? endLine, ReadSliceState state)
    {
        if (state.ReturnedLines == 0)
        {
            return state.TotalLinesRead == 0
                ? $"[EMPTY FILE: '{ToWorkspaceRelativePath(fullPath)}' has 0 lines.]"
                : $"ERROR [RANGE_OUT_OF_BOUNDS]: Requested startLine {effectiveStart} exceeds file length ({state.TotalLinesRead} lines).";
        }

        if (state.TruncatedByLineLimit)
        {
            state.Content.Append(
                CultureInfo.InvariantCulture,
                $"[TRUNCATED: Reached line limit ({_options.MaxReadLines} lines). Showing lines {state.FirstReturnedLine}-{state.LastReturnedLine}. Pass startLine={state.LastReturnedLine + 1} to continue.]");
        }
        else if (state.TruncatedByByteLimit)
        {
            state.Content.Append(
                CultureInfo.InvariantCulture,
                $"[TRUNCATED: Reached byte limit ({_options.MaxReadBytes} bytes). Showing lines {state.FirstReturnedLine}-{state.LastReturnedLine}. Pass startLine/endLine to read another slice.]");
        }
        else if (state.HasMoreLinesAfterRange)
        {
            state.Content.Append(
                CultureInfo.InvariantCulture,
                $"[TRUNCATED: Stopped at requested endLine={endLine!.Value} (more lines remain). Pass startLine={state.LastReturnedLine + 1} to continue.]");
        }

        return state.Content.ToString().TrimEnd('\r', '\n');
    }

    private sealed class ReadSliceState
    {
        public StringBuilder Content { get; } = new();
        public int TotalLinesRead { get; set; }
        public int ReturnedLines { get; private set; }
        public int AccumulatedBytes { get; set; }
        public int FirstReturnedLine { get; private set; }
        public int LastReturnedLine { get; private set; }
        public bool TruncatedByLineLimit { get; set; }
        public bool TruncatedByByteLimit { get; set; }
        public bool HasMoreLinesAfterRange { get; set; }

        public void RecordReturnedLine(int lineNumber)
        {
            if (FirstReturnedLine == 0)
            {
                FirstReturnedLine = lineNumber;
            }

            LastReturnedLine = lineNumber;
            ReturnedLines++;
        }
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

        var normalizedRelative = ToWorkspaceRelativePath(fullPath);
        if (TryRejectProtectedPath(normalizedRelative, out var protectedError))
        {
            return protectedError!;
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

        var normalizedRelative = ToWorkspaceRelativePath(fullPath);
        if (TryRejectProtectedPath(normalizedRelative, out var protectedError))
        {
            return protectedError!;
        }

        if (!File.Exists(fullPath))
        {
            return $"ERROR [NOT_FOUND]: File '{relativePath}' does not exist.";
        }

        if (!TryReadEditableFile(fullPath, normalizedRelative, out var existingContent, out var readError))
        {
            return readError!;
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

        if (!TryWriteUtf8File(fullPath, updatedContent, normalizedRelative, out var writeError))
        {
            return writeError!;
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

        var normalizedRelative = ToWorkspaceRelativePath(fullPath);
        if (TryRejectProtectedPath(normalizedRelative, out var protectedError))
        {
            return protectedError!;
        }

        if (Directory.Exists(fullPath))
        {
            return $"ERROR [IS_DIRECTORY]: '{relativePath}' is a directory. 'delete_file' can only delete individual files.";
        }

        if (!File.Exists(fullPath))
        {
            return $"ERROR [NOT_FOUND]: File '{relativePath}' does not exist.";
        }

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

    private bool TryRejectProtectedPath(string normalizedRelativePath, out string? error)
    {
        if (_options.ProtectedPaths?.IsProtected(normalizedRelativePath) == true)
        {
            error = $"ERROR [PROTECTED_PATH]: Modifying or deleting '{normalizedRelativePath}' is blocked by the factory protected-paths policy. Read-only inspection via read_file is allowed.";
            return true;
        }

        error = null;
        return false;
    }

    private bool TryReadEditableFile(string fullPath, string normalizedRelative, out string content, out string? error)
    {
        content = string.Empty;
        error = null;

        try
        {
            var fileInfo = new FileInfo(fullPath);
            if (fileInfo.Length > _options.MaxWriteBytes)
            {
                error = $"ERROR [SIZE_LIMIT_EXCEEDED]: File '{normalizedRelative}' ({fileInfo.Length} bytes) exceeds maximum editable size ({_options.MaxWriteBytes} bytes).";
                return false;
            }

            content = File.ReadAllText(fullPath, Encoding.UTF8);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"ERROR [IO_ERROR]: Could not read '{normalizedRelative}': {ex.Message}";
            return false;
        }
    }

    private static bool TryWriteUtf8File(string fullPath, string content, string normalizedRelative, out string? error)
    {
        error = null;
        try
        {
            File.WriteAllText(fullPath, content, Utf8NoBom);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"ERROR [IO_ERROR]: Could not write '{normalizedRelative}': {ex.Message}";
            return false;
        }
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
