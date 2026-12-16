#requires -Version 7.2
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_.-]+$')][string]$ServiceName = 'Yumlog.APIM.Service',
    [string]$ProjectPath = (Join-Path $PSScriptRoot '..\apps\Yumlog.Native\Yumlog.Native.fsproj'),
    [string]$PublishDir = (Join-Path $env:ProgramFiles 'Yumlog\APIM'),
    [string]$StateDir = (Join-Path $env:ProgramData 'Yumlog\APIM'),
    [string]$PackagePath,
    [string]$ClientSid,
    [string]$Urls = 'http://127.0.0.1:5118',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$NoStart,
    [int]$TimeoutSec = 30
)

$ErrorActionPreference = 'Stop'

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Install-YumlogAPIMService.ps1 must be run from an elevated PowerShell session.'
    }
}

Assert-Administrator

if ($ClientSid) {
    $identity = [Security.Principal.SecurityIdentifier]::new($ClientSid)
    if (-not $identity.IsAccountSid() -and $identity.Value -notmatch '^S-1-12-1-\d+-\d+-\d+-\d+$') {
        throw 'ClientSid must identify a Windows or Entra user account.'
    }
}
$ProjectPath = (Resolve-Path -LiteralPath $ProjectPath).Path
$PublishDir = [IO.Path]::GetFullPath($PublishDir)
$StateDir = [IO.Path]::GetFullPath($StateDir)
$origin = [Uri]$Urls
if ($origin.Scheme -ne 'http' -or -not $origin.IsLoopback -or $origin.AbsolutePath -ne '/' -or $origin.Query -or $origin.Fragment -or $origin.UserInfo -or $Urls.Contains(';')) {
    throw 'Urls must be one HTTP loopback origin.'
}
if ($StateDir.StartsWith($PublishDir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or $StateDir -eq $PublishDir) {
    throw 'StateDir must be separate from the versioned installation directory.'
}
$releaseDir = Join-Path $PublishDir ('releases\' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null

if ($PackagePath) {
    $PackagePath = (Resolve-Path -LiteralPath $PackagePath).Path
    $manifest = Get-Content -LiteralPath (Join-Path $PackagePath 'release-manifest.json') -Raw | ConvertFrom-Json
    $component = @($manifest.components | Where-Object path -eq 'Yumlog.Native\Yumlog.Native.exe')
    if ($manifest.schema -ne 'urn:yumlog:release:v1' -or $manifest.version -notmatch '^\d+\.\d+\.\d+$' -or $component.Count -ne 1) {
        throw 'PackagePath must contain a production release with exactly one Yumlog APIM service component.'
    }
    $source = Join-Path $PackagePath 'Yumlog.Native'
    $sourceExe = Join-Path $source 'Yumlog.Native.exe'
    if ((Get-FileHash -LiteralPath $sourceExe -Algorithm SHA256).Hash -ne $component[0].sha256) {
        throw 'The packaged service executable does not match its release manifest.'
    }
    $runtime = Get-Content -LiteralPath (Join-Path $source 'Yumlog.Native.runtimeconfig.json') -Raw | ConvertFrom-Json
    if ($runtime.runtimeOptions.tfm -ne 'net11.0') { throw 'The Windows service package must target .NET 11.' }
    $files = @(Get-ChildItem -LiteralPath $source -File -Recurse | Sort-Object FullName)
    $digestInput = [Text.StringBuilder]::new()
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($source, $file.FullName).Replace('\', '/')
        [void]$digestInput.Append("$relative`0$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant())`n")
    }
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($digestInput.ToString())))
    if ($files.Count -ne $component[0].payloadFileCount -or $digest -ne $component[0].payloadSha256) {
        throw 'The packaged service payload does not match its release manifest.'
    }
    Copy-Item -Path (Join-Path $source '*') -Destination $releaseDir -Recurse -Force
} else {
    dotnet publish $ProjectPath -c $Configuration -r win-x64 --self-contained true -o $releaseDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
}

$exePath = Join-Path $releaseDir 'Yumlog.Native.exe'
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "Expected service executable was not created: $exePath"
}
if (-not [Diagnostics.EventLog]::SourceExists('Yumlog.APIM.Service')) {
    [Diagnostics.EventLog]::CreateEventSource('Yumlog.APIM.Service', 'Application')
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$previous = if ($existing) { Get-CimInstance Win32_Service -Filter "Name='$ServiceName'" } else { $null }
$wasRunning = $existing -and $existing.Status -eq 'Running'
$accountSid = if (-not $previous) { 'S-1-5-19' } elseif ($previous.StartName -eq 'LocalSystem') { 'S-1-5-18' } else {
    ([Security.Principal.NTAccount]::new($previous.StartName)).Translate([Security.Principal.SecurityIdentifier]).Value
}
$configDir = Join-Path $StateDir 'config'
$dataDir = Join-Path $StateDir 'data'
$settingsPath = Join-Path $configDir 'service.json'
New-Item -ItemType Directory -Path $configDir, $dataDir -Force | Out-Null
# Configuration and data survive every upgrade/uninstall. A new installation
# runs without administrator privileges; existing service accounts are retained.
foreach ($directory in @($configDir, $dataDir)) {
    & icacls.exe $directory /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not protect service directory: $directory" }
}
if ($accountSid -ne 'S-1-5-18') {
    & icacls.exe $configDir /grant "*${accountSid}:(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not grant service account configuration access.' }
    & icacls.exe $dataDir /grant "*${accountSid}:(OI)(CI)M" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not grant service account data access.' }
}
if ($ClientSid -and $ClientSid -ne $accountSid) {
    foreach ($directory in @($configDir, $dataDir)) {
        & icacls.exe $directory /grant "*${ClientSid}:(OI)(CI)RX" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not grant the selected local client read access.' }
    }
}
if (-not (Test-Path -LiteralPath $settingsPath)) {
    $settings = Get-Content -LiteralPath (Join-Path $releaseDir 'appsettings.json') -Raw | ConvertFrom-Json -AsHashtable
    # Migrate the former in-place service configuration on the first upgrade.
    $oldSettings = $null
    if ($previous -and $previous.PathName -match '--settings\s+"([^"]+)"') {
        $oldSettings = $Matches[1]
    } elseif ($previous -and $previous.PathName -match '^"([^"]+)"') {
        $oldSettings = Join-Path (Split-Path -Parent $Matches[1]) 'appsettings.json'
    }
    if ($oldSettings) {
        if (Test-Path -LiteralPath $oldSettings) {
            $old = Get-Content -LiteralPath $oldSettings -Raw | ConvertFrom-Json -AsHashtable
            foreach ($key in $old.Keys) { $settings[$key] = $old[$key] }
        }
    }
    if (-not $settings.Protocols) { $settings.Protocols = @{ AllowedRoots = @(); EnableWrites = $false } }
    if (-not $settings.Protocols.DataDirectory) { $settings.Protocols.DataDirectory = $dataDir }
    if (-not $settings.Auth) { $settings.Auth = @{} }
    if (-not $settings.Auth.ApiKey) { $settings.Auth.ApiKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant() }
    $settings | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $settingsPath -Encoding UTF8
}
$operatorSettings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json -AsHashtable
if (-not $operatorSettings.Backends) { $operatorSettings.Backends = @{} }
if (-not $operatorSettings.Backends.OmniParser) { $operatorSettings.Backends.OmniParser = @{} }
if ([string]::IsNullOrWhiteSpace($operatorSettings.Backends.OmniParser.Origin) -or
    $operatorSettings.Backends.OmniParser.Origin -eq 'http://127.0.0.1:9157') {
    $operatorSettings.Backends.OmniParser.Origin = 'http://127.0.0.1:8000'
}
if (-not $operatorSettings.WingenImage) { $operatorSettings.WingenImage = @{} }
if ($operatorSettings.WingenImage.OmniParserEndpoint -eq 'http://127.0.0.1:9157') {
    $operatorSettings.WingenImage.OmniParserEndpoint = 'http://127.0.0.1:5118/omniparser'
}
if ($operatorSettings.WingenImage.LocalModelEndpoint -eq 'http://127.0.0.1:11434') {
    $operatorSettings.WingenImage.LocalModelEndpoint = 'http://127.0.0.1:5118/ollama'
}
$operatorSettings | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $settingsPath -Encoding UTF8
$binPath = "`"$exePath`" --apim --urls `"$Urls`" --settings `"$settingsPath`" --Service:Name `"$ServiceName`""

$created = $false
try {
    if ($existing) {
        if ($existing.Status -ne 'Stopped') {
            Stop-Service -Name $ServiceName
            $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds($TimeoutSec))
        }
        & sc.exe config $ServiceName binPath= $binPath
    } else {
        & sc.exe create $ServiceName binPath= $binPath start= auto obj= 'NT AUTHORITY\LocalService' DisplayName= 'Yumlog APIM Service'
    }
    if ($LASTEXITCODE -ne 0) { throw "sc.exe failed with exit code $LASTEXITCODE." }
    $created = -not $existing
    & sc.exe description $ServiceName 'Local Yumlog APIM, ACP stdio bridge, plugin API, and MCP transports.'
    if ($LASTEXITCODE -ne 0) { throw "sc.exe description failed with exit code $LASTEXITCODE." }
    if (-not $NoStart) {
        & (Join-Path $PSScriptRoot 'Start-YumlogAPIMService.ps1') -ServiceName $ServiceName -HealthUrl ($Urls.TrimEnd('/') + '/health') -TimeoutSec $TimeoutSec
    }
} catch {
    $failure = $_
    if ($previous) {
        $current = Get-Service -Name $ServiceName
        if ($current.Status -ne 'Stopped') { Stop-Service -Name $ServiceName; $current.WaitForStatus('Stopped', [TimeSpan]::FromSeconds($TimeoutSec)) }
        & sc.exe config $ServiceName binPath= $previous.PathName
        if ($LASTEXITCODE -ne 0) { throw "Upgrade failed and rollback could not restore the former binary path. Original error: $failure" }
        & sc.exe description $ServiceName ([string]$previous.Description)
        if ($LASTEXITCODE -ne 0) { Write-Warning 'The binary path was restored, but the prior service description could not be restored.' }
        if ($wasRunning) { Start-Service -Name $ServiceName }
    } elseif ($created) {
        $current = Get-Service -Name $ServiceName
        if ($current.Status -ne 'Stopped') { Stop-Service -Name $ServiceName; $current.WaitForStatus('Stopped', [TimeSpan]::FromSeconds($TimeoutSec)) }
        & sc.exe delete $ServiceName
        if ($LASTEXITCODE -ne 0) { throw "Installation failed and the new service registration could not be removed. Original error: $failure" }
    }
    throw $failure
}

Write-Host "Yumlog APIM service installed: $ServiceName"
Write-Host "Executable: $exePath"
Write-Host "URLs: $Urls"
Write-Host "Persistent configuration: $settingsPath (API key is not printed)"
Write-Host "Persistent data: $dataDir"
Write-Host 'Previous releases and all service data were retained. No ACP runtime is enabled automatically.'
