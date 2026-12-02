[CmdletBinding()]
param(
    [ValidateSet('Check', 'Test', 'BuildExe', 'Build', 'Dev')]
    [string]$Action = 'Build',
    [string]$ShortTargetRoot = (Join-Path ([IO.Path]::GetPathRoot($env:SystemDrive)) 'y\npu'),
    [string]$OutputRoot
)

$ErrorActionPreference = 'Stop'

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$application = Join-Path $repository 'apps\Yumlog.Native\Yumlog.NpuEmulator'
$manifest = Join-Path $application 'src-tauri\Cargo.toml'
if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) {
    throw "NPU emulator manifest is missing: $manifest"
}
$version = (Get-Content -LiteralPath (Join-Path $application 'package.json') -Raw | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid NPU emulator version: $version" }
if (-not $OutputRoot) { $OutputRoot = Join-Path $repository "dist\YumlogNpuEmulator-$version" }

$target = [IO.Path]::GetFullPath($ShortTargetRoot)
if ($target.Length -ge 32) {
    throw "NPU emulator target root must stay short; got $target"
}
[IO.Directory]::CreateDirectory($target) | Out-Null

function Initialize-NativeToolchain {
    if ($env:VCToolsInstallDir -and $env:WindowsSdkDir -and $env:LIB) {
        return
    }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
        throw 'Visual Studio Installer vswhere.exe is required for the NPU emulator native build.'
    }
    $installation = (& $vswhere -latest -products '*' `
        -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
        -property installationPath).Trim()
    if (-not $installation) {
        throw 'The Visual Studio C++ desktop workload is required for the NPU emulator build.'
    }
    $developerCommand = Join-Path $installation 'Common7\Tools\VsDevCmd.bat'
    if (-not (Test-Path -LiteralPath $developerCommand -PathType Leaf)) {
        throw "Visual Studio developer command is missing: $developerCommand"
    }
    $environment = & $env:ComSpec /d /s /c "`"$developerCommand`" -no_logo -arch=x64 -host_arch=x64 && set"
    if ($LASTEXITCODE -ne 0) {
        throw "Visual Studio developer environment initialization failed with exit code $LASTEXITCODE."
    }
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
            'Check' { & cargo check --manifest-path $manifest }
            'Test' { & cargo test --manifest-path $manifest }
            'BuildExe' { & (Join-Path $application 'node_modules\.bin\tauri.cmd') build --ci --no-bundle }
            'Build' {
                & (Join-Path $application 'node_modules\.bin\tauri.cmd') build
                if ($LASTEXITCODE -eq 0) {
                    & (Join-Path $repository 'launchers\Build-YumlogCardMsix.ps1') `
                        -Product YumlogNpuEmulator `
                        -PayloadPath (Join-Path $target 'release') `
                        -Version $version `
                        -OutputRoot $OutputRoot | Out-Null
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
