[CmdletBinding()]
param(
    [string]$FromLocal = "",
    [string]$ReleaseBaseUrl = "",
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Inver\bin"),
    [switch]$SkipPath
)

$ErrorActionPreference = "Stop"

function Resolve-SourceBinary {
    param([string]$LocalDir, [string]$BaseUrl, [string]$TempTarget)

    if (-not [string]::IsNullOrWhiteSpace($LocalDir)) {
        $resolvedDir = (Resolve-Path $LocalDir).Path
        $candidate = if (Test-Path $resolvedDir -PathType Leaf) {
            $resolvedDir
        } else {
            Join-Path $resolvedDir "inver.exe"
        }

        if (-not (Test-Path $candidate -PathType Leaf)) {
            throw "Local binary not found at: $candidate"
        }

        return $candidate
    }

    if ([string]::IsNullOrWhiteSpace($BaseUrl)) {
        throw "Provide either -FromLocal <publish-dir> or -ReleaseBaseUrl <url>."
    }

    $trimmedBase = $BaseUrl.TrimEnd('/')
    $arch = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64) {
        "win-arm64"
    } else {
        "win-x64"
    }

    $downloadUrl = "$trimmedBase/inver-$arch.exe"
    Write-Host "[Inver] Downloading $downloadUrl ..."
    Invoke-WebRequest -Uri $downloadUrl -OutFile $TempTarget -UseBasicParsing
    return $TempTarget
}

function Ensure-UserPathEntry {
    param([string]$Directory)

    $normalizedTarget = $Directory.TrimEnd('\')
    $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
    $entries = @()
    if (-not [string]::IsNullOrWhiteSpace($userPath)) {
        $entries = $userPath.Split(';', [System.StringSplitOptions]::RemoveEmptyEntries)
    }

    $alreadyPresent = $false
    foreach ($entry in $entries) {
        if ($entry.Trim().TrimEnd('\') -ieq $normalizedTarget) {
            $alreadyPresent = $true
            break
        }
    }

    if (-not $alreadyPresent) {
        $updatedEntries = @($entries + $normalizedTarget)
        [Environment]::SetEnvironmentVariable("Path", ($updatedEntries -join ';'), "User")
        Write-Host "[Inver] Added to User PATH: $normalizedTarget"
    }

    $sessionEntries = $env:Path.Split(';', [System.StringSplitOptions]::RemoveEmptyEntries)
    $inSession = $false
    foreach ($entry in $sessionEntries) {
        if ($entry.Trim().TrimEnd('\') -ieq $normalizedTarget) {
            $inSession = $true
            break
        }
    }

    if (-not $inSession) {
        $env:Path = "$normalizedTarget;$env:Path"
    }
}

$tempDownload = Join-Path ([System.IO.Path]::GetTempPath()) ("inver-download-" + [Guid]::NewGuid().ToString("N") + ".exe")

try {
    $sourceBinary = Resolve-SourceBinary -LocalDir $FromLocal -BaseUrl $ReleaseBaseUrl -TempTarget $tempDownload

    if (-not (Test-Path $InstallDir)) {
        New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    }

    $targetExe = Join-Path $InstallDir "inver.exe"
    Copy-Item -Path $sourceBinary -Destination $targetExe -Force

    if (-not $SkipPath) {
        Ensure-UserPathEntry -Directory $InstallDir
    }

    $versionOutput = & $targetExe --version
    Write-Host "[Inver] Installed successfully: $targetExe ($versionOutput)"
    Write-Host "[Inver] Next steps: run 'inver setup' and 'inver doctor'."
}
finally {
    if (Test-Path $tempDownload) {
        Remove-Item -Path $tempDownload -Force -ErrorAction SilentlyContinue
    }
}
