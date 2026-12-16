# Studio smoke: native workspace flow plus an optional Playwright UI pass over the real WebView2 Studio.
# Uses a synthetic FFmpeg fixture only. Outputs stay under dist\StudioSmoke-* (ignored by git).
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$OutputRoot,
    [string]$FfmpegPath,
    [int]$DevToolsPort = 47619,
    # Existing node_modules folder that already contains playwright-core (for offline or locked-down npm).
    [string]$NodeModules,
    [switch]$SkipUi
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$harness = Join-Path $repo 'qa\studio-smoke'
if (-not $OutputRoot) { $OutputRoot = Join-Path $repo ('dist\StudioSmoke-' + [guid]::NewGuid().ToString('N').Substring(0, 8)) }
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
New-Item -ItemType Directory -Force -Path $OutputRoot | Out-Null

if (-not $FfmpegPath) {
    $local = Join-Path $repo '.tools\ffmpeg\bin\ffmpeg.exe'
    $FfmpegPath = if (Test-Path -LiteralPath $local) { $local } else { (Get-Command ffmpeg -ErrorAction Stop).Source }
}

$bin = Join-Path $OutputRoot 'bin'
dotnet build (Join-Path $harness 'StudioSmoke.csproj') -c $Configuration --nologo -v q -o $bin
if ($LASTEXITCODE -ne 0) { throw 'Studio smoke host build failed.' }
if (-not (Test-Path -LiteralPath (Join-Path $bin 'Yumlog.Native.dll'))) {
    throw 'Studio smoke host did not receive the required Yumlog.Native.dll.'
}

$video = & (Join-Path $harness 'New-StudioSmokeFixture.ps1') -Output (Join-Path $OutputRoot 'fixture\Capture Review.mp4') -Ffmpeg $FfmpegPath
$workspace = Join-Path $OutputRoot 'workspace'
$smoke = Join-Path $bin 'StudioSmoke.exe'
& $smoke native $workspace $video
if ($LASTEXITCODE -ne 0) { throw "Studio native smoke failed (exit $LASTEXITCODE)." }

# Reflection assertions extend the native contract without replacing the user's smoke host.
# Only an .NET 11 PowerShell host can load the unified .NET 11 native assembly.
if ([Environment]::Version.Major -ge 11) {
    $assembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'Yumlog.Native.dll'))
    $flags = [Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
    $workspaceType = $assembly.GetType('Yumlog.Native.DesktopLibrary+Workspace', $true)
    $constructor = $workspaceType.GetConstructor($flags, $null, [Type[]]@([string]), $null)
    $snapshotMethod = $workspaceType.GetMethod('Snapshot', $flags)
    $runMethod = $workspaceType.GetMethod('Run', $flags)
    $options = [System.Text.Json.JsonSerializerOptions]::new()
    $options.PropertyNamingPolicy = [System.Text.Json.JsonNamingPolicy]::CamelCase
    function Assert-Profile([bool]$Passed, [string]$Detail) {
        if (-not $Passed) { throw "Profile contract: $Detail" }
    }
    function Get-ProfileState($Instance) {
        $state = $snapshotMethod.Invoke($Instance, @())
        [System.Text.Json.JsonSerializer]::Serialize($state, $state.GetType(), $options) | ConvertFrom-Json
    }
    function Invoke-ProfileCommand($Instance, [string]$Command, [hashtable]$Payload) {
        $json = [System.Text.Json.JsonDocument]::Parse(($Payload | ConvertTo-Json -Compress))
        try {
            $runMethod.Invoke($Instance, [object[]]@($Command, $json.RootElement, [string[]]@())) | Out-Null
        } finally { $json.Dispose() }
    }
    $profileRoot = [string](Join-Path $OutputRoot 'profile-contract')
    New-Item -ItemType Directory -Force -Path $profileRoot | Out-Null
    $statePath = Join-Path $profileRoot 'studio.json'
    $original = Get-Content -Raw -LiteralPath (Join-Path $workspace 'studio.json') | ConvertFrom-Json
    $original.settings.outputDirectory = Join-Path $profileRoot 'Exports'
    $original.settings.screenshotDirectory = 'C:\Users\darbot\Pictures\Screenshots'
    $beforeReferences = $original | Select-Object videos,captures,projects,selectedId,selectedProjectId | ConvertTo-Json -Depth 50 -Compress
    $original | ConvertTo-Json -Depth 50 | Set-Content -LiteralPath $statePath
    $instance = $constructor.Invoke([object[]]@($profileRoot))
    $state = Get-ProfileState $instance
    $profile = $state.profile
    Assert-Profile ($profile.userName -eq [Environment]::UserName) 'Identity is not the current Windows user.'
    Assert-Profile ($profile.userProfile -eq [Environment]::GetFolderPath('UserProfile')) 'User profile was hardcoded.'
    Assert-Profile ($profile.folderMode -eq 'isolated' -and $profile.oneDriveRoot -eq '') 'Smoke outputs are not isolated.'
    Assert-Profile (($profile.folders.key -join ',') -eq 'documents,pictures,videos,screenshots') 'Folder keys changed.'
    Assert-Profile (($profile.connections.id -join ',') -eq 'wsl,workiq,copilot') 'Connection IDs changed.'
    foreach ($connection in $profile.connections) {
        Assert-Profile ($connection.status -in @('not-checked', 'available', 'connected', 'unavailable', 'error')) 'Unknown status.'
        Assert-Profile (-not $connection.enabled -and $connection.status -ne 'connected') 'Executable detection claimed a connection.'
        Assert-Profile ($null -ne $connection.name -and $null -ne $connection.detail -and $null -ne $connection.executable) 'Missing connection fields.'
    }
    foreach ($folder in @($profile.folders | Where-Object key -ne 'screenshots')) {
        Assert-Profile ($folder.path.StartsWith($profileRoot, [StringComparison]::OrdinalIgnoreCase)) 'An output escaped the isolated workspace.'
        Assert-Profile (-not (Test-Path -LiteralPath $folder.path)) 'Snapshot created an output folder.'
    }
    $documents = ($profile.folders | Where-Object key -eq 'documents').path
    $videos = ($profile.folders | Where-Object key -eq 'videos').path
    Assert-Profile ($state.settings.outputDirectory -eq $documents) 'Obsolete Exports default was not migrated.'
    $defaultScreenshots = $assembly.GetType('Yumlog.Native.DesktopLibrary', $true).GetProperty('defaultScreenshotDirectory', $flags).GetValue($null)
    Assert-Profile ($state.settings.screenshotDirectory -eq $defaultScreenshots) 'Obsolete screenshot default was not migrated.'
    $saved = Get-Content -Raw -LiteralPath $statePath | ConvertFrom-Json
    $afterReferences = $saved | Select-Object videos,captures,projects,selectedId,selectedProjectId | ConvertTo-Json -Depth 50 -Compress
    Assert-Profile ($beforeReferences -eq $afterReferences) 'Migration altered existing media/project references.'
    Assert-Profile ($saved.settings.outputDirectory -eq $documents -and $saved.settings.screenshotDirectory -eq $defaultScreenshots) 'Migration was not persisted.'
    Invoke-ProfileCommand $instance 'newProject' @{ name = 'Profile contract fixture' }
    Assert-Profile (Test-Path -LiteralPath (Join-Path $documents 'projects\profile-contract-fixture\outputs')) 'Default project documents are misplaced.'
    Assert-Profile (Test-Path -LiteralPath (Join-Path $videos 'projects\profile-contract-fixture\recordings')) 'Default project recordings are misplaced.'
    Invoke-ProfileCommand $instance 'disconnectProfile' @{ connectionId = 'copilot' }
    $preferences = Get-Content -Raw -LiteralPath (Join-Path $profileRoot 'profile.json') | ConvertFrom-Json
    Assert-Profile (($preferences.PSObject.Properties.Name | Sort-Object) -join ',' -eq 'enabledConnections,selectedWslDistribution') 'Profile persisted more than local preferences.'
    $reopened = $constructor.Invoke([object[]]@($profileRoot))
    Assert-Profile (-not ((Get-ProfileState $reopened).profile.connections | Where-Object id -eq 'copilot').enabled) 'Disconnect was not persisted.'
    $rejected = $false
    try { Invoke-ProfileCommand $reopened 'openProfileFolder' @{ folderKey = '..\outside' } }
    catch { $rejected = $_.Exception.ToString().Contains('Unknown profile folder') }
    Assert-Profile $rejected 'Folder command accepted an arbitrary path.'
    $saved = Get-Content -Raw -LiteralPath $statePath | ConvertFrom-Json
    $custom = Join-Path $profileRoot 'custom-output'
    $customPhotos = Join-Path $profileRoot 'custom-photos'
    $saved.settings.outputDirectory = $custom
    $saved.settings.screenshotDirectory = $customPhotos
    $saved | ConvertTo-Json -Depth 50 | Set-Content -LiteralPath $statePath
    $customInstance = $constructor.Invoke([object[]]@($profileRoot))
    $customState = Get-ProfileState $customInstance
    Assert-Profile ($customState.settings.outputDirectory -eq $custom -and $customState.settings.screenshotDirectory -eq $customPhotos) 'Custom folders were rewritten.'
    Invoke-ProfileCommand $customInstance 'newProject' @{ name = 'Custom root fixture' }
    Assert-Profile (Test-Path -LiteralPath (Join-Path $custom 'projects\custom-root-fixture\recordings')) 'Custom project recordings did not retain the custom root.'
    Write-Host 'Profile contract passed (cached identity, folder isolation, migration persistence, media preservation, project routing, preference persistence, allowlists).'

    # Native semantic-library fixtures are isolated and never enumerate or analyze user libraries.
    function Invoke-LibraryCommand($Instance, [string]$Command, [hashtable]$Payload = @{}, [string[]]$Paths = @()) {
        $json = [System.Text.Json.JsonDocument]::Parse(($Payload | ConvertTo-Json -Compress))
        try {
            $reply = $runMethod.Invoke($Instance, [object[]]@($Command, $json.RootElement, $Paths))
            [System.Text.Json.JsonSerializer]::Serialize($reply, $reply.GetType(), $options) | ConvertFrom-Json -Depth 100
        } finally { $json.Dispose() }
    }
    function New-LibraryImage([string]$Path, [string]$Text, [int]$Height = 256) {
        $bitmap = [Drawing.Bitmap]::new(768, $Height)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $font = [Drawing.Font]::new('Arial', 28)
        try {
            $graphics.Clear([Drawing.Color]::White)
            $graphics.DrawString($Text, $font, [Drawing.Brushes]::Black, 20, 20)
            $graphics.FillRectangle([Drawing.Brushes]::Red, 0, 160, 256, 96)
            $graphics.FillRectangle([Drawing.Brushes]::Lime, 256, 160, 256, 96)
            $graphics.FillRectangle([Drawing.Brushes]::Blue, 512, 160, 256, 96)
            if ($Height -gt 256) { $graphics.DrawString('BOTTOM EVIDENCE ZEBRA', $font, [Drawing.Brushes]::Black, 20, ($Height - 80)) }
            $bitmap.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
        } finally { $font.Dispose(); $graphics.Dispose(); $bitmap.Dispose() }
    }
    $librariesRoot = [string](Join-Path $OutputRoot 'libraries-contract')
    New-Item -ItemType Directory -Force -Path $librariesRoot | Out-Null
    $libraries = $constructor.Invoke([object[]]@($librariesRoot))
    $initial = Get-ProfileState $libraries
    Assert-Profile ($null -eq $initial.selectedSource -and $initial.libraryAssets.Count -eq 0) 'New workspace scanned libraries or selected a source.'
    $visionType = $assembly.GetType('Yumlog.Native.StudioVision', $true)
    Assert-Profile ($initial.settings.imageAnalysisMode -eq 'ocr') 'Isolated workspaces must default to OCR-only without local-model calls.'
    Assert-Profile ($visionType.GetMethod('defaultMode', $flags).Invoke($null, @('windows')) -eq 'vision') 'Real Windows profiles must default to vision.'
    Assert-Profile ($visionType.GetMethod('defaultMode', $flags).Invoke($null, @('onedrive')) -eq 'vision') 'Real OneDrive profiles must default to vision.'
    Assert-Profile ($initial.settings.omniParserEndpoint -eq 'http://127.0.0.1:5118/omniparser' -and $initial.settings.localVisionEndpoint -eq 'http://127.0.0.1:5118/ollama' -and $initial.settings.visionModel -eq 'qwen3-vl:2b-instruct') 'Vision defaults must use the Yumlog APIM facades and explicit non-thinking local model.'
    $beforeStatusFiles = @(Get-ChildItem -LiteralPath $librariesRoot -File -Recurse).FullName -join '|'
    $visionStatus = (Invoke-LibraryCommand $libraries 'visionStatus').data
    Assert-Profile ($visionStatus.schema -eq 'urn:wingen.image:status:v1' -and -not $visionStatus.provisioningAttempted) 'Vision status did not return the SDK readiness receipt.'
    Assert-Profile (@($visionStatus.providers | Where-Object { $_.id -in @('omniparser', 'local-model-review') -and $_.status -ne 'disabled' }).Count -eq 0) 'Isolated status queried local inference providers.'
    Assert-Profile ((@(Get-ChildItem -LiteralPath $librariesRoot -File -Recurse).FullName -join '|') -eq $beforeStatusFiles) 'Vision status wrote workspace artifacts.'
    $photos = Join-Path $librariesRoot 'fixture-screenshots'
    $documents = ($initial.profile.folders | Where-Object key -eq 'documents').path
    $pictures = ($initial.profile.folders | Where-Object key -eq 'pictures').path
    $videos = ($initial.profile.folders | Where-Object key -eq 'videos').path
    New-Item -ItemType Directory -Force -Path $photos,$documents,$pictures,$videos | Out-Null
    $image = Join-Path $photos '00-invoice-synthetic.png'
    New-LibraryImage $image 'INVOICE LIBRARY SAMPLE 2026'
    $originalImageHash = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $photos '10-corrupt-synthetic.png'), 'Not an image - deliberate failure fixture')
    $missingImage = Join-Path $photos '20-unavailable-synthetic.png'
    Copy-Item -LiteralPath $image -Destination $missingImage
    Copy-Item -LiteralPath $image -Destination (Join-Path $pictures 'picture-synthetic.png')
    Copy-Item -LiteralPath $video -Destination (Join-Path $videos 'video-synthetic.mp4')
    [IO.File]::WriteAllText((Join-Path $documents '00-valid-synthetic.json'), '{"invoiceNumber":42,"customer":"Synthetic fixture"}')
    [IO.File]::WriteAllText((Join-Path $documents '10-invalid-synthetic.json'), '{invalid')
    [IO.File]::WriteAllText((Join-Path $documents '20-unsupported-synthetic.docx'), 'Unsupported Office fixture; must not be parsed')
    Invoke-LibraryCommand $libraries 'saveSettings' @{ outputDirectory = $documents; screenshotDirectory = $photos; ffmpegPath = $FfmpegPath } | Out-Null
    Invoke-LibraryCommand $libraries 'saveSettings' @{ imageAnalysisMode = 'vision'; visionModel = 'qwen3-vl:2b' } | Out-Null
    Invoke-LibraryCommand $libraries 'saveSettings' @{ outputDirectory = $documents } | Out-Null
    $settingsCheck = (Get-ProfileState $libraries).settings
    Assert-Profile ($settingsCheck.imageAnalysisMode -eq 'vision' -and $settingsCheck.visionModel -eq 'qwen3-vl:2b' -and $settingsCheck.ffmpegPath -eq $FfmpegPath) 'Saving old settings fields discarded the new settings or configured executable.'
    Invoke-LibraryCommand $libraries 'saveSettings' @{ omniParserEndpoint = 'http://127.0.0.1:9157'; localVisionEndpoint = 'http://127.0.0.1:11434' } | Out-Null
    $migratedSettings = (Get-ProfileState ($constructor.Invoke([object[]]@($librariesRoot)))).settings
    Assert-Profile ($migratedSettings.omniParserEndpoint -eq 'http://127.0.0.1:5118/omniparser' -and $migratedSettings.localVisionEndpoint -eq 'http://127.0.0.1:5118/ollama') 'Direct legacy provider defaults were not migrated to the Yumlog APIM facades.'
    foreach ($invalid in @(
        @{ imageAnalysisMode = 'automatic' }, @{ imageAnalysisMode = $null },
        @{ omniParserEndpoint = 'http://example.com:9157' }, @{ omniParserEndpoint = 'http://localhost:9157' },
        @{ omniParserEndpoint = 'http://user:pass@127.0.0.1:9157' }, @{ omniParserEndpoint = 'http://127.0.0.1:9157/parse' },
        @{ localVisionEndpoint = 'http://127.0.0.1:11434?x=1' }, @{ localVisionEndpoint = 'http://127.0.0.1:11434/#x' },
        @{ localVisionEndpoint = 'file:///C:/models' }, @{ visionModel = '' }, @{ visionModel = 'remote-cloud' }
    )) {
        $rejected = $false
        try { Invoke-LibraryCommand $libraries 'saveSettings' $invalid | Out-Null } catch { $rejected = $true }
        Assert-Profile $rejected 'Vision settings accepted an invalid mode, model or non-loopback origin.'
    }
    Invoke-LibraryCommand $libraries 'saveSettings' @{ imageAnalysisMode = 'ocr' } | Out-Null
    Assert-Profile ((Get-ProfileState ($constructor.Invoke([object[]]@($librariesRoot)))).settings.imageAnalysisMode -eq 'ocr') 'Vision settings were not persisted.'
    Invoke-LibraryCommand $libraries 'refreshLibraries' | Out-Null
    $discovered = Get-ProfileState $libraries
    Assert-Profile (($discovered.connectedLibraries.id -contains 'screenshots') -and ($discovered.connectedLibraries.id -contains 'pictures') -and ($discovered.connectedLibraries.id -contains 'videos') -and ($discovered.connectedLibraries.id -contains 'documents')) 'Missing standard connected libraries.'
    Assert-Profile (@($discovered.libraryAssets | Where-Object kind -eq 'video').Count -eq 1) 'Video discovery did not include the isolated Videos root.'
    Assert-Profile (@($discovered.libraryAssets | Where-Object status -eq 'not-supported').Count -eq 1) 'Office file was not explicitly marked unsupported.'
    Assert-Profile (@($discovered.libraryAssets | Where-Object libraryId -eq 'screenshots').Count -eq 3) 'Screenshot discovery count is incorrect.'
    $snapshotBefore = $discovered | ConvertTo-Json -Depth 100 -Compress
    [IO.File]::WriteAllText((Join-Path $documents '30-added-after-refresh.txt'), 'Explicit discovery only')
    Assert-Profile (((Get-ProfileState $libraries) | ConvertTo-Json -Depth 100 -Compress) -eq $snapshotBefore) 'Snapshot performed discovery or mutated cached state.'
    Remove-Item -LiteralPath (Join-Path $documents '30-added-after-refresh.txt')
    $photo = $discovered.screenshotGallery.photos | Where-Object name -eq '00-invoice-synthetic.png'
    Invoke-LibraryCommand $libraries 'selectPhoto' @{ photoId = $photo.id } | Out-Null
    $selectedImage = Get-ProfileState $libraries
    Assert-Profile ($null -eq $selectedImage.selectedSource.vision) 'An unanalysed image claimed a model review.'
    Assert-Profile ($selectedImage.selectedSource.kind -eq 'image' -and $selectedImage.selectedId -eq '' -and $selectedImage.selectedSource.sha256 -eq $originalImageHash -and $selectedImage.selectedSource.width -eq 768) 'Photo selection did not bind image identity/properties.'
    $libraries = $constructor.Invoke([object[]]@($librariesRoot))
    Assert-Profile ((Get-ProfileState $libraries).selectedSource.id -eq $selectedImage.selectedSource.id) 'Image selection did not survive restart.'
    $mediaMethod = $workspaceType.GetMethod('TryGetMedia', $flags)
    $registeredImage = $mediaMethod.Invoke($libraries, [object[]]@([string]$selectedImage.selectedSource.id))
    Assert-Profile ($null -ne $registeredImage -and $registeredImage.Value -eq $image) 'Selected image was not registered by its source-specific media ID.'
    Assert-Profile ($null -eq $mediaMethod.Invoke($libraries, [object[]]@([string]$image))) 'Media registry accepted an arbitrary path.'
    $analysis = Invoke-LibraryCommand $libraries 'decimate'
    $analyzed = Get-ProfileState $libraries
    Assert-Profile ($analysis.data.status -in @('completed','partial')) 'Image analysis returned no structured completion state.'
    Assert-Profile (@($analyzed.artifacts | Where-Object kind -in @('audio','transcript','voice','agentVoice')).Count -eq 0) 'Image analysis invented audio artifacts.'
    $atomic = (Invoke-LibraryCommand $libraries 'library').data
    Assert-Profile ($atomic.source.sha256 -eq $originalImageHash -and @($atomic.cards | Where-Object modality -ne 'image').Count -eq 0) 'Image cards have wrong hash or modality.'
    Assert-Profile ($atomic.cards[0].attributes.width.status -eq 'measured' -and $atomic.cards[1].attributes.tags.status -eq 'inferred') 'Measured and inferred evidence were conflated.'
    Assert-Profile ($atomic.cards[1].tags -contains 'invoice') 'Filename lexical evidence was not tagged.'
    Assert-Profile ($null -eq $analyzed.selectedSource.vision -and $null -ne $atomic.cards[1].attributes.ocr) 'OCR-only results either claimed vision review or discarded provider evidence.'
    $ocrEvidence = $atomic.cards[1].attributes.ocr
    if ($ocrEvidence.result) {
        Assert-Profile ($ocrEvidence.result.provider -eq 'windows-media-ocr-cpu' -and $ocrEvidence.windowsAi.isAvailable -eq $false) 'CPU fallback lost the blocked Windows AI diagnostic.'
        Assert-Profile (@($ocrEvidence.result.lines.words | Where-Object { $null -ne $_.confidence }).Count -eq 0) 'CPU OCR fabricated word confidence.'
    } else {
        Assert-Profile ($ocrEvidence.provider -eq 'windows-ai' -and $ocrEvidence.isAvailable) 'Available original Windows AI provider was bypassed.'
    }
    $ocr = $analyzed.artifacts | Where-Object kind -eq 'ocr' | Select-Object -First 1
    $ocrText = (Invoke-LibraryCommand $libraries 'readArtifact' @{ artifactId = $ocr.id }).data
    if ($analysis.data.status -eq 'completed') {
        Assert-Profile ($ocrText -match 'INVOICE|LIBRARY|SAMPLE') 'Available native OCR did not read the synthetic high-contrast fixture.'
    } else {
        Assert-Profile ($atomic.cards[1].attributes.ocrText.status -eq 'unavailable') 'Unavailable OCR was not explicitly reported.'
    }
    $photoAnalysis = $analyzed.photoAnalysis | Where-Object id -eq $photo.id
    Assert-Profile ($photoAnalysis.status -eq $analysis.data.status -and $photoAnalysis.sha256 -eq $originalImageHash -and $photoAnalysis.analyzedAt) 'Gallery analysis lost source status, hash or timestamp.'
    Assert-Profile (($photoAnalysis.tags -join ',') -eq ($atomic.cards[1].tags -join ',') -and $photoAnalysis.ocrCharacters -eq $ocrText.Length) 'Gallery tags/OCR count disagree with actual analysis.'
    Assert-Profile ($photoAnalysis.preview -ceq $ocrText.Substring(0, [Math]::Min(600, $ocrText.Length)) -and $null -eq $photoAnalysis.text) 'Snapshot leaked full OCR or did not return the bounded preview.'
    $unknown = Invoke-LibraryCommand $libraries 'searchScreenshots' @{ query = 'zzzxxyyunknown' }
    Assert-Profile (@($unknown.data).Count -eq 0) 'Unknown query matched unrelated screenshots.'
    $filenameMatches = Invoke-LibraryCommand $libraries 'searchScreenshots' @{ query = 'corrupt' }
    Assert-Profile (@($filenameMatches.data).Count -eq 1 -and $filenameMatches.data[0].method -eq 'BM25 lexical relevance' -and $filenameMatches.data[0].score -gt 0) 'Unanalyzed filename was not searchable with an honest lexical score.'
    if ($analysis.data.status -eq 'completed') {
        $ocrMatches = Invoke-LibraryCommand $libraries 'searchScreenshots' @{ query = 'SAMPLE' }
        Assert-Profile (@($ocrMatches.data | Where-Object id -eq $photo.id).Count -eq 1 -and $ocrMatches.data[0].matchedTerms -contains 'sample') 'OCR-only query did not find the image.'
        Assert-Profile (($ocrMatches.data | ConvertTo-Json -Compress) -eq ((Invoke-LibraryCommand $libraries 'searchScreenshots' @{ query = 'SAMPLE' }).data | ConvertTo-Json -Compress)) 'Repeated BM25 ranking was unstable.'
    }
    foreach ($query in @('', ('x' * 257), '!!!', 42)) {
        $rejected = $false
        try { Invoke-LibraryCommand $libraries 'searchScreenshots' @{ query = $query } | Out-Null }
        catch { $rejected = $_.Exception.ToString() -match 'query|Search requires' }
        Assert-Profile $rejected 'Search accepted an empty, oversized, nonlexical or non-string query.'
    }
    $cube = (Invoke-LibraryCommand $libraries 'bitcube').data
    Assert-Profile ($cube.schema -eq 'urn:yumlog:visual-pixel-cube:v1' -and $cube.modality -eq 'visual' -and $cube.source_sha256 -eq $originalImageHash) 'Visual cube schema/provenance is incorrect.'
    Assert-Profile ($cube.points_preview.Count -eq 4096 -and $null -eq $cube.sample_rate -and $null -eq $cube.layers.tonality -and $null -eq $cube.layers.confidence) 'Visual cube pretended to be an audio cube.'
    Assert-Profile (@($cube.points_preview | Where-Object { $_.r -eq 1 -and $_.g -eq 0 -and $_.b -eq 0 }).Count -gt 0) 'Cube RGB values are not measured from the source pixels.'
    Assert-Profile ($cube.layers.edge.mean -ge 0 -and $cube.layers.saturation.mean -gt 0) 'Native image feature measurements are missing.'
    $cubeSchema = $analyzed.artifacts | Where-Object { $_.kind -eq 'schema' -and $_.name -eq 'visual-bitcube.schema.json' } | Select-Object -First 1
    $schemaText = (Invoke-LibraryCommand $libraries 'readArtifact' @{ artifactId = $cubeSchema.id }).data
    Assert-Profile (($cube | ConvertTo-Json -Depth 100 -Compress | Test-Json -Schema $schemaText)) 'Visual cube does not validate against its emitted schema.'
    $cached = Invoke-LibraryCommand $libraries 'decimate'
    Assert-Profile $cached.data.cached 'Unchanged image analysis did not reuse its fingerprint cache.'
    $card = Join-Path $librariesRoot 'image-card.json'
    Invoke-LibraryCommand $libraries 'exportCard' @{} @($card) | Out-Null
    Assert-Profile ((Get-Content -Raw -LiteralPath $card | ConvertFrom-Json).asset.sha256 -eq $originalImageHash) 'Image Paperboy card lost source identity.'
    $bundle = Join-Path $librariesRoot 'image.paperboy.zip'
    Invoke-LibraryCommand $libraries 'bundle' @{} @($bundle) | Out-Null
    $archive = [IO.Compression.ZipFile]::OpenRead($bundle)
    try { Assert-Profile (@($archive.Entries | Where-Object Name -eq '00-invoice-synthetic.png').Count -eq 1) 'Image Harvest bundle omitted the source.' }
    finally { $archive.Dispose() }
    Assert-Profile ((Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash.ToLowerInvariant() -eq $originalImageHash) 'Analysis or gallery modified the original image.'
    $cachedStatePath = Join-Path $librariesRoot 'studio.json'
    $cachedSource = (Get-Content -Raw -LiteralPath $cachedStatePath | ConvertFrom-Json).sources | Where-Object { $_.asset.path -eq $image }
    Assert-Profile ($cachedSource.text -ceq $ocrText -and $cachedSource.ocrCharacters -eq $ocrText.Length) 'Full OCR was not persisted in the source cache.'
    $legacyCacheRoot = [string](Join-Path $OutputRoot 'legacy-ocr-cache')
    New-Item -ItemType Directory -Force -Path $legacyCacheRoot | Out-Null
    $legacyCache = Get-Content -Raw -LiteralPath $cachedStatePath | ConvertFrom-Json
    foreach ($source_ in $legacyCache.sources) {
        foreach ($name in @('tags','text','ocrCharacters','analyzedAt','visionMetadata')) { $source_.PSObject.Properties.Remove($name) }
        $source_ | Add-Member -NotePropertyName tags -NotePropertyValue $null
        $source_ | Add-Member -NotePropertyName text -NotePropertyValue $null
    }
    $legacyCache | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath (Join-Path $legacyCacheRoot 'studio.json')
    $legacyCacheInstance = $constructor.Invoke([object[]]@($legacyCacheRoot))
    $oldPhoto = (Get-ProfileState $legacyCacheInstance).photoAnalysis | Where-Object id -eq $photo.id
    Assert-Profile ($oldPhoto.tags.Count -eq 0 -and $oldPhoto.preview -eq '' -and $null -eq $oldPhoto.analyzedAt) 'Legacy cache was hydrated during Snapshot instead of explicit analysis.'
    Assert-Profile ($null -eq $oldPhoto.vision -and $null -eq (Get-ProfileState $legacyCacheInstance).selectedSource.vision) 'Legacy cached lexical analysis was presented as new vision review.'
    Assert-Profile ((Invoke-LibraryCommand $legacyCacheInstance 'decimate').data.cached) 'Legacy analysis rerun failed to reuse existing artifacts.'
    $migratedPhoto = (Get-ProfileState $legacyCacheInstance).photoAnalysis | Where-Object id -eq $photo.id
    Assert-Profile ($migratedPhoto.preview -ceq $photoAnalysis.preview -and ($migratedPhoto.tags -join ',') -eq ($photoAnalysis.tags -join ',') -and $migratedPhoto.analyzedAt) 'Explicit rerun did not recover persisted OCR and tags from legacy artifacts.'
    $ocrFile = $cachedSource.artifacts | Where-Object kind -eq 'ocr' | Select-Object -First 1
    $libraryFile = $cachedSource.artifacts | Where-Object kind -eq 'atomicLibrary' | Select-Object -First 1
    foreach ($file_ in @($ocrFile.path, $libraryFile.path)) { Move-Item -LiteralPath $file_ -Destination ($file_ + '.withheld') }
    try {
        $offlinePhoto = (Get-ProfileState $libraries).photoAnalysis | Where-Object id -eq $photo.id
        Assert-Profile (($offlinePhoto | ConvertTo-Json -Compress) -eq ($photoAnalysis | ConvertTo-Json -Compress)) 'Snapshot depended on reading OCR/library files.'
        if ($analysis.data.status -eq 'completed') {
            Assert-Profile (@((Invoke-LibraryCommand $libraries 'searchScreenshots' @{ query = 'SAMPLE' }).data | Where-Object id -eq $photo.id).Count -eq 1) 'Cached full-text search read analysis artifacts from disk.'
        }
    } finally {
        foreach ($file_ in @($ocrFile.path, $libraryFile.path)) { Move-Item -LiteralPath ($file_ + '.withheld') -Destination $file_ }
    }
    Assert-Profile (-not (Invoke-LibraryCommand $libraries 'decimate' @{ force = 'true' }).data.cached) 'String force did not bypass the analysis cache.'
    Assert-Profile (-not (Invoke-LibraryCommand $libraries 'ocr' @{ force = $true }).data.cached) 'Boolean force did not bypass the OCR cache.'
    Assert-Profile ((Invoke-LibraryCommand $libraries 'ocr').data.cached) 'Ordinary OCR rerun no longer reused its cache.'
    $beforeChange = Get-ProfileState $libraries
    $oldArtifactId = ($beforeChange.artifacts | Where-Object kind -eq 'ocr' | Select-Object -First 1).id
    $sourceDirectoryCount = @(Get-ChildItem -LiteralPath $photos -File).Count
    New-LibraryImage $image 'CHANGED SYNTHETIC IMAGE'
    Invoke-LibraryCommand $libraries 'probe' | Out-Null
    $changed = Get-ProfileState $libraries
    Assert-Profile ($changed.selectedSource.sha256 -ne $originalImageHash -and $changed.artifacts.Count -eq 0) 'Changed source retained stale semantic artifacts.'
    $invalidatedPhoto = $changed.photoAnalysis | Where-Object id -eq $photo.id
    Assert-Profile ($invalidatedPhoto.tags.Count -eq 0 -and $invalidatedPhoto.preview -eq '' -and $invalidatedPhoto.ocrCharacters -eq 0 -and $null -eq $invalidatedPhoto.analyzedAt) 'Changed source retained cached OCR/tags.'
    Assert-Profile ($null -eq $invalidatedPhoto.vision -and $null -eq $changed.selectedSource.vision) 'Changed source retained stale vision metadata.'
    Assert-Profile ($null -eq $mediaMethod.Invoke($libraries, [object[]]@([string]$oldArtifactId))) 'Changed source retained a stale media artifact registration.'
    Assert-Profile (@((Invoke-LibraryCommand $libraries 'searchScreenshots' @{ query = 'SAMPLE' }).data | Where-Object id -eq $photo.id).Count -eq 0) 'Changed source retained a stale lexical index.'
    Assert-Profile (-not (Invoke-LibraryCommand $libraries 'decimate').data.cached) 'Changed source incorrectly hit the analysis cache.'
    Assert-Profile (@(Get-ChildItem -LiteralPath $photos -File).Count -eq $sourceDirectoryCount) 'Derivations were written into the screenshot library.'
    Remove-Item -LiteralPath $missingImage
    $batch1 = Invoke-LibraryCommand $libraries 'decimateLibrary' @{ libraryId = 'screenshots'; limit = 1 }
    Assert-Profile ($batch1.data.total -eq 3 -and $batch1.data.remaining -eq 2 -and $batch1.data.skipped -eq 1) 'First batch did not report cached source and remaining items accurately.'
    $libraries = $constructor.Invoke([object[]]@($librariesRoot))
    $batch2 = Invoke-LibraryCommand $libraries 'decimateLibrary' @{ libraryId = 'screenshots'; limit = 1 }
    Assert-Profile ($batch2.data.failed -eq 1 -and $batch2.data.remaining -eq 1) 'Corrupt image failure or persisted cursor was lost.'
    $report = Get-Content -Raw -LiteralPath $batch2.data.reportPath | ConvertFrom-Json
    Assert-Profile ($report.items.Count -eq 2 -and $report.items[1].status -eq 'failed' -and $report.items[1].message.Length -gt 0) 'Per-file failure was not persisted immediately.'
    $batch3 = Invoke-LibraryCommand $libraries 'decimateLibrary' @{ libraryId = 'screenshots'; limit = 1 }
    Assert-Profile ($batch3.data.skipped -eq 1 -and $batch3.data.remaining -eq 0) 'Unavailable source was not explicitly skipped.'
    $documentsBatch = Invoke-LibraryCommand $libraries 'decimateLibrary' @{ libraryId = 'documents' }
    Assert-Profile ($documentsBatch.data.completed -eq 1 -and $documentsBatch.data.failed -eq 1 -and $documentsBatch.data.skipped -eq 1) 'Text structure, invalid JSON, or unsupported Office reporting is incorrect.'
    $videoAsset = (Get-ProfileState $libraries).libraryAssets | Where-Object kind -eq 'video' | Select-Object -First 1
    Invoke-LibraryCommand $libraries 'selectLibraryAsset' @{ assetId = $videoAsset.id } | Out-Null
    $videoAnalysis = Invoke-LibraryCommand $libraries 'decimate'
    Assert-Profile ($videoAnalysis.data.status -eq 'partial') 'Video without configured transcription falsely claimed full completion.'
    $videoState = Get-ProfileState $libraries
    $videoLibrary = (Invoke-LibraryCommand $libraries 'library').data
    Assert-Profile (@($videoLibrary.cards | Where-Object modality -eq 'video').Count -gt 0 -and @($videoLibrary.cards | Where-Object modality -eq 'audio').Count -eq 0) 'Audio-unavailable video lost visual evidence or invented speech.'
    $frame = $videoState.artifacts | Where-Object kind -eq 'frame' | Select-Object -First 1
    Invoke-LibraryCommand $libraries 'selectImageArtifact' @{ artifactId = $frame.id } | Out-Null
    Invoke-LibraryCommand $libraries 'decimate' | Out-Null
    $frameCards = (Invoke-LibraryCommand $libraries 'library').data
    Assert-Profile ($frameCards.cards[0].attributes.sourceProvenance.sourceSha256 -eq $videoLibrary.source.sha256) 'Frame analysis lost its parent recording hash.'
    Invoke-LibraryCommand $libraries 'selectVideo' @{ videoId = $videoState.selectedId } | Out-Null
    Assert-Profile ((Get-ProfileState $libraries).selectedSource.kind -eq 'video') 'Selecting a video did not clear static-source selection.'
    Invoke-LibraryCommand $libraries 'subtitles' | Out-Null
    Assert-Profile ((Invoke-LibraryCommand $libraries 'decimate').data.status -eq 'completed') 'Attached timed captions did not restore full supported video analysis.'
    Assert-Profile ((Invoke-LibraryCommand $libraries 'decimate').data.cached) 'Unchanged video/caption analysis did not reuse its cache.'
    $completeVideo = (Invoke-LibraryCommand $libraries 'library').data
    Assert-Profile (@($completeVideo.cards | Where-Object modality -eq 'audio').Count -gt 0) 'Existing speech cards were lost when timed captions are available.'
    $tallImage = Join-Path $pictures 'tall-ocr-fixture.png'
    New-LibraryImage $tallImage 'TOP NATIVE RECOGNITION' 6000
    Invoke-LibraryCommand $libraries 'refreshLibraries' | Out-Null
    $tallAsset = (Get-ProfileState $libraries).libraryAssets | Where-Object name -eq 'tall-ocr-fixture.png'
    Invoke-LibraryCommand $libraries 'selectLibraryAsset' @{ assetId = $tallAsset.id } | Out-Null
    $tallAnalysis = Invoke-LibraryCommand $libraries 'decimate'
    if ($analysis.data.status -eq 'completed') {
        Assert-Profile ($tallAnalysis.data.status -eq 'completed') 'Bounded native OCR tiling failed on a 6,000-pixel-tall image.'
        $tallLibrary = (Invoke-LibraryCommand $libraries 'library').data
        Assert-Profile ($tallLibrary.cards[1].attributes.ocrText.value -match 'ZEBRA' -and $tallLibrary.cards[1].attributes.ocrText.value -match "`n") 'Tiled OCR omitted bottom-of-image evidence or line separation.'
        Assert-Profile (@((Invoke-LibraryCommand $libraries 'searchScreenshots' @{ query = 'ZEBRA' }).data).Count -eq 1) 'OCR from the final tile was not indexed.'
    }
    Invoke-LibraryCommand $libraries 'selectVideo' @{ videoId = $videoState.selectedId } | Out-Null
    $python = Get-Command python -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($python -and $python.Source -notlike '*WindowsApps*') {
        & $python.Source -c 'import numpy' *> $null
        if ($LASTEXITCODE -eq 0) {
            $audioCube = (Invoke-LibraryCommand $libraries 'bitcube').data
            Assert-Profile ($audioCube.cube.sample_rate -gt 0 -and $audioCube.cube.layers.signal -and $audioCube.cube.layers.tonality) 'Existing audio cube pipeline/regression schema changed.'
            Write-Host 'Existing audio cube pipeline passed using the already-installed Python/NumPy runtime (no install).'
        } else { Write-Host 'Audio cube runtime validation skipped: existing NumPy is unavailable; native image analysis has no Python dependency.' }
    } else { Write-Host 'Audio cube runtime validation skipped: existing Python is unavailable; native image analysis has no Python dependency.' }
    $validDocument = (Get-ProfileState $libraries).libraryAssets | Where-Object name -eq '00-valid-synthetic.json'
    Invoke-LibraryCommand $libraries 'selectLibraryAsset' @{ assetId = $validDocument.id } | Out-Null
    $documentCards = (Invoke-LibraryCommand $libraries 'library').data
    Assert-Profile ($documentCards.cards[0].attributes.fields.value.name -contains 'invoiceNumber') 'Native JSON document fields were not preserved.'
    $legacyRoot = [string](Join-Path $OutputRoot 'libraries-legacy')
    New-Item -ItemType Directory -Force -Path $legacyRoot | Out-Null
    $legacy = Get-Content -Raw -LiteralPath (Join-Path $workspace 'studio.json') | ConvertFrom-Json
    foreach ($name in @('sources','selectedSourceId','connectedLibraries','libraryAssets')) { $legacy.PSObject.Properties.Remove($name) }
    $legacy | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath (Join-Path $legacyRoot 'studio.json')
    $legacyInstance = $constructor.Invoke([object[]]@($legacyRoot))
    $legacyState = Get-ProfileState $legacyInstance
    Assert-Profile ($legacyState.videos.Count -eq $legacy.videos.Count -and $legacyState.selectedId -eq $legacy.selectedId -and $legacyState.libraryAssets.Count -eq 0) 'Legacy video state did not migrate without changing references.'
    $legacy.captures = @($legacy.videos[0].artifacts | Where-Object kind -eq 'frame' | Select-Object -First 1)
    $legacy.captures[0].kind = 'screenshot'
    $legacy.selectedId = ''
    $legacy | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath (Join-Path $legacyRoot 'studio.json')
    $captureInstance = $constructor.Invoke([object[]]@($legacyRoot))
    Invoke-LibraryCommand $captureInstance 'selectImageArtifact' @{ artifactId = $legacy.captures[0].id } | Out-Null
    Assert-Profile ((Get-ProfileState $captureInstance).selectedSource.kind -eq 'image') 'Global standalone screenshot could not be selected.'
    $deepFolder = $documents
    1..8 | ForEach-Object { $deepFolder = Join-Path $deepFolder ('nested-' + $_) }
    New-Item -ItemType Directory -Force -Path $deepFolder | Out-Null
    [IO.File]::WriteAllText((Join-Path $deepFolder 'bounded-synthetic.txt'), 'Do not silently call bounded discovery complete')
    $junction = Join-Path $pictures 'linked-fixture'
    New-Item -ItemType Junction -Path $junction -Target $photos | Out-Null
    try {
        Invoke-LibraryCommand $libraries 'refreshLibraries' | Out-Null
        $boundedState = Get-ProfileState $libraries
        Assert-Profile (($boundedState.connectedLibraries | Where-Object id -eq 'documents').truncated) 'Depth-limited discovery silently claimed completion.'
        Assert-Profile (($boundedState.connectedLibraries | Where-Object id -eq 'pictures').truncated) 'Linked-folder exclusion was not reported.'
        Assert-Profile (@($boundedState.libraryAssets | Where-Object path -like '*linked-fixture*').Count -eq 0) 'Discovery followed a directory junction.'
        $boundedBatch = Invoke-LibraryCommand $libraries 'decimateLibrary' @{ libraryId = 'documents'; limit = 1 }
        Assert-Profile ($boundedBatch.message -match 'Discovery is incomplete') 'Bounded library batch claimed whole-library completion.'
    } finally { [IO.Directory]::Delete($junction) }
    Write-Host 'Semantic libraries passed (cached OCR/tags, BM25 ranking, no artifact reads in Snapshot/search, legacy cache migration, force retries, bounded native OCR tiling, source/media/index invalidation, durable batches, partial-video evidence and frame provenance).'

    # Real SDK evidence only: local services are disabled and model provisioning is never requested.
    [string]$sdkImage = Join-Path $pictures 'picture-synthetic.png'
    [string]$sdkHash = (Get-FileHash -LiteralPath $sdkImage -Algorithm SHA256).Hash.ToLowerInvariant()
    [string]$sdkOutput = Join-Path $OutputRoot 'vision-contract'
    New-Item -ItemType Directory -Force -Path $sdkOutput | Out-Null
    $request = $visionType.GetMethod('request', $flags).Invoke($null, @('ocr', 'http://127.0.0.1:9157', 'http://127.0.0.1:11434', 'qwen3-vl:2b'))
    Assert-Profile (-not $request.EnableOmniParser -and -not $request.EnableLocalReview -and -not $request.ProvisionWindowsModels) 'Offline SDK contract would invoke local models or provision Windows models.'
    $sdkAnalysis = $visionType.GetMethod('analyze', $flags).Invoke($null, @($request, $sdkImage, $sdkHash, $sdkOutput))
    $receipt = $sdkAnalysis.Receipt.GetRawText() | ConvertFrom-Json -Depth 100
    Assert-Profile ($receipt.schema -eq 'urn:wingen.image:analysis:v1' -and $receipt.source.sha256 -eq $sdkHash -and $receipt.status -in @('completed','partial')) 'SDK receipt lost source identity or completion status.'
    Assert-Profile ($receipt.review.status -eq 'disabled' -and @($receipt.tags | Where-Object { $null -ne $_.confidence.score -or $_.confidence.calibrated }).Count -eq 0) 'Disabled review fabricated semantic confidence.'
    foreach ($provider in @($receipt.providers | Where-Object { $_.id -like 'windows-ai-*' -and $_.status -ne 'completed' })) {
        Assert-Profile ($receipt.status -ne 'completed' -and $provider.message) 'Blocked Windows AI provider was falsely marked completed.'
    }
    foreach ($artifact in $receipt.artifacts) {
        Assert-Profile ((Get-FileHash -LiteralPath $artifact.path -Algorithm SHA256).Hash.ToLowerInvariant() -eq $artifact.sha256) 'SDK artifact hash does not match persisted bytes.'
    }
    $semanticType = $assembly.GetType('Yumlog.Native.StudioSemantic', $true)
    $runWithVision = $semanticType.GetMethod('runImageWithVision', $flags)
    $visionOption = $runWithVision.GetParameters()[4].ParameterType.GetMethod('Some').Invoke($null, @($sdkAnalysis))
    $origin = [System.Text.Json.JsonDocument]::Parse('{}')
    try { $indexed = $runWithVision.Invoke($null, @($sdkImage, $sdkHash, $sdkOutput, $origin.RootElement, $visionOption)) }
    finally { $origin.Dispose() }
    $indexedCards = Get-Content -Raw -LiteralPath $indexed.LibraryPath | ConvertFrom-Json -Depth 100
    Assert-Profile ($indexedCards.cards[1].attributes.ocrText.value -ceq $receipt.ocr.text) 'Image indexing reran CPU OCR instead of using authoritative SDK OCR.'
    Assert-Profile (($indexedCards.cards[1].attributes.ocr | ConvertTo-Json -Depth 100 -Compress) -ceq ($receipt.ocr | ConvertTo-Json -Depth 100 -Compress)) 'Original SDK word confidence/coordinates were discarded.'
    Assert-Profile (@($indexedCards.cards | Where-Object kind -eq 'wingenImage').Count -eq 1 -and @($indexedCards.cards | Where-Object kind -eq 'visionTag').Count -eq $receipt.tags.Count) 'Provider receipt or atomic tag layers are missing.'
    Assert-Profile (@($indexedCards.cards | Where-Object { $_.source.sha256 -ne $sdkHash -or $_.flipcard.back.evidence.sha256 -ne $sdkHash }).Count -eq 0) 'Vision atomic layers lost source provenance.'
    Assert-Profile ($indexed.Status -eq $receipt.status -and $indexed.OcrCharacters -eq $receipt.ocr.text.Length) 'SDK status or authoritative OCR count was overwritten.'
    $summary = $sdkAnalysis.Summary.GetRawText() | ConvertFrom-Json -Depth 100
    Assert-Profile ($null -eq $summary.atlas.cells -and $summary.atlas.cellCount -gt 0 -and $summary.analysisPath) 'Snapshot vision summary duplicated the full pixel atlas or lost its receipt reference.'
    $bitcubeType = $assembly.GetType('Yumlog.Native.StudioBitCube', $true)
    $buildVisualWithVision = $bitcubeType.GetMethod('buildVisualWithVision', $flags)
    $omniFixturePath = Join-Path $OutputRoot 'omni-bitcube-fixture.json'
    @{
        tags = @(
            @{
                id = 'omni-fixture-region'
                label = 'Open button'
                role = 'button'
                bounds = @{ x = 0.0; y = 0.0; width = 32.0; height = 24.0 }
                observations = @(
                    @{
                        id = 'omni-fixture-observation'
                        source = 'omniparser'
                        label = 'Open button'
                        role = 'button'
                        score = $null
                        model = $null
                    }
                )
            }
        )
    } | ConvertTo-Json -Depth 20 -Compress | Set-Content -LiteralPath $omniFixturePath -NoNewline
    $omniSummaryDoc = [System.Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($omniFixturePath))
    $omniOption = $buildVisualWithVision.GetParameters()[3].ParameterType.GetMethod('Some').Invoke($null, @($omniSummaryDoc.RootElement))
    try {
        $omniCubeOutput = Join-Path $OutputRoot 'omni-bitcube-contract'
        $omniCube = $buildVisualWithVision.Invoke($null, @($sdkImage, $sdkHash, $omniCubeOutput, $omniOption))
        $omniCubeJson = Get-Content -Raw -LiteralPath $omniCube.Item1 | ConvertFrom-Json -Depth 100
    } finally { $omniSummaryDoc.Dispose() }
    Assert-Profile ($omniCubeJson.layers.omniparser.status -eq 'observed' -and $omniCubeJson.layers.omniparser.regionCount -eq 1) 'Visual bitcube discarded the OmniParser receipt layer.'
    Assert-Profile (@($omniCubeJson.points_preview | Where-Object { @($_.omniRegionIds).Count -gt 0 }).Count -gt 0) 'Visual bitcube samples do not retain OmniParser region intersections for bounding-box rendering.'
    $schema = Get-Content -Raw -LiteralPath (Join-Path $repo 'apps\Yumlog.Native\Studio\paperboy-source-card.schema.json') | ConvertFrom-Json -AsHashtable
    $summarySchema = @{ '$schema' = $schema.'$schema'; '$defs' = $schema.'$defs'; '$ref' = '#/$defs/vision' } | ConvertTo-Json -Depth 100
    Assert-Profile (($summary | ConvertTo-Json -Depth 100 -Compress | Test-Json -Schema $summarySchema)) 'Vision summary violates the source-card schema.'
    $policy = $visionType.GetMethod('fingerprint', $flags)
    $ocrPolicy = $policy.Invoke($null, @('ocr', 'http://127.0.0.1:9157', 'http://127.0.0.1:11434', 'qwen3-vl:2b'))
    foreach ($arguments in @(
        @('vision', 'http://127.0.0.1:9157', 'http://127.0.0.1:11434', 'qwen3-vl:2b'),
        @('ocr', 'http://127.0.0.1:9158', 'http://127.0.0.1:11434', 'qwen3-vl:2b'),
        @('ocr', 'http://127.0.0.1:9157', 'http://127.0.0.1:11435', 'qwen3-vl:2b'),
        @('ocr', 'http://127.0.0.1:9157', 'http://127.0.0.1:11434', 'qwen3-vl:4b')
    )) {
        Assert-Profile ($ocrPolicy -ne $policy.Invoke($null, $arguments)) 'Image cache ignored provider policy, model or endpoint changes.'
    }
    [string]$visionCacheRoot = Join-Path $OutputRoot 'vision-cache-contract'
    New-Item -ItemType Directory -Force -Path $visionCacheRoot | Out-Null
    $visionWorkspace = $constructor.Invoke([object[]]@($visionCacheRoot))
    Invoke-LibraryCommand $visionWorkspace 'saveSettings' @{ screenshotDirectory = [IO.Path]::GetDirectoryName($sdkImage) } | Out-Null
    $sdkPhoto = (Get-ProfileState $visionWorkspace).screenshotGallery.photos | Where-Object name -eq 'picture-synthetic.png'
    Invoke-LibraryCommand $visionWorkspace 'selectPhoto' @{ photoId = $sdkPhoto.id } | Out-Null
    $visionStatePath = Join-Path $visionCacheRoot 'studio.json'
    $visionCache = Get-Content -Raw -LiteralPath $visionStatePath | ConvertFrom-Json -Depth 100
    $visionSource = $visionCache.sources | Where-Object { $_.asset.path -eq $sdkImage }
    # Persist the actual offline SDK receipt to exercise restart/snapshot without a model-service fixture.
    $visionSource.visionMetadata = $sdkAnalysis.Summary.GetRawText()
    $visionSource.status = $receipt.status
    $visionSource.tags = $indexed.Tags
    $visionSource.text = $indexed.Text
    $visionSource.ocrCharacters = $indexed.OcrCharacters
    $visionSource.analyzedAt = [DateTimeOffset]::UtcNow.ToString('o')
    $visionSource.artifacts = @($indexed.Artifacts | ForEach-Object {
        @{ id = [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($_.Item2.ToUpperInvariant())))
           kind = $_.Item1; path = $_.Item2; start = $null; duration = $null; sourcePath = $sdkImage; sourceSha256 = $sdkHash }
    })
    $visionCache | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $visionStatePath
    $visionWorkspace = $constructor.Invoke([object[]]@($visionCacheRoot))
    $visionSnapshot = Get-ProfileState $visionWorkspace
    Assert-Profile ($visionSnapshot.selectedSource.vision.source.sha256 -eq $sdkHash -and $visionSnapshot.photoAnalysis[0].vision.analysisPath -eq $sdkAnalysis.AnalysisPath) 'Cached vision metadata did not survive restart.'
    $visionSnapshotJson = $visionSnapshot.selectedSource.vision | ConvertTo-Json -Depth 100 -Compress
    Move-Item -LiteralPath $sdkAnalysis.AnalysisPath -Destination ($sdkAnalysis.AnalysisPath + '.withheld')
    try {
        Assert-Profile (((Get-ProfileState $visionWorkspace).selectedSource.vision | ConvertTo-Json -Depth 100 -Compress) -ceq $visionSnapshotJson) 'Snapshot reread the vision receipt from disk.'
    } finally { Move-Item -LiteralPath ($sdkAnalysis.AnalysisPath + '.withheld') -Destination $sdkAnalysis.AnalysisPath }
    $visionCard = Join-Path $visionCacheRoot 'vision-card.json'
    Invoke-LibraryCommand $visionWorkspace 'exportCard' @{} @($visionCard) | Out-Null
    Assert-Profile ((Get-Content -Raw -LiteralPath $visionCard | Test-Json -SchemaFile (Join-Path $repo 'apps\Yumlog.Native\Studio\paperboy-source-card.schema.json'))) 'Image source-card schema rejected the persisted vision receipt.'
    New-LibraryImage $sdkImage 'CHANGED VISION CONTRACT IMAGE'
    Invoke-LibraryCommand $visionWorkspace 'probe' | Out-Null
    $invalidVision = Get-ProfileState $visionWorkspace
    Assert-Profile ($null -eq $invalidVision.selectedSource.vision -and $null -eq $invalidVision.photoAnalysis[0].vision -and $invalidVision.artifacts.Count -eq 0) 'Source changes did not invalidate persisted vision evidence.'
    Write-Host 'Vision contract passed (defaults, validation, migration, no-provisioning readiness, authoritative SDK OCR, null unmeasured confidence, receipt/tag layers, cache persistence, source hashes and cache policy).'
} else {
    Write-Warning 'Additional in-process profile contract assertions require a PowerShell host on .NET 11. Native smoke and CLI selftests remain available.'
}

if ($SkipUi) { Write-Host 'Studio native smoke passed (UI pass skipped).'; return }

$ui = Join-Path $OutputRoot 'ui'
New-Item -ItemType Directory -Force -Path $ui | Out-Null
Copy-Item -LiteralPath (Join-Path $harness 'package.json'), (Join-Path $harness 'check-ui.mjs') -Destination $ui
$linkedModules = $null
if ($NodeModules) {
    if (-not (Test-Path -LiteralPath (Join-Path $NodeModules 'playwright-core\package.json'))) { throw "playwright-core was not found under $NodeModules." }
    $linkedModules = Join-Path $ui 'node_modules'
    New-Item -ItemType Junction -Path $linkedModules -Target ([IO.Path]::GetFullPath($NodeModules)) | Out-Null
} else {
    Push-Location $ui
    try {
        npm install --no-audit --no-fund --loglevel=error
        if ($LASTEXITCODE -ne 0) { throw 'npm install for the Studio UI check failed. Pass -NodeModules with an existing playwright-core install, or -SkipUi.' }
    } finally { Pop-Location }
}

$previous = $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=$DevToolsPort"
$host_ = $null
try {
    $host_ = Start-Process -FilePath $smoke -ArgumentList @('ui', "`"$workspace`"") -PassThru -WindowStyle Normal
    $deadline = (Get-Date).AddSeconds(60)
    $ready = $false
    while (-not $ready -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        if ($host_.HasExited) { throw "Studio UI host exited early (exit $($host_.ExitCode))." }
        try { $ready = @((Invoke-RestMethod "http://127.0.0.1:$DevToolsPort/json/list" -TimeoutSec 2) | Where-Object url -like '*yumlog-studio.local*').Count -gt 0 } catch { }
    }
    if (-not $ready) { throw 'Studio WebView2 did not expose the DevTools endpoint in time.' }
    node (Join-Path $ui 'check-ui.mjs') (Join-Path $OutputRoot 'studio-smoke.png')
    if ($LASTEXITCODE -ne 0) { throw "Studio UI check failed (exit $LASTEXITCODE)." }
} finally {
    $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = $previous
    if ($host_ -and -not $host_.HasExited) { $host_.Kill($true); $host_.WaitForExit(10000) | Out-Null }
    if ($linkedModules -and (Test-Path -LiteralPath $linkedModules)) { [IO.Directory]::Delete($linkedModules) }
}
Write-Host "Studio smoke passed (native and UI). Screenshot: $(Join-Path $OutputRoot 'studio-smoke.png')"
