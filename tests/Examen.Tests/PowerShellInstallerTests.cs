using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Examen.Tests;

public sealed class PowerShellInstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"examen-powershell-installer-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Install_WithValidChecksum_ExtractsAndReplacesExecutable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var fixture = await CreateFixtureAsync("valid");
        var result = await RunInstallerAsync(fixture);

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(fixture.ExtractionMarker));
        Assert.Equal(fixture.PayloadHash, await GetSha256Async(fixture.InstalledExecutable));
        Assert.Contains("Installed examen", result.StandardOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("mismatch")]
    public async Task Install_WithoutMatchingChecksum_FailsBeforeExtractionAndPreservesExecutable(string checksumMode)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var fixture = await CreateFixtureAsync(checksumMode);
        var result = await RunInstallerAsync(fixture);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("SHA256 verification failed", result.StandardError, StringComparison.Ordinal);
        Assert.False(File.Exists(fixture.ExtractionMarker));
        Assert.Equal("existing executable", await File.ReadAllTextAsync(fixture.InstalledExecutable));
    }

    private async Task<InstallerFixture> CreateFixtureAsync(string checksumMode)
    {
        Directory.CreateDirectory(_root);
        var archivePath = Path.Combine(_root, "fixture.zip");
        var sumsPath = Path.Combine(_root, "SHA256SUMS.txt");
        var installDir = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var installedExecutable = Path.Combine(installDir, "examen.exe");
        var extractionMarker = Path.Combine(_root, "extracted.txt");
        var payloadPath = await FindDotnetExecutableAsync();
        var payload = await File.ReadAllBytesAsync(payloadPath);

        using (var archive = await ZipFile.OpenAsync(archivePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("examen.exe");
            await using var entryStream = await entry.OpenAsync();
            await entryStream.WriteAsync(payload);
        }

        var archiveHash = await GetSha256Async(archivePath);
        var checksum = checksumMode switch
        {
            "valid" => archiveHash,
            "mismatch" => (archiveHash[0] == '0' ? '1' : '0') + archiveHash[1..],
            "missing" => string.Empty,
            _ => throw new ArgumentOutOfRangeException(nameof(checksumMode), checksumMode, "Unknown checksum fixture.")
        };
        var checksumEntry = string.IsNullOrEmpty(checksum)
            ? string.Empty
            : $"{checksum}  examen-v0.0.0-win-x64.zip{Environment.NewLine}";
        await File.WriteAllTextAsync(sumsPath, checksumEntry);
        await File.WriteAllTextAsync(installedExecutable, "existing executable");

        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var installerPath = Path.Combine(repoRoot, "scripts", "install.ps1");
        var harnessPath = Path.Combine(_root, "installer-harness.ps1");
        await File.WriteAllTextAsync(harnessPath, CreateHarness(installerPath));

        return new InstallerFixture(
            archivePath,
            sumsPath,
            installDir,
            installedExecutable,
            extractionMarker,
            harnessPath,
            Convert.ToHexStringLower(SHA256.HashData(payload)));
    }

    private static async Task<InstallerResult> RunInstallerAsync(InstallerFixture fixture)
    {
        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(fixture.HarnessPath);
        startInfo.Environment["EXAMEN_VERSION"] = "0.0.0";
        startInfo.Environment["EXAMEN_REPO"] = "offline/fixture";
        startInfo.Environment["EXAMEN_INSTALL_DIR"] = fixture.InstallDirectory;
        startInfo.Environment["FIXTURE_ARCHIVE"] = fixture.ArchivePath;
        startInfo.Environment["FIXTURE_SUMS"] = fixture.SumsPath;
        startInfo.Environment["FIXTURE_EXTRACT_MARKER"] = fixture.ExtractionMarker;

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start Windows PowerShell for the installer test.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new InstallerResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task<string> FindDotnetExecutableAsync()
    {
        var startInfo = new ProcessStartInfo("where.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("dotnet.exe");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not locate dotnet.exe for the Windows installer fixture.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        var executable = output
            .Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(File.Exists);
        return executable ?? throw new InvalidOperationException($"Could not locate dotnet.exe: {error}");
    }

    private static async Task<string> GetSha256Async(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path)));

    private static string CreateHarness(string installerPath) => $$"""
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.IO.Compression.FileSystem

        function Get-FileHash {
            throw 'Get-FileHash is unavailable in this installer test.'
        }

        function Invoke-WebRequest {
            param([string]$Uri, [string]$OutFile, [switch]$UseBasicParsing)
            if ($Uri.EndsWith('/SHA256SUMS.txt', [System.StringComparison]::Ordinal)) {
                Copy-Item -Path $env:FIXTURE_SUMS -Destination $OutFile
                return
            }
            if ($Uri.EndsWith('examen-v0.0.0-win-x64.zip', [System.StringComparison]::Ordinal)) {
                Copy-Item -Path $env:FIXTURE_ARCHIVE -Destination $OutFile
                return
            }
            throw "Unexpected network request in offline installer test: $Uri"
        }

        function Expand-Archive {
            param([string]$Path, [string]$DestinationPath, [switch]$Force)
            [System.IO.File]::WriteAllText($env:FIXTURE_EXTRACT_MARKER, 'called')
            [System.IO.Directory]::CreateDirectory($DestinationPath) | Out-Null
            [System.IO.Compression.ZipFile]::ExtractToDirectory($Path, $DestinationPath)
        }

        try {
            . '{{EscapePowerShellLiteral(installerPath)}}'
        } catch {
            [System.Console]::Error.WriteLine($_.ToString())
            exit 1
        }
        exit 0
        """;

    private static string EscapePowerShellLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private sealed record InstallerFixture(
        string ArchivePath,
        string SumsPath,
        string InstallDirectory,
        string InstalledExecutable,
        string ExtractionMarker,
        string HarnessPath,
        string PayloadHash);

    private sealed record InstallerResult(int ExitCode, string StandardOutput, string StandardError);
}
