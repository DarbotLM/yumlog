#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$ProjectPath = (Join-Path $PSScriptRoot '..\apps\Yumlog.Native\Yumlog.Native.fsproj'),
    [string]$BaseUrl = "http://127.0.0.1:5119",
    [string]$ApiKey = "local-roundtrip-key",
    [int]$TimeoutSec = 30,
    [string]$OutDir = (Join-Path $PSScriptRoot '..\Scratchpad\apim-roundtrip'),
    [ValidateSet('', 'normal', 'exit', 'malformed', 'timeout', 'nonreading')]
    [string]$LifecycleFixture = '',
    [string]$FixtureRoot = ''
)

$ErrorActionPreference = "Stop"

if ($LifecycleFixture) {
    # Test-only ACP peer: its prompt creates a sleeping child, never a model query.
    $sessionId = if ($LifecycleFixture -eq 'nonreading') { 'fixture-' + ('x' * 8192) } else { 'fixture-tree' }
    $clientVersion = ''
    while ($null -ne ($line = [Console]::In.ReadLine())) {
        $request = $line | ConvertFrom-Json
        $result = switch ($request.method) {
            'initialize' {
                $clientVersion = $request.params.clientInfo.version
                @{ protocolVersion = 1; agentCapabilities = @{ loadSession = $true }; authMethods = @() }
            }
            'session/new' { @{ sessionId = $sessionId } }
            'session/prompt' {
                $childStart = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
                $childStart.UseShellExecute = $false
                $childStart.CreateNoWindow = $true
                foreach ($arg in @('-NoProfile', '-Command', 'Start-Sleep -Seconds 120')) { $childStart.ArgumentList.Add($arg) }
                $child = [Diagnostics.Process]::Start($childStart)
                @{ runtimePid = $PID; childPid = $child.Id; clientVersion = $clientVersion } |
                    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $FixtureRoot "owned-$LifecycleFixture.json")
                if ($LifecycleFixture -eq 'malformed') { [Console]::Out.WriteLine('not-json'); Start-Sleep -Seconds 120; exit 1 }
                if ($LifecycleFixture -eq 'timeout') { Start-Sleep -Seconds 120; exit 1 }
                @{ stopReason = 'end_turn' }
            }
            default { @{} }
        }
        if ($null -ne $request.id) {
            [Console]::Out.WriteLine((@{ jsonrpc = '2.0'; id = $request.id; result = $result } | ConvertTo-Json -Depth 20 -Compress))
        }
        if ($request.method -eq 'session/prompt') {
            if ($LifecycleFixture -eq 'nonreading') { Start-Sleep -Seconds 120; exit 0 }
            if ($LifecycleFixture -eq 'exit') { exit 0 }
        }
    }
    exit 0
}

$uri = [Uri]$BaseUrl
if (-not $uri.IsLoopback -or $uri.Scheme -ne 'http' -or $uri.AbsolutePath -ne '/' -or $uri.Query -or $uri.Fragment -or $uri.UserInfo) {
    throw 'BaseUrl must be an HTTP loopback origin, for example http://127.0.0.1:5118.'
}
$BaseUrl = $BaseUrl.TrimEnd('/')
if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains $uri.Port) {
    throw "Port $($uri.Port) is already in use; choose an unused loopback port."
}
if ([string]::IsNullOrWhiteSpace($ApiKey)) {
    throw 'ApiKey must not be empty.'
}
$projectDirectory = Split-Path -Parent (Resolve-Path -LiteralPath $ProjectPath).Path
$assemblyPath = Join-Path (& (Join-Path $PSScriptRoot 'Get-YumlogBuildOutput.ps1') -Project (Resolve-Path -LiteralPath $ProjectPath).Path -Configuration Release) 'Yumlog.Native.dll'
if (-not (Test-Path -LiteralPath $assemblyPath)) {
    throw "Build the APIM project in Release before running this test: $ProjectPath"
}
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$artifactPath = Join-Path $OutDir "apim-roundtrip-$stamp.json"
$previousApiKey = $env:YUMLOG_APIM_API_KEY
$process = $null
$http = [Net.Http.HttpClient]::new()
$http.Timeout = [TimeSpan]::FromSeconds($TimeoutSec)
$streams = [Collections.Generic.List[object]]::new()
$ownedFixtureProcesses = [Collections.Generic.List[Diagnostics.Process]]::new()
$regressions = [ordered]@{}
$testRoot = Join-Path ([IO.Path]::GetFullPath($OutDir)) ("protocol-fixture-$stamp-$([guid]::NewGuid().ToString('N'))")
New-Item -ItemType Directory -Path $testRoot | Out-Null
$settingsPath = Join-Path $testRoot 'settings.json'
$sourcePath = Join-Path $testRoot 'frame.json'
'{"frameIndex":7,"timestamp":1234}' | Set-Content -LiteralPath $sourcePath -NoNewline
$fixtureExe = Join-Path $PSHOME 'pwsh.exe'
$fixtureScript = Join-Path $PSScriptRoot 'Test-YumlogAgentProtocol.ps1'
$settings = @{
    Protocols = @{ AllowedRoots = @($testRoot); DataDirectory = $testRoot; EnableWrites = $true }
    WingenImage = @{ EnableProvisioning = $false; EnableOmniParser = $false; EnableLocalReview = $false }
    Acp = @{
        DefaultRuntime = 'fixture'; AllowedWorkingDirectories = @($testRoot); RequestTimeoutSeconds = 2
        Runtimes = @{
            fixture = @{ Executable = $fixtureExe; Arguments = @('-NoProfile', '-File', $fixtureScript, '-AcpFixture'); WorkingDirectory = $testRoot }
            missing = @{ Executable = (Join-Path $testRoot 'missing.exe') }
            granted = @{ Executable = $fixtureExe; Arguments = @('-NoProfile', '-File', $fixtureScript, '-AcpFixture'); WorkingDirectory = $testRoot; AllowedPermissionKinds = @('read') }
        }
    }
}
foreach ($mode in @('normal', 'exit', 'malformed', 'timeout', 'nonreading')) {
    $settings.Acp.Runtimes[$mode] = @{
        Executable = $fixtureExe
        Arguments = @('-NoProfile', '-File', $PSCommandPath, '-LifecycleFixture', $mode, '-FixtureRoot', $testRoot)
        WorkingDirectory = $testRoot
    }
}
$settings | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $settingsPath
$releaseVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($assemblyPath).ProductVersion.Split('+')[0]
$invalidIds = @(
    @{ name = 'object'; value = @{ invalid = 1 } },
    @{ name = 'array'; value = @('invalid') },
    @{ name = 'boolean'; value = $true },
    @{ name = 'fractional'; value = 1.5 }
)

function Assert-Protocol([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Invoke-Protocol([string]$Path, $Body, [hashtable]$ExtraHeaders = @{}, [int]$Status = 200) {
    $h = @{ Authorization = "Bearer $ApiKey"; Accept = 'application/json' }
    foreach ($key in $ExtraHeaders.Keys) { $h[$key] = $ExtraHeaders[$key] }
    $r = Invoke-WebRequest -Method Post -Uri "$BaseUrl$Path" -Headers $h -ContentType 'application/json' -Body ($Body | ConvertTo-Json -Depth 30 -Compress) -SkipHttpErrorCheck -TimeoutSec $TimeoutSec
    Assert-Protocol ($r.StatusCode -eq $Status) "$Path expected HTTP $Status, received $($r.StatusCode): $($r.Content)"
    return $r
}
function Rpc([string]$Method, $Params = @{}, $Id = 1) { return @{ jsonrpc = '2.0'; id = $Id; method = $Method; params = $Params } }
function Open-Stream([string]$Path, [hashtable]$ExtraHeaders = @{}) {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, "$BaseUrl$Path")
    $request.Headers.Add('Accept', 'text/event-stream')
    $request.Headers.Add('Authorization', "Bearer $ApiKey")
    foreach ($key in $ExtraHeaders.Keys) { $request.Headers.Add($key, [string]$ExtraHeaders[$key]) }
    $response = $http.SendAsync($request, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
    Assert-Protocol ($response.StatusCode -eq 200) "SSE open failed: $($response.StatusCode)"
    $reader = [IO.StreamReader]::new($response.Content.ReadAsStream())
    $stream = @{ Reader = $reader; Response = $response; Request = $request }
    $streams.Add($stream)
    return $stream
}
function Read-Event($Stream, [string]$Expected) {
    $kind = ''
    $data = ''
    while ($true) {
        $line = $Stream.Reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($TimeoutSec)).GetAwaiter().GetResult()
        if ($null -eq $line) { throw "SSE ended while waiting for $Expected." }
        if ($line.StartsWith('event: ')) { $kind = $line.Substring(7) }
        elseif ($line.StartsWith('data: ')) { $data = $line.Substring(6) }
        elseif ($line -eq '' -and $kind -eq $Expected) { return $data }
    }
}
function New-Acp([string]$Runtime = 'fixture') {
    $r = Invoke-Protocol '/acp' (Rpc 'initialize' @{ protocolVersion = 1; clientCapabilities = @{}; _meta = @{ 'yumlog.runtime' = $Runtime } })
    Assert-Protocol (($r.Content | ConvertFrom-Json).result.protocolVersion -eq 1) 'ACP version negotiation failed.'
    Assert-Protocol (($r.Content | ConvertFrom-Json).result.agentInfo.version -eq $releaseVersion) 'ACP agentInfo version differs from its assembly.'
    return @{ 'X-Yumlog-ACP-Connection' = [string]$r.Headers.'X-Yumlog-ACP-Connection'[0] }
}
function Assert-RpcError($Reply, [int]$Code, $ExpectedId = $null) {
    Assert-Protocol ($Reply.jsonrpc -eq '2.0' -and $Reply.PSObject.Properties.Name -contains 'id' -and
        $Reply.id -ceq $ExpectedId -and $Reply.error.code -eq $Code -and $null -eq $Reply.result) "Incorrect JSON-RPC error: $($Reply | ConvertTo-Json -Compress -Depth 10)"
}
function Read-OwnedFixture([string]$Mode) {
    $record = Get-Content -LiteralPath (Join-Path $testRoot "owned-$Mode.json") -Raw | ConvertFrom-Json
    Assert-Protocol ($record.clientVersion -eq $releaseVersion) 'ACP runtime clientInfo version differs from its assembly.'
    foreach ($ownedId in @($record.runtimePid, $record.childPid)) {
        $owned = Get-Process -Id $ownedId -ErrorAction SilentlyContinue
        if ($owned) { $null = $owned.Handle; $ownedFixtureProcesses.Add($owned) }
    }
    return $record
}
function Assert-OwnedExited($Record) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $alive = @(Get-Process -Id $Record.runtimePid, $Record.childPid -ErrorAction SilentlyContinue)
        if ($alive.Count -eq 0) { return }
        Start-Sleep -Milliseconds 20
    } while ($watch.Elapsed.TotalSeconds -lt 2)
    throw "Owned runtime/descendant survived cleanup: $($alive.Id -join ',')."
}
function New-TreeConnection([string]$Mode) {
    $connection = New-Acp $Mode
    $sid = ((Invoke-Protocol '/acp' (Rpc 'session/new' @{ cwd = $testRoot; mcpServers = @() }) $connection).Content | ConvertFrom-Json).result.sessionId
    $expected = switch ($Mode) { 'malformed' { 502 }; 'timeout' { 504 }; default { 200 } }
    $reply = (Invoke-Protocol '/acp' (Rpc 'session/prompt' @{ sessionId = $sid; prompt = @(@{ type = 'text'; text = 'spawn-test-descendant' }) }) $connection $expected).Content | ConvertFrom-Json
    if ($expected -ne 200) { Assert-RpcError $reply -32000 1 }
    else { Assert-Protocol ($reply.result.stopReason -eq 'end_turn') 'Descendant fixture prompt failed.' }
    return @{ Headers = $connection; Session = $sid; Owned = (Read-OwnedFixture $Mode) }
}
function Start-CancelFlood($Connection) {
    $requests = [Collections.Generic.List[object]]::new()
    for ($i = 0; $i -lt 80; $i++) {
        $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, "$BaseUrl/acp")
        $request.Headers.Add('Authorization', "Bearer $ApiKey")
        $request.Headers.Add('X-Yumlog-ACP-Connection', $Connection.Headers.'X-Yumlog-ACP-Connection')
        $body = @{ jsonrpc = '2.0'; method = 'session/cancel'; params = @{ sessionId = $Connection.Session } } | ConvertTo-Json -Compress
        $request.Content = [Net.Http.StringContent]::new($body, [Text.Encoding]::UTF8, 'application/json')
        $requests.Add(@{ Request = $request; Task = $http.SendAsync($request) })
    }
    return ,$requests
}
function Complete-CancelFlood($Flood) {
    $failed = 0
    $timeouts = 0
    foreach ($entry in $Flood) {
        $response = $entry.Task.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        try {
            if ([int]$response.StatusCode -eq 202) { continue }
            $failed++
            if ([int]$response.StatusCode -eq 504) { $timeouts++ }
            Assert-Protocol ([int]$response.StatusCode -in @(400, 404, 502, 504)) "Cancellation failed with unexpected HTTP $($response.StatusCode)."
            $reply = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
            Assert-Protocol ($reply.error.code -in @(-32000, -32002)) 'Cancellation failure was not an explicit protocol error.'
            Assert-RpcError $reply $reply.error.code
        } finally { $response.Dispose(); $entry.Request.Dispose() }
    }
    Assert-Protocol ($failed -gt 0) 'Non-reading runtime did not backpressure any cancellation writes.'
    return @{ total = $Flood.Count; failed = $failed; timeouts = $timeouts }
}
function Test-ImageWritePolicy([bool]$EnableWrites, [string]$DataDirectory, [int]$ExpectedStatus) {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $policyUrl = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
    $listener.Stop()
    $policyStart = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $policyStart.UseShellExecute = $false
    $policyStart.CreateNoWindow = $true
    $policyStart.RedirectStandardInput = $true
    $policyStart.WorkingDirectory = $projectDirectory
    foreach ($arg in @($assemblyPath, '--apim', '--urls', $policyUrl, '--settings', $settingsPath,
        '--Service:StopOnStdinClose', 'true', '--Protocols:EnableWrites', $EnableWrites.ToString(),
        '--Protocols:DataDirectory', $DataDirectory, '--WingenImage:EnableProvisioning', 'true')) {
        $policyStart.ArgumentList.Add($arg)
    }
    $policyProcess = [Diagnostics.Process]::Start($policyStart)
    try {
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSec)
        $ready = $false
        do {
            try { $null = Invoke-RestMethod "$policyUrl/health" -TimeoutSec 2; $ready = $true; break }
            catch { Start-Sleep -Milliseconds 100 }
        } while ([DateTimeOffset]::UtcNow -lt $deadline)
        Assert-Protocol $ready 'Image policy fixture did not start.'
        Assert-Protocol ((Invoke-RestMethod "$policyUrl/version").processId -eq $policyProcess.Id) 'Image policy fixture PID mismatch.'
        $status = Invoke-RestMethod -Method Post -Uri "$policyUrl/api/operations/wingen.image.status" -Headers @{ 'X-Yumlog-APIM-Key' = $ApiKey } `
            -ContentType 'application/json' -Body '{}' -TimeoutSec $TimeoutSec
        Assert-Protocol ($status.executed -and $status.result.providers.Count -gt 0 -and -not $status.result.provisioningAttempted -and
            $status.result.servicePolicy.enableWrites -eq $EnableWrites) 'Read-only image status requires writes or attempted model provisioning.'
        foreach ($name in @('analyze', 'describe', 'provision')) {
            $arguments = if ($name -eq 'provision') { @{ feature = 'all' } } else { @{ imageBase64 = 'bm90LWFuLWltYWdl'; review = $false; omniParser = $false } }
            $reply = Invoke-WebRequest -Method Post -Uri "$policyUrl/api/operations/wingen.image.$name" -Headers @{ 'X-Yumlog-APIM-Key' = $ApiKey } `
                -ContentType 'application/json' -Body ($arguments | ConvertTo-Json -Compress) -SkipHttpErrorCheck -TimeoutSec $TimeoutSec
            Assert-Protocol ($reply.StatusCode -eq $ExpectedStatus -and ($reply.Content | ConvertFrom-Json).error) "Image $name did not enforce write policy before invoking the SDK."
        }
        $policyProcess.StandardInput.Close()
        Assert-Protocol ($policyProcess.WaitForExit(5000) -and $policyProcess.ExitCode -eq 0) 'Image policy fixture did not shut down cleanly.'
    } finally {
        if (-not $policyProcess.HasExited) { $policyProcess.Kill($true); $policyProcess.WaitForExit() }
        $policyProcess.Dispose()
    }
}
try {
    $env:YUMLOG_APIM_API_KEY = $ApiKey
    # Launch the built host directly so the PID we stop is the actual server, not dotnet run.
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.WorkingDirectory = $projectDirectory
    foreach ($arg in @($assemblyPath, '--apim', '--urls', $BaseUrl, '--settings', $settingsPath, '--Service:StopOnStdinClose', 'true')) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSec)
    $health = $null
    do {
        try {
            $health = Invoke-RestMethod -Uri "$BaseUrl/health" -TimeoutSec 2
            break
        } catch {
            Start-Sleep -Milliseconds 500
        }
    } while ([DateTimeOffset]::UtcNow -lt $deadline)

    if (-not $health) {
        throw "APIM service did not become healthy at $BaseUrl/health within $TimeoutSec seconds."
    }
    $version = Invoke-RestMethod -Uri "$BaseUrl/version"
    if ($version.processId -ne $process.Id) {
        throw 'The responding APIM service is not the process started by this test.'
    }

    $headers = @{ "X-Yumlog-APIM-Key" = $ApiKey }
    $capabilities = Invoke-RestMethod -Uri "$BaseUrl/capabilities" -Headers $headers
    $resources = Invoke-RestMethod -Uri "$BaseUrl/acp/resources" -Headers $headers
    $tools = Invoke-RestMethod -Uri "$BaseUrl/acp/tools" -Headers $headers
    $prompts = Invoke-RestMethod -Uri "$BaseUrl/acp/prompts" -Headers $headers
    $routes = Invoke-RestMethod -Uri "$BaseUrl/apim/routes" -Headers $headers
    $imageNames = @('wingen.image.status', 'wingen.image.provision', 'wingen.image.analyze', 'wingen.image.describe')
    $npuNames = @(
        'yumlog.npu.features', 'yumlog.npu.state', 'yumlog.npu.ensureReady',
        'yumlog.npu.probe', 'yumlog.npu.models', 'yumlog.npu.traces',
        'yumlog.npu.recognize'
    )
    $protocols = Invoke-RestMethod -Uri "$BaseUrl/protocols" -Headers $headers
    Assert-Protocol ($protocols.wingen_image.maxUploadBytes -eq 524288 -and -not $protocols.wingen_image.automaticProvisioning) 'Image protocol discovery or upload limit is incorrect.'
    $imageTools = ((Invoke-Protocol '/mcp' (Rpc 'tools/list')).Content | ConvertFrom-Json).result.tools
    foreach ($name in $imageNames) {
        Assert-Protocol ($imageTools.name -contains $name -and $protocols.wingen_image.operations -contains $name) "Image operation $name is not discoverable."
        Assert-Protocol ($routes.payload.routes.acpTool -contains $name -and $tools.payload.tools.name -contains $name) "Image operation $name is missing from APIM routes/tools."
    }
    foreach ($name in $npuNames) {
        Assert-Protocol ($imageTools.name -contains $name -and $routes.payload.routes.acpTool -contains $name) "NPU operation $name is not discoverable through MCP and APIM."
    }
    $npuState = ((Invoke-Protocol '/mcp' (Rpc 'tools/call' @{ name = 'yumlog.npu.state'; arguments = @{} })).Content | ConvertFrom-Json).result.content[0].text | ConvertFrom-Json
    Assert-Protocol ($npuState.name -eq 'TextRecognizer' -and $npuState.target -eq 'npu-emulated-cpu') 'The APIM-owned NPU state contract is incorrect.'
    foreach ($provider in @('ollama', 'omniparser', 'foundry_local')) {
        $providerRoot = Invoke-RestMethod -Uri "$BaseUrl/$provider" -Headers $headers
        Assert-Protocol ($providerRoot.provider -eq $provider -and $providerRoot.root -eq "/$provider") "Provider root /$provider is not APIM-owned."
    }
    $activity = Invoke-RestMethod -Method Post -Uri "$BaseUrl/activity" -Headers $headers -ContentType 'application/json' -Body (@{
        type = 'message'; id = 'activity-1'; channelId = 'test'; from = @{ id = 'client' }; conversation = @{ id = 'local' }
        channelData = @{ operation = 'yumlog.npu.models'; arguments = @{} }
    } | ConvertTo-Json -Depth 10 -Compress)
    Assert-Protocol ($activity.type -eq 'message' -and $activity.replyToId -eq 'activity-1' -and $activity.channelData.result[0].id -eq 'text-recognizer-ocr-v1') 'Activity protocol did not dispatch to the embedded NPU operation.'
    foreach ($transport in @('direct', 'route', 'mcp')) {
        $statusReply = switch ($transport) {
            'direct' { ((Invoke-Protocol '/api/operations/wingen.image.status' @{}).Content | ConvertFrom-Json).result }
            'route' { ((Invoke-Protocol '/apim/routes/invoke' @{ route = '/api/operations/wingen.image.status'; arguments = @{} }).Content | ConvertFrom-Json).payload.result }
            'mcp' { (((Invoke-Protocol '/mcp' (Rpc 'tools/call' @{ name = 'wingen.image.status'; arguments = @{} })).Content | ConvertFrom-Json).result.content[0].text | ConvertFrom-Json) }
        }
        Assert-Protocol ($statusReply.providers.Count -gt 0 -and $statusReply.servicePolicy.maxUploadBytes -eq 524288 -and -not $statusReply.servicePolicy.automaticProvisioning) "Image status through $transport did not return real provider diagnostics and service policy."
    }
    Assert-Protocol (-not (Test-Path -LiteralPath (Join-Path $testRoot 'WingenImage'))) 'Image status unexpectedly wrote job data.'
    Invoke-Protocol '/api/operations/wingen.image.status' @{ path = $sourcePath } @{} 400 | Out-Null
    Invoke-Protocol '/api/operations/wingen.image.provision' @{} @{} 400 | Out-Null
    Invoke-Protocol '/api/operations/wingen.image.provision' @{ feature = 'invalid' } @{} 400 | Out-Null
    foreach ($feature in @('ocr', 'description', 'all')) {
        Invoke-Protocol '/api/operations/wingen.image.provision' @{ feature = $feature } @{} 403 | Out-Null
    }
    $provisionMcp = (Invoke-Protocol '/mcp' (Rpc 'tools/call' @{ name = 'wingen.image.provision'; arguments = @{ feature = 'all' } })).Content | ConvertFrom-Json
    Assert-Protocol ($provisionMcp.result.isError) 'MCP image provisioning denial was presented as success.'
    foreach ($name in @('analyze', 'describe')) {
        $imagePath = "/api/operations/wingen.image.$name"
        foreach ($invalid in @(
            @{},
            @{ path = $sourcePath; imageBase64 = 'AAAA' },
            @{ imageBase64 = $null },
            @{ imageBase64 = 'not base64!' },
            @{ imageBase64 = 'data:image/png;base64,AAAA' },
            @{ imageBase64 = 'AA== ' },
            @{ imageBase64 = 'AB==' },
            @{ imageBase64 = 'AAAA'; fileName = '..\image.png' },
            @{ imageBase64 = 'AAAA'; fileName = 'C:\image.png' },
            @{ path = $sourcePath; fileName = 'image.png' },
            @{ imageBase64 = 'AAAA'; review = 'false' },
            @{ imageBase64 = 'AAAA'; omniParser = 0 },
            @{ imageBase64 = 'AAAA'; review = $null },
            @{ imageBase64 = 'AAAA'; gridCellSize = 0 },
            @{ imageBase64 = 'AAAA'; gridCellSize = 1025 },
            @{ imageBase64 = 'AAAA'; gridCellSize = 8.5 },
            @{ imageBase64 = 'AAAA'; gridCellSize = '8' },
            @{ imageBase64 = 'AAAA'; localModelEndpoint = 'http://127.0.0.1:11434' },
            @{ imageBase64 = 'AAAA'; localModel = 'client-model' },
            @{ path = $testRoot },
            @{ path = (Join-Path $env:SystemRoot 'win.ini') },
            @{ path = "$sourcePath`:stream" },
            @{ path = '..\frame.json' },
            @{ path = '\\localhost\share\image.png' }
        )) { Invoke-Protocol $imagePath $invalid @{} 400 | Out-Null }
        Invoke-Protocol $imagePath @{ imageBase64 = 'AAAA'; review = $true } @{} 503 | Out-Null
        Invoke-Protocol $imagePath @{ imageBase64 = 'AAAA'; omniParser = $true } @{} 503 | Out-Null
    }
    $tooLargeImage = [Convert]::ToBase64String([byte[]]::new(524289))
    Invoke-Protocol '/api/operations/wingen.image.analyze' @{ imageBase64 = $tooLargeImage; review = $false; omniParser = $false } @{} 400 | Out-Null
    $invalidImageRpc = (Invoke-Protocol '/mcp' (Rpc 'tools/call' @{ name = 'wingen.image.describe'; arguments = @{ imageBase64 = 'AAAA'; review = 'false' } }) @{} 400).Content | ConvertFrom-Json
    Assert-RpcError $invalidImageRpc -32602 1
    $imageLink = Join-Path $testRoot 'image-link'
    New-Item -ItemType Junction -Path $imageLink -Target $testRoot | Out-Null
    try { Invoke-Protocol '/api/operations/wingen.image.analyze' @{ path = (Join-Path $imageLink 'frame.json') } @{} 400 | Out-Null }
    finally { Remove-Item -LiteralPath $imageLink -Force }
    Test-ImageWritePolicy $false $testRoot 403
    Test-ImageWritePolicy $true '' 503
    Assert-Protocol (-not (Test-Path -LiteralPath (Join-Path $testRoot 'WingenImage'))) 'Denied image operations wrote job data or reached analysis.'
    foreach ($name in @('analyze', 'describe')) {
        # Valid base64, deliberately not an image: real SDK decode rejection must precede all inference.
        $failedImage = (Invoke-Protocol "/api/operations/wingen.image.$name" @{
            imageBase64 = 'bm90LWFuLWltYWdl'; fileName = 'invalid.png'; review = $false; omniParser = $false
        } @{} 422).Content | ConvertFrom-Json
        Assert-Protocol ($failedImage.executed -and $failedImage.result.status -eq 'failed' -and $failedImage.result.error -and
            $failedImage.result.providers.Count -eq 0) 'SDK image-format failure was hidden or mislabeled as complete.'
        $job = $failedImage.result.job
        $expectedSource = Join-Path (Join-Path (Join-Path $testRoot 'WingenImage') $job.id) 'source\input.png'
        $expectedResult = Join-Path (Join-Path (Join-Path $testRoot 'WingenImage') $job.id) 'result'
        Assert-Protocol ($job.id -match '^[a-f0-9]{32}$' -and $job.inputPath -eq $expectedSource -and $job.outputDirectory -eq $expectedResult -and
            $job.sourceKind -eq 'upload' -and $job.fileName -eq 'invalid.png') 'Image job/source paths are not confined to their GUID directory.'
        Assert-Protocol ([Convert]::ToBase64String([IO.File]::ReadAllBytes($job.inputPath)) -ceq 'bm90LWFuLWltYWdl' -and
            (Test-Path -LiteralPath $job.outputDirectory -PathType Container)) 'Image source bytes or result directory were not retained.'
        Assert-Protocol (($failedImage | ConvertTo-Json -Depth 30 -Compress) -notmatch [regex]::Escape($ApiKey)) 'Image response leaked the API credential.'
    }
    $decodeFailure = (Invoke-Protocol '/mcp' (Rpc 'tools/call' @{
        name = 'wingen.image.analyze'; arguments = @{ imageBase64 = 'bm90LWFuLWltYWdl'; review = $false; omniParser = $false }
    })).Content | ConvertFrom-Json
    Assert-Protocol ($decodeFailure.result.isError -and
        ($decodeFailure.result.content[0].text | ConvertFrom-Json).status -eq 'failed') 'MCP disguised an SDK decode failure as a successful tool result.'
    $regressions.imageContracts = @{ discovery = $true; sdkStatus = $true; sdkDecodeRejection = $true; sourceRetention = $true; strictSchema = $true; writePolicy = $true; provisioningDenied = $true; uploadLimitBytes = 524288; noInference = $true }

    $resourceReadBody = @{
        uri = "acp://capabilities"
        auth = @{ scheme = "api-key"; token = $ApiKey }
    } | ConvertTo-Json -Depth 10
    $resourceRead = Invoke-RestMethod -Method Post -Uri "$BaseUrl/acp/resources/read" -Headers $headers -ContentType "application/json" -Body $resourceReadBody

    $promptBody = @{
        name = "apim.route.design"
        arguments = @{ intent = "OCR APIM smoke"; backend = "Yumlog.Native" }
        auth = @{ scheme = "api-key"; token = $ApiKey }
    } | ConvertTo-Json -Depth 10
    $promptGet = Invoke-RestMethod -Method Post -Uri "$BaseUrl/acp/prompts/get" -Headers $headers -ContentType "application/json" -Body $promptBody

    $toolBody = @{
        name = "apim.route.invoke"
        arguments = @{ route = "/api/operations/yumlog.service.status"; arguments = @{} }
        auth = @{ scheme = "api-key"; token = $ApiKey }
    } | ConvertTo-Json -Depth 10
    $toolCall = Invoke-RestMethod -Method Post -Uri "$BaseUrl/acp/tools/call" -Headers $headers -ContentType "application/json" -Body $toolBody

    $routeBody = @{
        route = "/api/operations/livetile.widget.render"
        method = "POST"
        arguments = @{ title = "Roundtrip"; text = "Local render assertion" }
        auth = @{ scheme = "api-key"; token = $ApiKey }
    } | ConvertTo-Json -Depth 10
    $routeInvoke = Invoke-RestMethod -Method Post -Uri "$BaseUrl/apim/routes/invoke" -Headers $headers -ContentType "application/json" -Body $routeBody

    foreach ($media in @('application/json', 'text/event-stream')) {
        foreach ($method in @('initialize', 'tools/list', 'resources/list', 'prompts/list', 'tools/call')) {
            $parameters = switch ($method) {
                'initialize' { @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'local-contract'; version = '1' } } }
                'tools/call' { @{ name = 'yumlog.file.hash'; arguments = @{ path = $sourcePath } } }
                default { @{} }
            }
            $r = Invoke-Protocol '/mcp' (Rpc $method $parameters) @{ Accept = $media }
            Assert-Protocol (-not $r.Headers.ContainsKey('Mcp-Session-Id')) 'Stateless MCP must not allocate a session ID.'
            $payload = if ($media -eq 'text/event-stream') {
                Assert-Protocol ($r.Content -match 'event: message') 'Missing Streamable HTTP SSE message.'
                (@($r.Content -split "`n" | Where-Object { $_.StartsWith('data: ') })[0].Substring(6) | ConvertFrom-Json)
            } else { $r.Content | ConvertFrom-Json }
            Assert-Protocol ($null -ne $payload.result -and -not $payload.error) "$method did not return a result."
            if ($method -eq 'initialize') {
                Assert-Protocol ($payload.result.serverInfo.version -eq $releaseVersion -and $payload.result.protocolVersion -eq '2025-06-18') 'MCP release/version negotiation mismatch.'
            }
            if ($method -eq 'tools/call') {
                $hash = ($payload.result.content[0].text | ConvertFrom-Json).hash
                Assert-Protocol ($hash -eq (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash.ToLowerInvariant()) 'Real SHA-256 tool returned an incorrect hash.'
            }
        }
    }
    $r = Invoke-Protocol '/mcp' @{ jsonrpc = '2.0'; method = 'notifications/initialized'; params = @{} } @{} 202
    Assert-Protocol ($r.RawContentLength -eq 0) 'MCP notifications must return empty HTTP 202.'
    $r = Invoke-Protocol '/mcp' (Rpc 'resources/read' @{ uri = 'acp://apim/routes' })
    Assert-Protocol (($r.Content | ConvertFrom-Json).result.contents[0].text -match 'yumlog.file.hash') 'MCP resource did not expose registered routes.'
    $r = Invoke-Protocol '/mcp' (Rpc 'prompts/get' @{ name = 'apim.route.design'; arguments = @{ intent = 'local-test'; backend = 'local-registry' } })
    Assert-Protocol (($r.Content | ConvertFrom-Json).result.messages[0].content.text -match 'local-test') 'MCP prompt arguments were not rendered.'
    Invoke-Protocol '/mcp' (Rpc 'ping') @{ 'MCP-Protocol-Version' = 'invalid' } 400 | Out-Null
    Invoke-Protocol '/mcp' (Rpc 'ping') @{ Origin = 'http://evil.example' } 403 | Out-Null
    Invoke-Protocol '/mcp' (Rpc 'ping') @{ Host = "evil.example:$($uri.Port)" } 403 | Out-Null
    Invoke-Protocol '/mcp' (Rpc 'ping') @{ Accept = 'text/event-stream;q=0,application/json;q=0,*/*;q=1' } 406 | Out-Null
    Invoke-Protocol '/mcp' (Rpc 'unknown') @{} 400 | Out-Null
    foreach ($invalid in @('{"jsonrpc":"2.0","id":1,"id":2,"method":"ping"}', '{"jsonrpc":', '[]')) {
        $bad = Invoke-WebRequest -Method Post -Uri "$BaseUrl/mcp" -Headers $headers -ContentType 'application/json' -Body $invalid -SkipHttpErrorCheck
        Assert-Protocol ($bad.StatusCode -eq 400 -and ($bad.Content | ConvertFrom-Json).error) 'Malformed or duplicate JSON was not rejected.'
    }
    foreach ($case in $invalidIds) {
        foreach ($path in @('/mcp', '/acp')) {
            $bad = (Invoke-Protocol $path (Rpc 'ping' @{} $case.value) @{} 400).Content | ConvertFrom-Json
            Assert-RpcError $bad -32600
        }
    }
    foreach ($validId in @(73, 'valid-method-id')) {
        $bad = (Invoke-Protocol '/mcp' (Rpc 'unknown' @{} $validId) @{} 400).Content | ConvertFrom-Json
        Assert-RpcError $bad -32601 $validId
    }
    foreach ($supportedVersion in @('2025-03-26', '2025-06-18')) {
        $negotiation = (Invoke-Protocol '/mcp' (Rpc 'initialize' @{ protocolVersion = $supportedVersion }) @{ 'MCP-Protocol-Version' = $supportedVersion }).Content | ConvertFrom-Json
        Assert-Protocol ($negotiation.result.protocolVersion -eq $supportedVersion) 'Streamable HTTP version support regressed.'
    }
    Invoke-Protocol '/mcp' (Rpc 'ping') @{ 'MCP-Protocol-Version' = '2024-11-05' } 400 | Out-Null
    Invoke-Protocol '/api/operations/yumlog.file.hash' @{ path = (Join-Path $env:SystemRoot 'win.ini') } @{} 400 | Out-Null
    Invoke-Protocol '/api/operations/yumlog.file.hash' @{ path = $sourcePath; command = 'not-allowed' } @{} 400 | Out-Null
    Invoke-Protocol '/apim/routes/invoke' @{ route = 'http://example.com'; arguments = @{} } @{} 404 | Out-Null
    Invoke-Protocol '/apim/routes/invoke' @{ route = '/apim/routes/invoke'; arguments = @{} } @{} 404 | Out-Null
    $ocrAlias = (Invoke-Protocol '/api/operations/yumlog.ocr.analyze' @{ path = $sourcePath } @{} 422).Content | ConvertFrom-Json
    Assert-Protocol ($ocrAlias.status -eq 'failed' -and $ocrAlias.result.schema -eq 'urn:wingen.image:analysis:v1') 'Original OCR alias did not reach the shared image pipeline.'
    $frame = (Invoke-Protocol '/api/operations/yumlog.art.frame.read' @{ path = $sourcePath }).Content | ConvertFrom-Json
    Assert-Protocol ($frame.executed -and $frame.result.frameIndex -eq 7) 'ART JSON checkpoint read failed.'
    $sample = (Invoke-Protocol '/api/operations/yumlog.mdkg.write' @{ layer = 6; sample = @{ frameIndex = 7 } }).Content | ConvertFrom-Json
    Assert-Protocol ((Get-Content -LiteralPath $sample.result.path -Raw | ConvertFrom-Json).sample.frameIndex -eq 7) 'MDKG write was not persisted.'
    $pack = (Invoke-Protocol '/api/operations/paperboy.bundle.pack' @{ sourcePaths = @($sourcePath) }).Content | ConvertFrom-Json
    Assert-Protocol ($pack.executed -and (Get-ChildItem -LiteralPath $testRoot -Filter '*.paperboy.zip').Count -eq 1) 'Real Paperboy bundle was not created.'
    $cards = (Invoke-Protocol '/api/operations/paperboy.cards.list' @{}).Content | ConvertFrom-Json
    Assert-Protocol ($cards.executed -and @($cards.result).Count -gt 0 -and $cards.result[0].id) 'Paperboy Agent Cards were not returned.'
    $validation = (Invoke-Protocol '/api/operations/widgetstudio.project.validate' @{ project = @{ name = 'Contract'; bindings = @(@{ tool = 'yumlog.file.hash' }) } }).Content | ConvertFrom-Json
    Assert-Protocol ($validation.result.valid) 'Valid local tool binding failed validation.'
    $validation = (Invoke-Protocol '/api/operations/widgetstudio.project.validate' @{ project = @{ name = 'Contract'; bindings = @(@{ tool = 'arbitrary.exec' }) } }).Content | ConvertFrom-Json
    Assert-Protocol (-not $validation.result.valid) 'Unknown tool binding incorrectly validated.'

    $plugin = Invoke-RestMethod "$BaseUrl/.well-known/ai-plugin.json"
    $openapi = Invoke-RestMethod "$BaseUrl/openapi.json"
    Assert-Protocol ($openapi.info.version -eq $releaseVersion) 'OpenAPI info version differs from its assembly.'
    Assert-Protocol ($plugin.schema_version -eq 'v1' -and $plugin.name_for_model -eq 'yumlog_plugin' -and $plugin.auth.type -eq 'user_http' -and $plugin.auth.authorization_type -eq 'bearer') 'Plugin v1 manifest/auth mismatch.'
    $operation = $openapi.paths.'/api/operations/livetile.widget.render'.post
    Assert-Protocol ($operation.operationId -eq 'livetile_widget_render' -and $operation.requestBody.content.'application/json'.schema.required -contains 'title') 'Plugin OpenAPI does not describe the executable operation.'
    foreach ($name in $imageNames) {
        $imageOperation = $openapi.paths.PSObject.Properties["/api/operations/$name"].Value.post
        $imageSchema = $imageOperation.requestBody.content.'application/json'.schema | ConvertTo-Json -Depth 20 -Compress
        $toolSchema = ($imageTools | Where-Object name -eq $name).inputSchema | ConvertTo-Json -Depth 20 -Compress
        Assert-Protocol ($imageOperation.operationId -eq $name.Replace('.', '_') -and $imageSchema -ceq $toolSchema) "Image OpenAPI/MCP schemas disagree for $name."
    }
    $analysisSchema = ($imageTools | Where-Object name -eq 'wingen.image.analyze').inputSchema
    Assert-Protocol ($analysisSchema.oneOf.Count -eq 2 -and $analysisSchema.properties.review.type -eq 'boolean' -and
        $analysisSchema.properties.omniParser.type -eq 'boolean' -and $analysisSchema.properties.gridCellSize.default -eq 8 -and
        $analysisSchema.properties.imageBase64.maxLength -eq 699052 -and -not $analysisSchema.additionalProperties) 'Image input schema is not concrete or bounded.'
    $render = (Invoke-Protocol '/api/operations/livetile.widget.render' @{ title = 'Plugin'; text = 'Executable operation' }).Content | ConvertFrom-Json
    Assert-Protocol ($render.executed -and $render.result.type -eq 'AdaptiveCard') 'Plugin operation was not executed.'

    $sseA = Open-Stream '/sse'
    $sseB = Open-Stream '/sse'
    $endpointA = Read-Event $sseA 'endpoint'
    $endpointB = Read-Event $sseB 'endpoint'
    Assert-Protocol ($endpointA -ne $endpointB) 'Connection-routed SSE sessions share an endpoint.'
    foreach ($entry in @(@{ endpoint = $endpointA; stream = $sseA }, @{ endpoint = $endpointB; stream = $sseB })) {
        Invoke-Protocol $entry.endpoint (Rpc 'initialize' @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'connection-client'; version = '1' } } 'connection-init') @{} 202 | Out-Null
        $connectionInit = Read-Event $entry.stream 'message' | ConvertFrom-Json
        Assert-Protocol ($connectionInit.id -eq 'connection-init' -and $connectionInit.result.protocolVersion -eq '2024-11-05' -and $connectionInit.result.serverInfo.version -eq $releaseVersion) 'Connection-routed SSE initialize did not preserve the requested protocol version.'
        Invoke-Protocol $entry.endpoint @{ jsonrpc = '2.0'; method = 'notifications/initialized'; params = @{} } @{} 202 | Out-Null
    }
    foreach ($case in $invalidIds) {
        Invoke-Protocol $endpointA (Rpc 'ping' @{} $case.value) @{} 202 | Out-Null
        Assert-RpcError (Read-Event $sseA 'message' | ConvertFrom-Json) -32600
    }
    foreach ($validId in @(73, 'valid-method-id')) {
        Invoke-Protocol $endpointA (Rpc 'unknown' @{} $validId) @{} 202 | Out-Null
        Assert-RpcError (Read-Event $sseA 'message' | ConvertFrom-Json) -32601 $validId
    }
    $regressions.connectionInitialize20241105 = $true
    Invoke-Protocol $endpointB (Rpc 'tools/list' @{} 202) @{} 202 | Out-Null
    Invoke-Protocol $endpointA (Rpc 'ping' @{} 101) @{} 202 | Out-Null
    Assert-Protocol (((Read-Event $sseA 'message') | ConvertFrom-Json).id -eq 101) 'Connection-routed SSE A received another session response.'
    Assert-Protocol (((Read-Event $sseB 'message') | ConvertFrom-Json).id -eq 202) 'Connection-routed SSE B received another session response.'

    Invoke-Protocol '/acp' (Rpc 'session/new' @{ cwd = $testRoot; mcpServers = @() }) @{} 404 | Out-Null
    $missing = Invoke-Protocol '/acp' (Rpc 'initialize' @{ protocolVersion = 1; _meta = @{ 'yumlog.runtime' = 'missing' } }) @{} 503
    Assert-Protocol (($missing.Content | ConvertFrom-Json).error.message -match 'absolute .exe') 'Missing ACP runtime error is unclear.'
    Invoke-Protocol '/acp' (Rpc 'initialize' @{ protocolVersion = 1; _meta = @{ 'yumlog.runtime' = 'unregistered' } }) @{} 503 | Out-Null
    $acpA = New-Acp
    $acpB = New-Acp
    $events = Open-Stream '/acp/events' $acpA
    $session = ((Invoke-Protocol '/acp' (Rpc 'session/new' @{ cwd = $testRoot; mcpServers = @() }) $acpA).Content | ConvertFrom-Json).result.sessionId
    foreach ($validId in @(73, 'valid-method-id')) {
        Assert-RpcError ((Invoke-Protocol '/acp' (Rpc 'unknown' @{} $validId) $acpA 400).Content | ConvertFrom-Json) -32601 $validId
    }
    Invoke-Protocol '/acp' (Rpc 'initialize' @{ protocolVersion = 1 }) $acpA 400 | Out-Null
    Invoke-Protocol '/acp' (Rpc 'session/prompt' @{ sessionId = $session; prompt = @(@{ type = 'text'; text = 'fixture-turn' }) }) $acpB 404 | Out-Null
    Invoke-Protocol '/acp' (Rpc 'session/new' @{ cwd = $testRoot; mcpServers = @(@{ name = 'no'; command = 'cmd.exe' }) }) $acpA 400 | Out-Null
    Invoke-Protocol '/acp' (Rpc 'session/new' @{ cwd = $env:SystemRoot; mcpServers = @() }) $acpA 400 | Out-Null
    Invoke-Protocol '/acp' (Rpc 'session/prompt' @{ sessionId = $session; prompt = @(@{ type = 'image'; data = 'invalid' }) }) $acpA 400 | Out-Null
    $turn = (Invoke-Protocol '/acp' (Rpc 'session/prompt' @{ sessionId = $session; prompt = @(@{ type = 'text'; text = 'fixture-turn' }) }) $acpA).Content | ConvertFrom-Json
    Assert-Protocol ($turn.result.stopReason -eq 'end_turn') 'ACP prompt did not finish.'
    $update = Read-Event $events 'message' | ConvertFrom-Json
    Assert-Protocol ($update.method -eq 'session/update' -and $update.params.update.content.text -eq 'fixture-permission:deny') 'ACP permission default was not deny.'
    Invoke-Protocol '/acp' (Rpc 'session/load' @{ sessionId = $session; cwd = $testRoot; mcpServers = @() }) $acpA | Out-Null
    Assert-Protocol ((Read-Event $events 'message' | ConvertFrom-Json).params.update.content.text -eq 'fixture-history') 'ACP load replay was not forwarded.'

    $promptRequest = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, "$BaseUrl/acp")
    $promptRequest.Headers.Add('Authorization', "Bearer $ApiKey")
    $promptRequest.Headers.Add('X-Yumlog-ACP-Connection', $acpA.'X-Yumlog-ACP-Connection')
    $promptRequest.Content = [Net.Http.StringContent]::new(((Rpc 'session/prompt' @{ sessionId = $session; prompt = @(@{ type = 'text'; text = 'fixture-wait' }) } 83) | ConvertTo-Json -Depth 20 -Compress), [Text.Encoding]::UTF8, 'application/json')
    $pendingTurn = $http.SendAsync($promptRequest)
    Read-Event $events 'message' | Out-Null
    Invoke-Protocol '/acp' (Rpc 'session/prompt' @{ sessionId = $session; prompt = @(@{ type = 'text'; text = 'fixture-turn' }) }) $acpA 400 | Out-Null
    Invoke-Protocol '/acp' @{ jsonrpc = '2.0'; method = 'session/cancel'; params = @{ sessionId = $session } } $acpA 202 | Out-Null
    $cancelResponse = $pendingTurn.WaitAsync([TimeSpan]::FromSeconds($TimeoutSec)).GetAwaiter().GetResult()
    Assert-Protocol (($cancelResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json).result.stopReason -eq 'cancelled') 'ACP cancellation did not finish the active prompt.'
    $cancelResponse.Dispose()
    $promptRequest.Dispose()

    $granted = New-Acp 'granted'
    $grantedEvents = Open-Stream '/acp/events' $granted
    $grantedSession = ((Invoke-Protocol '/acp' (Rpc 'session/new' @{ cwd = $testRoot; mcpServers = @() }) $granted).Content | ConvertFrom-Json).result.sessionId
    Invoke-Protocol '/acp' (Rpc 'session/prompt' @{ sessionId = $grantedSession; prompt = @(@{ type = 'text'; text = 'fixture-turn' }) }) $granted | Out-Null
    Assert-Protocol ((Read-Event $grantedEvents 'message' | ConvertFrom-Json).params.update.content.text -eq 'fixture-permission:allow') 'Operator-granted read permission was not honored.'
    $deleteHeaders = @{ Authorization = "Bearer $ApiKey"; 'X-Yumlog-ACP-Connection' = $granted.'X-Yumlog-ACP-Connection' }
    $closed = Invoke-WebRequest -Method Delete -Uri "$BaseUrl/acp" -Headers $deleteHeaders
    Assert-Protocol ($closed.StatusCode -eq 204) 'ACP connection close failed.'
    Invoke-Protocol '/acp' (Rpc 'session/prompt' @{ sessionId = $grantedSession; prompt = @(@{ type = 'text'; text = 'fixture-turn' }) }) $granted 404 | Out-Null

    foreach ($scenario in @('fixture-crash', 'fixture-malformed', 'fixture-wait')) {
        $fault = New-Acp
        $s = ((Invoke-Protocol '/acp' (Rpc 'session/new' @{ cwd = $testRoot; mcpServers = @() }) $fault).Content | ConvertFrom-Json).result.sessionId
        $expectedStatus = if ($scenario -eq 'fixture-wait') { 504 } else { 502 }
        $r = Invoke-Protocol '/acp' (Rpc 'session/prompt' @{ sessionId = $s; prompt = @(@{ type = 'text'; text = $scenario }) }) $fault $expectedStatus
        Assert-Protocol ($null -ne ($r.Content | ConvertFrom-Json).error) 'Runtime fault was presented as success.'
    }

    foreach ($mode in @('normal', 'exit', 'malformed', 'timeout')) {
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $tree = New-TreeConnection $mode
        if ($mode -eq 'normal') {
            Assert-Protocol ($null -ne (Get-Process -Id $tree.Owned.childPid -ErrorAction SilentlyContinue)) 'Fixture descendant was not running before DELETE.'
            $watch.Restart()
            $deleteHeaders = @{ Authorization = "Bearer $ApiKey"; 'X-Yumlog-ACP-Connection' = $tree.Headers.'X-Yumlog-ACP-Connection' }
            $deleted = Invoke-WebRequest -Method Delete -Uri "$BaseUrl/acp" -Headers $deleteHeaders -TimeoutSec 5
            Assert-Protocol ($deleted.StatusCode -eq 204) 'Descendant connection deletion failed.'
        }
        Assert-OwnedExited $tree.Owned
        Assert-Protocol ($watch.Elapsed.TotalSeconds -lt 5) "$mode descendant cleanup exceeded five seconds."
        $regressions["tree-$mode"] = @{ descendantsExited = $true; elapsedMs = $watch.ElapsedMilliseconds }
    }
    foreach ($action in @('deadline', 'delete')) {
        $blocked = New-TreeConnection 'nonreading'
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $flood = Start-CancelFlood $blocked
        Start-Sleep -Milliseconds 200
        $waiting = @($flood | Where-Object { -not $_.Task.IsCompleted }).Count
        Assert-Protocol ($waiting -gt 0) 'Cancellation flood did not exercise a blocked pipe.'
        $deleteMs = $null
        if ($action -eq 'delete') {
            $deleteWatch = [Diagnostics.Stopwatch]::StartNew()
            $deleteHeaders = @{ Authorization = "Bearer $ApiKey"; 'X-Yumlog-ACP-Connection' = $blocked.Headers.'X-Yumlog-ACP-Connection' }
            $deleted = Invoke-WebRequest -Method Delete -Uri "$BaseUrl/acp" -Headers $deleteHeaders -TimeoutSec 5
            $deleteMs = $deleteWatch.ElapsedMilliseconds
            Assert-Protocol ($deleted.StatusCode -eq 204 -and $deleteMs -lt 3000) 'DELETE blocked behind cancellation writes.'
        }
        $counts = Complete-CancelFlood $flood
        if ($action -eq 'deadline') { Assert-Protocol ($counts.timeouts -gt 0) 'Cancellation write deadline did not produce HTTP 504.' }
        Assert-OwnedExited $blocked.Owned
        Assert-Protocol ($watch.Elapsed.TotalSeconds -lt 5) 'Cancellation flood exceeded its bounded deadline/cleanup budget.'
        $regressions["cancel-$action"] = @{ requests = $counts.total; failed = $counts.failed; timeouts = $counts.timeouts; blocked = $waiting; elapsedMs = $watch.ElapsedMilliseconds; deleteMs = $deleteMs; descendantsExited = $true }
    }

    $stdioStart = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $stdioStart.UseShellExecute = $false
    $stdioStart.RedirectStandardInput = $true
    $stdioStart.RedirectStandardOutput = $true
    $stdioStart.RedirectStandardError = $true
    foreach ($arg in @($assemblyPath, '--acp', '--runtime', 'fixture', '--settings', $settingsPath)) { $stdioStart.ArgumentList.Add($arg) }
    $stdio = [Diagnostics.Process]::Start($stdioStart)
    try {
        $stdio.StandardInput.WriteLine(((Rpc 'initialize' @{ protocolVersion = 1 }) | ConvertTo-Json -Compress))
        $reply = $stdio.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($TimeoutSec)).GetAwaiter().GetResult() | ConvertFrom-Json
        Assert-Protocol ($reply.result.protocolVersion -eq 1 -and $reply.jsonrpc -eq '2.0') 'ACP stdio output is not clean newline-delimited JSON-RPC.'
        Assert-Protocol ($reply.result.agentInfo.version -eq $releaseVersion) 'ACP stdio agentInfo version differs from its assembly.'
        foreach ($case in $invalidIds) {
            $stdio.StandardInput.WriteLine(((Rpc 'ping' @{} $case.value) | ConvertTo-Json -Depth 10 -Compress))
            Assert-RpcError ($stdio.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($TimeoutSec)).GetAwaiter().GetResult() | ConvertFrom-Json) -32600
        }
        foreach ($validId in @(73, 'valid-method-id')) {
            $stdio.StandardInput.WriteLine(((Rpc 'unknown' @{} $validId) | ConvertTo-Json -Compress))
            Assert-RpcError ($stdio.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($TimeoutSec)).GetAwaiter().GetResult() | ConvertFrom-Json) -32601 $validId
        }
        $stdio.StandardInput.WriteLine('{"jsonrpc":"2.0","id":"invalid-params","method":"session/new","params":[]}')
        Assert-RpcError ($stdio.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($TimeoutSec)).GetAwaiter().GetResult() | ConvertFrom-Json) -32600 'invalid-params'
        $stdio.StandardInput.WriteLine(((Rpc 'session/new' @{ cwd = $testRoot; mcpServers = @() }) | ConvertTo-Json -Compress))
        $reply = $stdio.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($TimeoutSec)).GetAwaiter().GetResult() | ConvertFrom-Json
        Assert-Protocol ($reply.result.sessionId -like 'fixture-*') 'ACP stdio session/new failed.'
        $stdioSession = $reply.result.sessionId
        $stdio.StandardInput.WriteLine(((Rpc 'session/prompt' @{ sessionId = $stdioSession; prompt = @(@{ type = 'text'; text = 'fixture-wait' }) } 4) | ConvertTo-Json -Depth 20 -Compress))
        $notification = $stdio.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($TimeoutSec)).GetAwaiter().GetResult() | ConvertFrom-Json
        Assert-Protocol ($notification.method -eq 'session/update') 'ACP stdio did not deliver session/update.'
        $stdio.StandardInput.WriteLine((@{ jsonrpc = '2.0'; method = 'session/cancel'; params = @{ sessionId = $stdioSession } } | ConvertTo-Json -Compress))
        $reply = $stdio.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($TimeoutSec)).GetAwaiter().GetResult() | ConvertFrom-Json
        Assert-Protocol ($reply.id -eq 4 -and $reply.result.stopReason -eq 'cancelled') 'ACP stdio cancellation blocked behind a prompt.'
        $stdio.StandardInput.Close()
        Assert-Protocol ($stdio.WaitForExit(10000) -and $stdio.ExitCode -eq 0) 'ACP stdio did not cleanly stop on EOF.'
    } finally { if (-not $stdio.HasExited) { $stdio.Kill($true) }; $stdio.Dispose() }
    $regressions.invalidIds = @{ transports = @('MCP HTTP', 'connection SSE', 'ACP HTTP', 'ACP stdio'); types = @($invalidIds.name); cases = 16; errorCode = -32600; errorId = $null; validMethodFailureIdsPreserved = $true }

    $stdioStart.ArgumentList.Clear()
    foreach ($arg in @($assemblyPath, '--acp', '--runtime', 'normal', '--settings', $settingsPath)) { $stdioStart.ArgumentList.Add($arg) }
    $stdio = [Diagnostics.Process]::Start($stdioStart)
    try {
        foreach ($message in @(
            (Rpc 'initialize' @{ protocolVersion = 1 }),
            (Rpc 'session/new' @{ cwd = $testRoot; mcpServers = @() }),
            (Rpc 'session/prompt' @{ sessionId = 'fixture-tree'; prompt = @(@{ type = 'text'; text = 'spawn-test-descendant' }) })
        )) {
            $stdio.StandardInput.WriteLine(($message | ConvertTo-Json -Depth 20 -Compress))
            $reply = $stdio.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($TimeoutSec)).GetAwaiter().GetResult() | ConvertFrom-Json
            Assert-Protocol ($null -ne $reply.result -and -not $reply.error) 'Stdio descendant fixture failed.'
        }
        $owned = Read-OwnedFixture 'normal'
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $stdio.StandardInput.Close()
        Assert-Protocol ($stdio.WaitForExit(3000) -and $stdio.ExitCode -eq 0) 'Stdio EOF shutdown exceeded three seconds.'
        Assert-OwnedExited $owned
        Assert-Protocol ($watch.Elapsed.TotalSeconds -lt 3) 'Stdio EOF left a descendant alive beyond three seconds.'
        $regressions.stdioEofTree = @{ elapsedMs = $watch.ElapsedMilliseconds; descendantsExited = $true }
    } finally { if (-not $stdio.HasExited) { $stdio.Kill($true) }; $stdio.Dispose() }
    $regressions.releaseVersion = $releaseVersion

    $unauthorizedPassed = $false
    try {
        Invoke-RestMethod -Uri "$BaseUrl/acp/resources" -Headers @{ "X-Yumlog-APIM-Key" = "wrong" } -TimeoutSec 2 | Out-Null
    } catch {
        if ($_.Exception.Response.StatusCode.value__ -eq 401) {
            $unauthorizedPassed = $true
        }
    }

    $result = [ordered]@{
        baseUrl = $BaseUrl
        serviceProcessId = $process.Id
        healthStatus = $health.status
        capabilitiesStatus = $capabilities.status
        resourceCount = @($resources.payload.resources).Count
        toolCount = @($tools.payload.tools).Count
        promptCount = @($prompts.payload.prompts).Count
        routeCount = @($routes.payload.routes).Count
        resourceReadKind = $resourceRead.envelope.kind
        promptText = $promptGet.payload.messages[0].content
        toolStatus = $toolCall.payload.status
        routeStatus = $routeInvoke.payload.status
        unauthorizedRejected = $unauthorizedPassed
        mcpJsonAndSse = $true
        statelessNoSession = $true
        connectionSseIsolation = $true
        executablePluginOperation = $true
        acpLocalFixtureOnly = $true
        acpStdioAndHttpLifecycle = $true
        acpPermissionDenyAndGrant = $true
        acpCrashMalformedAndTimeout = $true
        externalModelPromptSent = $false
        artifactPath = $artifactPath
        regressions = $regressions
    }

    $result | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $artifactPath -Encoding UTF8
    if ($health.status -ne 'healthy' -or $capabilities.status -ne 'ready' -or
        $result.resourceCount -ne 7 -or $result.toolCount -lt 8 -or $result.promptCount -ne 5 -or $result.routeCount -lt 4 -or
        $resourceRead.envelope.kind -ne 'acp.resource.read.result' -or $promptGet.envelope.kind -ne 'acp.prompt.get.result' -or
        $toolCall.payload.status -ne 'completed' -or $toolCall.payload.executed -ne $true -or
        $routeInvoke.payload.status -ne 'completed' -or $routeInvoke.payload.executed -ne $true -or -not $unauthorizedPassed) {
        throw "APIM round-trip assertions failed. See $artifactPath"
    }
    $shutdownRequest = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, "$BaseUrl/acp")
    $shutdownRequest.Headers.Add('Authorization', "Bearer $ApiKey")
    $shutdownRequest.Headers.Add('X-Yumlog-ACP-Connection', $acpA.'X-Yumlog-ACP-Connection')
    $shutdownRequest.Content = [Net.Http.StringContent]::new(((Rpc 'session/prompt' @{ sessionId = $session; prompt = @(@{ type = 'text'; text = 'fixture-wait' }) }) | ConvertTo-Json -Depth 20 -Compress), [Text.Encoding]::UTF8, 'application/json')
    $shutdownTurn = $http.SendAsync($shutdownRequest)
    Read-Event $events 'message' | Out-Null
    $shutdownBlocked = New-TreeConnection 'nonreading'
    $shutdownFlood = Start-CancelFlood $shutdownBlocked
    Start-Sleep -Milliseconds 200
    Assert-Protocol (@($shutdownFlood | Where-Object { -not $_.Task.IsCompleted }).Count -gt 0) 'Shutdown did not exercise blocked cancellation writes.'
    $childIds = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($process.Id)" | Select-Object -ExpandProperty ProcessId)
    $shutdownWatch = [Diagnostics.Stopwatch]::StartNew()
    $process.StandardInput.Close()
    Assert-Protocol ($process.WaitForExit(5000) -and $process.ExitCode -eq 0) 'HTTP service did not shut down within five seconds with active SSE/ACP and blocked writes.'
    Assert-OwnedExited $shutdownBlocked.Owned
    $regressions.serviceShutdown = @{ elapsedMs = $shutdownWatch.ElapsedMilliseconds; blockedCancelRequests = $shutdownFlood.Count; descendantsExited = $true }
    foreach ($childId in $childIds) { Assert-Protocol (-not (Get-Process -Id $childId -ErrorAction SilentlyContinue)) "ACP child process $childId survived shutdown." }
    try { $shutdownResponse = $shutdownTurn.GetAwaiter().GetResult(); $shutdownResponse.Dispose() }
    catch [Net.Http.HttpRequestException] { <# Closing the host may close the pending HTTP response. #> }
    $shutdownRequest.Dispose()
    foreach ($entry in $shutdownFlood) {
        try { $response = $entry.Task.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult(); $response.Dispose() }
        catch [Net.Http.HttpRequestException] { <# The shutting-down host may close these HTTP responses. #> }
        finally { $entry.Request.Dispose() }
    }
    $result.cleanShutdownWithActivePrompt = $true
    $result | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $artifactPath -Encoding UTF8
    [PSCustomObject]$result
}
finally {
    if ($process -and -not $process.HasExited) {
        $process.Kill($true)
        $process.WaitForExit()
    }
    foreach ($stream in $streams) { $stream.Reader.Dispose(); $stream.Response.Dispose(); $stream.Request.Dispose() }
    foreach ($owned in $ownedFixtureProcesses) {
        if (-not $owned.HasExited) { $owned.Kill($true); $null = $owned.WaitForExit(3000) }
        $owned.Dispose()
    }
    $http.Dispose()
    Remove-Item -LiteralPath $testRoot -Recurse -Force
    $env:YUMLOG_APIM_API_KEY = $previousApiKey
}
