namespace Yumlog.Native

open System
open System.Collections.Concurrent
open System.Globalization
open System.IO
open System.IO.Compression
open System.Net
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Paperboy.Desktop.Services
open Yumlog.Native.Mdkg

module DesktopLibrary =
    type Settings =
        { OutputDirectory: string
          ScreenshotDirectory: string
          CardSize: string
          DlmLibRoot: string
          FfmpegPath: string
          WhisperPath: string
          WhisperModel: string
          GenAudioPython: string
          GenAudioRoot: string
          GenAudioEngine: string
          GenAudioVoice: string
          VibeVoiceModel: string
          ImageAnalysisMode: string
          OmniParserEndpoint: string
          LocalVisionEndpoint: string
          VisionModel: string
          BitNetEndpoint: string
          WingenEndpoint: string }

    type Artifact =
        { Id: string
          Kind: string
          Path: string
          Start: Nullable<float>
          Duration: Nullable<float>
          SourcePath: string
          SourceSha256: string }

    type Photo =
        { Id: string
          Name: string
          ModifiedAt: DateTimeOffset
          Bytes: int64 }

    type ScreenshotGallery =
        { Directory: string
          Status: string
          Message: string
          Photos: Photo array
          Truncated: bool }

    type Video =
        { Id: string
          Path: string
          AddedAt: DateTimeOffset
          Media: DesktopMedia.MediaInfo option
          Poster: string
          Artifacts: Artifact array
          ProjectId: string }

    type Project =
        { Id: string
          Name: string
          Path: string }

    type SourceState =
        { Asset: StudioLibraries.Asset
          Width: int; Height: int; Sha256: string; Pipeline: string; Status: string
          Origin: string; Artifacts: Artifact array
          Tags: string array; Text: string; OcrCharacters: int; AnalyzedAt: Nullable<DateTimeOffset>
          VisionMetadata: string }

    let private emptySource asset hash origin : SourceState =
        { Asset = asset; Width = 0; Height = 0; Sha256 = hash; Pipeline = ""; Status = "not-analyzed"
          Origin = origin; Artifacts = [||]; Tags = [||]; Text = ""; OcrCharacters = 0; AnalyzedAt = Nullable(); VisionMetadata = "" }

    type BatchItem =
        { AssetId: string; Path: string; Sha256: string; Pipeline: string; Status: string
          Message: string; UpdatedAt: DateTimeOffset }

    type BatchReport =
        { LibraryId: string; Items: BatchItem array; Cursor: int; Total: int
          AssetIds: string array; DiscoveryTruncated: bool; UpdatedAt: DateTimeOffset }

    type Library =
        { Settings: Settings
          SelectedId: string
          Videos: Video array
          Captures: Artifact array
          Projects: Project array
          SelectedProjectId: string
          SelectedSourceId: string
          Sources: SourceState array
          ConnectedLibraries: StudioLibraries.Connection array
          LibraryAssets: StudioLibraries.Asset array }

    type ToolTab =
        { Key: string
          Label: string
          Role: string
          Inputs: string array
          Outputs: string array
          Actions: string array }

    let tabs =
        [| { Key = "video"; Label = "Video"; Role = "recording-and-clips"
             Inputs = [| "recording"; "startSeconds"; "endSeconds"; "captureDuration" |]
             Outputs = [| "video"; "clip" |]; Actions = [| "import"; "record"; "clip"; "openSource" |] }
           { Key = "screenshot"; Label = "Screenshot"; Role = "screen-and-scene-capture"
             Inputs = [| "recording"; "timestamp"; "sceneThreshold"; "frameLimit" |]
             Outputs = [| "frame"; "screenshot"; "systemSpecs"; "photoGallery" |]
             Actions = [| "capture"; "systemSpecs"; "windowsTask"; "ocr"; "decimate"; "analyzeImage"; "frame"; "scenes"; "refreshScreenshots"; "searchScreenshots"; "chooseScreenshotsDirectory"; "selectPhoto"; "selectImageArtifact" |] }
           { Key = "audio"; Label = "Audio"; Role = "audio-extraction"
             Inputs = [| "audioTrack" |]; Outputs = [| "audio"; "spectrogram" |]; Actions = [| "wave"; "spectrogram" |] }
           { Key = "transcript"; Label = "Transcript"; Role = "caption-and-speech-transcription"
             Inputs = [| "captionFile"; "subtitleTrack"; "audioTrack"; "whisperModel" |]; Outputs = [| "transcript" |]
             Actions = [| "attachTranscript"; "subtitles"; "transcribe"; "genAudioTranscribe" |] }
           { Key = "agents"; Label = "Agents"; Role = "native-capability-catalog"
             Inputs = [| "extensionManifests"; "windowsAiRuntime"; "audioTrack" |]
             Outputs = [| "catalog"; "ocrReadiness"; "agentVoices"; "agentVoice" |]
             Actions = [| "catalog"; "ocrStatus"; "loadOcr"; "visionStatus"; "provisionVision"; "detectAgentVoices"; "agentVoices" |] }
           { Key = "voices"; Label = "Voices"; Role = "recording-speakers-and-narration"
             Inputs = [| "audioTrack"; "installedVoice"; "script" |]
             Outputs = [| "agentVoices"; "agentVoice"; "voice" |]
             Actions = [| "detectAgentVoices"; "agentVoices"; "voices"; "speak"; "genAudioSpeak" |] }
           { Key = "insights"; Label = "Insights"; Role = "recording-and-frame-analysis"
             Inputs = [| "recording"; "frame"; "timedMetadata" |]; Outputs = [| "mediaInfo"; "ocr"; "runbook" |]
             Actions = [| "probe"; "ocr"; "runbook"; "decimate"; "importAnalysis" |] }
           { Key = "bitcube"; Label = "bitcube"; Role = "inverse-hdr-cube"
             Inputs = [| "audioTrack"; "selectedImage" |]; Outputs = [| "bitcube"; "audio"; "visualPixelCube" |]
             Actions = [| "bitcube"; "wave" |] }
           { Key = "library"; Label = "Library"; Role = "atomic-flipcard-schemas"
             Inputs = [| "sourceRecording"; "selectedImage"; "transcript"; "documents"; "connectedLibraries" |]; Outputs = [| "atomicLibrary"; "bitdot"; "schema" |]
             Actions = [| "library"; "decimate"; "refreshLibraries"; "selectLibraryAsset"; "decimateLibrary"; "attachDocument"; "exportArtifact" |] }
           { Key = "harvest"; Label = "Harvest"; Role = "paperboy-delivery"
             Inputs = [| "workspaceFolder"; "recording"; "derivedArtifacts"; "paperboyCard" |]
             Outputs = [| "cardJson"; "paperboyBundle"; "semanticModel"; "inverseHdrGrid"; "fileTags"; "similarityPatterns" |]
             Actions = [| "harvestWorkspace"; "exportCard"; "copyCard"; "copySchema"; "bundle"; "openArtifact"; "exportArtifact" |] }
           { Key = "settings"; Label = "Settings"; Role = "local-workspace-configuration"
             Inputs = [| "outputDirectory"; "cardSize"; "dlmLibRoot"; "ffmpeg"; "whisper"; "imageAnalysisMode"; "omniParserEndpoint"; "localVisionEndpoint"; "visionModel"; "bitNetEndpoint"; "wingenEndpoint" |]; Outputs = [| "workspaceSettings" |]
             Actions = [| "detectLocalTools"; "saveSettings"; "setSize"; "openOutput" |] } |]

    let cardSizes = [| "compact"; "studio"; "wide" |]
    let defaultScreenshotDirectory = (StudioProfile.currentFolders ()).Screenshots
    let private photoExtensions = StudioLibraries.imageExtensions
    let cardSchema = "https://darbotlabs.github.io/yumlog/paperboy-video-card.schema.json"

    let private existingFile path =
        not (String.IsNullOrWhiteSpace(path)) && File.Exists(path)

    let private existingDirectory path =
        not (String.IsNullOrWhiteSpace(path)) && Directory.Exists(path)

    let private commandOnPath (name: string) =
        let separator = string Path.PathSeparator
        (Environment.GetEnvironmentVariable("PATH") |> orEmptyIfNull).Split(separator)
        |> Array.filter (String.IsNullOrWhiteSpace >> not)
        |> Array.collect (fun directory ->
            [| Path.Combine(directory, name)
               Path.Combine(directory, name + ".exe")
               Path.Combine(directory, name + ".cmd") |])
        |> Array.tryFind existingFile
        |> Option.defaultValue ""

    let private childFiles directory patterns =
        if not (existingDirectory directory) then [||]
        else
            patterns
            |> Array.collect (fun pattern ->
                try Directory.GetFiles(directory, pattern, SearchOption.AllDirectories)
                with :? IOException | :? UnauthorizedAccessException -> [||])

    let private firstExistingPath values =
        values |> Array.tryFind (fun path -> existingFile path || existingDirectory path) |> Option.defaultValue ""

    let private asDlmLibPath value =
        if String.IsNullOrWhiteSpace(value) then ""
        elif String.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(value)), "dlm-lib", StringComparison.OrdinalIgnoreCase) then Path.GetFullPath(value)
        else Path.GetFullPath(Path.Combine(value, "dlm-lib"))

    let private detectDlmLibRoot () =
        // An explicitly configured root (DLM_LIB_ROOT / YUMLOG_DLM_LIB) wins even when it does not exist yet.
        // Otherwise use an existing well-known root, and finally the per-user LocalAppData root, so a
        // machine-specific drive letter is never chosen as a default.
        let explicitRoots =
            [| asDlmLibPath (Environment.GetEnvironmentVariable("DLM_LIB_ROOT") |> orEmptyIfNull)
               asDlmLibPath (Environment.GetEnvironmentVariable("YUMLOG_DLM_LIB") |> orEmptyIfNull) |]
            |> Array.filter (String.IsNullOrWhiteSpace >> not)
        let configured =
            [| yield! explicitRoots
               @"E:\dlm-lib"; @"D:\dlm-lib"; @"G:\dlm-lib"
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dlm-lib") |]
        firstExistingPath configured
        |> fun path ->
            if path <> "" then path
            elif explicitRoots.Length > 0 then explicitRoots[0]
            else Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DarbotLabs", "Yumlog", "dlm-lib")

    let private detectGenAudioRoot dlm =
        firstExistingPath [|
            Environment.GetEnvironmentVariable("GEN_AUDIO_ROOT") |> orEmptyIfNull
            Environment.GetEnvironmentVariable("YUMLOG_GEN_AUDIO_ROOT") |> orEmptyIfNull
            @"G:\gen-audio"; @"D:\gen-audio"; @"E:\gen-audio"
            Path.Combine(dlm, "services", "gen-audio")
            Path.Combine(dlm, "gen-audio")
        |]

    let private detectVibeVoiceModel dlm =
        firstExistingPath [|
            Environment.GetEnvironmentVariable("GEN_AUDIO_VIBEVOICE_ASR_MODEL") |> orEmptyIfNull
            Path.Combine(dlm, "models", "vibevoice-asr-hf")
            Path.Combine(dlm, "models", "VibeVoice-ASR")
        |]

    let private detectGenAudioPython root =
        let candidates =
            [| Environment.GetEnvironmentVariable("GEN_AUDIO_PYTHON") |> orEmptyIfNull
               Path.Combine(root, ".venv-kokoro-onnx", "Scripts", "python.exe")
               Path.Combine(root, ".venv", "Scripts", "python.exe")
               commandOnPath "python"
               commandOnPath "py" |]
        candidates |> Array.tryFind existingFile |> Option.defaultValue ""

    let private key (path: string) =
        path.ToUpperInvariant() |> Encoding.UTF8.GetBytes |> SHA256.HashData |> Convert.ToHexStringLower

    let private artifact kind path start duration : Artifact =
        { Id = key path; Kind = kind; Path = path; Start = start; Duration = duration; SourcePath = ""; SourceSha256 = "" }

    let private plain kind path = artifact kind path (Nullable()) (Nullable())

    let private fileName (path: string) = Path.GetFileName(path) |> orEmptyIfNull
    let private title (path: string) = Path.GetFileNameWithoutExtension(path) |> orEmptyIfNull

    let private descriptor (item: Artifact) =
        {| id = item.Id; kind = item.Kind; name = fileName item.Path; start = item.Start; duration = item.Duration
           exists = File.Exists(item.Path) |}

    let private metadataPath (video: Video) =
        [ yield! video.Artifacts |> Array.filter (fun a -> a.Kind = "timedMetadata") |> Array.map (fun a -> a.Path)
          yield Path.ChangeExtension(video.Path, ".mdkg") |> orEmptyIfNull ]
        |> List.tryFind File.Exists

    let private artifacts (video: Video) =
        match metadataPath video with
        | Some path when not (video.Artifacts |> Array.exists (fun item -> item.Id = key path)) ->
            Array.append video.Artifacts [| plain "timedMetadata" path |]
        | _ -> video.Artifacts

    let private manifest (size: string) (video: Video) =
        {| schema = cardSchema
           version = "1.0"
           id = "paperboy.video." + video.Id
           title = title video.Path
           role = "video-workspace"
           description = "Yumlog recording and derived media"
           inputs = [| "video"; "captureSettings"; "optionalSidecars" |]
           outputs = tabs |> Array.collect (fun tab -> tab.Outputs) |> Array.distinct
           actions = tabs |> Array.collect (fun tab -> tab.Actions) |> Array.distinct
           liveTileState = if File.Exists(video.Path) then "ready" else "missing"
           asset = {| name = fileName video.Path; addedAt = video.AddedAt; media = video.Media |}
           artifacts = artifacts video |> Array.map descriptor
           flipcard =
               {| size = size
                  sizes = cardSizes
                  front = {| title = title video.Path; defaultTab = "video" |}
                  back = {| title = "Paperboy"; schema = cardSchema |}
                  tabs = tabs |} |}

    let private writeAtomic (path: string) value =
        let staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp"
        try
            NativeJson.write staging value
            File.Move(staging, path, true)
        finally
            File.Delete(staging)

    let field (name: string) (payload: JsonElement) =
        if payload.ValueKind = JsonValueKind.Object then
            match payload.TryGetProperty(name) with
            | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> orEmptyIfNull
            | _ -> ""
        else ""

    let private bounded name min max payload =
        match Double.TryParse(field name payload, NumberStyles.Float, CultureInfo.InvariantCulture) with
        | true, value when Double.IsFinite(value) && value >= min && value <= max -> value
        | _ -> invalidArg name $"Enter {name} between {DesktopMedia.number min} and {DesktopMedia.number max}."

    let private forceRequested (payload: JsonElement) =
        match payload.TryGetProperty("force") with
        | false, _ -> false
        | true, value when value.ValueKind = JsonValueKind.True -> true
        | true, value when value.ValueKind = JsonValueKind.False -> false
        | true, value when value.ValueKind = JsonValueKind.String ->
            match Boolean.TryParse(value.GetString()) with
            | true, force -> force
            | _ -> invalidArg "force" "force must be true or false."
        | _ -> invalidArg "force" "force must be a boolean or the string true/false."

    let private readPreview (path: string) =
        use reader = new StreamReader(path)
        let buffer = Array.zeroCreate<char> 160000
        let read = reader.ReadBlock(buffer)
        let suffix = if reader.EndOfStream then "" else "\n\n[Preview truncated. Open the file to read the rest.]"
        String(buffer, 0, read) + suffix

    let private ocrStatus () =
        match WinAppRuntime.tryInitialize() with
        | Error hr -> $"Windows App Runtime bootstrap failed: {WinAppRuntime.hresultText hr}"
        | Ok () ->
            let state = WindowsAiOcr.getReadyState()
            $"Windows AI OCR: {WindowsAiOcr.readyStateName state}."

    type Workspace(root: string) =
        let folders = StudioProfile.workspaceFolders root
        let profile = StudioProfile.Manager(root, folders)
        let dlmRoot = detectDlmLibRoot ()
        let genAudioRoot = detectGenAudioRoot dlmRoot
        let settings =
            { OutputDirectory = folders.Documents; ScreenshotDirectory = folders.Screenshots; CardSize = "studio"
              DlmLibRoot = dlmRoot
              FfmpegPath = ""; WhisperPath = ""; WhisperModel = ""
              GenAudioPython = detectGenAudioPython genAudioRoot
              GenAudioRoot = genAudioRoot
              GenAudioEngine = Environment.GetEnvironmentVariable("YUMLOG_GEN_AUDIO_ENGINE") |> orEmptyIfNull |> fun value -> if String.IsNullOrWhiteSpace(value) then "kokoro_onnx" else value
              GenAudioVoice = Environment.GetEnvironmentVariable("YUMLOG_GEN_AUDIO_VOICE") |> orEmptyIfNull |> fun value -> if String.IsNullOrWhiteSpace(value) then "kokoro_onnx.af_heart" else value
              VibeVoiceModel = detectVibeVoiceModel dlmRoot
              ImageAnalysisMode = StudioVision.defaultMode folders.Mode; OmniParserEndpoint = StudioVision.defaultOmniParserEndpoint
              LocalVisionEndpoint = StudioVision.defaultLocalVisionEndpoint; VisionModel = StudioVision.defaultModel
              BitNetEndpoint = "http://127.0.0.1:5118/bitnet"; WingenEndpoint = "http://127.0.0.1:5118/wingen" }
        let statePath = Path.Combine(root, "studio.json")
        let defaults =
            { Settings = settings; SelectedId = ""; Videos = [||]; Captures = [||]; Projects = [||]; SelectedProjectId = ""
              SelectedSourceId = ""; Sources = [||]; ConnectedLibraries = [||]; LibraryAssets = [||] }
        let normalize (library: Library) =
            { library with
                Settings =
                    { library.Settings with
                        FfmpegPath = StudioProfile.migrateFfmpegPath library.Settings.FfmpegPath
                        ScreenshotDirectory = StudioProfile.migrateScreenshotDirectory folders.Screenshots library.Settings.ScreenshotDirectory
                        OutputDirectory = StudioProfile.migrateOutputDirectory root folders.Documents library.Settings.OutputDirectory
                        DlmLibRoot = if String.IsNullOrWhiteSpace library.Settings.DlmLibRoot then settings.DlmLibRoot else library.Settings.DlmLibRoot
                        GenAudioPython =
                            if String.IsNullOrWhiteSpace library.Settings.GenAudioPython
                               || (StudioProfile.samePath library.Settings.GenAudioRoot settings.GenAudioRoot
                                   && String.Equals(library.Settings.GenAudioPython, commandOnPath "python", StringComparison.OrdinalIgnoreCase)
                                   && not (String.IsNullOrWhiteSpace settings.GenAudioPython))
                            then settings.GenAudioPython
                            else library.Settings.GenAudioPython
                        GenAudioRoot = if String.IsNullOrWhiteSpace library.Settings.GenAudioRoot then settings.GenAudioRoot else library.Settings.GenAudioRoot
                        GenAudioEngine = if String.IsNullOrWhiteSpace library.Settings.GenAudioEngine then settings.GenAudioEngine else library.Settings.GenAudioEngine
                        GenAudioVoice = if String.IsNullOrWhiteSpace library.Settings.GenAudioVoice then settings.GenAudioVoice else library.Settings.GenAudioVoice
                        VibeVoiceModel = if String.IsNullOrWhiteSpace library.Settings.VibeVoiceModel then settings.VibeVoiceModel else library.Settings.VibeVoiceModel
                        ImageAnalysisMode = if String.IsNullOrEmpty library.Settings.ImageAnalysisMode then settings.ImageAnalysisMode else library.Settings.ImageAnalysisMode
                        OmniParserEndpoint = if String.IsNullOrEmpty library.Settings.OmniParserEndpoint then settings.OmniParserEndpoint else library.Settings.OmniParserEndpoint
                        LocalVisionEndpoint =
                            if String.IsNullOrWhiteSpace library.Settings.LocalVisionEndpoint
                               || String.Equals(library.Settings.LocalVisionEndpoint, "http://127.0.0.1:11434", StringComparison.OrdinalIgnoreCase)
                            then settings.LocalVisionEndpoint
                            else library.Settings.LocalVisionEndpoint
                        VisionModel =
                            if String.IsNullOrWhiteSpace library.Settings.VisionModel
                               || String.Equals(library.Settings.VisionModel, "qwen3-vl:2b-instruct", StringComparison.OrdinalIgnoreCase)
                            then settings.VisionModel
                            else library.Settings.VisionModel
                        BitNetEndpoint = if String.IsNullOrEmpty library.Settings.BitNetEndpoint then settings.BitNetEndpoint else library.Settings.BitNetEndpoint
                        WingenEndpoint = if String.IsNullOrEmpty library.Settings.WingenEndpoint then settings.WingenEndpoint else library.Settings.WingenEndpoint }
                SelectedProjectId = orEmptyIfNull library.SelectedProjectId
                SelectedSourceId = orEmptyIfNull library.SelectedSourceId
                Sources =
                    (if obj.ReferenceEquals(library.Sources, null) then [||] else library.Sources)
                    |> Array.map (fun source ->
                        { source with
                            Tags = (if obj.ReferenceEquals(source.Tags, null) then [||] else source.Tags) |> Array.filter (String.IsNullOrWhiteSpace >> not) |> Array.distinct
                            Text = StudioLibraries.boundedText source.Text
                            OcrCharacters = max (orEmptyIfNull source.Text).Length (max 0 source.OcrCharacters)
                            Status = if (orEmptyIfNull source.Text).Length > StudioLibraries.maxCachedTextCharacters then "partial" else source.Status
                            Origin = orEmptyIfNull source.Origin
                            VisionMetadata = orEmptyIfNull source.VisionMetadata
                            Artifacts = if obj.ReferenceEquals(source.Artifacts, null) then [||] else source.Artifacts })
                ConnectedLibraries = if obj.ReferenceEquals(library.ConnectedLibraries, null) then [||] else library.ConnectedLibraries
                LibraryAssets = if obj.ReferenceEquals(library.LibraryAssets, null) then [||] else library.LibraryAssets
                Projects = if obj.ReferenceEquals(library.Projects, null) then [||] else library.Projects
                Videos = library.Videos |> Array.map (fun video -> { video with ProjectId = orEmptyIfNull video.ProjectId }) }
        let loaded = if File.Exists(statePath) then NativeJson.readOver defaults statePath else defaults
        let mutable state = normalize loaded
        do
            // Persist only obsolete defaults. References to old media and custom project roots are not rewritten.
            if loaded.Settings <> state.Settings then writeAtomic statePath state
        let mediaPaths = ConcurrentDictionary<string, string>(StringComparer.Ordinal)
        let photoPaths = ConcurrentDictionary<string, string>(StringComparer.Ordinal)
        let mutable gallery =
            { Directory = state.Settings.ScreenshotDirectory; Status = "missing"; Message = "Screenshot folder is unavailable."
              Photos = [||]; Truncated = false }
        let config () = NativeConfig.load NativeConfig.defaultConfigPath
        let recordConfig () =
            let original = (config ()).Record
            if String.IsNullOrWhiteSpace(state.Settings.FfmpegPath) then original
            else { original with FFmpegPath = state.Settings.FfmpegPath }
        let ffmpeg () = NativeRecording.resolveFfmpeg (recordConfig ())
        let validateLocalEndpoint name (value: string) =
            match Uri.TryCreate(value, UriKind.Absolute) with
            | true, parsed ->
                let uri = nonNull parsed
                if uri.Scheme <> "http" || uri.UserInfo <> "" || uri.Query <> "" || uri.Fragment <> "" then
                    invalidArg name "Use an HTTP loopback endpoint without credentials, query, or fragment."
                match IPAddress.TryParse(uri.Host.Trim('[', ']')) with
                | true, address when IPAddress.IsLoopback(nonNull address) ->
                    uri.GetComponents(UriComponents.SchemeAndServer ||| UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/')
                | _ -> invalidArg name "Use an HTTP loopback IP endpoint, not a DNS name or remote host."
            | _ -> invalidArg name "Use an HTTP loopback endpoint such as http://127.0.0.1:5118/bitnet."
        let localToolDetection () =
            let dlm = state.Settings.DlmLibRoot
            let models = Path.Combine(dlm, "models")
            let services = Path.Combine(dlm, "services")
            let commandValues names =
                names |> Array.choose (fun name -> let path = commandOnPath name in if path = "" then None else Some path) |> Array.distinct
            let discoveredModel pattern roots =
                roots |> Array.collect (fun root -> childFiles root [| pattern |]) |> Array.distinct
            let ffmpegCandidates =
                [| Path.Combine(AppContext.BaseDirectory, ".tools", "ffmpeg", "bin", "ffmpeg.exe")
                   Path.Combine(AppContext.BaseDirectory, "Yumlog.Native", ".tools", "ffmpeg", "bin", "ffmpeg.exe")
                   Environment.GetEnvironmentVariable("YUMLOG_FFMPEG") |> orEmptyIfNull
                   Environment.GetEnvironmentVariable("FFMPEG") |> orEmptyIfNull
                   yield! commandValues [| "ffmpeg" |]
                   if state.Settings.FfmpegPath <> "" then state.Settings.FfmpegPath |]
                |> Array.filter existingFile |> Array.distinct
            let pythonCandidates =
                [| Environment.GetEnvironmentVariable("GEN_AUDIO_PYTHON") |> orEmptyIfNull
                   yield! commandValues [| "python"; "py" |]
                   if state.Settings.GenAudioPython <> "" then state.Settings.GenAudioPython |]
                |> Array.filter existingFile |> Array.distinct
            let whisperCandidates =
                [| Environment.GetEnvironmentVariable("WHISPER_PATH") |> orEmptyIfNull
                   Environment.GetEnvironmentVariable("YUMLOG_WHISPER_PATH") |> orEmptyIfNull
                   yield! commandValues [| "whisper-cli"; "whisper" |]
                   if state.Settings.WhisperPath <> "" then state.Settings.WhisperPath |]
                |> Array.filter existingFile |> Array.distinct
            let whisperModels =
                [| Environment.GetEnvironmentVariable("WHISPER_MODEL") |> orEmptyIfNull
                   Environment.GetEnvironmentVariable("YUMLOG_WHISPER_MODEL") |> orEmptyIfNull
                   yield! discoveredModel "*.bin" [| Path.Combine(models, "whisper"); Path.Combine(dlm, "whisper") |]
                   if state.Settings.WhisperModel <> "" then state.Settings.WhisperModel |]
                |> Array.filter existingFile |> Array.distinct
            let genAudioRoots =
                [| Environment.GetEnvironmentVariable("GEN_AUDIO_ROOT") |> orEmptyIfNull
                   Environment.GetEnvironmentVariable("YUMLOG_GEN_AUDIO_ROOT") |> orEmptyIfNull
                   Path.Combine(services, "gen-audio"); Path.Combine(dlm, "gen-audio")
                   if state.Settings.GenAudioRoot <> "" then state.Settings.GenAudioRoot |]
                |> Array.filter existingDirectory |> Array.distinct
            let vibeModels =
                [| Environment.GetEnvironmentVariable("GEN_AUDIO_VIBEVOICE_ASR_MODEL") |> orEmptyIfNull
                   Path.Combine(models, "vibevoice"); Path.Combine(dlm, "vibevoice")
                   Path.Combine(models, "vibevoice-asr-hf"); Path.Combine(dlm, "models", "vibevoice-asr-hf")
                   Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "huggingface", "hub", "models--microsoft--VibeVoice-ASR")
                   if state.Settings.VibeVoiceModel <> "" then state.Settings.VibeVoiceModel |]
                |> Array.filter existingDirectory |> Array.distinct
            let genAudioRoot =
                [| Environment.GetEnvironmentVariable("GEN_AUDIO_ROOT") |> orEmptyIfNull
                   Environment.GetEnvironmentVariable("YUMLOG_GEN_AUDIO_ROOT") |> orEmptyIfNull
                   @"G:\gen-audio"; @"D:\gen-audio"; @"E:\gen-audio"
                   Path.Combine(services, "gen-audio"); Path.Combine(dlm, "gen-audio")
                   if state.Settings.GenAudioRoot <> "" then state.Settings.GenAudioRoot |]
                |> Array.filter existingDirectory |> Array.distinct
                |> Array.tryHead |> Option.defaultValue ""
            let kokoroPython = Path.Combine(genAudioRoot, ".venv-kokoro-onnx", "Scripts", "python.exe")
            let selectedPython =
                if existingFile kokoroPython then kokoroPython
                else Array.tryHead pythonCandidates |> Option.defaultValue state.Settings.GenAudioPython
            let voiceCandidates =
                if existingDirectory (Path.Combine(genAudioRoot, "voices", "kokoro_onnx")) then
                    Directory.GetFiles(Path.Combine(genAudioRoot, "voices", "kokoro_onnx"), "*.json")
                    |> Array.map (fun file -> "kokoro_onnx." + Path.GetFileNameWithoutExtension(file))
                else [||]
            let selectedVoice =
                [| Environment.GetEnvironmentVariable("YUMLOG_GEN_AUDIO_VOICE") |> orEmptyIfNull
                   "kokoro_onnx.af_heart"
                   yield! voiceCandidates |]
                |> Array.tryFind (fun voice -> voice = "kokoro_onnx.af_heart" || voiceCandidates |> Array.contains voice)
                |> Option.defaultValue state.Settings.GenAudioVoice
            let fields =
                {| dlmLibRoot = dlm
                   ffmpegPath = Array.tryHead ffmpegCandidates |> Option.defaultValue state.Settings.FfmpegPath
                   whisperPath = Array.tryHead whisperCandidates |> Option.defaultValue state.Settings.WhisperPath
                   whisperModel = Array.tryHead whisperModels |> Option.defaultValue state.Settings.WhisperModel
                   genAudioPython = selectedPython
                   genAudioRoot = genAudioRoot
                   genAudioEngine = if String.IsNullOrWhiteSpace(state.Settings.GenAudioEngine) then (Environment.GetEnvironmentVariable("YUMLOG_GEN_AUDIO_ENGINE") |> orEmptyIfNull |> fun value -> if value = "" then "kokoro_onnx" else value) else state.Settings.GenAudioEngine
                   genAudioVoice = if String.IsNullOrWhiteSpace(state.Settings.GenAudioVoice) then selectedVoice else state.Settings.GenAudioVoice
                   vibeVoiceModel = Array.tryHead vibeModels |> Option.defaultValue state.Settings.VibeVoiceModel |}
            {| fields = fields
               candidates =
                {| dlmLibRoot =
                    [| dlm
                       asDlmLibPath (Environment.GetEnvironmentVariable("DLM_LIB_ROOT") |> orEmptyIfNull)
                       asDlmLibPath (Environment.GetEnvironmentVariable("YUMLOG_DLM_LIB") |> orEmptyIfNull)
                       @"E:\dlm-lib"; @"D:\dlm-lib"; @"G:\dlm-lib" |]
                    |> Array.filter (String.IsNullOrWhiteSpace >> not) |> Array.distinct
                   ffmpegPath = ffmpegCandidates; whisperPath = whisperCandidates; whisperModel = whisperModels
                   genAudioPython = [| selectedPython; yield! pythonCandidates |] |> Array.distinct
                   genAudioRoot = [| genAudioRoot; yield! genAudioRoots |] |> Array.distinct
                   genAudioEngine = [| fields.genAudioEngine; "kokoro_onnx"; "vibevoice_realtime" |] |> Array.distinct
                   genAudioVoice = [| fields.genAudioVoice; yield! voiceCandidates |] |> Array.distinct
                   vibeVoiceModel = [| Path.Combine(models, "vibevoice-asr-hf"); yield! vibeModels |] |> Array.distinct
                   bitNetEndpoint = [| state.Settings.BitNetEndpoint; "http://127.0.0.1:5118/bitnet" |] |> Array.distinct
                   wingenEndpoint = [| state.Settings.WingenEndpoint; "http://127.0.0.1:5118/wingen" |] |> Array.distinct |}
               apimPort = 5118
               ffmpegBundled = Array.exists (fun (path: string) -> path.Contains(".tools", StringComparison.OrdinalIgnoreCase)) ffmpegCandidates |}
        let genAudio () =
            { GenAudio.defaults with
                Python = state.Settings.GenAudioPython; Root = state.Settings.GenAudioRoot
                Engine = state.Settings.GenAudioEngine; Voice = state.Settings.GenAudioVoice
                VibeVoiceModel = state.Settings.VibeVoiceModel }

        let projectById id = state.Projects |> Array.tryFind (fun project -> project.Id = id)
        let usesProfileFolders () = StudioProfile.samePath state.Settings.OutputDirectory folders.Documents
        let recordingRoot (project: Project) =
            if StudioProfile.samePath project.Path (Path.Combine(folders.Documents, "projects", project.Id)) then
                Path.Combine(folders.Videos, "projects", project.Id, "recordings")
            else Path.Combine(project.Path, "recordings")
        let captureRoot () =
            match projectById state.SelectedProjectId with
            | Some project when StudioProfile.samePath project.Path (Path.Combine(folders.Documents, "projects", project.Id)) ->
                Path.Combine(folders.Pictures, "projects", project.Id)
            | Some project -> Path.Combine(project.Path, "outputs")
            | None -> if usesProfileFolders () then folders.Pictures else state.Settings.OutputDirectory
        let under (rootPath: string) (file: string) =
            if String.IsNullOrWhiteSpace(rootPath) || String.IsNullOrWhiteSpace(file) then false
            else
                let rootFull = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                let fileFull = Path.GetFullPath(file)
                fileFull.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
                || fileFull.StartsWith(rootFull + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || fileFull.StartsWith(rootFull + string Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        let inferProject path =
            state.Projects |> Array.tryFind (fun project -> under project.Path path || under (recordingRoot project) path)
        let slug (name: string) =
            let cleaned = Regex.Replace(name.Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-')
            if cleaned = "" then "project" else cleaned
        let projectRoot (video: Video) =
            match projectById video.ProjectId with
            | Some project -> Directory.CreateDirectory(Path.Combine(project.Path, "outputs")).FullName
            | None -> state.Settings.OutputDirectory
        let hasAudio (video: Video) =
            match video.Media with
            | Some info -> not (String.IsNullOrWhiteSpace info.AudioCodec)
            | None -> true
        let live id = state.Videos |> Array.find (fun video -> video.Id = id)
        let save updated =
            writeAtomic statePath updated
            state <- updated

        let selected () =
            if state.SelectedSourceId <> "" then None
            else state.Videos |> Array.tryFind (fun video -> video.Id = state.SelectedId)
        let selectedAsset () = state.Sources |> Array.tryFind (fun item -> item.Asset.Id = state.SelectedSourceId)
        let activeArtifacts () =
            match selectedAsset (), selected () with
            | Some item, _ -> item.Artifacts
            | _, Some video -> artifacts video
            | _ -> state.Captures
        let current () : Video = selected () |> Option.defaultWith (fun () -> invalidOp "Open a recording first.")
        let source () =
            let video = current ()
            StudioLibraries.ensureLocal video.Path
            video

        let update (video: Video) =
            save { state with Videos = state.Videos |> Array.map (fun original -> if original.Id = video.Id then video else original) }

        let newDirectory root =
            let name = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..7]
            Directory.CreateDirectory(Path.Combine(root, name)).FullName

        let jobAt root produce =
            let directory = newDirectory root
            try produce directory
            with _ ->
                try Directory.Delete(directory, true) with _ -> ()
                reraise ()

        let job produce = jobAt state.Settings.OutputDirectory produce

        let attach (video: Video) files =
            update { video with Artifacts = Array.append files video.Artifacts }

        let createArtifactAt root (video: Video) kind name create =
            jobAt root (fun directory ->
                let file = Path.Combine(directory, name)
                create file
                if not (File.Exists(file)) then invalidOp "The tool did not produce an output file."
                attach video [| plain kind file |])

        let createArtifact (video: Video) kind name create =
            createArtifactAt (projectRoot video) video kind name create

        let makeVideo path =
            if not (File.Exists(path)) || not (DesktopMedia.videoExtensions.Contains(DesktopMedia.extension path)) then
                invalidOp "Choose a supported video file."
            StudioLibraries.ensureLocal path
            let id = key path
            let info =
                try Some(DesktopMedia.probe (ffmpeg ()) path)
                with
                | :? ComponentModel.Win32Exception -> None
                | :? UnauthorizedAccessException -> None
                | :? InvalidOperationException as error when not (error.Message.EndsWith("does not contain a video track.", StringComparison.Ordinal)) -> None
            let poster =
                let directory = Directory.CreateDirectory(Path.Combine(root, "Posters")).FullName
                let destination = Path.Combine(directory, id + ".jpg")
                if not (File.Exists(destination)) then
                    let temporary = Path.Combine(directory, id + ".new.jpg")
                    try
                        File.Delete(temporary)
                        DesktopMedia.poster (ffmpeg ()) path temporary
                        if File.Exists(temporary) then File.Move(temporary, destination)
                    with _ -> File.Delete(temporary)
                if File.Exists(destination) then destination else ""
            { Id = id; Path = path; AddedAt = DateTimeOffset.UtcNow; Media = info; Poster = poster; Artifacts = [||]; ProjectId = "" }

        let place (path: string) =
            if path.StartsWith(@"\\", StringComparison.Ordinal) then
                path
            else
                match projectById state.SelectedProjectId with
                | Some project when not (under project.Path path || under (recordingRoot project) path) ->
                    let folder = Directory.CreateDirectory(recordingRoot project).FullName
                    let destination = Path.Combine(folder, fileName path)
                    let target =
                        if not (File.Exists(destination)) then destination
                        elif String.Equals(GenAudio.sha256 destination, GenAudio.sha256 path, StringComparison.OrdinalIgnoreCase) then destination
                        else
                            let stem = Path.GetFileNameWithoutExtension(path) |> orEmptyIfNull
                            let ext = Path.GetExtension(path) |> orEmptyIfNull
                            Path.Combine(folder, stem + "-" + Guid.NewGuid().ToString("N")[..7] + ext)
                    if not (String.Equals(Path.GetFullPath(path), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) then
                        File.Copy(path, target, false)
                    target
                | _ -> path

        let assign (video: Video) =
            let projectId =
                match inferProject video.Path with
                | Some project -> project.Id
                | None -> orEmptyIfNull state.SelectedProjectId
            { video with ProjectId = projectId }

        let extractWave (video: Video) =
            if video.Artifacts |> Array.exists (fun artifact -> artifact.Kind = "audio" && File.Exists(artifact.Path)) then live video.Id
            else
                createArtifact video "audio" "audio.wav" (DesktopMedia.wave (ffmpeg ()) video.Path)
                live video.Id

        let extractCube (video: Video) =
            if video.Artifacts |> Array.exists (fun artifact -> artifact.Kind = "bitcube" && File.Exists(artifact.Path)) then live video.Id
            else
                let wav =
                    video.Artifacts
                    |> Array.tryFind (fun artifact -> artifact.Kind = "audio" && File.Exists(artifact.Path))
                    |> Option.map (fun artifact -> artifact.Path)
                    |> Option.defaultWith (fun () -> invalidOp "Extract the audio track before building a bitcube.")
                let directory = newDirectory (projectRoot video)
                let built = StudioBitCube.build root (genAudio ()) wav directory (title video.Path) (title video.Path)
                let files =
                    [| Some(plain "bitcube" built.AssetPath)
                       if built.CubeJsonPath <> "" && File.Exists(built.CubeJsonPath) then Some(plain "bitcubeCube" built.CubeJsonPath) else None
                       if built.PngPath <> "" && File.Exists(built.PngPath) then Some(plain "bitcubePng" built.PngPath) else None |]
                    |> Array.choose id
                attach (live video.Id) files
                live video.Id

        let ingestProjectVideo (video: Video) =
            if String.IsNullOrWhiteSpace video.ProjectId then video
            elif not (hasAudio video) then video
            else
                let withWave = extractWave (live video.Id)
                try extractCube withWave
                with _ -> withWave

        let import (paths: string array) =
            let placed = paths |> Array.map place
            let ids = placed |> Array.map key
            let previous = state.Videos |> Array.map (fun video -> video.Id) |> Set.ofArray
            let additions =
                placed |> Array.distinctBy key |> Array.filter (fun path -> not (previous.Contains(key path))) |> Array.map (makeVideo >> assign)
            if ids.Length > 0 then
                save { state with Videos = Array.append additions state.Videos; SelectedId = ids[0]; SelectedSourceId = "" }
            for video in additions do
                ingestProjectVideo (live video.Id) |> ignore
            match additions.Length with
            | 0 -> "Recording already in the library."
            | 1 -> "Recording added."
            | count -> $"Added {count} recordings."

        let findArtifact id =
            let files = activeArtifacts ()
            Array.append files state.Captures
            |> Array.tryFind (fun item -> item.Id = id && File.Exists(item.Path))
            |> Option.defaultWith (fun () -> invalidOp "The selected output is unavailable.")

        let register (id: string) (path: string) =
            if File.Exists(path) then mediaPaths[id] <- path

        let refreshScreenshots () =
            photoPaths.Clear()
            let folder = state.Settings.ScreenshotDirectory
            let unavailable status message =
                photoPaths.Clear()
                gallery <- { Directory = folder; Status = status; Message = message; Photos = [||]; Truncated = false }
            try
                let directory = DirectoryInfo(folder)
                StudioLibraries.ensurePath folder
                let options = EnumerationOptions(RecurseSubdirectories = false, IgnoreInaccessible = false,
                                                 AttributesToSkip = enum<FileAttributes> 0)
                // Hydrated cloud files are local; links/placeholders never trigger hydration.
                let entries = directory.EnumerateFiles("*", options) |> Seq.truncate 10001 |> Seq.toArray
                let mutable excluded = 0
                let photos =
                    entries |> Seq.truncate 10000
                    |> Seq.filter (fun file -> photoExtensions.Contains(DesktopMedia.extension file.Name))
                    |> Seq.filter (fun file ->
                        try StudioLibraries.ensureLocal file.FullName; true
                        with
                        | :? IOException | :? UnauthorizedAccessException | :? InvalidOperationException | :? ComponentModel.Win32Exception ->
                            excluded <- excluded + 1
                            false)
                    |> Seq.sortBy (fun file -> -file.LastWriteTimeUtc.Ticks, file.Name)
                    |> Seq.toArray
                let truncated = entries.Length > 10000
                let rows =
                    photos |> Array.map (fun file ->
                        let id = "photo-" + key file.FullName
                        photoPaths[id] <- file.FullName
                        { Id = id; Name = file.Name; ModifiedAt = DateTimeOffset(file.LastWriteTimeUtc); Bytes = file.Length })
                gallery <-
                    { Directory = folder; Status = if truncated || excluded > 0 then "partial" elif rows.Length = 0 then "empty" else "ready"
                      Message =
                        (if truncated then $"Showing {rows.Length} images from the first 10,000 files; folder discovery is incomplete. Choose a smaller folder to see more."
                         elif rows.Length = 0 then "No local PNG, JPEG, WebP, GIF, BMP or TIFF photos in this folder."
                         else $"{rows.Length} photos. Newest first.")
                        + (if excluded > 0 then $" {excluded} unavailable/linked images skipped; hydrate cloud files manually before refreshing." else "")
                      Photos = rows; Truncated = truncated || excluded > 0 }
            with
            | :? DirectoryNotFoundException
            | :? FileNotFoundException -> unavailable "missing" "Screenshot folder not found. Choose a folder or update its path in Settings."
            | :? UnauthorizedAccessException -> unavailable "unavailable" "Access to the screenshot folder was denied."
            | :? IOException as error -> unavailable "unavailable" $"Screenshot folder could not be read: {error.Message}"
            | :? InvalidOperationException as error -> unavailable "unavailable" error.Message
            | :? ComponentModel.Win32Exception as error -> unavailable "unavailable" error.Message
            | :? ArgumentException
            | :? NotSupportedException -> unavailable "unavailable" "The screenshot directory path is invalid. Update it in Settings."

        let photoPath id =
            match photoPaths.TryGetValue(id) with
            | true, path ->
                try
                    StudioLibraries.ensureLocal path
                    if String.Equals((Path.GetDirectoryName(path) |> orEmptyIfNull).TrimEnd('\\'),
                                        gallery.Directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) then
                        Some path
                    else None
                with
                | :? IOException
                | :? UnauthorizedAccessException
                | :? InvalidOperationException
                | :? ComponentModel.Win32Exception -> None
            | _ -> None

        let libraryRoots () =
            [| yield "screenshots", "Screenshots", state.Settings.ScreenshotDirectory
               yield "pictures", "Pictures · Yumlog", folders.Pictures
               yield "videos", "Videos · Yumlog", folders.Videos
               yield "documents", "Documents · Yumlog", folders.Documents
               if folders.Mode <> "isolated" then
                   yield "windowsVideos", "Windows Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
               yield "outputDocuments", "Configured output documents", state.Settings.OutputDirectory
               for project in state.Projects do
                   yield "project-" + project.Id, "Project · " + project.Name, project.Path
                   yield "recordings-" + project.Id, "Recordings · " + project.Name, recordingRoot project |]
            |> Array.filter (fun (_, _, path) -> not (String.IsNullOrWhiteSpace path))
            |> Array.distinctBy (fun (_, _, path) -> Path.GetFullPath(path).TrimEnd('\\').ToUpperInvariant())

        let cachedConnections () =
            let folders =
                libraryRoots () |> Array.map (fun (id, name, path) ->
                    state.ConnectedLibraries |> Array.tryFind (fun connection -> connection.Id = id && StudioProfile.samePath connection.Path path)
                    |> Option.defaultValue
                        { Id = id; Name = name; Path = path; Status = "not-checked"
                          Message = "Refresh connected libraries to discover local assets."; Total = 0; Truncated = false })
            let videos: StudioLibraries.Connection =
                { Id = "libraryVideos"; Name = "Registered video references"; Path = ""; Status = "ready"
                  Message = "Existing imported recording references; originals are not copied."; Total = state.Videos.Length; Truncated = false }
            Array.append folders [| videos |]

        let clearSourceMedia (item: SourceState) =
            mediaPaths.TryRemove(item.Asset.Id) |> ignore
            for artifact in item.Artifacts do mediaPaths.TryRemove(artifact.Id) |> ignore
            let videos =
                state.Videos |> Array.map (fun video ->
                    if StudioProfile.samePath video.Path item.Asset.Path then
                        for artifact in video.Artifacts do mediaPaths.TryRemove(artifact.Id) |> ignore
                        mediaPaths.TryRemove(video.Id + "-poster") |> ignore
                        { video with Artifacts = [||]; Media = None; Poster = "" }
                    else video)
            if videos <> state.Videos then save { state with Videos = videos }

        let refreshLibraries () =
            let roots = libraryRoots ()
            let discovered =
                roots |> Array.map (fun ((_, _, path) as root) ->
                    let excluded = roots |> Array.choose (fun (_, _, other) -> if StudioProfile.samePath path other then None else Some other)
                    StudioLibraries.discover excluded root)
            let registered =
                state.Videos |> Array.map (fun video -> StudioLibraries.describe "libraryVideos" video.Path)
            let rows =
                Array.append (discovered |> Array.collect snd) registered
                |> Array.distinctBy (fun asset -> asset.Id)
                |> Array.map (fun asset ->
                    let analyzed = asset.Status = "ready" && state.Sources |> Array.exists (fun source ->
                        source.Asset.Id = asset.Id && source.Asset.Bytes = asset.Bytes && source.Asset.ModifiedAt = asset.ModifiedAt
                        && Array.contains source.Status [| "completed"; "partial" |] && source.Artifacts |> Array.exists (fun a -> a.Kind = "atomicLibrary" && File.Exists(a.Path)))
                    { asset with Analyzed = analyzed })
            let sources =
                state.Sources |> Array.map (fun source ->
                    match rows |> Array.tryFind (fun asset -> asset.Id = source.Asset.Id) with
                    | Some asset when asset.Bytes <> source.Asset.Bytes || asset.ModifiedAt <> source.Asset.ModifiedAt || asset.Status <> "ready" ->
                        clearSourceMedia source
                        { emptySource asset "" source.Origin with Status = if asset.Status = "ready" then "not-analyzed" else asset.Status }
                    | _ -> source)
            save { state with ConnectedLibraries = discovered |> Array.map fst; LibraryAssets = rows; Sources = sources }

        let putSource (item: SourceState) =
            match state.Sources |> Array.tryFind (fun previous -> previous.Asset.Id = item.Asset.Id) with
            | Some previous ->
                for artifact in previous.Artifacts do
                    if not (item.Artifacts |> Array.exists (fun current -> current.Id = artifact.Id)) then mediaPaths.TryRemove(artifact.Id) |> ignore
            | _ -> ()
            let sources = Array.append [| item |] (state.Sources |> Array.filter (fun previous -> previous.Asset.Id <> item.Asset.Id))
            let assets = state.LibraryAssets |> Array.map (fun asset -> if asset.Id = item.Asset.Id then { item.Asset with LibraryId = asset.LibraryId } else asset)
            save { state with Sources = sources; LibraryAssets = assets }

        let fingerprint (asset: StudioLibraries.Asset) origin =
            let fresh = StudioLibraries.describe asset.LibraryId asset.Path
            let old = state.Sources |> Array.tryFind (fun source -> source.Asset.Id = asset.Id)
            let clearRegistered () =
                old |> Option.iter clearSourceMedia
            if fresh.Status <> "ready" then
                clearRegistered ()
                putSource { emptySource fresh "" origin with Status = fresh.Status }
                invalidOp fresh.Message
            StudioLibraries.ensureLocal asset.Path
            let hash = FileHash.sha256 asset.Path
            let record =
                match old with
                | Some item when item.Sha256 = hash ->
                    if origin <> "{}" && not (String.IsNullOrWhiteSpace origin) && item.Origin <> origin then
                        { emptySource fresh hash origin with Width = item.Width; Height = item.Height }
                    else { item with Asset = { fresh with Analyzed = item.Asset.Analyzed } }
                | _ ->
                    emptySource fresh hash origin
            if old |> Option.exists (fun previous -> previous.Sha256 <> hash || previous.Origin <> record.Origin) then
                // Invalidate before decoding, so a now-corrupt image cannot retain old semantic results.
                clearRegistered ()
                putSource record
            let record =
                if record.Asset.Kind = "image" && record.Width = 0 then
                    use input = File.OpenRead(asset.Path)
                    use bitmap = new System.Drawing.Bitmap(input)
                    { record with Width = bitmap.Width; Height = bitmap.Height }
                else record
            if old <> Some record then putSource record
            mediaPaths[record.Asset.Id] <- record.Asset.Path
            record

        let selectAsset (asset: StudioLibraries.Asset) origin =
            let asset = StudioLibraries.describe asset.LibraryId asset.Path
            if asset.Kind = "video" then
                StudioLibraries.ensureLocal asset.Path
                let id = key asset.Path
                if not (state.Videos |> Array.exists (fun video -> video.Id = id)) then
                    let video = makeVideo asset.Path |> assign
                    save { state with Videos = Array.append state.Videos [| video |] }
                save { state with SelectedId = id; SelectedSourceId = "" }
            else
                // Unsupported/unavailable documents remain visible and selectable without reading their content.
                let source =
                    if asset.Status = "ready" then fingerprint asset origin
                    else
                        state.Sources |> Array.tryFind (fun source -> source.Asset.Id = asset.Id) |> Option.iter clearSourceMedia
                        let source = { emptySource asset "" origin with Status = asset.Status }
                        putSource source
                        source
                save { state with SelectedId = ""; SelectedSourceId = source.Asset.Id }

        let checkedAsset () =
            let current = selectedAsset () |> Option.defaultWith (fun () -> invalidOp "Select an image or text document.")
            if current.Asset.Status = "not-supported" then invalidOp current.Asset.Message
            fingerprint current.Asset current.Origin

        let visionCache = ConcurrentDictionary<string, string * JsonElement option>()
        let visionSummary (item: SourceState) =
            match visionCache.TryGetValue(item.Asset.Id) with
            | true, (metadata, summary) when metadata = item.VisionMetadata -> summary
            | _ ->
                let summary = StudioVision.cachedSummary item.VisionMetadata
                visionCache[item.Asset.Id] <- item.VisionMetadata, summary
                summary

        let visionRequest mode =
            StudioVision.request mode state.Settings.OmniParserEndpoint state.Settings.LocalVisionEndpoint state.Settings.VisionModel

        let selectedPath () =
            match selectedAsset () with
            | Some item -> StudioLibraries.ensureLocal item.Asset.Path; item.Asset.Path
            | None -> (source ()).Path

        let sourceManifest (item: SourceState) =
            {| schema = "urn:yumlog:paperboy-source-card:v1"; version = "1.0"; id = "paperboy." + item.Asset.Id
               title = title item.Asset.Path; role = item.Asset.Kind + "-workspace"
               description = "Original local source and evidence-linked native derivations"
               inputs = [| item.Asset.Kind; "filename"; "localEvidence" |]
               outputs = [| "atomicLibrary"; "semanticReport"; "bitdot"; "schema"; "agentCard"
                            if item.Asset.Kind = "image" then
                                "ocr"; "visualPixelCube"; "wingenImage"; "visionDescription"; "visionTags"; "bitdotAtlas"; "atlasOverlay"; "uiContext"; "confidenceReview" |]
               actions = [| "openSource"; "probe"; "decimate"; "library"; "exportCard"; "bundle"; "readArtifact"; "exportArtifact"
                            if item.Asset.Kind = "image" then "ocr"; "bitcube"; "analyzeImage"; "visionStatus"; "provisionVision" |]
               liveTileState = if item.Asset.Exists then item.Status else "missing"
               asset = {| kind = item.Asset.Kind; name = item.Asset.Name; path = item.Asset.Path; sha256 = item.Sha256
                          bytes = item.Asset.Bytes; width = item.Width; height = item.Height; libraryId = item.Asset.LibraryId |}
               artifacts = item.Artifacts |> Array.map descriptor
               vision = visionSummary item
               flipcard = {| size = state.Settings.CardSize; sizes = cardSizes; tabs = tabs
                             front = {| title = title item.Asset.Path; defaultTab = if item.Asset.Kind = "image" then "screenshot" else "library" |}
                             back = {| title = "Paperboy"; schema = "urn:yumlog:paperboy-source-card:v1" |} |} |}

        let activeManifest () =
            match selectedAsset () with
            | Some item -> JsonSerializer.SerializeToElement(sourceManifest item, NativeJson.options)
            | None -> JsonSerializer.SerializeToElement(manifest state.Settings.CardSize (current ()), NativeJson.options)

        let sourceOutput (item: SourceState) =
            // Full hashes remain in manifests; short directory labels avoid legacy Windows codec path limits.
            Path.Combine(state.Settings.OutputDirectory, "semantic-libraries", item.Asset.Id[..21], item.Sha256[..15])

        let recoverAnalysisCache (item: SourceState) =
            let library = item.Artifacts |> Array.find (fun a -> a.Kind = "atomicLibrary")
            if FileInfo(library.Path).Length > 16_777_216L then invalidOp "Legacy atomic library exceeds the 16 MiB cache migration limit; rerun with force=true."
            use document = JsonDocument.Parse(File.ReadAllText library.Path)
            let tags =
                document.RootElement.GetProperty("cards").EnumerateArray()
                |> Seq.collect (fun card -> card.GetProperty("tags").EnumerateArray())
                |> Seq.choose (fun tag -> if tag.ValueKind = JsonValueKind.String then Some(tag.GetString() |> orEmptyIfNull) else None)
                |> Seq.filter (String.IsNullOrWhiteSpace >> not) |> Seq.distinct |> Seq.toArray
            let text, characters =
                match item.Artifacts |> Array.tryFind (fun a -> a.Kind = "ocr" && item.Asset.Kind = "image") with
                | None -> "", 0
                | Some ocr ->
                    if FileInfo(ocr.Path).Length > 16_777_216L then invalidOp "Legacy OCR exceeds the 16 MiB cache migration limit; rerun with force=true."
                    let text = File.ReadAllText ocr.Path
                    StudioLibraries.boundedText text, text.Length
            let analyzedAt =
                match document.RootElement.TryGetProperty("generatedUtc") with
                | true, value -> match value.TryGetDateTimeOffset() with true, time -> time | _ -> DateTimeOffset(File.GetLastWriteTimeUtc library.Path)
                | _ -> DateTimeOffset(File.GetLastWriteTimeUtc library.Path)
            { item with Tags = tags; Text = text; OcrCharacters = characters; AnalyzedAt = Nullable analyzedAt
                        Status = if characters > StudioLibraries.maxCachedTextCharacters then "partial" else item.Status }

        let analyzeStatic force mode =
            let item = checkedAsset ()
            let pipeline =
                if item.Asset.Kind = "image" then
                    StudioLibraries.pipelineVersion + ":" + StudioVision.fingerprint mode state.Settings.OmniParserEndpoint state.Settings.LocalVisionEndpoint state.Settings.VisionModel
                else StudioLibraries.pipelineVersion
            let cached =
                item.Pipeline = pipeline && Array.contains item.Status [| "completed"; "partial" |]
                && item.Artifacts |> Array.exists (fun a -> a.Kind = "atomicLibrary" && File.Exists(a.Path))
                && item.Artifacts |> Array.forall (fun a -> File.Exists(a.Path))
            if cached && not force then
                let ready = if item.AnalyzedAt.HasValue then item else recoverAnalysisCache item
                if ready <> item then putSource ready
                ready.Status, "Unchanged source: cached native analysis reused.", true
            else
                let output = newDirectory (sourceOutput item)
                let vision =
                    if item.Asset.Kind = "image" && StudioVision.validateMode mode = "vision" then
                        Some(StudioVision.analyze (visionRequest mode) item.Asset.Path item.Sha256 output)
                    else None
                let run =
                    if item.Asset.Kind = "image" then
                        let origin = if String.IsNullOrWhiteSpace item.Origin then "{}" else item.Origin
                        use document = JsonDocument.Parse(origin)
                        StudioSemantic.runImageWithVision item.Asset.Path item.Sha256 output document.RootElement vision
                    else StudioSemantic.runDocument item.Asset.Path item.Sha256 output
                let files = run.Artifacts |> Array.map (fun (kind, path, start, duration) ->
                    { artifact kind path start duration with SourcePath = item.Asset.Path; SourceSha256 = item.Sha256 })
                let files =
                    if item.Asset.Kind = "image" then
                        let cubePath, schemaPath =
                            StudioBitCube.buildVisualWithVision item.Asset.Path item.Sha256 output (vision |> Option.map _.Summary)
                        Array.append files
                            ([| plain "bitcube" cubePath; plain "schema" schemaPath |]
                             |> Array.map (fun file -> { file with SourcePath = item.Asset.Path; SourceSha256 = item.Sha256 }))
                    else files
                if FileHash.sha256 item.Asset.Path <> item.Sha256 then invalidOp "The source changed during analysis."
                let keepPrior = (run.Status <> "completed" || (vision.IsNone && item.VisionMetadata <> "")) && item.Artifacts.Length > 0
                let missingOcr =
                    vision |> Option.exists (fun analysis ->
                        let ocr = StudioVision.property "ocr" analysis.Receipt
                        StudioVision.text "status" ocr <> "completed" && run.Text = "")
                let keepText = keepPrior && (missingOcr || run.Status = "failed")
                let files =
                    if not keepPrior then files
                    elif keepText then Array.append item.Artifacts files |> Array.distinctBy _.Id
                    else Array.append files item.Artifacts |> Array.distinctBy _.Id
                let metadata = vision |> Option.map (fun analysis -> analysis.Summary.GetRawText()) |> Option.defaultValue item.VisionMetadata
                putSource { item with Artifacts = files; Pipeline = if run.Status = "failed" then "" else pipeline
                                      Status = if run.Status = "failed" && keepPrior then "partial" else run.Status
                                      Asset = { item.Asset with Analyzed = run.Status <> "failed" || item.Asset.Analyzed }
                                      Tags = if keepPrior then Array.append run.Tags item.Tags |> Array.distinct else run.Tags
                                      Text = if keepText then item.Text else run.Text
                                      OcrCharacters = if keepText then item.OcrCharacters else run.OcrCharacters
                                      VisionMetadata = metadata; AnalyzedAt = Nullable DateTimeOffset.UtcNow }
                run.Status, run.Message, false

        let analyzeVideo force =
            let video = source ()
            let libraryId = state.LibraryAssets |> Array.tryFind (fun item -> StudioProfile.samePath item.Path video.Path)
                            |> Option.map _.LibraryId |> Option.defaultValue "libraryVideos"
            let asset = StudioLibraries.describe libraryId video.Path
            let existing = state.Sources |> Array.tryFind (fun item -> item.Asset.Id = asset.Id)
            let item = fingerprint asset "{}"
            let sourceChanged = existing |> Option.exists (fun old -> old.Sha256 <> item.Sha256)
            if sourceChanged then
                mediaPaths.TryRemove(video.Id + "-poster") |> ignore
                update { video with Artifacts = [||]; Media = None; Poster = "" }
                update { live video.Id with Media = Some(DesktopMedia.probe (ffmpeg ()) video.Path) }
            let video = live video.Id
            let transcript = video.Artifacts |> Array.tryFind (fun a -> a.Kind = "transcript" && File.Exists(a.Path) && Set.contains (DesktopMedia.extension a.Path) (set [ ".srt"; ".vtt" ]))
            let documents = video.Artifacts |> Array.filter (fun a -> a.Kind = "document" && File.Exists(a.Path))
                            |> Array.rev |> Array.distinctBy (fun a -> DesktopMedia.extension a.Path, FileHash.sha256 a.Path)
            let pipeline =
                StudioLibraries.pipelineVersion + ":" + key (Path.Combine(root, "pipeline-" +
                    (Encoding.UTF8.GetBytes(state.Settings.WhisperPath + "|" + state.Settings.WhisperModel
                        + "|" + (transcript |> Option.map (fun a -> FileHash.sha256 a.Path) |> Option.defaultValue "")
                        + "|" + (documents |> Array.map (fun a -> FileHash.sha256 a.Path) |> String.concat "|"))
                     |> SHA256.HashData |> Convert.ToHexStringLower)))
            if not force && Array.contains item.Status [| "completed"; "partial" |] && item.Pipeline = pipeline && item.Artifacts.Length > 0 && item.Artifacts |> Array.forall (fun a -> File.Exists(a.Path)) then
                item.Status, "Unchanged source: cached native analysis reused.", true
            else
                let directory = newDirectory (sourceOutput item)
                if documents.Length > 0 then
                    let destination = Directory.CreateDirectory(Path.Combine(directory, "documents")).FullName
                    documents |> Array.iteri (fun i doc -> File.Copy(doc.Path, Path.Combine(destination, string i + "-" + fileName doc.Path)))
                let run = StudioSemantic.run (ffmpeg ()) state.Settings.WhisperPath state.Settings.WhisperModel video.Path
                              (transcript |> Option.map _.Path |> Option.defaultValue "") directory
                let files = run.Artifacts |> Array.map (fun (kind, path, start, duration) ->
                    { artifact kind path start duration with SourcePath = video.Path; SourceSha256 = item.Sha256 })
                attach video files
                putSource { item with Artifacts = files; Pipeline = pipeline; Status = run.Status
                                      Asset = { item.Asset with Analyzed = true }; Tags = run.Tags; AnalyzedAt = Nullable DateTimeOffset.UtcNow }
                run.Status, run.Message, false

        let analyzeSelected force =
            match selectedAsset () with Some _ -> analyzeStatic force state.Settings.ImageAnalysisMode | None -> analyzeVideo force

        let decimateLibrary libraryId limit =
            let connection = cachedConnections () |> Array.tryFind (fun item -> item.Id = libraryId)
                             |> Option.defaultWith (fun () -> invalidOp "Unknown connected library.")
            if connection.Status = "not-checked" then invalidOp "Refresh connected libraries before batch analysis."
            let assets =
                if libraryId = "libraryVideos" then state.Videos |> Array.map (fun video -> StudioLibraries.describe libraryId video.Path)
                else state.LibraryAssets |> Array.filter (fun item -> item.LibraryId = libraryId)
            let reportRoot = Directory.CreateDirectory(Path.Combine(state.Settings.OutputDirectory, "semantic-libraries", "reports")).FullName
            let reportPath = Path.Combine(reportRoot, key (Path.Combine(root, libraryId)) + ".json")
            let empty: BatchReport =
                { LibraryId = libraryId; Items = [||]; Cursor = 0; Total = assets.Length
                  AssetIds = assets |> Array.map _.Id; DiscoveryTruncated = connection.Truncated; UpdatedAt = DateTimeOffset.UtcNow }
            let previous = if File.Exists(reportPath) then NativeJson.readOver empty reportPath else empty
            let mutable report = { previous with Total = assets.Length; DiscoveryTruncated = connection.Truncated; AssetIds = empty.AssetIds
                                                 Items = previous.Items |> Array.filter (fun row -> empty.AssetIds |> Array.contains row.AssetId)
                                                 Cursor = if previous.Cursor >= assets.Length || previous.AssetIds <> empty.AssetIds then 0 else previous.Cursor }
            let mutable completed, partial, failed, skipped = 0, 0, 0, 0
            let originalId, originalSource = state.SelectedId, state.SelectedSourceId
            try
                let finish = min assets.Length (report.Cursor + limit)
                for index in report.Cursor .. finish - 1 do
                    let asset = assets[index]
                    let mutable hash = ""
                    let status, message =
                        try
                            let fresh = StudioLibraries.describe asset.LibraryId asset.Path
                            if fresh.Status <> "ready" then
                                skipped <- skipped + 1
                                fresh.Status, fresh.Message
                            else
                                selectAsset fresh "{}"
                                let status, message, cached = analyzeSelected false
                                hash <- FileHash.sha256 asset.Path
                                if status = "partial" then partial <- partial + 1
                                elif cached then skipped <- skipped + 1
                                elif status = "completed" then completed <- completed + 1
                                else failed <- failed + 1
                                (if cached && status = "completed" then "cached" else status), message
                        with error ->
                            Diagnostics.Trace.TraceError($"Library analysis failed for {asset.Path}: {error}")
                            failed <- failed + 1
                            "failed", error.Message
                    let entry =
                        { AssetId = asset.Id; Path = asset.Path; Sha256 = hash; Pipeline = StudioLibraries.pipelineVersion
                          Status = status; Message = message; UpdatedAt = DateTimeOffset.UtcNow }
                    report <- { report with Items = Array.append (report.Items |> Array.filter (fun row -> row.AssetId <> asset.Id)) [| entry |]
                                            Cursor = index + 1; UpdatedAt = DateTimeOffset.UtcNow }
                    writeAtomic reportPath report
                if assets.Length = 0 then writeAtomic reportPath report
            finally
                save { state with SelectedId = originalId; SelectedSourceId = originalSource }
            let remaining = assets.Length - report.Cursor
            let detail = if connection.Truncated then " Discovery is incomplete; totals cover discovered files only." else ""
            let message = $"Batch: {completed} completed, {partial} partial, {failed} failed, {skipped} cached/skipped, {remaining} remaining of {assets.Length} discovered files.{detail}"
            message, {| completed = completed; partial = partial; failed = failed; skipped = skipped; remaining = remaining; total = assets.Length; reportPath = reportPath |}

        do refreshScreenshots ()

        let mutable indexedSources = Unchecked.defaultof<SourceState array>
        let mutable indexedAssets = Unchecked.defaultof<StudioLibraries.Asset array>
        let mutable indexedPhotos = Unchecked.defaultof<Photo array>
        let mutable searchIndex: StudioLibraries.SearchDocument array = [||]
        let searchScreenshots query =
            if not (obj.ReferenceEquals(indexedSources, state.Sources) && obj.ReferenceEquals(indexedAssets, state.LibraryAssets)
                    && obj.ReferenceEquals(indexedPhotos, gallery.Photos)) then
                searchIndex <-
                    [| for source in state.Sources do
                           if source.Asset.Kind = "image" then
                               yield "photo-" + key source.Asset.Path, source.Asset.ModifiedAt, source.Asset.Name, source.Tags, source.Text
                       for asset in state.LibraryAssets do
                           if asset.Kind = "image" then yield "photo-" + key asset.Path, asset.ModifiedAt, asset.Name, [||], ""
                       for photo in gallery.Photos do yield photo.Id, photo.ModifiedAt, photo.Name, [||], "" |]
                    |> Array.distinctBy (fun (id, _, _, _, _) -> id)
                    |> Array.map (fun (id, modified, name, tags, text) -> StudioLibraries.indexDocument id modified name tags text)
                indexedSources <- state.Sources
                indexedAssets <- state.LibraryAssets
                indexedPhotos <- gallery.Photos
            StudioLibraries.search query searchIndex

        member _.TryGetMedia(id: string) =
            let candidate =
                if id.StartsWith("photo-", StringComparison.Ordinal) then photoPath id
                else
                    match mediaPaths.TryGetValue(id) with
                    | true, path -> Some path
                    | _ -> None
            candidate |> Option.bind (fun path ->
                try StudioLibraries.ensureLocal path; Some path
                with
                | :? IOException | :? UnauthorizedAccessException | :? InvalidOperationException | :? ComponentModel.Win32Exception -> None)

        member _.Snapshot() =
            let active = selected ()
            let selectedSource =
                match selectedAsset (), active with
                | Some item, _ ->
                    if item.Asset.Status = "ready" then register item.Asset.Id item.Asset.Path
                    Some {| id = item.Asset.Id; kind = item.Asset.Kind; name = item.Asset.Name; title = title item.Asset.Path
                            path = item.Asset.Path; exists = item.Asset.Exists; bytes = item.Asset.Bytes; width = item.Width; height = item.Height
                            sha256 = item.Sha256; libraryId = item.Asset.LibraryId; vision = visionSummary item |}
                | _, Some video ->
                    let tracked = state.Sources |> Array.tryFind (fun item -> StudioProfile.samePath item.Asset.Path video.Path)
                    Some {| id = video.Id; kind = "video"; name = fileName video.Path; title = title video.Path; path = video.Path
                            exists = File.Exists(video.Path); bytes = video.Media |> Option.map _.Bytes |> Option.defaultValue 0L
                            width = video.Media |> Option.map _.Width |> Option.defaultValue 0
                            height = video.Media |> Option.map _.Height |> Option.defaultValue 0
                            sha256 = tracked |> Option.map _.Sha256 |> Option.defaultValue ""; vision = None
                            libraryId = state.LibraryAssets |> Array.tryFind (fun item -> StudioProfile.samePath item.Path video.Path)
                                        |> Option.map _.LibraryId |> Option.defaultValue "libraryVideos" |}
                | _ -> None
            let rows =
                state.Videos |> Array.map (fun video ->
                    register video.Id video.Path
                    register (video.Id + "-poster") video.Poster
                    {| id = video.Id; title = title video.Path; name = fileName video.Path; exists = File.Exists(video.Path)
                       addedAt = video.AddedAt; media = video.Media; hasPoster = File.Exists(video.Poster); projectId = orEmptyIfNull video.ProjectId |})
            let outputs = activeArtifacts ()
            for item in outputs do
                register item.Id item.Path
            let projects =
                state.Projects |> Array.map (fun project ->
                    let members = state.Videos |> Array.filter (fun video -> video.ProjectId = project.Id)
                    let outputCount = members |> Array.sumBy (fun video -> (artifacts video).Length)
                    {| id = project.Id; name = project.Name; path = project.Path; recordingCount = members.Length; outputCount = outputCount |})
            {| videos = rows
               selectedId = state.SelectedId
               selectedSource = selectedSource
               connectedLibraries = cachedConnections ()
               libraryAssets = state.LibraryAssets
               selectedProjectId = orEmptyIfNull state.SelectedProjectId
               workspacePath = state.Settings.OutputDirectory
               projects = projects
               settings = state.Settings
               profile = profile.Snapshot(state.Settings.ScreenshotDirectory)
               screenshotGallery = gallery
               photoAnalysis =
                   state.Sources |> Array.filter (fun source -> source.Asset.Kind = "image")
                   |> Array.map (fun source ->
                       {| id = "photo-" + key source.Asset.Path
                          status = if not source.AnalyzedAt.HasValue && source.Status = "completed" then "partial" else source.Status
                          tags = source.Tags
                          preview = source.Text.Substring(0, min 600 source.Text.Length); ocrCharacters = source.OcrCharacters
                          sha256 = source.Sha256; analyzedAt = source.AnalyzedAt; vision = visionSummary source |})
               tabs = tabs
               artifacts = Array.map descriptor outputs
               artifactPaths = outputs |> Array.map (fun item -> item.Id, item.Path) |> dict
               hasTimedMetadata = active |> Option.bind metadataPath |> Option.isSome
               paperboy = if selectedSource.IsSome then Some(activeManifest ()) else None |}

        member _.SuggestedName(command: string, id: string) =
            match command with
            | "exportCard" -> title (selectedPath ()) + ".paperboy-card.json"
            | "bundle" -> title (selectedPath ()) + ".paperboy.zip"
            | "exportArtifact" -> fileName (findArtifact id).Path
            | _ -> ""

        member _.Run(command: string, payload: JsonElement, paths: string array) =
            if payload.ValueKind <> JsonValueKind.Object then invalidArg "payload" "Command payload must be a JSON object."
            let get name = field name payload
            let result message = {| message = message; data = None |}
            let data message value = {| message = message; data = Some(box value) |}
            let path () = paths |> Array.exactlyOne
            let openFile (file: string) =
                Diagnostics.Process.Start(Diagnostics.ProcessStartInfo(file, UseShellExecute = true)) |> ignore
            let videoTime video name =
                let limit =
                    match video.Media with
                    | Some info when info.Duration > 0.0 -> info.Duration
                    | _ -> 604800.0
                bounded name 0.0 limit payload
            let writeText (file: string) (value: string) = File.WriteAllText(file, value)

            if selectedAsset().IsSome && Array.contains command [| "library"; "readArtifact"; "exportArtifact"; "openArtifact"; "exportCard"; "bundle" |] then
                checkedAsset () |> ignore

            match command with
            | "npuStatus" ->
                data "NPU-emulated CPU runtime readiness." (NativeOcr.readiness "npu-emulated")
            | "detectLocalTools" ->
                let detection = localToolDetection ()
                let current = state.Settings
                let pick detected fallback = if String.IsNullOrWhiteSpace(fallback) then detected else fallback
                let detected =
                    { current with
                        DlmLibRoot = detection.fields.dlmLibRoot
                        FfmpegPath = pick detection.fields.ffmpegPath current.FfmpegPath
                        WhisperPath = pick detection.fields.whisperPath current.WhisperPath
                        WhisperModel = pick detection.fields.whisperModel current.WhisperModel
                        GenAudioPython = pick detection.fields.genAudioPython current.GenAudioPython
                        GenAudioRoot = pick detection.fields.genAudioRoot current.GenAudioRoot
                        GenAudioEngine = pick detection.fields.genAudioEngine current.GenAudioEngine
                        GenAudioVoice = pick detection.fields.genAudioVoice current.GenAudioVoice
                        VibeVoiceModel = pick detection.fields.vibeVoiceModel current.VibeVoiceModel
                        BitNetEndpoint = pick "http://127.0.0.1:5118/bitnet" current.BitNetEndpoint
                        WingenEndpoint = pick "http://127.0.0.1:5118/wingen" current.WingenEndpoint }
                if detected <> current then save { state with Settings = detected }
                data "Local tools auto-detected from PATH, environment variables, bundled tools and dlm-lib." detection
            | "npuRecognize" ->
                let item =
                    if selectedAsset().IsSome then checkedAsset().Asset.Path
                    else selected () |> Option.map _.Path |> Option.defaultWith (fun () -> invalidOp "Select an image or recording source first.")
                if not (NativeAnalysis.isImage item) then invalidOp "Select an image source for the NPU-emulated OCR card."
                data "NPU-emulated CPU OCR completed." (NativeOcr.recognize "npu-emulated-cpu" item)
            | "snapshot" -> result ""
            | "searchScreenshots" ->
                match payload.TryGetProperty("query") with
                | true, query when query.ValueKind = JsonValueKind.String ->
                    data "BM25 lexical relevance over cached filename, tags and OCR (equal field weights; k1=1.2, b=0.75). No embeddings or disk reads; OCR cache is limited to 1 MiB UTF-16 per image."
                        (searchScreenshots (query.GetString() |> orEmptyIfNull))
                | _ -> invalidArg "query" "query must be a string between 1 and 256 characters."
            | "refreshLibraries" ->
                refreshLibraries ()
                result $"Discovered {state.LibraryAssets.Length} local library assets. Unavailable or bounded roots are explicitly marked."
            | "selectLibraryAsset" ->
                let asset = state.LibraryAssets |> Array.tryFind (fun asset -> asset.Id = get "assetId")
                            |> Option.defaultWith (fun () -> invalidOp "Unknown library asset. Refresh libraries first.")
                selectAsset asset "{}"
                result "Library source selected."
            | "selectPhoto" ->
                let photo = photoPath (get "photoId") |> Option.defaultWith (fun () -> invalidOp "The selected photo is unavailable. Refresh the gallery.")
                selectAsset (StudioLibraries.describe "screenshots" photo) "{}"
                result "Screenshot selected for native analysis."
            | "selectImageArtifact" ->
                let candidate =
                    Array.concat [| state.Captures; state.Videos |> Array.collect _.Artifacts; state.Sources |> Array.collect _.Artifacts |]
                    |> Array.tryFind (fun a -> a.Id = get "artifactId" && Array.contains a.Kind [| "screenshot"; "frame" |])
                    |> Option.defaultWith (fun () -> invalidOp "Select a registered screenshot or frame artifact.")
                let origin =
                    JsonSerializer.Serialize(
                        {| artifactId = candidate.Id; sourcePath = orEmptyIfNull candidate.SourcePath
                           sourceSha256 = orEmptyIfNull candidate.SourceSha256; startSeconds = candidate.Start
                           method = if candidate.Kind = "frame" then "Extracted video frame; parent hash is recorded only when available at extraction." else "Native desktop capture" |}, NativeJson.options)
                selectAsset (StudioLibraries.describe "captures" candidate.Path) origin
                result "Image artifact selected; original provenance retained."
            | "decimateLibrary" ->
                let requested =
                    match payload.TryGetProperty("limit") with
                    | true, value -> match Int32.TryParse(value.ToString()) with true, n -> n | _ -> 20
                    | _ -> 20
                let maximum = if state.Settings.ImageAnalysisMode = "vision" then 1 else 20
                let message, summary = decimateLibrary (get "libraryId") (max 1 (min maximum requested))
                data message summary
            | "harvestWorkspace" ->
                let workspace = get "workspaceDirectory"
                if String.IsNullOrWhiteSpace workspace then invalidArg "workspaceDirectory" "Enter an absolute workspace folder."
                if not (Path.IsPathFullyQualified workspace) || not (Directory.Exists workspace) then
                    invalidArg "workspaceDirectory" "The workspace folder must be an existing absolute path."
                let output =
                    let requested = get "outputDirectory"
                    if String.IsNullOrWhiteSpace requested then Path.Combine(state.Settings.OutputDirectory, "workspace-harvest")
                    else
                        if not (Path.IsPathFullyQualified requested) then invalidArg "outputDirectory" "Harvest output must be an absolute path."
                        requested
                let maximum =
                    match payload.TryGetProperty("maxFiles") with
                    | true, value ->
                        match Int32.TryParse(value.ToString()) with
                        | true, number -> number
                        | _ -> 500
                    | _ -> 500
                let harvest =
                    StudioHarvest.run
                        { Input = workspace
                          OutDir = output
                          Ffmpeg = state.Settings.FfmpegPath
                          MaxFiles = maximum
                          VisionRequest = if state.Settings.ImageAnalysisMode = "vision" then Some(visionRequest "vision") else None }
                data $"Harvest grade {harvest.Grade} ({harvest.AverageGrade:F1}/100): {harvest.Files} files, {harvest.SimilarityGroups} groups." harvest
            | "refreshProfile" -> result (profile.Refresh())
            | "connectProfile" -> result (profile.Connect(get "connectionId", get "wslDistribution"))
            | "disconnectProfile" -> result (profile.Disconnect(get "connectionId"))
            | "openProfileConnection" -> result (profile.Open(get "connectionId", get "wslDistribution"))
            | "openProfileFolder" ->
                let key = get "folderKey"
                let folder = profile.Folder(key, state.Settings.ScreenshotDirectory)
                if key = "screenshots" then
                    if not (Directory.Exists(folder)) then invalidOp "The screenshot gallery folder does not exist. Choose it in Settings."
                else Directory.CreateDirectory(folder) |> ignore
                openFile folder
                result "Folder opened."
            | "refreshScreenshots" ->
                refreshScreenshots ()
                result gallery.Message
            | "chooseScreenshotsDirectory"
            | "setScreenshotDirectory" ->
                let folder = if command = "chooseScreenshotsDirectory" then path () else get "screenshotDirectory"
                if not (Path.IsPathFullyQualified(folder)) then invalidArg "screenshotDirectory" "Enter an absolute screenshot directory."
                save { state with Settings = { state.Settings with ScreenshotDirectory = Path.GetFullPath(folder) } }
                refreshScreenshots ()
                result gallery.Message
            | "openScreenshot" ->
                let photo = photoPath (get "photoId") |> Option.defaultWith (fun () -> invalidOp "The selected photo is unavailable. Refresh the gallery.")
                openFile photo
                result ""
            | "selectProject" ->
                let id = get "projectId"
                if id <> "" && projectById id = None then invalidOp "Project not found."
                save { state with SelectedProjectId = id }
                result ""
            | "newProject" ->
                let name = get "name"
                if String.IsNullOrWhiteSpace(name) then invalidOp "Enter a project name."
                let id = slug name
                if state.Projects |> Array.exists (fun project -> project.Id = id) then invalidOp "A project with that name already exists."
                let path = Path.Combine(state.Settings.OutputDirectory, "projects", id)
                let project = { Id = id; Name = name.Trim(); Path = path }
                Directory.CreateDirectory(recordingRoot project) |> ignore
                Directory.CreateDirectory(Path.Combine(path, "outputs")) |> ignore
                save { state with Projects = Array.append state.Projects [| project |]; SelectedProjectId = id }
                result $"Project '{project.Name}' created."
            | "refreshContext" ->
                let discovered =
                    state.Projects
                    |> Array.collect (fun project ->
                        let roots =
                            [| project.Path
                               Path.Combine(project.Path, "recordings")
                               recordingRoot project |]
                            |> Array.distinct
                        roots
                        |> Array.filter Directory.Exists
                        |> Array.collect (fun folder -> Directory.GetFiles(folder))
                        |> Array.filter (fun file -> DesktopMedia.videoExtensions.Contains(DesktopMedia.extension file)))
                result (import discovered)
            | "bitcube" when selectedAsset().IsSome ->
                let item = checkedAsset ()
                if item.Asset.Kind <> "image" then invalidOp "A pixel cube requires an image; text documents have no pixel or audio signal."
                let existing = item.Artifacts |> Array.tryFind (fun a -> a.Kind = "bitcube" && File.Exists(a.Path))
                let asset =
                    match existing with
                    | Some item -> item
                    | None ->
                        let directory = newDirectory (sourceOutput item)
                        let cube, schema =
                            StudioBitCube.buildVisualWithVision item.Asset.Path item.Sha256 directory (visionSummary item)
                        let output = plain "bitcube" cube
                        putSource { item with Artifacts = Array.append [| output; plain "schema" schema |] item.Artifacts }
                        output
                data "Native visual pixel cube ready. RGB measurements are not semantic identity." (JsonNode.Parse(File.ReadAllText(asset.Path)))
            | "bitcube" ->
                let video = source ()
                if not (hasAudio video) then invalidOp "This recording has no audio track."
                let ready = extractWave video |> extractCube
                let asset =
                    ready.Artifacts
                    |> Array.tryFind (fun artifact -> artifact.Kind = "bitcube" && File.Exists(artifact.Path))
                    |> Option.defaultWith (fun () -> invalidOp "Bitcube generation did not write an asset.")
                data $"Bitcube ready." (JsonNode.Parse(File.ReadAllText(asset.Path)))
            | "select" | "selectVideo" ->
                let id = get "videoId"
                if not (state.Videos |> Array.exists (fun video -> video.Id = id)) then invalidOp "Recording not found."
                save { state with SelectedId = id; SelectedSourceId = "" }
                result ""
            | "import" -> result (import paths)
            | "openSource" -> openFile (selectedPath ()); result ""
            | "openOutput" -> openFile (Directory.CreateDirectory(state.Settings.OutputDirectory).FullName); result ""
            | "openArtifact" -> openFile (findArtifact (get "artifactId")).Path; result ""
            | "exportArtifact" -> File.Copy((findArtifact (get "artifactId")).Path, path (), true); result "File exported."
            | "readArtifact" ->
                let item = findArtifact (get "artifactId")
                if NativeAnalysis.isImage item.Path then invalidOp "Image artifacts use the media preview; export them to preserve their original bytes."
                if not (Array.contains item.Kind [| "transcript"; "runbook"; "ocr"; "imageText"; "catalog"; "atomicLibrary"; "semanticReport"; "bitdot"; "schema"; "document"; "agentVoices"; "systemSpecs"; "bitcube"; "agentCard";
                                                  "wingenImage"; "visionDescription"; "visionTags"; "bitdotAtlas"; "uiContext"; "confidenceReview" |]) then
                    invalidOp "This output cannot be displayed as text."
                data "" (readPreview item.Path)
            | "setSize" ->
                let size = get "cardSize"
                if not (Array.contains size cardSizes) then invalidArg "cardSize" "Unknown card size."
                save { state with Settings = { state.Settings with CardSize = size } }
                result ""
            | "saveSettings" ->
                let setting name current =
                    match payload.TryGetProperty(name: string) with
                    | false, _ -> current
                    | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> orEmptyIfNull
                    | _ -> invalidArg name $"Setting {name} must be a string."
                let output = setting "outputDirectory" state.Settings.OutputDirectory
                if not (Path.IsPathFullyQualified(output)) then invalidArg "outputDirectory" "Enter an absolute output directory."
                let screenshots = (get "screenshotDirectory").Trim()
                let screenshots = if screenshots = "" then state.Settings.ScreenshotDirectory else screenshots
                if not (Path.IsPathFullyQualified(screenshots)) then invalidArg "screenshotDirectory" "Enter an absolute screenshot directory."
                let file name current =
                    let value = (setting name current).Trim()
                    if value <> "" && (not (Path.IsPathFullyQualified(value)) || not (File.Exists(value))) then
                        invalidOp $"The configured file for {name} is unavailable."
                    value
                let folder name current =
                    let value = (setting name current).Trim()
                    if value <> "" && (not (Path.IsPathFullyQualified(value)) || not (Directory.Exists(value))) then
                        invalidOp $"The configured folder for {name} is unavailable."
                    value
                let dlmRoot = (setting "dlmLibRoot" state.Settings.DlmLibRoot).Trim()
                if String.IsNullOrWhiteSpace(dlmRoot) || not (Path.IsPathFullyQualified(dlmRoot)) then
                    invalidArg "dlmLibRoot" "Enter an absolute dlm-lib folder."
                Directory.CreateDirectory(Path.Combine(dlmRoot, "models")) |> ignore
                Directory.CreateDirectory(Path.Combine(dlmRoot, "services")) |> ignore
                let updated =
                    { state.Settings with OutputDirectory = Path.GetFullPath(output); ScreenshotDirectory = Path.GetFullPath(screenshots)
                                          DlmLibRoot = Path.GetFullPath(dlmRoot)
                                          FfmpegPath = file "ffmpegPath" state.Settings.FfmpegPath
                                          WhisperPath = file "whisperPath" state.Settings.WhisperPath; WhisperModel = file "whisperModel" state.Settings.WhisperModel
                                          GenAudioPython = file "genAudioPython" state.Settings.GenAudioPython; GenAudioRoot = folder "genAudioRoot" state.Settings.GenAudioRoot
                                          GenAudioEngine = (setting "genAudioEngine" state.Settings.GenAudioEngine).Trim(); GenAudioVoice = (setting "genAudioVoice" state.Settings.GenAudioVoice).Trim()
                                          VibeVoiceModel = folder "vibeVoiceModel" state.Settings.VibeVoiceModel
                                          ImageAnalysisMode = setting "imageAnalysisMode" state.Settings.ImageAnalysisMode |> StudioVision.validateMode
                                          OmniParserEndpoint = setting "omniParserEndpoint" state.Settings.OmniParserEndpoint |> StudioVision.validateEndpoint "omniParserEndpoint"
                                          LocalVisionEndpoint = setting "localVisionEndpoint" state.Settings.LocalVisionEndpoint |> StudioVision.validateEndpoint "localVisionEndpoint"
                                          VisionModel = setting "visionModel" state.Settings.VisionModel |> StudioVision.validateModel
                                          BitNetEndpoint = setting "bitNetEndpoint" state.Settings.BitNetEndpoint |> validateLocalEndpoint "bitNetEndpoint"
                                          WingenEndpoint = setting "wingenEndpoint" state.Settings.WingenEndpoint |> validateLocalEndpoint "wingenEndpoint" }
                Directory.CreateDirectory(updated.OutputDirectory) |> ignore
                save { state with Settings = updated }
                refreshScreenshots ()
                result "Settings saved."
            | "record" ->
                let duration = bounded "duration" 1.0 600.0 payload |> int
                let recordRoot =
                    match projectById state.SelectedProjectId with
                    | Some project -> recordingRoot project
                    | None -> if usesProfileFolders () then folders.Videos else state.Settings.OutputDirectory
                jobAt recordRoot (fun directory ->
                    let config = recordConfig ()
                    let isFfmpeg = config.Backend = "ffmpeg"
                    let format = if isFfmpeg then "mp4" else config.Container
                    let output = Path.Combine(directory, "Desktop-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "." + format)
                    let mdkg = Path.ChangeExtension(output, ".mdkg") |> orEmptyIfNull
                    NativeRecording.record
                        { config with OutFile = output; Container = format; DurationSec = duration
                                      TimedMetadataOut = if isFfmpeg then "" else mdkg }
                    |> ignore
                    import [| output |] |> ignore)
                result "Desktop recording saved."
            | "capture" ->
                jobAt (captureRoot ()) (fun directory ->
                    let config = (config ()).Capture
                    let files =
                        NativeCapture.capture { config with OutDir = directory; Count = 1; DurationSec = 1; ImageFormat = "png" }
                        |> Array.map (fun frame -> plain "screenshot" frame.Path)
                    match selected () with
                    | Some video -> attach video files
                    | None -> save { state with Captures = Array.append files state.Captures; SelectedId = ""; SelectedSourceId = "" })
                result "Desktop screenshot saved."
            | "systemSpecs" ->
                // Machine-level capture: always lands in the library captures, never on a recording.
                let settings = SystemSpecs.load ()
                let folder = Path.Combine((if usesProfileFolders () then folders.Pictures else state.Settings.OutputDirectory), settings.LibraryFolder)
                let sidecar, sidecarPath = SystemSpecs.captureAndTag settings folder
                save { state with Captures = Array.append [| plain "screenshot" sidecar.Screenshot.Path; plain "systemSpecs" sidecarPath |] state.Captures }
                let specs = sidecar.Specs
                data $"System specs captured: {specs.DeviceName}, {specs.Processor}, {specs.InstalledRamGb} GB RAM, {specs.OsEdition} {specs.OsVersion}."
                    {| screenshot = sidecar.Screenshot.Path; sidecar = sidecarPath; tags = sidecar.Tags |}
            | "clip" ->
                let video = source ()
                let start, finish = videoTime video "start", videoTime video "end"
                if finish - start < 0.05 then invalidOp "Clip end must be at least 0.05 seconds after the start."
                job (fun directory ->
                    let output = Path.Combine(directory, "clip.mp4")
                    DesktopMedia.clip (ffmpeg ()) video.Path start (finish - start) output
                    attach video [| artifact "clip" output (Nullable(start)) (Nullable(finish - start)) |])
                result "Clip exported."
            | "frame" ->
                let video = source ()
                let seconds = videoTime video "timestamp"
                let hash = FileHash.sha256 video.Path
                job (fun directory ->
                    let output = Path.Combine(directory, "frame-" + DesktopMedia.number seconds + "s.png")
                    DesktopMedia.still (ffmpeg ()) video.Path seconds output
                    if FileHash.sha256 video.Path <> hash then invalidOp "The recording changed during frame extraction."
                    attach video [| { artifact "frame" output (Nullable(seconds)) (Nullable()) with SourcePath = video.Path; SourceSha256 = hash } |])
                result "Video frame exported."
            | "scenes" ->
                let video = source ()
                let threshold = bounded "threshold" 0.01 0.95 payload
                let count = bounded "limit" 1.0 300.0 payload |> int
                let hash = FileHash.sha256 video.Path
                let frames =
                    job (fun directory ->
                        let frames = DesktopMedia.scenes (ffmpeg ()) video.Path threshold count directory
                        if FileHash.sha256 video.Path <> hash then invalidOp "The recording changed during scene extraction."
                        attach video (frames |> Array.map (fun (file, seconds) ->
                            { artifact "frame" file (Nullable(seconds)) (Nullable()) with SourcePath = video.Path; SourceSha256 = hash }))
                        frames.Length)
                let detail = if frames = count then " Frame limit reached." else ""
                result $"Exported {frames} scene frames.{detail}"
            | "wave" ->
                let video = source ()
                createArtifact video "audio" "audio.wav" (DesktopMedia.wave (ffmpeg ()) video.Path)
                result "WAV extracted."
            | "spectrogram" ->
                let video = source ()
                createArtifact video "spectrogram" "spectrogram.png" (DesktopMedia.spectrogram (ffmpeg ()) video.Path)
                result "Spectrogram generated."
            | "attachTranscript" ->
                let input = path ()
                let extension = DesktopMedia.extension input
                if not (DesktopMedia.transcriptExtensions.Contains(extension)) then invalidOp "Choose an SRT, WebVTT, or text file."
                createArtifact (current ()) "transcript" ("transcript" + extension) (fun output -> File.Copy(input, output))
                result "Transcript attached."
            | "subtitles" | "transcribe" ->
                let video = source ()
                let extract =
                    if command = "subtitles" then DesktopMedia.subtitles (ffmpeg ()) video.Path
                    else DesktopMedia.transcribe (ffmpeg ()) state.Settings.WhisperPath state.Settings.WhisperModel video.Path
                createArtifact video "transcript" "transcript.srt" extract
                result "Transcript saved."
            | "genAudioTranscribe" ->
                let video = source ()
                let receipt = ref None
                createArtifact video "transcript" "transcript-vibevoice.srt" (fun output ->
                    let pcm = Path.ChangeExtension(output, ".wav") |> orEmptyIfNull
                    try
                        DesktopMedia.voiceAnalysisWave (ffmpeg ()) video.Path pcm
                        let transcript = GenAudio.transcribe (genAudio ()) pcm
                        File.WriteAllText(output, GenAudio.toSrt transcript)
                        receipt.Value <- Some transcript
                    finally
                        File.Delete(pcm))
                data "Transcript saved from gen-audio VibeVoice." receipt.Value.Value
            | "attachDocument" ->
                let input = path ()
                if not (Set.contains (DesktopMedia.extension input) (set [ ".txt"; ".md"; ".json"; ".csv" ])) then
                    invalidOp "Choose a text, Markdown, JSON, or CSV document."
                if FileInfo(input).Length > 8000000L then invalidOp "Document exceeds the 8 MB limit."
                createArtifact (current ()) "document" (fileName input) (fun output -> File.Copy(input, output))
                result "Document attached. Run decimation to distill its schema."
            | "importAnalysis" ->
                let video = source ()
                let input = path ()
                if fileName input <> "source-sha256.json" then invalidOp "Select source-sha256.json from the previous analysis directory."
                use hashDocument = JsonDocument.Parse(File.ReadAllText(input))
                let expected = field "Hash" hashDocument.RootElement
                if not (String.Equals(expected, FileHash.sha256 video.Path, StringComparison.OrdinalIgnoreCase)) then
                    invalidOp "Analysis source hash does not match this recording."
                let directory = Path.GetDirectoryName(input) |> nonNull
                let known = [| "transcript", "transcript.srt"; "document", "chapters.json"; "document", "semantic-graph.json"
                               "semanticReport", "synthesis.json"; "timedMetadata", "semantic-timeline.mdkg"
                               "semanticReport", "validation.json" |]
                let imported =
                    job (fun output ->
                        let files = known |> Array.choose (fun (kind, name) ->
                            let from = Path.Combine(directory, name)
                            if File.Exists(from) then
                                let target = Path.Combine(output, name)
                                File.Copy(from, target)
                                Some(plain kind target)
                            else None)
                        if files.Length = 0 then invalidOp "No supported analysis files were found."
                        File.Copy(input, Path.Combine(output, "source-sha256.json"))
                        attach video (Array.append files [| plain "semanticReport" (Path.Combine(output, "source-sha256.json")) |])
                        files.Length)
                result $"Imported {imported} source-verified analysis files. Run full decimation to build the Library."
            | "decimate" ->
                let status, detail, cached = analyzeSelected (forceRequested payload)
                data $"Native analysis {status}: {detail}" {| status = status; cached = cached |}
            | "visionStatus" ->
                let current = StudioVision.status (visionRequest state.Settings.ImageAnalysisMode)
                let status = (JsonNode.Parse(current.GetRawText()) |> nonNull).AsObject()
                let previous = Path.Combine(root, "vision-provisioning.json")
                if File.Exists(previous) then status["lastProvisioning"] <- JsonNode.Parse(File.ReadAllText(previous))
                data "Vision provider readiness; no models provisioned." status
            | "provisionVision" ->
                let receipt = StudioVision.provision (get "feature")
                writeAtomic (Path.Combine(root, "vision-provisioning.json")) {| observedUtc = DateTimeOffset.UtcNow; result = receipt |}
                data "Vision provisioning result; inspect provider status and diagnostics." receipt
            | "analyzeImage" ->
                let item = checkedAsset ()
                if item.Asset.Kind <> "image" then invalidOp "Vision analysis requires a selected image."
                let status, detail, cached = analyzeStatic (forceRequested payload) "vision"
                data detail {| status = status; cached = cached; vision = selectedAsset () |> Option.bind visionSummary |}
            | "library" ->
                let library = activeArtifacts () |> Array.tryFind (fun a -> a.Kind = "atomicLibrary" && File.Exists(a.Path))
                match library with
                | None -> data "Run full decimation to populate the Library." {| cards = ([||] : string array) |}
                | Some item ->
                    use document = JsonDocument.Parse(File.ReadAllText(item.Path))
                    data "Atomic Library loaded." (document.RootElement.Clone())
            | "catalog" ->
                let catalog = NativeExtensibility.catalog (config ()).Extensions
                data "Native capabilities loaded." catalog.Capabilities
            | "ocrStatus" -> result (ocrStatus ())
            | "loadOcr" ->
                match WindowsAiOcr.ensureReady() with
                | Ok () -> result (ocrStatus ())
                | Error detail -> invalidOp detail
            | "agentVoices" ->
                let manifest =
                    selected () |> Option.bind (fun video ->
                        video.Artifacts |> Array.tryFind (fun a -> a.Kind = "agentVoices" && File.Exists(a.Path)))
                match manifest with
                | None -> data "Detect speakers to build Agent Voices." {| voices = ([||] : string array) |}
                | Some item ->
                    use document = JsonDocument.Parse(File.ReadAllText(item.Path))
                    data "Agent Voices loaded." (document.RootElement.Clone())
            | "detectAgentVoices" ->
                let video = source ()
                let executable = ffmpeg ()
                let media = DesktopMedia.probe executable video.Path
                if String.IsNullOrWhiteSpace(media.AudioCodec) then invalidOp "The recording has no audio track."
                if media.Duration <= 0. then invalidOp "A recording with a known duration is required."
                if not (StudioDiarization.available ()) then invalidOp (StudioDiarization.status ())
                let summary =
                    job (fun directory ->
                        let sourceHash = FileHash.sha256 video.Path
                        let voices = StudioAgentVoices.run executable video.Path media.Duration directory
                        if FileHash.sha256 video.Path <> sourceHash then invalidOp "The recording changed during speaker detection."
                        let voiceArtifacts =
                            voices |> Array.map (fun voice ->
                                artifact "agentVoice" voice.Path (Nullable()) (Nullable(voice.DurationSeconds)))
                        let entries =
                            (voices, voiceArtifacts) ||> Array.map2 (fun voice output ->
                                {| id = voice.Id; alias = voice.Alias; name = fileName voice.Path
                                   artifactId = output.Id; sha256 = voice.Sha256
                                   durationSeconds = voice.DurationSeconds; turns = voice.Turns |})
                        let index = Path.Combine(directory, "agent-voices.json")
                        let manifest =
                            {| schema = "urn:yumlog:agent-voices:v1"; method = StudioDiarization.methodName
                               sourceSha256 = sourceHash; durationSeconds = media.Duration; voices = entries |}
                        NativeJson.write index manifest
                        let retained = video.Artifacts |> Array.filter (fun a -> a.Kind <> "agentVoice" && a.Kind <> "agentVoices")
                        let generated = Array.append [| plain "agentVoices" index |] voiceArtifacts
                        update { video with Media = Some media; Artifacts = Array.append generated retained }
                        manifest)
                data $"Detected {summary.voices.Length} speaker groups. Open Agent Voices to review their appearances." summary
            | "voices" -> data "Installed voices loaded." (DesktopMedia.voices ())
            | "speak" ->
                let script = get "script"
                if String.IsNullOrWhiteSpace(script) || script.Length > 10000 then invalidOp "Enter between 1 and 10,000 characters."
                createArtifact (current ()) "voice" "narration.wav" (DesktopMedia.speak (get "voice") script)
                result "Narration rendered."
            | "genAudioSpeak" ->
                let script = get "script"
                if String.IsNullOrWhiteSpace(script) || script.Length > 10000 then invalidOp "Enter between 1 and 10,000 characters."
                let settings =
                    match (get "voice").Trim() with
                    | "" -> genAudio ()
                    | voice -> { genAudio () with Voice = voice }
                let receipt = ref None
                createArtifact (current ()) "voice" "narration-gen-audio.wav" (fun output ->
                    receipt.Value <- Some(GenAudio.renderSpeech settings script output))
                data "Narration rendered with gen-audio." receipt.Value.Value
            | "probe" when selectedAsset().IsSome ->
                let item = checkedAsset ()
                data "Native source properties refreshed." {| kind = item.Asset.Kind; width = item.Width; height = item.Height; bytes = item.Asset.Bytes; sha256 = item.Sha256 |}
            | "probe" ->
                let video = source ()
                update { video with Media = Some(DesktopMedia.probe (ffmpeg ()) video.Path) }
                result "Media metadata refreshed."
            | "ocr" when selectedAsset().IsSome ->
                let item = checkedAsset ()
                if item.Asset.Kind <> "image" then invalidOp "OCR requires an image; text documents use native document analysis."
                let status, message, cached = analyzeStatic (forceRequested payload) "ocr"
                data message {| status = status; cached = cached |}
            | "ocr" ->
                let video = current ()
                let frame = findArtifact (get "artifactId")
                if not (NativeAnalysis.isImage frame.Path) then invalidOp "Select a screenshot or video frame."
                let results = NativeAnalysis.analyzeWithoutProvisioning { (config ()).Analyze with Input = frame.Path }
                createArtifact video "ocr" "frame-analysis.json" (fun output -> NativeJson.write output results)
                result "Frame analysis saved."
            | "runbook" ->
                let video = current ()
                let metadata = metadataPath video |> Option.defaultWith (fun () -> invalidOp "A matching MDKG sidecar is required.")
                use reader = openReader metadata
                let runbook = MdkgIntel.buildRunbook reader
                let verification = MdkgIntel.verifyRunbook reader runbook
                if not verification.Verified then invalidOp "MDKG proof verification failed."
                createArtifact video "runbook" "runbook.md" (fun output -> writeText output (MdkgIntel.toMarkdown runbook))
                result "MDKG runbook exported."
            | "exportCard" ->
                let destination = path ()
                if DesktopMedia.extension destination <> ".json" then invalidOp "Use a .json file for the Paperboy card."
                writeAtomic destination (activeManifest ())
                result "Paperboy card exported."
            | "bundle" ->
                let sourcePath = selectedPath ()
                let destination = path ()
                if DesktopMedia.extension destination <> ".zip" then invalidOp "Use a .zip file for the Paperboy bundle."
                let staging = destination + "." + Guid.NewGuid().ToString("N") + ".tmp"
                let scratch = newDirectory (Path.Combine(root, "Staging"))
                try
                    let cardPath = Path.Combine(scratch, if selectedAsset().IsSome then "paperboy-source-card.json" else "paperboy-video-card.json")
                    let card = activeManifest ()
                    NativeJson.write cardPath card
                    let inputs =
                        [ yield sourcePath
                          yield cardPath
                          yield! activeArtifacts () |> Array.map (fun item -> item.Path) |> Array.filter File.Exists ]
                    let bundler = PaperboyBundleService()
                    bundler.CreateBundleAsync(inputs, staging, CompressionLevel.Fastest, true, false, null).GetAwaiter().GetResult() |> ignore
                    let verification = bundler.VerifyBundleAsync(staging).GetAwaiter().GetResult()
                    if not verification.Verified then
                        invalidOp ("Paperboy payload integrity failed: " + String.Join("; ", verification.Errors))
                    match selectedAsset () with
                    | Some item when FileHash.sha256 sourcePath <> item.Sha256 -> invalidOp "The source changed while its bundle was being created."
                    | _ -> ()
                    File.Move(staging, destination, true)
                    result "Paperboy bundle exported."
                finally
                    File.Delete(staging)
                    Directory.Delete(scratch, true)
            | _ -> invalidOp "Unknown Yumlog action."
