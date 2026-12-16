[CmdletBinding()]
param(
    [ValidateSet('Check', 'Test', 'BuildExe', 'Build', 'Dev')]
    [string]$Action = 'Build',
    [string]$ShortTargetRoot,
    [string]$OutputRoot
)

$ErrorActionPreference = 'Stop'

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$application = Join-Path $repository 'apps\Yumlog.Native'
$manifest = Join-Path $application 'src-tauri\Cargo.toml'
if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) {
    throw "NPU emulator manifest is missing: $manifest"
}
$version = (Get-Content -LiteralPath (Join-Path $application 'package.json') -Raw | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid NPU emulator version: $version" }
if (-not $OutputRoot) { $OutputRoot = Join-Path $repository "dist\YumlogNpuEmulator-$version" }

if (-not $ShortTargetRoot) {
    $ShortTargetRoot = Join-Path $repository 'dist\build\npu'
    # The Windows Actions checkout can put the default path over the native build limit.
    if ($ShortTargetRoot.Length -ge 32) { $ShortTargetRoot = Join-Path $repository 'dist\npu' }
    if ($ShortTargetRoot.Length -ge 32 -and $env:RUNNER_TEMP) {
        $runnerTarget = Join-Path $env:RUNNER_TEMP 'yumlog-npu'
        if ([IO.Path]::GetFullPath($runnerTarget).Length -lt 32) { $ShortTargetRoot = $runnerTarget }
    }
}
$target = [IO.Path]::GetFullPath($ShortTargetRoot)
if ($target.Length -ge 32) {
    throw "NPU emulator target root must stay under 32 characters; pass -ShortTargetRoot if needed. Got $target"
}
[IO.Directory]::CreateDirectory($target) | Out-Null

function Initialize-NativeToolchain {
    if ($env:VCToolsInstallDir -and $env:WindowsSdkDir -and $env:LIB -and
        (Test-Path -LiteralPath (Join-Path $env:VCToolsInstallDir 'include\vcruntime.h')) -and
        (Test-Path -LiteralPath (Join-Path $env:VCToolsInstallDir 'lib\x64\msvcrt.lib'))) { return }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'vswhere.exe is required to select a complete native toolchain.' }
    $json = & $vswhere -all -products '*' -format json
    if ($LASTEXITCODE -ne 0) { throw 'Visual Studio discovery failed.' }
    $toolchain = $null
    foreach ($installation in (@(($json -join "`n") | ConvertFrom-Json) | Sort-Object { [version]$_.installationVersion } -Descending)) {
        $toolsets = Get-ChildItem -LiteralPath (Join-Path $installation.installationPath 'VC\Tools\MSVC') -Directory -ErrorAction SilentlyContinue | Sort-Object { [version]$_.Name } -Descending
        foreach ($toolset in $toolsets) {
            $missing = @('bin\Hostx64\x64\cl.exe', 'include\vcruntime.h', 'lib\x64\msvcrt.lib', 'lib\x64\libcmt.lib') | Where-Object {
                -not (Test-Path -LiteralPath (Join-Path $toolset.FullName $_) -PathType Leaf)
            }
            $vcvars = Join-Path $installation.installationPath 'VC\Auxiliary\Build\vcvars64.bat'
            if (-not $missing -and (Test-Path -LiteralPath $vcvars -PathType Leaf)) {
                $toolchain = @{ Command = $vcvars; Version = $toolset.Name }
                break
            }
        }
        if ($toolchain) { break }
    }
    if (-not $toolchain) { throw 'A complete MSVC x64 compiler, headers, and libraries are required.' }
    $environment = & $env:ComSpec /d /s /c "`"$($toolchain.Command)`" -vcvars_ver=$($toolchain.Version) >nul && set"
    if ($LASTEXITCODE -ne 0) { throw "Visual Studio initialization failed with exit code $LASTEXITCODE." }
    foreach ($line in $environment) {
        if ($line -match '^(Path|INCLUDE|LIB|LIBPATH|WindowsSdkDir|WindowsSDKVersion|VCToolsInstallDir)=(.*)$') {
            [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2], 'Process')
        }
    }
}

$previousTarget = $env:CARGO_TARGET_DIR
$env:CARGO_TARGET_DIR = $target
try {
    Initialize-NativeToolchain
    Write-Host "NPU emulator $Action with short Cargo target: $target"
    Push-Location $application
    try {
        switch ($Action) {
            'Check' { & cargo check --locked --manifest-path $manifest }
            'Test' { & cargo test --locked --manifest-path $manifest }
            'BuildExe' { & (Join-Path $application 'node_modules\.bin\tauri.cmd') build --ci --no-bundle -- --locked }
            'Build' {
                & (Join-Path $application 'node_modules\.bin\tauri.cmd') build --ci -- --locked
                if ($LASTEXITCODE -eq 0) {
                    & (Join-Path $repository 'launchers\Build-YumlogCardMsix.ps1') `
                        -Product YumlogNpuEmulator `
                        -PayloadPath (Join-Path $target 'release') `
                        -Version $version `
                        -OutputRoot $OutputRoot -NoSign | Out-Null
                }
            }
            'Dev' { & (Join-Path $application 'node_modules\.bin\tauri.cmd') dev }
        }
        if ($LASTEXITCODE -ne 0) {
            throw "NPU emulator $Action failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }
}
finally {
    $env:CARGO_TARGET_DIR = $previousTarget
}
