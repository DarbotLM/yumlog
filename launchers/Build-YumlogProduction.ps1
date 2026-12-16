[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$OutputRoot,
    [string]$DotnetPath = 'dotnet',
    [switch]$AgentPluginOnly
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

# The desktop workflow package is source-only. This branch never builds, installs,
# launches, captures a screen, provisions models, or bundles a local service.
if ($AgentPluginOnly) {
    $pluginRoot = Join-Path $repoRoot 'plugins/yumlog'
    $manifestPath = Join-Path $pluginRoot 'plugin.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
    if ($manifest['$schema'] -ne 'https://agent-plugins.org/schemas/1.0.0/plugin.schema.json' -or $manifest.name -ne 'yumlog') {
        throw 'Expected the portable Yumlog Agent Plugins 1.0 manifest.'
    }
    if ($manifest.version -notmatch '^\d+\.\d+\.\d+$') { throw 'Plugin version must be major.minor.patch.' }
    $openai = $manifest.extensions['com.openai']
    if ($openai.requires_local_executor -ne $true) { throw 'The native Yumlog plugin must require local execution.' }
    foreach ($forbidden in @('apps', 'hooks', 'mcpServers')) {
        if ($manifest.ContainsKey($forbidden) -or $openai.ContainsKey($forbidden)) {
            throw "The native CLI plugin must not declare $forbidden."
        }
    }
    $listing = $openai.interface
    foreach ($field in @{ displayName = 30; shortDescription = 30; longDescription = 4000; developerName = 80 }.GetEnumerator()) {
        $value = $listing[$field.Key]
        if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value) -or $value.Length -gt $field.Value) {
            throw "Invalid public listing field $($field.Key)."
        }
        if ($field.Key -ne 'longDescription' -and $value -match '[\r\n]') { throw "$($field.Key) must be single-line." }
    }
    if ($listing.category -ne 'Productivity') { throw 'The Yumlog category must be Productivity.' }
    if (@($listing.defaultPrompt).Count -gt 3) { throw 'At most three starter prompts are supported.' }
    foreach ($prompt in @($listing.defaultPrompt)) {
        if ([string]::IsNullOrWhiteSpace($prompt) -or $prompt.Length -gt 128 -or $prompt -match '@') {
            throw 'Invalid starter prompt.'
        }
    }
    $files = @(Get-ChildItem -LiteralPath $pluginRoot -Force -Recurse -File)
    [string[]]$relativePaths = @($files | ForEach-Object { [IO.Path]::GetRelativePath($pluginRoot, $_.FullName).Replace('\', '/') })
    # Use the same ordinal entry order for the ZIP and the returned manifest.
    [Array]::Sort($relativePaths, [StringComparer]::Ordinal)
    if ($files.Count -gt 5000 -or ($files | Measure-Object Length -Sum).Sum -gt 512MB) {
        throw 'The source package exceeds the public archive limits.'
    }
    foreach ($entry in Get-ChildItem -LiteralPath $pluginRoot -Force -Recurse) {
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Plugin symlinks are not supported.' }
    }
    foreach ($relative in $relativePaths) {
        if ($relative -notmatch '^(plugin\.json|LICENSE\.txt|assets/[^/]+\.svg|skills/[a-z0-9-]+/SKILL\.md)$') {
            throw "Unexpected file in the source-only plugin: $relative"
        }
    }
    foreach ($path in @($listing.logo, $listing.composerIcon, $openai.onboardingSkill)) {
        if (-not $path.StartsWith('./') -or $relativePaths -notcontains $path.Substring(2)) {
            throw "Missing or unsafe plugin reference: $path"
        }
    }
    if ($relativePaths -notcontains 'LICENSE.txt') { throw 'The plugin must include its license.' }
    $skills = @($relativePaths | Where-Object { $_ -match '^skills/[^/]+/SKILL\.md$' })
    if ($skills.Count -eq 0) { throw 'The native workflow plugin must contain a skill.' }
    foreach ($skill in $skills) {
        $body = Get-Content -LiteralPath (Join-Path $pluginRoot $skill) -Raw
        if ($body -notmatch '(?s)\A---\r?\n(?<frontmatter>.*?)\r?\n---\r?\n') { throw "Missing skill frontmatter: $skill" }
        $frontmatter = $Matches.frontmatter
        $skillName = ($skill -split '/')[1]
        if ($frontmatter -notmatch "(?m)^name: $([regex]::Escape($skillName))\r?$" -or $frontmatter -notmatch '(?m)^description: .+') {
            throw "Invalid skill name or description: $skill"
        }
    }
    foreach ($icon in @($listing.logo, $listing.composerIcon) | Select-Object -Unique) {
        $iconPath = Join-Path $pluginRoot $icon.Substring(2)
        if ((Get-Item -LiteralPath $iconPath).Length -gt 5MB) { throw 'Plugin icon exceeds 5 MiB.' }
        $svg = [xml](Get-Content -LiteralPath $iconPath -Raw)
        $bounds = @($svg.svg.viewBox -split '\s+')
        if ($bounds.Count -ne 4 -or [double]$bounds[2] -lt 48 -or $bounds[2] -ne $bounds[3]) {
            throw 'Plugin SVG must have a square viewBox of at least 48 pixels.'
        }
    }
    if (-not $OutputRoot) { $OutputRoot = Join-Path $repoRoot 'dist/plugins' }
    $OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
    [IO.Directory]::CreateDirectory($OutputRoot) | Out-Null
    $archivePath = Join-Path $OutputRoot "yumlog-$($manifest.version).zip"
    $temporaryArchive = "$archivePath.$([Guid]::NewGuid().ToString('N')).tmp"
    try {
        $archive = [IO.Compression.ZipFile]::Open($temporaryArchive, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($relative in $relativePaths) {
                $entry = $archive.CreateEntry($relative, [IO.Compression.CompressionLevel]::Optimal)
                # Stable timestamps make identical source bytes produce the same ZIP.
                $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
                $inputStream = [IO.File]::OpenRead([IO.Path]::Combine($pluginRoot, $relative))
                try {
                    $outputStream = $entry.Open()
                    try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
                } finally { $inputStream.Dispose() }
            }
        } finally { $archive.Dispose() }
        if ((Get-Item -LiteralPath $temporaryArchive).Length -gt 100MB) { throw 'Plugin ZIP exceeds 100 MiB.' }
        Move-Item -LiteralPath $temporaryArchive -Destination $archivePath -Force
    } finally {
        if (Test-Path -LiteralPath $temporaryArchive) { Remove-Item -LiteralPath $temporaryArchive -Force }
    }
    $hash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath "$archivePath.sha256" -Value "$hash  $([IO.Path]::GetFileName($archivePath))" -Encoding ascii
    [pscustomobject]@{
        Plugin = $manifest.name
        Version = $manifest.version
        Archive = $archivePath
        Sha256 = $hash
        Bytes = (Get-Item -LiteralPath $archivePath).Length
        Entries = $relativePaths
        NativeRuntimeBundled = $false
    }
    return
}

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
