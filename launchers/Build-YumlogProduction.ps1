[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$OutputRoot,
    [string]$DotnetPath = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
# The version comes from Yumlog.Native.fsproj (bumped by toolbox.ps1), never from this script.
$version = & (Join-Path $PSScriptRoot 'Get-YumlogVersion.ps1') -RepoRoot $repoRoot
if (-not $OutputRoot) { $OutputRoot = Join-Path $repoRoot "dist\Yumlog-$version" }
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$stage = Join-Path $OutputRoot 'staging'
$packageRoot = Join-Path $OutputRoot 'package'

if (([IO.Path]::GetFullPath($OutputRoot)) -eq [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($OutputRoot))) {
    throw 'OutputRoot cannot be a filesystem root.'
}

Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $stage -Force | Out-Null

function Publish-Component {
    param(
        [Parameter(Mandatory)][string]$Project,
        [Parameter(Mandatory)][string]$Name,
        [string]$TargetRuntime = 'win-x64'
    )

    $output = Join-Path $stage $Name
    & $DotnetPath publish $Project -c $Configuration -r $TargetRuntime --self-contained true --nologo -o $output
    if ($LASTEXITCODE -ne 0) {
        throw "$Name publish failed with exit code $LASTEXITCODE."
    }
}

function Get-PayloadDigest {
    param([Parameter(Mandatory)][string]$Path)

    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        $files = Get-ChildItem -LiteralPath $Path -File -Recurse | Sort-Object FullName
        $buffer = [Collections.Generic.List[byte]]::new()
        foreach ($file in $files) {
            $relative = [IO.Path]::GetRelativePath($Path, $file.FullName).Replace('\', '/')
            $bytes = [Text.Encoding]::UTF8.GetBytes("$relative`0$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant())`n")
            $buffer.AddRange($bytes)
        }
        [Convert]::ToHexString($sha256.ComputeHash($buffer.ToArray())).ToLowerInvariant()
    } finally {
        $sha256.Dispose()
    }
}

Publish-Component -Project (Join-Path $repoRoot 'apps\Yumlog.Native\Yumlog.Native.fsproj') -Name 'Yumlog.Native'
foreach ($artifact in @('Yumlog.Native.dll', 'Yumlog.Native.exe')) {
    $path = Join-Path $stage "Yumlog.Native\$artifact"
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Yumlog.Native publish did not generate the required $artifact."
    }
}
# `yumlog` on the user PATH (the installer adds the Yumlog.Native folder) forwards to the unified CLI/Studio host.
Set-Content -LiteralPath (Join-Path $stage 'Yumlog.Native\yumlog.cmd') -Value "@echo off`r`nif `"%~1`"==`"`" (`r`n  `"%~dp0Yumlog.Native.exe`" --help`r`n  exit /b`r`n)`r`n`"%~dp0Yumlog.Native.exe`" %*`r`n" -Encoding ascii -NoNewline

$toolsRoot = Join-Path $repoRoot '.tools\ffmpeg'
$ffmpegRelease = & (Join-Path $PSScriptRoot 'Get-YumlogFfmpeg.ps1') -Destination $toolsRoot
foreach ($file in $ffmpegRelease.files.PSObject.Properties) {
    $target = Join-Path (Join-Path $stage 'Yumlog.Native\.tools\ffmpeg') $file.Name
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
    Copy-Item -LiteralPath (Join-Path $toolsRoot $file.Name) -Destination $target -Force
}

Copy-Item -LiteralPath (Join-Path $repoRoot 'config') -Destination (Join-Path $stage 'config') -Recurse -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'README.md') -Destination $stage -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE.txt') -Destination $stage -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'NOTICE.md') -Destination $stage -Force

$exes = @(
    'Yumlog.Native\Yumlog.Native.exe'
)

$nativeExe = Join-Path $stage $exes[0]
$yumlogShim = Join-Path $stage 'Yumlog.Native\yumlog.cmd'
$shimHelp = & $yumlogShim 2>&1
if ($LASTEXITCODE -ne 0 -or ($shimHelp -join [Environment]::NewLine) -notmatch 'Usage:') {
    throw 'The published yumlog shim does not return CLI help for an empty invocation.'
}
foreach ($arguments in @(
    @('--version'),
    @('selftest'),
    @('widget', 'self-test'),
    @('image', 'selftest')
)) {
    & $nativeExe @arguments | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Published Yumlog mode failed: $($arguments -join ' ')"
    }
}

$manifest = [ordered]@{
    schema = 'urn:yumlog:release:v1'
    version = $version
    configuration = $Configuration
    createdUtc = [DateTimeOffset]::UtcNow.ToString('o')
    runtime = 'win-x64-self-contained'
    ffmpeg = $ffmpegRelease
    components = $exes | ForEach-Object {
        $path = Join-Path $stage $_
        if (-not (Test-Path -LiteralPath $path)) {
            throw "Published executable is missing: $path"
        }
        $componentRoot = Split-Path -Parent $path
        [ordered]@{
            path = $_
            bytes = (Get-Item -LiteralPath $path).Length
            sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
            payloadFileCount = @(Get-ChildItem -LiteralPath $componentRoot -File -Recurse).Count
            payloadSha256 = Get-PayloadDigest -Path $componentRoot
        }
    }
    nativeAssemblies = @(
        'Yumlog.Native\Yumlog.Native.dll'
    ) | ForEach-Object {
        $path = Join-Path $stage $_
        [ordered]@{
            path = $_
            bytes = (Get-Item -LiteralPath $path).Length
            sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
}

$manifestPath = Join-Path $stage 'release-manifest.json'
$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

Remove-Item -LiteralPath $packageRoot -Recurse -Force -ErrorAction SilentlyContinue
Move-Item -LiteralPath $stage -Destination $packageRoot

$archivePath = Join-Path $OutputRoot "Yumlog-$version-win-x64.zip"
Remove-Item -LiteralPath $archivePath -Force -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $packageRoot '*') -DestinationPath $archivePath -CompressionLevel Optimal

[pscustomobject]@{
    Version = $version
    Package = $packageRoot
    Archive = $archivePath
    Bytes = (Get-Item -LiteralPath $archivePath).Length
}
