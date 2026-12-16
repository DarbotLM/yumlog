@echo off
setlocal

:: Resolve script directory
set "YUMLOG_ROOT=%~dp0"
set "YUMLOG_ROOT=%YUMLOG_ROOT:~0,-1%"

:: Auto-set FFMPEG_PATH if not already set
if not defined FFMPEG_PATH (
    if exist "%YUMLOG_ROOT%\.tools\ffmpeg\bin\ffmpeg.exe" (
        set "FFMPEG_PATH=%YUMLOG_ROOT%\.tools\ffmpeg\bin\ffmpeg.exe"
    )
)

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%YUMLOG_ROOT%\launchers\yumlog.ps1" %*

endlocal
