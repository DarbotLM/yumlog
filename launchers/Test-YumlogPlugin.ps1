#requires -Version 7.2
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$temp = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
$originalCulture = [cultureinfo]::CurrentCulture
$override = $env:YUMLOG_INSTALL_ROOT
$local = $env:LOCALAPPDATA
try {
    New-Item -ItemType Directory -Path $temp | Out-Null
    # Isolate negative tests so a regression cannot uprev or install the checkout.
    Copy-Item -LiteralPath (Join-Path $repo 'toolbox.ps1') -Destination $temp
    $env:LOCALAPPDATA = $null
    foreach ($step in 'Install', 'Launch', 'All') {
        $env:YUMLOG_INSTALL_ROOT = if ($step -eq 'Launch') { '  ' } else { $null }
        try {
            & (Join-Path $temp 'toolbox.ps1') -Step $step
            throw "Missing prerequisite accepted for $step"
        } catch {
            if ($_.Exception.Message -notlike '*require YUMLOG_INSTALL_ROOT or LOCALAPPDATA*') { throw }
        }
    }

    $env:YUMLOG_INSTALL_ROOT = $null
    $firstHash = $null
    foreach ($locale in 'en-US', 'tr-TR', 'sv-SE') {
        [cultureinfo]::CurrentCulture = [cultureinfo]::GetCultureInfo($locale)
        $result = & (Join-Path $PSScriptRoot 'Build-YumlogProduction.ps1') -AgentPluginOnly -OutputRoot $temp
        $hash = (Get-FileHash -LiteralPath $result.Archive).Hash
        if ($firstHash -and $firstHash -ne $hash) { throw "ZIP changed under $locale" }
        $firstHash = $hash
        $zip = [IO.Compression.ZipFile]::OpenRead($result.Archive)
        try {
            $previous = $null
            foreach ($entry in $zip.Entries) {
                if ([string]::CompareOrdinal($previous, $entry.FullName) -ge 0) {
                    throw "Incorrect ZIP order under $locale at $($entry.FullName)"
                }
                $previous = $entry.FullName
                $source = Join-Path $repo "plugins/yumlog/$previous"
                $stream = $entry.Open()
                try { $actual = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
                if ($actual -ne (Get-FileHash -LiteralPath $source).Hash) { throw "Content mismatch for $previous" }
            }
        } finally { $zip.Dispose() }
    }
    Write-Output "Plugin checks passed. SHA256 $firstHash"
} finally {
    [cultureinfo]::CurrentCulture = $originalCulture
    $env:YUMLOG_INSTALL_ROOT = $override
    $env:LOCALAPPDATA = $local
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
