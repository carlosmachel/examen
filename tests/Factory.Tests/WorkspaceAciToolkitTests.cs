using Factory.Agents.Native;
using Factory.Infrastructure.Security;

namespace Factory.Tests;

public sealed class WorkspaceAciToolkitTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceRoot;
    private readonly string _outsideRoot;

    public WorkspaceAciToolkitTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"software-factory-aci-tests-{Guid.NewGuid():N}");
        _workspaceRoot = Path.Combine(_tempRoot, "workspace");
        _outsideRoot = Path.Combine(_tempRoot, "outside");

        Directory.CreateDirectory(_workspaceRoot);
        Directory.CreateDirectory(_outsideRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void CreateTools_ExposesExactlyFiveFileTools_AndReadOnlyExposesStrictlyTwo()
    {
        var toolkit = CreateToolkit();
        var tools = toolkit.CreateTools();
        var readOnlyTools = toolkit.CreateReadOnlyTools();

        var names = tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var readOnlyNames = readOnlyTools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        Assert.Equal(["delete_file", "edit_file", "list_files", "read_file", "write_file"], names);
        Assert.Equal(["list_files", "read_file"], readOnlyNames);
    }

    [Fact]
    public void HappyPath_ListReadWriteEdit_WorksAndTracksModifiedFiles()
    {
        var toolkit = CreateToolkit();

        var writeResult = toolkit.WriteFile("src/Calculator.cs", "public class Calculator\n{\n    public int Add(int a, int b) => a - b;\n}\n");
        Assert.StartsWith("OK:", writeResult);

        var listResult = toolkit.ListFiles(".", "*.cs");
        Assert.Contains("src/Calculator.cs", listResult);

        var readResult = toolkit.ReadFile("src/Calculator.cs");
        Assert.Contains("1: public class Calculator", readResult);
        Assert.Contains("3:     public int Add(int a, int b) => a - b;", readResult);

        var editResult = toolkit.EditFile(
            "src/Calculator.cs",
            "    public int Add(int a, int b) => a - b;",
            "    public int Add(int a, int b) => a + b;");
        Assert.StartsWith("OK:", editResult);

        var readAfterEdit = toolkit.ReadFile("src/Calculator.cs", startLine: 3, endLine: 3);
        Assert.Contains("3:     public int Add(int a, int b) => a + b;", readAfterEdit);

        Assert.Equal(["src/Calculator.cs"], toolkit.GetModifiedFiles());
    }

    [Fact]
    public void ListFiles_EnforcesMaxEntriesCap_AndExcludesBlockedDirectories()
    {
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "src"));
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, ".git"));
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "src", "bin"));
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "src", "obj"));

        File.WriteAllText(Path.Combine(_workspaceRoot, ".git", "HEAD"), "ref: refs/heads/main");
        File.WriteAllText(Path.Combine(_workspaceRoot, "src", "bin", "App.dll"), "binary");
        File.WriteAllText(Path.Combine(_workspaceRoot, "src", "obj", "project.assets.json"), "{}");

        for (var i = 1; i <= 5; i++)
        {
            File.WriteAllText(Path.Combine(_workspaceRoot, "src", $"File{i}.cs"), $"// file {i}");
        }

        var toolkit = CreateToolkit(new NativeCodingAgentOptions(maxListEntries: 3));
        var output = toolkit.ListFiles(".");

        Assert.Contains("[TRUNCATED:", output);
        Assert.DoesNotContain(".git", output);
        Assert.DoesNotContain("bin/", output);
        Assert.DoesNotContain("obj/", output);

        var listedLines = output.Split('\n').Where(line => line.StartsWith("src/File", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, listedLines.Length);
    }

    [Fact]
    public void ReadFile_SupportsLineRange_AndReportsLineAndByteTruncationClearly()
    {
        var lines = Enumerable.Range(1, 20).Select(i => $"line-content-{i:000} " + new string('x', 40));
        File.WriteAllLines(Path.Combine(_workspaceRoot, "sample.txt"), lines);

        // Slice range
        var rangeToolkit = CreateToolkit();
        var slice = rangeToolkit.ReadFile("sample.txt", startLine: 5, endLine: 7);
        Assert.Contains("5: line-content-005", slice);
        Assert.Contains("7: line-content-007", slice);
        Assert.DoesNotContain("4: line-content-004", slice);
        Assert.DoesNotContain("8: line-content-008", slice);
        Assert.Contains("[TRUNCATED:", slice);

        // Truncation by line cap
        var lineCapToolkit = CreateToolkit(new NativeCodingAgentOptions(maxReadLines: 4));
        var lineTruncated = lineCapToolkit.ReadFile("sample.txt");
        Assert.Contains("1: line-content-001", lineTruncated);
        Assert.Contains("4: line-content-004", lineTruncated);
        Assert.DoesNotContain("5: line-content-005", lineTruncated);
        Assert.Contains("[TRUNCATED: Reached line limit (4 lines)", lineTruncated);

        // Truncation by byte cap
        var byteCapToolkit = CreateToolkit(new NativeCodingAgentOptions(maxReadLines: 100, maxReadBytes: 256));
        var byteTruncated = byteCapToolkit.ReadFile("sample.txt");
        Assert.Contains("[TRUNCATED: Reached byte limit (256 bytes)", byteTruncated);
    }

    [Fact]
    public void EditFile_ReturnsStructuredActionableErrors_WhenOldTextMissingOrAmbiguous()
    {
        var filePath = Path.Combine(_workspaceRoot, "Service.cs");
        File.WriteAllText(
            filePath,
            """
            public sealed class Service
            {
                public string First() => "duplicate";
                public string Second() => "duplicate";
            }
            """);

        var toolkit = CreateToolkit();

        var missingResult = toolkit.EditFile("Service.cs", "non_existent_block", "replacement");
        Assert.Contains("ERROR [OLD_TEXT_NOT_FOUND]", missingResult);
        Assert.Contains("read_file", missingResult);

        var ambiguousResult = toolkit.EditFile("Service.cs", "\"duplicate\"", "\"unique\"");
        Assert.Contains("ERROR [AMBIGUOUS_MATCH]", ambiguousResult);
        Assert.Contains("2 times", ambiguousResult);
        Assert.Contains("lines 3, 4", ambiguousResult);

        Assert.Empty(toolkit.GetModifiedFiles());
    }

    [Theory]
    [InlineData("../outside/secret.txt")]
    [InlineData("../../etc/passwd")]
    [InlineData("/etc/passwd")]
    [InlineData("sub/../../outside/secret.txt")]
    public void AllTools_BlockPathTraversalAndAbsolutePaths(string maliciousPath)
    {
        File.WriteAllText(Path.Combine(_outsideRoot, "secret.txt"), "top-secret");
        var toolkit = CreateToolkit();

        Assert.Contains("ERROR [PATH_VIOLATION]", toolkit.ListFiles(maliciousPath));
        Assert.Contains("ERROR [PATH_VIOLATION]", toolkit.ReadFile(maliciousPath));
        Assert.Contains("ERROR [PATH_VIOLATION]", toolkit.WriteFile(maliciousPath, "pwned"));
        Assert.Contains("ERROR [PATH_VIOLATION]", toolkit.EditFile(maliciousPath, "top", "hacked"));
        Assert.Empty(toolkit.GetModifiedFiles());
    }

    [Theory]
    [InlineData(".git/config")]
    [InlineData(".git/HEAD")]
    [InlineData("bin/Debug/app.dll")]
    [InlineData("src/App/bin/output.txt")]
    [InlineData("obj/Debug/project.assets.json")]
    [InlineData("src/App/obj/temp.cs")]
    public void AllTools_BlockGitBinAndObjPaths(string blockedPath)
    {
        var fullBlockedPath = Path.Combine(_workspaceRoot, blockedPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullBlockedPath)!);
        File.WriteAllText(fullBlockedPath, "internal");

        var toolkit = CreateToolkit();

        Assert.Contains("ERROR [BLOCKED_PATH]", toolkit.ReadFile(blockedPath));
        Assert.Contains("ERROR [BLOCKED_PATH]", toolkit.WriteFile(blockedPath, "overwrite"));
        Assert.Contains("ERROR [BLOCKED_PATH]", toolkit.EditFile(blockedPath, "internal", "mutated"));

        var blockedDir = Path.GetDirectoryName(blockedPath)!.Replace('\\', '/');
        Assert.Contains("ERROR [BLOCKED_PATH]", toolkit.ListFiles(blockedDir));
        Assert.Empty(toolkit.GetModifiedFiles());
    }

    [Fact]
    public void WriteAndEdit_EnforceMaxWriteBytesLimit()
    {
        var toolkit = CreateToolkit(new NativeCodingAgentOptions(maxWriteBytes: 256));

        var oversizedContent = new string('A', 300);
        var writeResult = toolkit.WriteFile("large.txt", oversizedContent);
        Assert.Contains("ERROR [SIZE_LIMIT_EXCEEDED]", writeResult);
        Assert.False(File.Exists(Path.Combine(_workspaceRoot, "large.txt")));

        var okWrite = toolkit.WriteFile("small.txt", "hello");
        Assert.StartsWith("OK:", okWrite);

        var oversizedEdit = toolkit.EditFile("small.txt", "hello", new string('B', 300));
        Assert.Contains("ERROR [SIZE_LIMIT_EXCEEDED]", oversizedEdit);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(_workspaceRoot, "small.txt")));
    }

    [Fact]
    public void DeleteFile_DeletesValidWorkspaceFile_TracksModifiedFiles_AndBlocksForbiddenOrDirectoryTargets()
    {
        var obsoletePath = Path.Combine(_workspaceRoot, "src", "Obsolete.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(obsoletePath)!);
        File.WriteAllText(obsoletePath, "<Project />");

        var gitConfig = Path.Combine(_workspaceRoot, ".git", "config");
        Directory.CreateDirectory(Path.GetDirectoryName(gitConfig)!);
        File.WriteAllText(gitConfig, "[core]");

        var outsideFile = Path.Combine(_outsideRoot, "do-not-delete.txt");
        File.WriteAllText(outsideFile, "keep");

        var toolkit = CreateToolkit();

        // Valid deletion inside workspace
        var deleted = toolkit.DeleteFile("src/Obsolete.csproj");
        Assert.StartsWith("OK: Deleted 'src/Obsolete.csproj'", deleted);
        Assert.False(File.Exists(obsoletePath));
        Assert.Equal(["src/Obsolete.csproj"], toolkit.GetModifiedFiles());

        // Missing file
        Assert.Contains("ERROR [NOT_FOUND]", toolkit.DeleteFile("src/Obsolete.csproj"));

        // Directory blocked
        Assert.Contains("ERROR [IS_DIRECTORY]", toolkit.DeleteFile("src"));

        // Blocked internal directory (.git)
        Assert.Contains("ERROR [BLOCKED_PATH]", toolkit.DeleteFile(".git/config"));
        Assert.True(File.Exists(gitConfig));

        // Path traversal blocked
        Assert.Contains("ERROR [PATH_VIOLATION]", toolkit.DeleteFile("../outside/do-not-delete.txt"));
        Assert.True(File.Exists(outsideFile));

        // Symlink escape blocked (Unix)
        if (!OperatingSystem.IsWindows())
        {
            var escapeLink = Path.Combine(_workspaceRoot, "escape-link.txt");
            File.CreateSymbolicLink(escapeLink, outsideFile);
            Assert.Contains("ERROR [PATH_VIOLATION]", toolkit.DeleteFile("escape-link.txt"));
            Assert.True(File.Exists(outsideFile));
        }
    }

    private WorkspaceAciToolkit CreateToolkit(NativeCodingAgentOptions? options = null)
    {
        var guard = new SafePathGuard(_workspaceRoot);
        return new WorkspaceAciToolkit(guard, options);
    }
}
