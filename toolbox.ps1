#Requires -Version 7.2
<#
.SYNOPSIS
Yumlog Windows toolbox: uprev, gate, clean production build, package verify, install, launch and verify.

.DESCRIPTION
One entry point for the Yumlog release workflow, modeled on the a2swe toolbox.

Steps (run in this order when -Step All, the default):
  Uprev    Bumps the version (default: Minor, since releases are even minors; -Bump Patch|Major, or -Version x.y.z) in
           every version source and keeps them in sync: the single Yumlog.fsproj
           Version/AssemblyVersion/FileVersion, Package.appxmanifest, Paperboy's
           generated-card version, the NPU emulator package.json/package-lock.json,
           Cargo.toml, Cargo.lock entry and tauri.conf.json, and the production
           Build/Install/Test launchers.
  Gate     Canonical validation entry point used by .github/workflows/ci.yml
           (all builds, native and Widget Studio self-tests, native extension
           contracts, cargo check/test). Fails on any red step.
  Build    Clean production build: removes every app bin/obj and dist\Yumlog-<version>,
           then runs launchers\Build-YumlogProduction.ps1 (self-contained win-x64).
  Verify   SHA256 and size of the production archive.
  Plugin   Build only the portable ChatGPT/Codex desktop workflow ZIP. Explicit
           opt-in step; does not run with All or install the native runtime.
  Install  Stops running Yumlog processes, then installs the package in place
           (launchers\Install-YumlogProduction.ps1 -Force).
  Launch   Starts the installed Yumlog.Native.exe and checks for a responsive
           "Yumlog Studio" window whose ProductVersion matches the repo version.

Every run writes a timestamped log under logs\toolbox-*.log.

.EXAMPLE
pwsh -File .\toolbox.ps1 -Bump Minor             # 0.5.0 -> 0.6.0, gate, build, verify, install, launch
pwsh -File .\toolbox.ps1 -Step Uprev -Bump Minor # only bump versions
pwsh -File .\toolbox.ps1 -NoUprev                # rebuild the current version
#>
[CmdletBinding()]
param(
    [ValidateSet('All', 'Uprev', 'Gate', 'Build', 'Verify', 'Plugin', 'Install', 'Launch')]
    [string[]]$Step = 'All',
    [ValidateSet('Patch', 'Minor', 'Major')]
    [string]$Bump = 'Minor',
    [string]$Version,
    [ValidateSet('Studio', 'Paperboy')]
    [string]$LaunchMode = 'Studio',
    [switch]$NoUprev,
    [switch]$SkipStudioUi,
    [switch]$SkipCargo
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
# Validate before All can change versions or Install can stop processes.
$all = $Step -contains 'All'
if ($all -or $Step -contains 'Install' -or $Step -contains 'Launch') {
    if (-not [string]::IsNullOrWhiteSpace($env:YUMLOG_INSTALL_ROOT)) {
        $installRoot = $env:YUMLOG_INSTALL_ROOT
    } elseif (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $installRoot = Join-Path $env:LOCALAPPDATA 'DarbotLabs\Yumlog'
    } else {
        throw 'Install and Launch require YUMLOG_INSTALL_ROOT or LOCALAPPDATA. Set one before running these steps or All.'
    }
}

$logs = Join-Path $repo 'logs'
New-Item -ItemType Directory -Force -Path $logs | Out-Null
$yumlogProcessNames = 'Yumlog.Native'
$log = Join-Path $logs ('toolbox-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')

function Write-Log([string]$Message) {
    $line = '{0} {1}' -f (Get-Date -Format 'HH:mm:ss'), $Message
    Write-Host $line
    Add-Content -LiteralPath $log -Value $line
}

function Invoke-Checked([string]$Name, [scriptblock]$Block) {
    Write-Log "== $Name"
    $global:LASTEXITCODE = 0
    & $Block 2>&1 | ForEach-Object { Add-Content -LiteralPath $log -Value $_; $_ }
    if ($LASTEXITCODE -ne 0) { throw "$Name failed with exit code $LASTEXITCODE." }
}

function Get-RepoVersion {
    $project = [xml](Get-Content -LiteralPath (Join-Path $repo 'apps\Yumlog.Native\Yumlog.Native.fsproj') -Raw)
    $value = @($project.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
    if ($value -notmatch '^\d+\.\d+\.\d+$') { throw "Unexpected Yumlog.Native version '$value'." }
    $value
}

function Get-NextVersion([string]$Current) {
    if ($Version) {
        if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "-Version must be major.minor.patch, got '$Version'." }
        return $Version
    }
    $major, $minor, $patch = $Current.Split('.') | ForEach-Object { [int]$_ }
    switch ($Bump) {
        'Major' { "$($major + 1).0.0" }
        'Minor' { "$major.$($minor + 1).0" }
        default { "$major.$minor.$($patch + 1)" }
    }
}

function Update-File([string]$RelativePath, [scriptblock]$Transform) {
    $path = Join-Path $repo $RelativePath
    $text = [IO.File]::ReadAllText($path)
    $updated = & $Transform $text
    if ($updated -eq $text) { throw "Uprev made no change in $RelativePath." }
    [IO.File]::WriteAllText($path, $updated, [Text.UTF8Encoding]::new($false))
    Write-Log "   updated $RelativePath"
}

function Invoke-Uprev {
    $old = Get-RepoVersion
    $new = Get-NextVersion $old
    if ($new -eq $old) { throw "Version is already $new." }
    Write-Log "== Uprev $old -> $new ($Bump)"
    $o = [regex]::Escape($old)
    $projects = @('apps\Yumlog.Native\Yumlog.Native.fsproj')
    foreach ($project in $projects) {
        Update-File $project {
            param($t)
            $t = [regex]::Replace($t, "<Version>$o</Version>", "<Version>$new</Version>")
            [regex]::Replace($t, "<(AssemblyVersion|FileVersion)>$o\.0</\1>", { param($m) "<$($m.Groups[1].Value)>$new.0</$($m.Groups[1].Value)>" })
        }
    }
    Update-File 'apps\Yumlog.Native\Package.appxmanifest' { param($t) [regex]::Replace($t, "Version=`"$o\.0`"", "Version=`"$new.0`"") }
    Update-File 'apps\Yumlog.Native\package.json' { param($t) [regex]::Replace($t, "(?m)^(  `"version`": `")$o`"", "`${1}$new`"") }
    Update-File 'apps\Yumlog.Native\package-lock.json' {
        param($t)
        $t = [regex]::Replace($t, "(?m)^(  `"version`": `")$o`"", "`${1}$new`"", 1)
        [regex]::Replace($t, "(?s)(`"packages`": \{\s*`"`": \{.*?`"version`": `")$o`"", "`${1}$new`"", 1)
    }
    Update-File 'apps\Yumlog.Native\src-tauri\Cargo.toml' { param($t) [regex]::Replace($t, "(?m)^version = `"$o`"", "version = `"$new`"", 1) }
    Update-File 'apps\Yumlog.Native\src-tauri\Cargo.lock' { param($t) [regex]::Replace($t, "(name = `"yumlog-npu-emulator`"\r?\nversion = `")$o`"", "`${1}$new`"") }
    Update-File 'apps\Yumlog.Native\src-tauri\tauri.conf.json' { param($t) [regex]::Replace($t, "(`"version`": `")$o`"", "`${1}$new`"", 1) }
    # Package, archive and shortcut names come from launchers\Get-YumlogVersion.ps1, so the launchers need no edit.
    Update-File 'apps\Yumlog.Native\EXTENSIBILITY.md' { param($t) $t.Replace("``$old.0``", "``$new.0``") }
    $left = git -C $repo grep -n -F $old -- 'apps/Yumlog.Native/Yumlog.Native.fsproj' 'launchers/*Production*.ps1' 'apps/Yumlog.Native/Package.appxmanifest'
    if ($left) { throw "Uprev left old version references:`n$($left -join "`n")" }
    Write-Log "   version is now $new"
}

# Rust's MSVC linker needs the VC tools LIB/INCLUDE paths. A shell that is not a VS developer prompt (a
# detached job, a scheduled task) has none, and link.exe then fails with LNK1104 'msvcrt.lib'. Import the
# environment from the newest VS install that has the x64 VC tools; YUMLOG_VCVARS overrides the batch file.
function Import-MsvcEnvironment {
    if ($env:LIB -and $env:INCLUDE) { return }
    $vcvars = $env:YUMLOG_VCVARS
    if (-not $vcvars) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
        if (-not (Test-Path -LiteralPath $vswhere)) { Write-Log '   vswhere not found; leaving the MSVC environment as is'; return }
        $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if (-not $vs) { Write-Log '   no Visual Studio install with x64 VC tools; leaving the MSVC environment as is'; return }
        $vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
    }
    if (-not (Test-Path -LiteralPath $vcvars)) { throw "MSVC environment script not found: $vcvars" }
    Write-Log "   importing MSVC environment from $vcvars"
    foreach ($line in (cmd /d /c "`"$vcvars`" >nul 2>&1 && set")) {
        if ($line -match '^([^=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2], 'Process') }
    }
    if (-not $env:LIB) { throw "MSVC environment from $vcvars did not set LIB." }
}

function Invoke-Gate {
    Push-Location $repo
    try {
        Invoke-Checked 'Plugin packaging and install prerequisites' { & ./launchers/Test-YumlogPlugin.ps1 }
        Invoke-Checked 'Single managed project' {
            $projects = @(
                Get-ChildItem -LiteralPath $repo -Recurse -File -Include '*.csproj', '*.fsproj' -ErrorAction SilentlyContinue |
                    Where-Object {
                        $_.FullName -notmatch '\\(dist|bin|obj|node_modules)\\' -and
                        $_.FullName -notlike "$repo\purgatory\*"
                    } |
                    ForEach-Object { [IO.Path]::GetRelativePath($repo, $_.FullName) -replace '/', '\' }
            )
            if ($projects.Count -ne 1 -or $projects[0] -ne 'apps\Yumlog.Native\Yumlog.Native.fsproj') {
                throw "Expected exactly one managed project, found: $($projects -join ', ')."
            }
        }
        Invoke-Checked 'Unified Yumlog build' { dotnet build .\apps\Yumlog.Native\Yumlog.Native.fsproj -c Release --nologo -v q }
        $native = Join-Path (& .\launchers\Get-YumlogBuildOutput.ps1 -Project Yumlog.Native -Configuration Release) 'Yumlog.Native.exe'
        Invoke-Checked 'Native self-test' { & $native selftest }
        Invoke-Checked 'Widget Studio self-test through Native' { & $native widget self-test }
        Invoke-Checked 'Wingen image self-test through Native' { & $native image selftest }
        Invoke-Checked 'Native extension contracts' {
            .\apps\Yumlog.Native\Test-YumlogNativeExtensibility.ps1 -Configuration Release
        }
        if (-not $SkipCargo) {
            Import-MsvcEnvironment
            Invoke-Checked 'NPU emulator npm dependencies' { npm ci --prefix apps/Yumlog.Native --ignore-scripts --no-audit --no-fund }
            Invoke-Checked 'NPU emulator cargo check' {
                & (Join-Path $repo 'launchers\Build-YumlogNpuEmulator.ps1') -Action Check
                # cargo tree below resets LASTEXITCODE, so a failed check must stop here.
                if ($LASTEXITCODE -ne 0) { throw "cargo check failed with exit code $LASTEXITCODE." }
                $graph = cargo tree --locked --manifest-path apps/Yumlog.Native/src-tauri/Cargo.toml -i glib --target all
                if ($LASTEXITCODE -ne 0 -or ($graph -join [Environment]::NewLine) -match 'glib v0\.(?:[0-9]|1[0-9])\.') { throw "Vulnerable glib graph detected." }
                $randGraph = cargo tree --locked --manifest-path apps/Yumlog.Native/src-tauri/Cargo.toml -d --target all
                if (($randGraph -join [Environment]::NewLine) -match 'rand v0\.7\.') { throw "Vulnerable rand graph detected." }
            }
            Invoke-Checked 'NPU emulator cargo test' { & (Join-Path $repo 'launchers\Build-YumlogNpuEmulator.ps1') -Action Test }
            Invoke-Checked 'NPU emulator executable' { & (Join-Path $repo 'launchers\Build-YumlogNpuEmulator.ps1') -Action BuildExe }
        }
    } finally { Pop-Location }
    Write-Log 'Gate passed.'
}

function Invoke-CleanBuild {
    $current = Get-RepoVersion
    Push-Location $repo
    try {
        Write-Log "== Clean production build $current"
        Import-MsvcEnvironment
        # The single managed project builds under dist\build (see Directory.Build.props); this scan removes legacy in-tree output.
        Remove-Item -LiteralPath (Join-Path $repo 'dist\build') -Recurse -Force -ErrorAction SilentlyContinue
        Get-ChildItem -LiteralPath (Join-Path $repo 'apps') -Recurse -Directory |
            Where-Object { $_.Name -in @('bin', 'obj') } |
            Sort-Object FullName -Descending |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath (Join-Path $repo "dist\Yumlog-$current") -Recurse -Force -ErrorAction SilentlyContinue
        Invoke-Checked 'FFmpeg tools' { .\launchers\install.ps1 }
        Invoke-Checked 'Production package' { .\launchers\Build-YumlogProduction.ps1 -DotnetPath dotnet | Format-List | Out-String }
    } finally { Pop-Location }
}

function Invoke-PackageVerify {
    $current = Get-RepoVersion
    $archive = Join-Path $repo "dist\Yumlog-$current\Yumlog-$current-win-x64.zip"
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Log "   artifact $archive"
    Write-Log "   sha256 $hash bytes $((Get-Item -LiteralPath $archive).Length)"
}

function Stop-Yumlog {
    $root = $installRoot
    Get-Process $yumlogProcessNames -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) } |
        ForEach-Object { Write-Log "   stopping $($_.Name) pid $($_.Id)"; $_.Kill($true); $_.WaitForExit(10000) | Out-Null }
}

function Invoke-Install {
    $current = Get-RepoVersion
    Stop-Yumlog
    Invoke-Checked 'Install in place' { & (Join-Path $repo 'launchers\Install-YumlogProduction.ps1') -PackagePath (Join-Path $repo "dist\Yumlog-$current\package") -Destination $installRoot -Force | Format-List | Out-String }
}

function Invoke-LaunchVerify {
    $current = Get-RepoVersion
    $root = (Get-Content -LiteralPath (Join-Path $installRoot 'current.txt') -Raw).Trim()
    $exe = Join-Path $root 'Yumlog.Native\Yumlog.Native.exe'
    $product = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
    if (-not $product.StartsWith($current, [StringComparison]::Ordinal)) { throw "Installed ProductVersion $product does not match $current." }
    Stop-Yumlog
    $launchArguments = switch ($LaunchMode) {
        'Paperboy' { @('paperboy') }
        default { @() }
    }
    $expectedTitle = switch ($LaunchMode) {
        'Paperboy' { 'Paperboy' }
        default { 'Yumlog Studio' }
    }
    $process = Start-Process -FilePath $exe -ArgumentList $launchArguments -WorkingDirectory (Split-Path -Parent $exe) -PassThru
    $deadline = (Get-Date).AddSeconds(45)
    do { Start-Sleep -Seconds 1; $process.Refresh() } until ($process.HasExited -or $process.MainWindowTitle -eq $expectedTitle -or (Get-Date) -gt $deadline)
    if ($process.HasExited) { throw "$LaunchMode exited during launch (exit $($process.ExitCode))." }
    if ($process.MainWindowTitle -ne $expectedTitle -or -not $process.Responding) { throw "$LaunchMode window not ready (title '$($process.MainWindowTitle)', responding $($process.Responding))." }
    Write-Log "   launched pid $($process.Id) title '$($process.MainWindowTitle)' responding $($process.Responding) version $product"
}

Write-Log "Yumlog toolbox: steps $($Step -join ',') log $log"
try {
    if (($all -and -not $NoUprev) -or $Step -contains 'Uprev') { Invoke-Uprev }
    if ($all -or $Step -contains 'Gate') { Invoke-Gate }
    if ($all -or $Step -contains 'Build') { Invoke-CleanBuild }
    if ($all -or $Step -contains 'Verify') { Invoke-PackageVerify }
    if ($Step -contains 'Plugin') {
        Invoke-Checked 'Native agent plugin package' {
            & (Join-Path $repo 'launchers/Build-YumlogProduction.ps1') -AgentPluginOnly | Format-List | Out-String
        }
    }
    if ($all -or $Step -contains 'Install') { Invoke-Install }
    if ($all -or $Step -contains 'Launch') { Invoke-LaunchVerify }
    Write-Log "Toolbox finished: version $(Get-RepoVersion)"
} catch {
    Write-Log "TOOLBOX FAILED: $($_.Exception.Message)"
    throw
}
