$ErrorActionPreference = 'Stop'

$Repo = if ($env:EXAMEN_REPO) { $env:EXAMEN_REPO } else { 'carlosmachel/examen' }
$InstallDir = if ($env:EXAMEN_INSTALL_DIR) { $env:EXAMEN_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'examen\bin' }
$Version = $env:EXAMEN_VERSION

function Resolve-ReleaseTag {
    param([string]$RequestedVersion, [string]$Repository)

    if (-not [string]::IsNullOrWhiteSpace($RequestedVersion)) {
        if ($RequestedVersion.StartsWith('v', [System.StringComparison]::OrdinalIgnoreCase)) {
            return $RequestedVersion
        }
        return "v$RequestedVersion"
    }

    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/releases/latest" -Headers @{ 'User-Agent' = 'examen-installer' }
    if (-not $release.tag_name) {
        throw "Could not resolve latest release tag for '$Repository'. Set `$env:EXAMEN_VERSION explicitly."
    }
    return [string]$release.tag_name
}

function Get-Sha256Hash {
    param([string]$Path)

    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($Path)
        try {
            return [System.BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '').ToLowerInvariant()
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $sha256.Dispose()
    }
}

if (-not [System.Environment]::Is64BitOperatingSystem) {
    throw 'Unsupported Windows architecture: win-x64 is required.'
}

$tag = Resolve-ReleaseTag -RequestedVersion $Version -Repository $Repo
$archiveName = "examen-$tag-win-x64.zip"
$baseUrl = "https://github.com/$Repo/releases/download/$tag"

$tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ("examen-install-" + [System.Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmpDir | Out-Null

try {
    $archivePath = Join-Path $tmpDir $archiveName
    $sumsPath = Join-Path $tmpDir 'SHA256SUMS.txt'

    Write-Host "Downloading $archiveName ($tag)..."
    Invoke-WebRequest -Uri "$baseUrl/$archiveName" -OutFile $archivePath -UseBasicParsing
    Invoke-WebRequest -Uri "$baseUrl/SHA256SUMS.txt" -OutFile $sumsPath -UseBasicParsing

    $expectedHash = $null
    foreach ($line in Get-Content -Path $sumsPath) {
        if ($line -match '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$') {
            if ($Matches[2] -eq $archiveName) {
                $expectedHash = $Matches[1].ToLowerInvariant()
                break
            }
        }
    }

    if (-not $expectedHash) {
        throw "SHA256 verification failed: no checksum entry for '$archiveName' in SHA256SUMS.txt."
    }

    $actualHash = Get-Sha256Hash -Path $archivePath
    if ($actualHash -ne $expectedHash) {
        throw "SHA256 verification failed for '$archiveName': expected $expectedHash, got $actualHash."
    }

    $extractDir = Join-Path $tmpDir 'extract'
    Expand-Archive -Path $archivePath -DestinationPath $extractDir -Force

    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    $targetExe = Join-Path $InstallDir 'examen.exe'
    Copy-Item -Path (Join-Path $extractDir 'examen.exe') -Destination $targetExe -Force

    $installedVersion = & $targetExe --version
    Write-Host "Installed examen $installedVersion to $targetExe"

    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $pathEntries = if ($userPath) { $userPath -split ';' } else { @() }
    if (-not ($pathEntries | Where-Object { $_.TrimEnd('\') -ieq $InstallDir.TrimEnd('\') })) {
        Write-Host "Add $InstallDir to your user PATH:"
        Write-Host "  [Environment]::SetEnvironmentVariable('Path', `"`$env:Path;$InstallDir`", 'User')"
    }
}
finally {
    Remove-Item -Recurse -Force $tmpDir -ErrorAction SilentlyContinue
}
