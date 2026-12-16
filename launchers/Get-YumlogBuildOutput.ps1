# Resolves the output folder for the single Yumlog managed project.
# Launchers and toolbox.ps1 use this instead of guessing framework or runtime folders.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Project,
    [string]$Configuration = 'Release',
    [string]$RepoRoot = (Join-Path $PSScriptRoot '..'),
    [string]$DotnetPath = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$path = if ([IO.Path]::IsPathRooted($Project) -or $Project -match '\.fsproj$') {
    $Project
} elseif ($Project -in @('Yumlog', 'Yumlog.Native')) {
    Join-Path $RepoRoot 'apps\Yumlog.Native\Yumlog.Native.fsproj'
} else {
    throw "Unknown project '$Project'. Yumlog has one managed project: Yumlog.Native."
}
if (-not $path) { throw "Project file not found for '$Project' under $RepoRoot." }
if (-not [IO.Path]::IsPathRooted($path)) { $path = Join-Path $RepoRoot $path }
if (-not (Test-Path -LiteralPath $path)) { throw "Project file not found for '$Project' under $RepoRoot." }
Set-StrictMode -Version 3.0
$targetDir = & $DotnetPath msbuild $path -nologo "-getProperty:TargetDir" "-p:Configuration=$Configuration"
if ($LASTEXITCODE -ne 0 -or -not $targetDir) { throw "Could not resolve TargetDir for $path ($Configuration)." }
[IO.Path]::GetFullPath(($targetDir | Select-Object -Last 1).Trim()).TrimEnd('\')
