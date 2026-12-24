[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$FromLocal = "",
    [string]$ReleaseBaseUrl = "",
    [string]$InstallDir = "",
    [switch]$SkipPath,
    [switch]$Setup,
    [switch]$SkipSetup
)

$ErrorActionPreference = "Stop"

$DefaultRepoBaseUrl = "https://github.com/Hoshikawa-Kaguya/Inver"

function Test-EnvTruthy {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) {
        return $false
    }

    return $Value.Trim().ToLowerInvariant() -in @("1", "true", "yes", "on")
}

function Normalize-ReleaseTag {
    param([string]$RawVersion)
    $trimmed = $RawVersion.Trim()
    if ([string]::IsNullOrWhiteSpace($trimmed) -or $trimmed -ieq "latest") {
        return ""
    }

    if ($trimmed.StartsWith("v", [System.StringComparison]::OrdinalIgnoreCase)) {
        return "v" + $trimmed.Substring(1)
    }

    return "v" + $trimmed
}

function Resolve-EffectiveReleaseBaseUrl {
    param([string]$ExplicitBaseUrl, [string]$RawVersion)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitBaseUrl)) {
        return $ExplicitBaseUrl.TrimEnd('/')
    }

    $tag = Normalize-ReleaseTag -RawVersion $RawVersion
    if ([string]::IsNullOrWhiteSpace($tag)) {
        return "$DefaultRepoBaseUrl/releases/latest/download"
    }

    return "$DefaultRepoBaseUrl/releases/download/$tag"
}

function Resolve-ExpectedSha256 {
    param([string]$ManifestContent, [string]$AssetName)

    foreach ($rawLine in ($ManifestContent -split "`r?`n")) {
        $line = $rawLine.Trim()
        if ([string]::IsNullOrWhiteSpace($line) -or $line.StartsWith("#")) {
            continue
        }

        if ($line -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
            $hash = $Matches[1].ToLowerInvariant()
            $entryName = [System.IO.Path]::GetFileName($Matches[2].Trim().Replace('\', '/'))
            if ($entryName -ieq $AssetName) {
                return $hash
            }
        }
    }

    return $null
}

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

    $arch = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64) {
        "win-arm64"
    } else {
        "win-x64"
    }

    $assetName = "inver-$arch.exe"
    $trimmedBase = $BaseUrl.TrimEnd('/')
    $checksumUrl = "$trimmedBase/SHA256SUMS.txt"
    $downloadUrl = "$trimmedBase/$assetName"

    Write-Host "[Inver] Fetching checksum manifest: $checksumUrl"
    $checksumResponse = Invoke-WebRequest -Uri $checksumUrl -UseBasicParsing
    # GitHub Releases 对 SHA256SUMS.txt 返回 application/octet-stream，PowerShell 会将 Content 解析为 byte[]。
    $manifestContent = if ($checksumResponse.Content -is [byte[]]) {
        [System.Text.Encoding]::UTF8.GetString($checksumResponse.Content)
    } else {
        [string]$checksumResponse.Content
    }
    $expectedHash = Resolve-ExpectedSha256 -ManifestContent $manifestContent -AssetName $assetName
    if ([string]::IsNullOrWhiteSpace($expectedHash)) {
        throw "SHA256SUMS.txt does not contain an entry for '$assetName'. Installation aborted."
    }

    Write-Host "[Inver] Downloading $downloadUrl ..."
    Invoke-WebRequest -Uri $downloadUrl -OutFile $TempTarget -UseBasicParsing

    $actualHash = (Get-FileHash -Path $TempTarget -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedHash) {
        throw "SHA-256 verification failed for $assetName (expected: $expectedHash, actual: $actualHash). Installation aborted."
    }

    Write-Host "[Inver] SHA-256 verified: $actualHash"
    return $TempTarget
}

function Install-BinarySafely {
    param([string]$SourceFile, [string]$TargetExe)

    $backupExe = $null
    if (Test-Path $TargetExe -PathType Leaf) {
        $timestamp = [DateTimeOffset]::UtcNow.ToString("yyyyMMddHHmmss")
        $backupExe = "$TargetExe.old.$timestamp"
        # Windows 正在运行的可执行文件（如后台 inver mcp）不可直接覆盖，但支持同目录重命名。
        Move-Item -Path $TargetExe -Destination $backupExe -Force
    }

    try {
        Copy-Item -Path $SourceFile -Destination $TargetExe -Force
    }
    catch {
        if ($backupExe -and (Test-Path $backupExe) -and -not (Test-Path $TargetExe)) {
            Move-Item -Path $backupExe -Destination $TargetExe -Force -ErrorAction SilentlyContinue
        }
        throw
    }

    if ($backupExe -and (Test-Path $backupExe)) {
        Remove-Item -Path $backupExe -Force -ErrorAction SilentlyContinue
    }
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

function Resolve-ConfigPath {
    if (-not [string]::IsNullOrWhiteSpace($env:INVER_CONFIG_PATH)) {
        return $env:INVER_CONFIG_PATH
    }

    return (Join-Path $env:APPDATA "inver\config.json")
}

function Test-InteractiveConsole {
    if (Test-EnvTruthy -Value $env:CI) {
        return $false
    }

    if (-not [Environment]::UserInteractive) {
        return $false
    }

    try {
        return (-not [Console]::IsInputRedirected) -and (-not [Console]::IsOutputRedirected)
    }
    catch {
        return $false
    }
}

function Invoke-FirstTimeSetupGuide {
    param([string]$TargetExe, [bool]$ForceSetup, [bool]$Skip)

    $configPath = Resolve-ConfigPath
    if (Test-Path $configPath -PathType Leaf) {
        Write-Host "[Inver] Existing configuration preserved: $configPath"
        Write-Host "[Inver] Run 'inver' to launch TUI or 'inver doctor' to verify environment."
        return
    }

    if ($Skip -or -not (Test-InteractiveConsole)) {
        Write-Host "[Inver] Next steps: run 'inver setup', 'inver rules inject --agent all', and 'inver doctor'."
        return
    }

    $runSetup = $ForceSetup
    if (-not $runSetup) {
        $answer = Read-Host "[Inver] No config.json found. Run interactive initialization now (inver setup)? [Y/n]"
        $runSetup = [string]::IsNullOrWhiteSpace($answer) -or $answer.Trim().ToLowerInvariant() -in @("y", "yes")
    }

    if (-not $runSetup) {
        Write-Host "[Inver] Skipped initialization. Run 'inver setup' whenever you are ready."
        return
    }

    & $TargetExe setup
    if ($LASTEXITCODE -ne 0) {
        throw "inver setup exited with code $LASTEXITCODE"
    }

    $injectAnswer = Read-Host "[Inver] Bind global AI Agent rules & MCP now (inver rules inject --agent all)? [Y/n]"
    if ([string]::IsNullOrWhiteSpace($injectAnswer) -or $injectAnswer.Trim().ToLowerInvariant() -in @("y", "yes")) {
        & $TargetExe rules inject --agent all
    }

    & $TargetExe doctor
}

if ([string]::IsNullOrWhiteSpace($Version) -and -not [string]::IsNullOrWhiteSpace($env:INVER_VERSION)) {
    $Version = $env:INVER_VERSION
}

if ([string]::IsNullOrWhiteSpace($ReleaseBaseUrl) -and -not [string]::IsNullOrWhiteSpace($env:INVER_RELEASE_BASE_URL)) {
    $ReleaseBaseUrl = $env:INVER_RELEASE_BASE_URL
}

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = if (-not [string]::IsNullOrWhiteSpace($env:INVER_INSTALL_DIR)) {
        $env:INVER_INSTALL_DIR
    } else {
        Join-Path $env:LOCALAPPDATA "Inver\bin"
    }
}

$effectiveSkipPath = $SkipPath.IsPresent -or (Test-EnvTruthy -Value $env:INVER_SKIP_PATH)
$effectiveSetup = $Setup.IsPresent -or (Test-EnvTruthy -Value $env:INVER_SETUP)
$effectiveSkipSetup = $SkipSetup.IsPresent -or (Test-EnvTruthy -Value $env:INVER_SKIP_SETUP)

$tempDownload = Join-Path ([System.IO.Path]::GetTempPath()) ("inver-download-" + [Guid]::NewGuid().ToString("N") + ".exe")

try {
    $effectiveReleaseBase = Resolve-EffectiveReleaseBaseUrl -ExplicitBaseUrl $ReleaseBaseUrl -RawVersion $Version
    $sourceBinary = Resolve-SourceBinary -LocalDir $FromLocal -BaseUrl $effectiveReleaseBase -TempTarget $tempDownload

    if (-not (Test-Path $InstallDir)) {
        New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    }

    $targetExe = Join-Path $InstallDir "inver.exe"
    Install-BinarySafely -SourceFile $sourceBinary -TargetExe $targetExe

    if (-not $effectiveSkipPath) {
        Ensure-UserPathEntry -Directory $InstallDir
    }

    $versionOutput = & $targetExe --version
    Write-Host "[Inver] Installed successfully: $targetExe ($versionOutput)"

    Invoke-FirstTimeSetupGuide -TargetExe $targetExe -ForceSetup $effectiveSetup -Skip $effectiveSkipSetup
}
finally {
    if (Test-Path $tempDownload) {
        Remove-Item -Path $tempDownload -Force -ErrorAction SilentlyContinue
    }
}
