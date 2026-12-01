BeforeAll {
    . "$PSScriptRoot\Run-FFmpeg.ps1"
    . "$PSScriptRoot\Record-Screen.ps1"
    . "$PSScriptRoot\Capture-Screens.ps1"
}

Describe "yumlog Record-Screen" {
    It "passes the requested recording contract to FFmpeg" {
        Mock Run-FFmpeg

        Record-Screen -Fps 12 -DurationSec 7 -OutFile "recording.mp4"

        Should -Invoke Run-FFmpeg -Times 1 -Exactly -ParameterFilter {
            $Arguments -contains '-framerate' -and
            $Arguments -contains '12' -and
            $Arguments -contains '-t' -and
            $Arguments -contains '7' -and
            $Arguments[-1] -eq 'recording.mp4'
        }
    }

    It "records HEVC with libx265 by default and keeps H.264 with libx264 as an option" {
        Mock Run-FFmpeg

        Record-Screen -Fps 5 -DurationSec 1 -OutFile "hevc.mp4"
        Should -Invoke Run-FFmpeg -Times 1 -Exactly -ParameterFilter {
            ($Arguments -join ' ') -match '-c:v libx265 -tag:v hvc1' -and ($Arguments -join ' ') -match '-preset medium'
        }

        Record-Screen -Fps 5 -DurationSec 1 -OutFile "h264.mp4" -Codec h264
        Should -Invoke Run-FFmpeg -Times 1 -Exactly -ParameterFilter {
            ($Arguments -join ' ') -match '-c:v libx264' -and $Arguments -notcontains 'libx265'
        }
    }

    It "rejects invalid timing" {
        { Record-Screen -Fps 0 -DurationSec 1 } | Should -Throw
        { Record-Screen -Fps 1 -DurationSec 0 } | Should -Throw
    }
}

Describe "yumlog Capture-Screens" {
    It "rejects invalid timing before touching the display" {
        { Capture-Screens -Fps 0 -DurationSec 1 } | Should -Throw
        { Capture-Screens -Fps 1 -DurationSec 0 } | Should -Throw
    }
}

Describe "yumlog FFmpeg wrapper" {
    It "surfaces a nonzero FFmpeg exit code" {
        $oldFfmpegPath = $env:FFMPEG_PATH
        try {
            $env:FFMPEG_PATH = 'ffmpeg'
            Mock Get-Command -ParameterFilter { $Name -eq 'ffmpeg' } { [pscustomobject]@{ Source = 'ffmpeg' } }
            Mock Start-Process {
                $script:ffmpegErrorLog = $RedirectStandardError
                Set-Content -Path $RedirectStandardError -Value 'encoder failed'
                [pscustomobject]@{ ExitCode = 3 }
            }

            { Run-FFmpeg -Arguments @('-version') } | Should -Throw '*exit code 3*'
            Test-Path $script:ffmpegErrorLog | Should -BeFalse
        } finally {
            $env:FFMPEG_PATH = $oldFfmpegPath
        }
    }

    It "rejects an invalid FFMPEG_PATH before invoking FFmpeg" {
        $oldFfmpegPath = $env:FFMPEG_PATH
        try {
            $env:FFMPEG_PATH = 'C:\missing\ffmpeg.exe'
            Mock Get-Command { $null }
            Mock Start-Process

            { Run-FFmpeg -Arguments @('-version') } | Should -Throw '*FFMPEG_PATH*'
            Should -Invoke Start-Process -Times 0 -Exactly
        } finally {
            $env:FFMPEG_PATH = $oldFfmpegPath
        }
    }
}
