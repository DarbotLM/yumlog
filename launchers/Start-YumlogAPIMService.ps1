[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_.-]+$')][string]$ServiceName = 'Yumlog.APIM.Service',
    [string]$HealthUrl = 'http://127.0.0.1:5118/health',
    [int]$TimeoutSec = 30,
    [switch]$SkipHealthCheck
)

$ErrorActionPreference = 'Stop'

$service = Get-Service -Name $ServiceName -ErrorAction Stop
if ($service.Status -ne 'Running') {
    Start-Service -Name $ServiceName
    $service.WaitForStatus('Running', [TimeSpan]::FromSeconds($TimeoutSec))
}

Write-Host "$ServiceName status: $((Get-Service -Name $ServiceName).Status)"

if ($SkipHealthCheck) {
    return
}

$deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSec)
do {
    try {
        $health = Invoke-RestMethod -Uri $HealthUrl -TimeoutSec 2
        if ($health.status -ne 'healthy' -or $health.service -notin @('Yumlog.Native', 'Yumlog.APIM.Service')) {
            throw 'The health endpoint did not identify a healthy Yumlog APIM service.'
        }
        $expectedProcess = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").ProcessId
        $versionUrl = [Uri]::new([Uri]$HealthUrl, '/version').AbsoluteUri
        $version = Invoke-RestMethod -Uri $versionUrl -TimeoutSec 2
        if ($version.processId -ne $expectedProcess) { throw 'Health belongs to a different process than the installed service.' }
        Write-Host "Health: $($health.status) at $($health.utc)"
        return
    } catch {
        Start-Sleep -Seconds 1
    }
} while ([DateTimeOffset]::UtcNow -lt $deadline)

throw "Service started, but its health/version checks failed before timeout: $HealthUrl"
