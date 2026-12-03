[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Paperboy', 'YumlogNpuEmulator')]
    [string]$Product,
    [Parameter(Mandatory)]
    [string]$PayloadPath,
    [Parameter(Mandatory)]
    [string]$Version,
    [string]$OutputRoot,
    [switch]$NoSign
)

$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must be MAJOR.MINOR.PATCH: $Version"
}

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$payload = (Resolve-Path -LiteralPath $PayloadPath).Path
if (-not (Test-Path -LiteralPath $payload -PathType Container)) {
    throw "MSIX payload must be a directory: $payload"
}
$definition = switch ($Product) {
    'Paperboy' {
        @{
            Identity = 'DarbotLabs.Paperboy'
            Display = 'Paperboy'
            Exe = 'Paperboy.exe'
            AppId = 'PaperboyDesktop'
            Description = 'Yumlog Paperboy card-container for bundle, agent-card, model, and APIM workflows.'
        }
    }
    'YumlogNpuEmulator' {
        @{
            Identity = 'DarbotLabs.YumlogNpuEmulator'
            Display = 'Yumlog NPU Emulator'
            Exe = 'yumlog-npu-emulator.exe'
            AppId = 'YumlogNpuEmulator'
            Description = 'Yumlog NPU emulator card-container for readiness, provisioning, recognition, and trace capture.'
        }
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $payload $definition.Exe) -PathType Leaf)) {
    throw "Expected executable is missing from payload: $($definition.Exe)"
}
if (-not $OutputRoot) {
    $OutputRoot = Join-Path $repoRoot "dist\$Product"
}
[IO.Directory]::CreateDirectory($OutputRoot) | Out-Null
$layout = Join-Path $OutputRoot 'layout'
if (Test-Path -LiteralPath $layout) {
    Remove-Item -LiteralPath $layout -Recurse -Force
}
[IO.Directory]::CreateDirectory((Join-Path $layout 'Assets')) | Out-Null
$payloadItems = Get-ChildItem -LiteralPath $payload
if ($Product -eq 'YumlogNpuEmulator') {
    # A Cargo release directory also contains compiler caches and link artifacts.
    # Package the executable and CEF runtime without bundling those build outputs.
    $cargoDirectories = @('build', 'deps', 'examples', 'incremental', '.fingerprint')
    $linkExtensions = @('.d', '.pdb', '.rlib', '.rmeta', '.lib', '.exp')
    $payloadItems = $payloadItems | Where-Object {
        if ($_.PSIsContainer) { $_.Name -notin $cargoDirectories }
        else { $_.Extension -notin $linkExtensions -and $_.Name -notlike '.cargo-*' -and $_.Name -ne 'CMakeLists.txt' }
    }
}
foreach ($item in $payloadItems) {
    Copy-Item -LiteralPath $item.FullName -Destination $layout -Recurse -Force
}
$assetRoot = Join-Path $repoRoot 'apps\Yumlog.Native\Assets'
Copy-Item -LiteralPath @(
    (Join-Path $assetRoot 'StoreLogo.png'),
    (Join-Path $assetRoot 'Square44x44Logo.png'),
    (Join-Path $assetRoot 'Square150x150Logo.png')
) -Destination (Join-Path $layout 'Assets') -Force

$publisher = 'CN=Darbot Labs'
$manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
 xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
 xmlns:uap10="http://schemas.microsoft.com/appx/manifest/uap/windows10/10"
 xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
 IgnorableNamespaces="uap uap10 rescap">
 <Identity Name="$($definition.Identity)" Publisher="$publisher" Version="$Version.0" ProcessorArchitecture="x64" />
 <Properties><DisplayName>$($definition.Display)</DisplayName><PublisherDisplayName>Darbot Labs</PublisherDisplayName><Logo>Assets\StoreLogo.png</Logo></Properties>
 <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.22621.0" MaxVersionTested="10.0.26226.0" /></Dependencies>
 <Resources><Resource Language="en-us" /></Resources>
 <Applications><Application Id="$($definition.AppId)" Executable="$($definition.Exe)" EntryPoint="Windows.FullTrustApplication"
  uap10:RuntimeBehavior="packagedClassicApp" uap10:TrustLevel="mediumIL">
  <uap:VisualElements DisplayName="$($definition.Display)" Description="$($definition.Description)" BackgroundColor="transparent"
   Square150x150Logo="Assets\Square150x150Logo.png" Square44x44Logo="Assets\Square44x44Logo.png" />
 </Application></Applications>
 <Capabilities><rescap:Capability Name="runFullTrust" /></Capabilities>
</Package>
"@
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest, [Text.UTF8Encoding]::new($false))

function Find-SdkTool([string]$Name) {
    $root = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $tool = Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop |
        Sort-Object Name -Descending |
        ForEach-Object { Join-Path $_.FullName "x64\$Name" } |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $tool) { throw "$Name was not found in the Windows SDK." }
    return $tool
}

$package = Join-Path $OutputRoot "$($definition.Identity)_${Version}.0_x64.msix"
if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package -Force }
& (Find-SdkTool 'makeappx.exe') pack /d $layout /p $package /o
if ($LASTEXITCODE -ne 0) { throw "MSIX packaging failed for $Product." }

if (-not $NoSign) {
    $certificate = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object { $_.Subject -eq $publisher -and $_.HasPrivateKey } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $certificate) {
        $certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject $publisher `
            -FriendlyName "$Product MSIX Code Signing" -CertStoreLocation Cert:\CurrentUser\My `
            -KeyExportPolicy Exportable -KeyUsage DigitalSignature -HashAlgorithm SHA256
    }
    $certificatePath = Join-Path $OutputRoot "$($definition.Identity).cer"
    Export-Certificate -Cert $certificate -FilePath $certificatePath -Force | Out-Null
    Import-Certificate -FilePath $certificatePath -CertStoreLocation Cert:\CurrentUser\TrustedPeople | Out-Null
    Import-Certificate -FilePath $certificatePath -CertStoreLocation Cert:\CurrentUser\Root | Out-Null
    & (Find-SdkTool 'signtool.exe') sign /fd SHA256 /sha1 $certificate.Thumbprint $package
    if ($LASTEXITCODE -ne 0) { throw "MSIX signing failed for $Product." }
}

[pscustomobject]@{ Product = $Product; Version = $Version; Package = $package; Executable = (Join-Path $payload $definition.Exe) }
