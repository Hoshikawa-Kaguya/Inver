[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Inver\bin"),
    [switch]$SkipPath
)

$ErrorActionPreference = "Stop"

$targetExe = Join-Path $InstallDir "inver.exe"
if (Test-Path $targetExe) {
    Remove-Item -Path $targetExe -Force
    Write-Host "[Inver] Removed binary: $targetExe"
} else {
    Write-Host "[Inver] Binary not found at: $targetExe"
}

if (Test-Path $InstallDir) {
    $remaining = Get-ChildItem -Path $InstallDir -Force
    if ($remaining.Count -eq 0) {
        Remove-Item -Path $InstallDir -Force
    }
}

if (-not $SkipPath) {
    $normalizedTarget = $InstallDir.TrimEnd('\')
    $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
    if (-not [string]::IsNullOrWhiteSpace($userPath)) {
        $kept = @(
            $userPath.Split(';', [System.StringSplitOptions]::RemoveEmptyEntries) |
            Where-Object { $_.Trim().TrimEnd('\') -ine $normalizedTarget }
        )
        [Environment]::SetEnvironmentVariable("Path", ($kept -join ';'), "User")
        Write-Host "[Inver] Cleaned User PATH entry: $normalizedTarget"
    }
}

Write-Host "[Inver] Uninstall complete. Your Vault data and config.json were preserved."
Write-Host "[Inver] Tip: run 'inver rules eject' before uninstalling if you also want to remove AI Agent bindings."
