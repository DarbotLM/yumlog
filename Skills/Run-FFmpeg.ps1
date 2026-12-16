function Run-FFmpeg {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)]
        [ValidateNotNullOrEmpty()]
        [string[]]$Arguments
    )
    $ErrorActionPreference = 'Stop'
    $ffmpegPath = $env:FFMPEG_PATH
    if ($ffmpegPath) {
        if (Test-Path $ffmpegPath -PathType Leaf) {
            $ffmpegPath = (Resolve-Path $ffmpegPath).Path
        } elseif (-not (Get-Command $ffmpegPath -ErrorAction SilentlyContinue)) {
            throw "FFmpeg not found at FFMPEG_PATH '$ffmpegPath'."
        }
    }
    if (-not $ffmpegPath) {
        # Auto-discover from .tools relative to this script
        $localFfmpeg = Join-Path $PSScriptRoot "..\\.tools\\ffmpeg\\bin\\ffmpeg.exe"
        if (Test-Path $localFfmpeg) {
            $ffmpegPath = (Resolve-Path $localFfmpeg).Path
        } elseif (Get-Command ffmpeg -ErrorAction SilentlyContinue) {
            $ffmpegPath = "ffmpeg"
        } else {
            throw "FFmpeg not found. Run .\launchers\install.ps1 to install it."
        }
    }
    Write-Verbose "Invoking: $ffmpegPath $($Arguments -join ' ')" -Verbose:$($VerbosePreference -eq 'Continue')
    $errLog = [System.IO.Path]::GetTempFileName()
    $outLog = [System.IO.Path]::GetTempFileName()
    try {
        $process = Start-Process -FilePath $ffmpegPath -ArgumentList $Arguments -NoNewWindow -Wait -PassThru -RedirectStandardError $errLog -RedirectStandardOutput $outLog
        if ($process.ExitCode -ne 0) {
            $err = Get-Content $errLog -Raw
            throw "FFmpeg failed with exit code $($process.ExitCode): $err"
        }
    } finally {
        Remove-Item $errLog, $outLog -Force -ErrorAction SilentlyContinue
    }
}

# Only export if we're being imported as a module
if ($MyInvocation.Line -match 'Import-Module') {
    Export-ModuleMember -Function Run-FFmpeg
}
