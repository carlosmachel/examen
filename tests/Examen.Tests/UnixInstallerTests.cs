using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Examen.Tests;

public sealed class UnixInstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"examen-installer-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Install_VerifiesChecksum_PreservesExitStatus_AndCleansOwnTemporaryDirectory(bool validChecksum)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var tools = Directory.CreateDirectory(Path.Combine(_root, "tools")).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(_root, "temp")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "installed")).FullName;
        var sentinel = Path.Combine(temp, "unrelated");
        await File.WriteAllTextAsync(sentinel, "preserve");
        var installedBinary = Path.Combine(destination, "examen");
        await File.WriteAllTextAsync(installedBinary, "existing binary");
        const string binary = "#!/usr/bin/env bash\nprintf 'fixture-version\\n'\n";
        var archive = Path.Combine(_root, "fixture.tar.gz");
        await CreateArchiveAsync(archive, binary);
        var hash = validChecksum
            ? Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(archive)))
            : new string('0', 64);
        var sums = Path.Combine(_root, "SHA256SUMS.txt");
        await File.WriteAllTextAsync(sums, $"{hash}  examen-v0.0.0-linux-x64.tar.gz\n");

        await WriteToolAsync(tools, "uname", """
            #!/usr/bin/env bash
            case "$1" in
              -s) printf 'Linux\n' ;;
              -m) printf 'x86_64\n' ;;
              *) exit 99 ;;
            esac
            """);
        await WriteToolAsync(tools, "mktemp", """
            #!/usr/bin/env bash
            [ "$#" -eq 1 ] && [ "$1" = "-d" ] || exit 99
            exec /usr/bin/mktemp -d "$FIXTURE_TEMP_ROOT/installer.XXXXXXXX"
            """);
        await WriteToolAsync(tools, "curl", """
            #!/usr/bin/env bash
            set -euo pipefail
            [ "$#" -eq 4 ] && [ "$1" = "-fsSL" ] && [ "$3" = "-o" ] || exit 99
            printf '%s\n' "${4%/*}" > "$FIXTURE_TEMP_RECORD"
            case "$2" in
              */examen-v0.0.0-linux-x64.tar.gz) cp "$FIXTURE_ARCHIVE" "$4" ;;
              */SHA256SUMS.txt) cp "$FIXTURE_SUMS" "$4" ;;
              *) exit 99 ;;
            esac
            """);

        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var startInfo = new ProcessStartInfo("bash")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(Path.Combine(repoRoot, "scripts", "install.sh"));
        startInfo.Environment["PATH"] = tools + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        startInfo.Environment["TMPDIR"] = temp + Path.DirectorySeparatorChar;
        startInfo.Environment["FIXTURE_TEMP_ROOT"] = temp;
        startInfo.Environment["EXAMEN_VERSION"] = "0.0.0";
        startInfo.Environment["EXAMEN_INSTALL_DIR"] = destination;
        startInfo.Environment["FIXTURE_ARCHIVE"] = archive;
        startInfo.Environment["FIXTURE_SUMS"] = sums;
        var record = Path.Combine(_root, "created-temp.txt");
        startInfo.Environment["FIXTURE_TEMP_RECORD"] = record;
        using var process = Process.Start(startInfo)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.True(File.Exists(record), $"Installer did not reach the offline download: {stderr}");
        var createdTemp = (await File.ReadAllTextAsync(record)).Trim();
        Assert.True(createdTemp.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.Ordinal),
            $"Expected a directory under '{temp}', got '{createdTemp}'. stderr: {stderr}");
        Assert.False(Directory.Exists(createdTemp), $"Installer left temporary directory '{createdTemp}': {stderr}");
        Assert.Equal([sentinel], Directory.GetFileSystemEntries(temp));
        Assert.Equal("preserve", await File.ReadAllTextAsync(sentinel));
        Assert.DoesNotContain("unbound variable", stderr);
        if (validChecksum)
        {
            Assert.True(process.ExitCode == 0, $"Exit {process.ExitCode}: {stderr}");
            Assert.Equal(binary, await File.ReadAllTextAsync(installedBinary));
            Assert.Contains("Installed examen fixture-version", stdout);
            Assert.True((File.GetUnixFileMode(installedBinary) & UnixFileMode.UserExecute) != 0);
        }
        else
        {
            Assert.Equal(1, process.ExitCode);
            Assert.Contains("SHA256 verification failed", stderr);
            Assert.Equal("existing binary", await File.ReadAllTextAsync(installedBinary));
        }
    }

    private static async Task CreateArchiveAsync(string archive, string binary)
    {
        await using var file = File.Create(archive);
        await using var gzip = new GZipStream(file, CompressionMode.Compress);
        await using var writer = new TarWriter(gzip);
        using var data = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(binary));
        await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "examen") { DataStream = data });
    }

    private static async Task WriteToolAsync(string tools, string name, string script)
    {
        var path = Path.Combine(tools, name);
        await File.WriteAllTextAsync(path, script + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
