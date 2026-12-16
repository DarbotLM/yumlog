# launchers/install.ps1
param()
$ErrorActionPreference = 'Stop'

$ffmpegDir = Join-Path $PSScriptRoot '../.tools/ffmpeg/bin'
& (Join-Path $PSScriptRoot 'Get-YumlogFfmpeg.ps1') | Out-Null

# Prepend .tools/ffmpeg/bin to PATH for this session
$env:PATH = "$ffmpegDir;" + $env:PATH

# Install npm dependencies if package.json exists
$pkg = Join-Path $PSScriptRoot '../package.json'
if (Test-Path $pkg) {
    Write-Host "Running npm install..."
    npm install
    Write-Host "npm install complete."
}

Write-Host "Install script complete."

