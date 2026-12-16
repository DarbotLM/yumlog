[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'DarbotLabs\Yumlog'),
    [switch]$SkipBuild,
    [switch]$Force,
    [switch]$NoUserIntegration
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$version = & (Join-Path $repoRoot 'launchers\Get-YumlogVersion.ps1') -RepoRoot $repoRoot
$packageRoot = Join-Path $repoRoot "dist\Yumlog-$version\package"

if (-not $SkipBuild) {
    & (Join-Path $repoRoot 'launchers\Build-YumlogProduction.ps1') `
        -Configuration $Configuration
}

& (Join-Path $repoRoot 'launchers\Install-YumlogProduction.ps1') `
    -PackagePath $packageRoot `
    -ExpectedVersion $version `
    -Destination $Destination `
    -Force:$Force `
    -NoUserIntegration:$NoUserIntegration
