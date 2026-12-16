[CmdletBinding()]
param(
    [string]$PackagePath = (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot "..\dist\Yumlog.Native") -Filter "DarbotLabs.Yumlog.Native_*_x64.msix" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName),
    [string]$CertificatePath = (Join-Path $PSScriptRoot "..\dist\Yumlog.Native\DarbotLabs.Yumlog.Native.cer"),
    [string]$LogPath = (Join-Path $PSScriptRoot "..\dist\Yumlog.Native\install-elevated.log"),
    [switch]$Reinstall
)

$ErrorActionPreference = "Stop"
$launcherRoot = Split-Path -Parent $PSCommandPath
$elevatedScript = Join-Path $launcherRoot "Install-YumlogNativeMsixElevated.ps1"

if (-not (Test-Path -LiteralPath $elevatedScript)) {
    throw "Elevated installer not found: $elevatedScript"
}

$arguments = @(
    "-NoProfile",
    "-ExecutionPolicy", "Bypass",
    "-File", "`"$elevatedScript`"",
    "-PackagePath", "`"$PackagePath`"",
    "-CertificatePath", "`"$CertificatePath`"",
    "-LogPath", "`"$LogPath`""
)
if ($Reinstall) {
    $arguments += "-Reinstall"
}

$process = Start-Process -FilePath "powershell.exe" -ArgumentList $arguments -Verb RunAs -Wait -PassThru

[PSCustomObject]@{
    ExitCode = $process.ExitCode
    LogPath  = $LogPath
}

if (Test-Path -LiteralPath $LogPath) {
    Get-Content -LiteralPath $LogPath -Tail 120
}

if ($process.ExitCode -ne 0) {
    throw "Elevated MSIX installer failed with exit code $($process.ExitCode). See $LogPath."
}
