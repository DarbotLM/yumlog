[CmdletBinding()]
param(
    [string]$PackagePath,
    [string]$ExpectedVersion,
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'DarbotLabs\Yumlog'),
    [switch]$Force,
    [switch]$NoUserIntegration
)

$ErrorActionPreference = 'Stop'

function Get-ReleasePayloadDigest {
    param([Parameter(Mandatory)][string]$Path)

    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        $buffer = [Collections.Generic.List[byte]]::new()
        foreach ($file in @(Get-ChildItem -LiteralPath $Path -File -Recurse | Sort-Object FullName)) {
            $relative = [IO.Path]::GetRelativePath($Path, $file.FullName).Replace('\', '/')
            $bytes = [Text.Encoding]::UTF8.GetBytes("$relative`0$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant())`n")
            $buffer.AddRange($bytes)
        }
        [Convert]::ToHexString($sha256.ComputeHash($buffer.ToArray())).ToLowerInvariant()
    } finally {
        $sha256.Dispose()
    }
}

# Inside a checkout the expected version is the repo version; elsewhere the package manifest decides.
$repoVersion = & (Join-Path $PSScriptRoot 'Get-YumlogVersion.ps1')
if (-not $ExpectedVersion) { $ExpectedVersion = $repoVersion }
if (-not $PackagePath) {
    if (-not $repoVersion) { throw 'Pass -PackagePath when running outside a Yumlog checkout.' }
    $PackagePath = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..')).Path "dist\Yumlog-$repoVersion\package"
}
$manifestPath = Join-Path $PackagePath 'release-manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath)) {
    throw "Production package manifest was not found: $manifestPath"
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.schema -ne 'urn:yumlog:release:v1' -or $manifest.version -notmatch '^\d+\.\d+\.\d+$' -or ($ExpectedVersion -and $manifest.version -ne $ExpectedVersion)) {
    throw "Unsupported package version '$($manifest.version)'."
}

$PackagePath = (Resolve-Path -LiteralPath $PackagePath).Path.TrimEnd('\')
# Reject mismatched release bits before replacing an existing installation.
foreach ($component in @($manifest.components)) {
    if ($component.path -notmatch '^[A-Za-z0-9][A-Za-z0-9.]*\\[A-Za-z0-9][A-Za-z0-9.]*\.exe$') { throw "Invalid release component path: $($component.path)" }
    if ($component.sha256 -notmatch '^[0-9a-fA-F]{64}$' -or $component.payloadSha256 -notmatch '^[0-9a-fA-F]{64}$' -or
        $component.payloadFileCount -notmatch '^\d+$') {
        throw "Invalid release component manifest: $($component.path)"
    }
    $exe = Join-Path $PackagePath $component.path
    foreach ($path in @($exe, [IO.Path]::ChangeExtension($exe, '.dll'))) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or [Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion -ne "$($manifest.version).0") {
            throw "Release component is missing or has the wrong version: $path"
        }
    }
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ne $component.sha256) {
        throw "Apphost hash mismatch: $($component.path)"
    }
    $componentRoot = Split-Path -Parent $exe
    $files = @(Get-ChildItem -LiteralPath $componentRoot -File -Recurse)
    if ($files.Count -ne [long]$component.payloadFileCount -or
        (Get-ReleasePayloadDigest -Path $componentRoot) -ne $component.payloadSha256) {
        throw "Release payload mismatch: $($component.path)"
    }
}
if (@($manifest.components).Count -eq 0) { throw 'The package manifest has no release components.' }
foreach ($assembly in @($manifest.nativeAssemblies)) {
    if ($assembly.path -notmatch '^[A-Za-z0-9][A-Za-z0-9.]*\\[A-Za-z0-9][A-Za-z0-9.]*\.dll$' -or
        $assembly.sha256 -notmatch '^[0-9a-fA-F]{64}$') {
        throw "Invalid native assembly manifest: $($assembly.path)"
    }
    $path = Join-Path $PackagePath $assembly.path
    if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $assembly.sha256) {
        throw "Native assembly hash mismatch: $($assembly.path)"
    }
}
if (@($manifest.nativeAssemblies).Count -eq 0) { throw 'The package manifest has no native assemblies.' }

$Destination = [IO.Path]::GetFullPath($Destination).TrimEnd('\')
$versionRoot = Join-Path $Destination $manifest.version
if ($PackagePath -eq $versionRoot -or $PackagePath.StartsWith("$versionRoot\", [StringComparison]::OrdinalIgnoreCase) -or
    $versionRoot.StartsWith("$PackagePath\", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The package source and installed version directory must not overlap.'
}
# The package ships default settings (backend ffmpeg). Carry the user's native config over an
# upgrade or a -Force reinstall instead of resetting it; only a parseable config under this root is kept.
$userConfig = $null
$currentFile = Join-Path $Destination 'current.txt'
$previousRoot = if (Test-Path -LiteralPath $currentFile) { (Get-Content -LiteralPath $currentFile -Raw).Trim() } else { $null }
foreach ($candidateRoot in @($previousRoot, $versionRoot)) {
    if (-not $candidateRoot -or -not ([IO.Path]::GetFullPath($candidateRoot)).StartsWith("$Destination\", [StringComparison]::OrdinalIgnoreCase)) { continue }
    $candidateConfig = Join-Path $candidateRoot 'config\yumlog.native.json'
    if (-not (Test-Path -LiteralPath $candidateConfig -PathType Leaf)) { continue }
    try {
        Get-Content -LiteralPath $candidateConfig -Raw | ConvertFrom-Json | Out-Null
        $userConfig = [IO.File]::ReadAllBytes($candidateConfig)
        break
    } catch {
        Write-Warning "Ignoring unreadable native config $candidateConfig; the packaged default is installed."
    }
}
New-Item -ItemType Directory -Path $Destination -Force | Out-Null
if (Test-Path -LiteralPath $versionRoot) {
    if (-not $Force) {
        throw "Version $($manifest.version) is already installed at $versionRoot. Use -Force to replace it."
    }
    # Stop any running Yumlog processes rooted in the version being replaced so DLL locks do not fail reinstall.
    $locking = @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and $_.Path.StartsWith("$versionRoot\", [StringComparison]::OrdinalIgnoreCase) } catch { $false }
    })
    foreach ($proc in $locking) {
        Write-Host "Stopping running Yumlog process $($proc.ProcessName) (PID $($proc.Id)) before replacing $versionRoot..."
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    }
    if ($locking.Count -gt 0) { Start-Sleep -Milliseconds 750 }
    Remove-Item -LiteralPath $versionRoot -Recurse -Force
}

New-Item -ItemType Directory -Path $versionRoot -Force | Out-Null
Copy-Item -Path (Join-Path $PackagePath '*') -Destination $versionRoot -Recurse -Force
if ($null -ne $userConfig) {
    $installedConfig = Join-Path $versionRoot 'config\yumlog.native.json'
    New-Item -ItemType Directory -Path (Split-Path -Parent $installedConfig) -Force | Out-Null
    [IO.File]::WriteAllBytes($installedConfig, $userConfig)
}
# Packages up to 0.6.0 carry a CLI apphost without its dll in the Studio folder; it fails with
# "The application to execute does not exist". Drop that stub; the real CLI lives in Yumlog.Native.Cli.
$studioRoot = Join-Path $versionRoot 'Yumlog.Native'
if (-not (Test-Path -LiteralPath (Join-Path $studioRoot 'Yumlog.Native.Cli.dll'))) {
    foreach ($stubName in @('Yumlog.Native.Cli.exe', 'Yumlog.Native.Cli.deps.json', 'Yumlog.Native.Cli.runtimeconfig.json', 'Yumlog.Native.Cli.pdb')) {
        $stubPath = Join-Path $studioRoot $stubName
        if (Test-Path -LiteralPath $stubPath) { Remove-Item -LiteralPath $stubPath -Force }
    }
}
# `yumlog` on the user PATH forwards to the unified native executable (older packages used Yumlog.Native.Cli).
$shimPath = Join-Path $studioRoot 'yumlog.cmd'
if ((Test-Path -LiteralPath (Join-Path $studioRoot 'Yumlog.Native.exe')) -and -not (Test-Path -LiteralPath $shimPath)) {
    Set-Content -LiteralPath $shimPath -Value "@echo off`r`n`"%~dp0Yumlog.Native.exe`" %*`r`n" -Encoding ascii -NoNewline
}
Set-Content -LiteralPath (Join-Path $Destination 'current.txt') -Value $versionRoot -Encoding UTF8
# Upgrade in place: one installed version only. Remove other version folders
# and their user PATH entries once the new version is in place.
# Only a DarbotLabs\Yumlog install root is cleaned, and only folders that hold a Yumlog release manifest.
$managedRoot = $Destination.EndsWith('\DarbotLabs\Yumlog', [StringComparison]::OrdinalIgnoreCase)
$retired = @(if ($managedRoot) {
    Get-ChildItem -LiteralPath $Destination -Directory | Where-Object {
        $oldManifest = Join-Path $_.FullName 'release-manifest.json'
        $_.Name -match '^\d+\.\d+\.\d+$' -and $_.Name -ne $manifest.version -and (Test-Path -LiteralPath $oldManifest) -and
            ((Get-Content -LiteralPath $oldManifest -Raw | ConvertFrom-Json).schema -eq 'urn:yumlog:release:v1')
    }
})
foreach ($old in $retired) {
    Remove-Item -LiteralPath $old.FullName -Recurse -Force
}

$cliRoot = $studioRoot
$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$retiredCliRoots = @(
    Join-Path $versionRoot 'Yumlog.Native.Cli'
    $retired | ForEach-Object { Join-Path $_.FullName 'Yumlog.Native.Cli'; Join-Path $_.FullName 'Yumlog.Native' }
)
$pathEntries = @($userPath -split ';' | Where-Object { $_ -and $retiredCliRoots -notcontains $_ })
if (-not $NoUserIntegration -and $retiredCliRoots.Count -gt 0 -and $pathEntries -contains $cliRoot) {
    [Environment]::SetEnvironmentVariable('Path', ($pathEntries -join ';'), 'User')
}
if (-not $NoUserIntegration -and $pathEntries -notcontains $cliRoot) {
    [Environment]::SetEnvironmentVariable('Path', (($pathEntries + $cliRoot) -join ';'), 'User')
}

$shortcutDirectory = $null
if (-not $NoUserIntegration) {
    $shell = New-Object -ComObject WScript.Shell
    $shortcutDirectory = Join-Path ([Environment]::GetFolderPath('StartMenu')) 'Programs\DarbotLabs Yumlog'
    New-Item -ItemType Directory -Path $shortcutDirectory -Force | Out-Null
    $shortcutTargets = @{
        'Yumlog Native' = 'Yumlog.Native\Yumlog.Native.exe'
        'Paperboy' = 'Yumlog.Native\Yumlog.Native.exe'
        'Yumlog Widget Studio' = 'Yumlog.Native\Yumlog.Native.exe'
    }
    $legacyShortcutTargets = @{
        'Paperboy' = 'Paperboy\Paperboy.exe'
        'Yumlog Widget Studio' = 'Yumlog.WidgetStudio\Yumlog.WidgetStudio.exe'
    }
    # A name alone does not establish ownership; remove only links to our versioned payload.
    foreach ($file in Get-ChildItem -LiteralPath $shortcutDirectory -Filter '*.lnk' -File) {
        if ($file.Name -match '^(Yumlog Native|Yumlog Widget Studio|Paperboy) (\d+\.\d+\.\d+)\.lnk$') {
            $ownedTarget = Join-Path (Join-Path $Destination $Matches[2]) $shortcutTargets[$Matches[1]]
            if ($shell.CreateShortcut($file.FullName).TargetPath -eq $ownedTarget) {
                Remove-Item -LiteralPath $file.FullName -Force
            }
        }
    }

    foreach ($shortcut in @(
        @{ Name = 'Yumlog Native'; RelativeTarget = $shortcutTargets['Yumlog Native']; Arguments = '' }
        @{ Name = 'Paperboy'; RelativeTarget = $shortcutTargets['Paperboy']; Arguments = 'paperboy' }
        @{ Name = 'Yumlog Widget Studio'; RelativeTarget = $shortcutTargets['Yumlog Widget Studio']; Arguments = 'widget --help' }
    )) {
        $linkPath = Join-Path $shortcutDirectory "$($shortcut.Name) (Portable).lnk"
        $link = $shell.CreateShortcut($linkPath)
        if (Test-Path -LiteralPath $linkPath) {
            $ownedRelativeTargets = @($shortcut.RelativeTarget)
            if ($legacyShortcutTargets.ContainsKey($shortcut.Name)) {
                $ownedRelativeTargets += $legacyShortcutTargets[$shortcut.Name]
            }
            $owned = $false
            foreach ($relativeTarget in $ownedRelativeTargets) {
                $ownedPattern = '^' + [regex]::Escape("$Destination\") + '\d+\.\d+\.\d+\\' + [regex]::Escape($relativeTarget) + '$'
                if ($link.TargetPath -match $ownedPattern) {
                    $owned = $true
                    break
                }
            }
            if (-not $owned) {
                Write-Warning "Leaving an unrelated shortcut unchanged: $linkPath"
                continue
            }
        }
        $link.TargetPath = Join-Path $versionRoot $shortcut.RelativeTarget
        $link.Arguments = $shortcut.Arguments
        $link.WorkingDirectory = Split-Path -Parent $link.TargetPath
        $link.IconLocation = "$($link.TargetPath),0"
        $link.Description = "DarbotLabs $($shortcut.Name) $($manifest.version) (Portable)"
        $link.Save()
    }
}

[pscustomobject]@{
    Version = $manifest.version
    InstallRoot = $versionRoot
    StartMenu = $shortcutDirectory
    CliAddedToUserPath = -not $NoUserIntegration
}
