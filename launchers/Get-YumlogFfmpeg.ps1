[CmdletBinding()]
param(
    [string]$Destination = (Join-Path $PSScriptRoot '..\.tools\ffmpeg'),
    [switch]$VerifyOnly
)
$ErrorActionPreference = 'Stop'
$pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\config\ffmpeg-win-x64.json') -Raw | ConvertFrom-Json
$files = @($pin.files.PSObject.Properties)
function Test-PinnedFile([string]$Path, [string]$Digest) {
    (Test-Path -LiteralPath $Path -PathType Leaf) -and (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Digest
}
$missing = @($files | Where-Object { -not (Test-PinnedFile (Join-Path $Destination $_.Name) $_.Value) })
if ($missing.Count -and $VerifyOnly) {
    throw "FFmpeg $($pin.version) verification failed in $Destination for $($missing.Name -join ', ')."
}
if ($missing.Count) {
    [IO.Directory]::CreateDirectory($Destination) | Out-Null
    $archive = Join-Path $Destination ([IO.Path]::GetFileName($pin.archiveUrl))
    if (-not (Test-PinnedFile $archive $pin.archiveSha256)) {
        $download = "$archive.$([guid]::NewGuid()).download"
        try {
            Invoke-WebRequest -Uri $pin.archiveUrl -OutFile $download
            if (-not (Test-PinnedFile $download $pin.archiveSha256)) { throw "FFmpeg archive SHA256 mismatch." }
            Move-Item -Force -LiteralPath $download -Destination $archive
        } finally {
            if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
        }
    }
    $members = @($files | ForEach-Object { "$($pin.archiveRoot)/$($_.Name)" })
    & tar.exe -xf $archive -C $Destination @members
    if ($LASTEXITCODE -ne 0) { throw "Unable to extract FFmpeg distribution." }
    foreach ($file in $files) {
        $source = Join-Path (Join-Path $Destination $pin.archiveRoot) $file.Name
        if (-not (Test-PinnedFile $source $file.Value)) { throw "FFmpeg release file SHA256 mismatch: $($file.Name)" }
    }
    foreach ($file in $missing) {
        $target = Join-Path $Destination $file.Name
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        Copy-Item -LiteralPath (Join-Path (Join-Path $Destination $pin.archiveRoot) $file.Name) -Destination $target -Force
        if (-not (Test-PinnedFile $target $file.Value)) { throw "Unable to stage $target." }
    }
}
$pin
