#requires -Version 7.2
[CmdletBinding()]
param(
    [ValidateSet('Studio', 'Apim', 'Npu')]
    [string]$Mode = 'Studio',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$Build,
    [switch]$NoNewWindow
)

$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$project = Join-Path $repoRoot 'apps\Yumlog.Native\Yumlog.Native.fsproj'
if ($Mode -eq 'Npu') {
    & (Join-Path $repoRoot 'launchers\Build-YumlogNpuEmulator.ps1') -Action Dev
    return
}

if ($Build) {
    & dotnet build $project -c $Configuration --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "Yumlog.Native build failed with exit code $LASTEXITCODE." }
}

if ($Mode -eq 'Apim') {
    & (Join-Path $repoRoot 'launchers\Start-YumlogAPIMService.ps1')
    return
}

$output = & (Join-Path $repoRoot 'launchers\Get-YumlogBuildOutput.ps1') -Project $project -Configuration $Configuration
$exe = Join-Path $output 'Yumlog.Native.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    throw "Yumlog.Native.exe was not found at $exe. Run .\studio.ps1 -Build."
}

$start = @{
    FilePath = $exe
    ArgumentList = '--studio'
    WorkingDirectory = $output
    PassThru = $true
}
if ($NoNewWindow) { $start.NoNewWindow = $true }

$process = Start-Process @start
[pscustomobject]@{
    Mode = $Mode
    ProcessId = $process.Id
    Executable = $exe
    TargetFramework = 'net11.0-windows10.0.26100.0'
}
