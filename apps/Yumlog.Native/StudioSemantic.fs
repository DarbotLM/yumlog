namespace Yumlog.Native

open System
open System.Collections.Generic
open System.Drawing
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Windows.Graphics.Imaging
open Windows.Storage
open Windows.Storage.Streams
open System.Runtime.InteropServices.WindowsRuntime
open Windows.Media.Ocr
open Yumlog.Native.Mdkg

/// Local, evidence-preserving sparse indexing. This is not a vision-language model:
/// unmeasured identity, typography and acoustic interpretation remain explicitly unknown.
module StudioSemantic =
    type Result =
        { Artifacts: (string * string * Nullable<float> * Nullable<float>) array
          LibraryPath: string
          ReportPath: string
          CardCount: int
          Status: string
          Message: string
          Tags: string array; Text: string; OcrCharacters: int }

    type Cue = { Start: float; End: float; Text: string }
    type Source = { Path: string; Sha256: string }
    type Evidence = { Path: string; Sha256: string; StartSeconds: float; EndSeconds: float }
    type Provenance = { Method: string; Status: string; Limitations: string array }
    type Flipcard = { Front: JsonElement; Back: JsonElement }
    type Card =
        { Id: string; Modality: string; Kind: string; Title: string
          StartSeconds: float; EndSeconds: float; Source: Source; Evidence: Evidence
          Attributes: JsonElement; Tags: string array; Provenance: Provenance; Flipcard: Flipcard }

    let private json value = JsonSerializer.SerializeToElement(value, NativeJson.options)
    let private stamp (seconds: float) = TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
    let private unknown reason = {| status = "unknown"; value = ""; reason = reason |}
    let private measured value = {| status = "measured"; value = value |}
    let private stopWords =
        set [ "that"; "this"; "with"; "have"; "from"; "there"; "they"; "what"; "your"; "just"; "like"; "about"; "when"; "then"
              "because"; "actually"; "going"; "right"; "also"; "which"; "would"; "will"; "these"; "those"; "more"; "some"; "into"
              "them"; "very"; "want"; "think"; "been"; "does"; "their"; "were"; "where"; "thing"; "things"; "know"; "really"
              "different"; "here"; "still"; "yeah"; "okay"; "something"; "basically"; "every"; "each"; "only"; "than"; "well" ]

    let private tags (text: string) =
        Regex.Matches(text.ToLowerInvariant(), @"\b[a-z][a-z0-9-]{3,}\b")
        |> Seq.map (fun m -> m.Value)
        |> Seq.filter (fun word -> not (stopWords.Contains(word)))
        |> Seq.countBy id
        |> Seq.sortBy (fun (word, count) -> -count, word)
        |> Seq.truncate 8
        |> Seq.map fst
        |> Seq.toArray

    let private time (value: string) =
        let parts = value.Replace(',', '.').Split(':')
        if parts.Length < 2 || parts.Length > 3 then invalidOp "Invalid subtitle timestamp."
        let numbers = parts |> Array.map (fun x -> Double.Parse(x, CultureInfo.InvariantCulture))
        if numbers |> Array.exists (Double.IsFinite >> not) then invalidOp "Subtitle timestamps must be finite."
        if parts.Length = 3 then numbers[0] * 3600. + numbers[1] * 60. + numbers[2]
        else numbers[0] * 60. + numbers[1]

    /// Keep transcript source bytes intact. Whisper endpoints may round up by <=250 ms;
    /// clamp that bounded drift in the index only, and reject larger speech misalignment.
    let readTranscript (path: string) duration =
        let content = File.ReadAllText(path)
        let blocks = Regex.Split(content.Replace("\r\n", "\n"), @"\n\s*\n")
        blocks
        |> Array.choose (fun block ->
            let lines = block.Split('\n')
            let timing = lines |> Array.tryFindIndex (fun line -> line.Contains("-->"))
            match timing with
            | None -> None
            | Some index ->
                let m = Regex.Match(lines[index], @"(?<start>(?:\d+:)?\d{2}:\d{2}[.,]\d+)\s*-->\s*(?<end>(?:\d+:)?\d{2}:\d{2}[.,]\d+)")
                if not m.Success then invalidOp "A subtitle cue has an invalid time range."
                let start = time m.Groups["start"].Value
                let finish = time m.Groups["end"].Value
                if start < 0. || finish < start then invalidOp "A subtitle cue has reversed or negative timestamps."
                let text = lines |> Array.skip (index + 1) |> String.concat " " |> fun x -> Regex.Replace(x, "<[^>]+>", "").Trim()
                if String.IsNullOrWhiteSpace(text) || text = "[BLANK_AUDIO]" then None
                elif start >= duration then invalidOp "A speech cue starts beyond the recording; fix alignment before decimation."
                elif finish > duration + 0.250 then invalidOp "A speech cue extends more than 250 ms beyond the recording; fix alignment before decimation."
                else Some { Start = start; End = min duration finish; Text = text })
        |> Array.sortBy _.Start

    let private palette (path: string) =
        use input = File.OpenRead(path)
        use image = new Bitmap(input)
        let colors = Dictionary<int, int>()
        for gy in 0 .. 35 do
            for gx in 0 .. 63 do
                let pixel = image.GetPixel(min (image.Width - 1) (gx * image.Width / 64), min (image.Height - 1) (gy * image.Height / 36))
                let key = (int pixel.R / 32 <<< 6) ||| (int pixel.G / 32 <<< 3) ||| (int pixel.B / 32)
                colors[key] <- (match colors.TryGetValue(key) with true, n -> n + 1 | _ -> 1)
        let values =
            colors |> Seq.sortBy (fun pair -> -pair.Value, pair.Key) |> Seq.truncate 6
            |> Seq.map (fun pair ->
                let r = ((pair.Key >>> 6) &&& 7) * 32 + 16
                let g = ((pair.Key >>> 3) &&& 7) * 32 + 16
                let b = (pair.Key &&& 7) * 32 + 16
                {| hex = sprintf "#%02X%02X%02X" r g b; fraction = float pair.Value / 2304. |}) |> Seq.toArray
        image.Width, image.Height, values

    type private ImageOcr =
        { Text: string; Message: string; Available: bool; Evidence: JsonElement }

    let private classicOcr (path: string) =
        let text = StringBuilder()
        let evidence = ResizeArray<JsonElement>()
        let result available message =
            { Text = StudioLibraries.boundedText (text.ToString()); Message = message; Available = available
              Evidence = json {| provider = "windows-media-ocr-cpu"; status = if available then "completed" elif text.Length > 0 then "partial" else "unavailable"
                                 lines = evidence.ToArray(); confidence = Nullable<float>(); confidenceSource = "unmeasured" |} }
        try
            match OcrEngine.TryCreateFromUserProfileLanguages() with
            | null -> result false "No installed classic Windows OCR language."
            | engine ->
                use stream = new InMemoryRandomAccessStream()
                stream.WriteAsync(File.ReadAllBytes(path).AsBuffer()).AsTask().GetAwaiter().GetResult() |> ignore
                stream.Seek(0UL) |> ignore
                let decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult()
                let width, height, limit = int decoder.PixelWidth, int decoder.PixelHeight, int OcrEngine.MaxImageDimension
                let columns, rows = (width + limit - 1) / limit, (height + limit - 1) / limit
                if int64 width * int64 height > 100_000_000L || columns * rows > 64 then
                    invalidOp "OCR exceeds the 100-megapixel / 64-tile limit."
                let deadline = Diagnostics.Stopwatch.StartNew()
                for row in 0 .. rows - 1 do
                    for column in 0 .. columns - 1 do
                        if deadline.Elapsed > TimeSpan.FromSeconds(60.) then invalidOp "OCR exceeded the 60-second per-image budget."
                        let x, y = column * limit, row * limit
                        let transform = BitmapTransform()
                        transform.Bounds <- BitmapBounds(X = uint32 x, Y = uint32 y, Width = uint32 (min limit (width - x)), Height = uint32 (min limit (height - y)))
                        use bitmap = decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                                                                      ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult()
                        let recognizedTile = engine.RecognizeAsync(bitmap).AsTask().WaitAsync(TimeSpan.FromSeconds(15.)).GetAwaiter().GetResult()
                        for line in recognizedTile.Lines do
                            evidence.Add(json {| text = line.Text
                                                 words = line.Words |> Seq.map (fun word ->
                                                     {| text = word.Text; confidence = Nullable<float>(); confidenceSource = "unmeasured"
                                                        bounds = {| x = float x + word.BoundingRect.X; y = float y + word.BoundingRect.Y
                                                                    width = word.BoundingRect.Width; height = word.BoundingRect.Height |} |}) |> Seq.toArray |})
                        let lines = recognizedTile.Lines |> Seq.map _.Text |> String.concat "\n"
                        let recognized = if String.IsNullOrEmpty lines then recognizedTile.Text else lines
                        if text.Length > 0 && recognized.Length > 0 then text.Append('\n') |> ignore
                        text.Append(recognized) |> ignore
                        if text.Length > StudioLibraries.maxCachedTextCharacters then invalidOp "OCR reached the 1 MiB UTF-16 text limit; remaining tiles were not processed."
                result true ("Classic Windows OCR CPU fallback; word confidence is unmeasured; automatic text may be inaccurate."
                    + (if columns * rows > 1 then $" {columns * rows} native-resolution tiles in row-major order; words crossing tile boundaries may be split. First image frame only." else ""))
        with error ->
            result false ((if text.Length = 0 then "Classic Windows OCR unavailable: " else "Classic Windows OCR partial: ") + error.Message)

    let private nativeOcr path =
        let native = NativeOcr.recognizeWithoutProvisioning "windows-ai" path
        if native.IsAvailable then
            { Text = native.Text; Available = true; Message = "Windows AI TextRecognizer; original provider word confidence."
              Evidence = json native }
        else
            Diagnostics.Trace.TraceWarning($"Studio Windows AI OCR blocked: {native.Message}; using explicit tiled CPU fallback.")
            let fallback = classicOcr path
            { fallback with Message = fallback.Message + " Windows AI OCR blocked: " + native.Message
                            Evidence = json {| result = fallback.Evidence; windowsAi = json native |} }

    let private schema = """{
      "$schema":"https://json-schema.org/draft/2020-12/schema",
      "$id":"urn:yumlog:atomic-flipcard:v1",
      "title":"Evidence-linked atomic flipcard","type":"object",
      "required":["id","modality","kind","title","startSeconds","endSeconds","source","evidence","attributes","tags","provenance","flipcard"],
      "properties":{
        "id":{"type":"string","minLength":1},"modality":{"enum":["image","video","audio","document"]},
        "kind":{"type":"string"},"title":{"type":"string"},
        "startSeconds":{"type":"number","minimum":0},"endSeconds":{"type":"number","minimum":0},
        "source":{"type":"object","required":["path","sha256"],"properties":{"path":{"type":"string"},"sha256":{"type":"string","pattern":"^[0-9a-fA-F]{64}$"}}},
        "evidence":{"type":"object","required":["path","sha256","startSeconds","endSeconds"],"properties":{"path":{"type":"string"},"sha256":{"type":"string","pattern":"^[0-9a-fA-F]{64}$"},"startSeconds":{"type":"number","minimum":0},"endSeconds":{"type":"number","minimum":0}}},
        "attributes":{"type":"object","description":"Each interpretation includes measured, inferred, or unknown status; absence of measurement is not zero confidence."},
        "tags":{"type":"array","items":{"type":"string"}},
        "provenance":{"type":"object","required":["method","status","limitations"],"properties":{"method":{"type":"string"},"status":{"type":"string"},"limitations":{"type":"array","items":{"type":"string"}}}},
        "flipcard":{"type":"object","required":["front","back"],"properties":{"front":{"type":"object"},"back":{"type":"object"}}}
      }}"""

    let run (ffmpeg: string) (whisper: string) (model: string) (videoPath: string) (transcriptPath: string) (outputDirectory: string) : Result =
        let videoPath = Path.GetFullPath(videoPath)
        if not (File.Exists(videoPath)) then invalidArg "videoPath" "Recording is missing."
        let output = Path.GetFullPath(outputDirectory)
        Directory.CreateDirectory(output) |> ignore
        let libraryPath = Path.Combine(output, "atomic-library.json")
        if File.Exists(libraryPath) then invalidOp "Use a new output directory for semantic decimation."
        let media = DesktopMedia.probe ffmpeg videoPath
        if media.Duration <= 0. || media.Duration > 604800. then invalidOp "A finite recording duration of at most seven days is required."
        let source: Source = { Path = videoPath; Sha256 = FileHash.sha256 videoPath }
        let transcript = Path.Combine(output, "transcript.srt")
        let reused = not (String.IsNullOrWhiteSpace(transcriptPath))
        if reused then
            if not (File.Exists(transcriptPath)) then invalidArg "transcriptPath" "Attached transcript is missing."
            let extension = (orEmptyIfNull (Path.GetExtension(transcriptPath))).ToLowerInvariant()
            if extension <> ".srt" && extension <> ".vtt" then invalidOp "Full decimation requires a timestamped SRT or VTT transcript; plain text cannot be aligned honestly."
            File.Copy(transcriptPath, transcript, false)
        elif media.AudioCodec <> "" && File.Exists(whisper) && File.Exists(model) then DesktopMedia.transcribe ffmpeg whisper model videoPath transcript
        else File.WriteAllText(transcript, "")
        let cues = readTranscript transcript media.Duration
        let audioAvailable = media.AudioCodec = "" || cues.Length > 0
        let audioStatus = if media.AudioCodec = "" then "not-applicable" elif cues.Length > 0 then "indexed" else "unavailable"
        let transcriptHash = FileHash.sha256 transcript
        let frameDirectory = Directory.CreateDirectory(Path.Combine(output, "frames")).FullName
        let frames = DesktopMedia.scenes ffmpeg videoPath 0.12 10000 frameDirectory
        if frames.Length = 10000 then invalidOp "Visual extraction reached its safety limit; full duration coverage cannot be asserted."
        let cards = ResizeArray<Card>()
        let mutable ocrFrames = 0
        let mutable unavailableOcrFrames = 0
        let mutable ocrStatus = "Not attempted."
        let artifacts = ResizeArray<string * string * Nullable<float> * Nullable<float>>()
        let addArtifact kind path start duration = artifacts.Add(kind, path, start, duration)
        let addCard modality kind title start finish evidence attributes cardTags method limitations =
            let id = sprintf "atom-%s-%06d" modality (cards.Count + 1)
            let provenance = { Method = method; Status = "evidence-linked"; Limitations = limitations }
            cards.Add({ Id = id; Modality = modality; Kind = kind; Title = title; StartSeconds = start; EndSeconds = finish
                        Source = source; Evidence = evidence; Attributes = json attributes; Tags = cardTags; Provenance = provenance
                        Flipcard = { Front = json {| title = title; modality = modality; tags = cardTags; startSeconds = start |}
                                     Back = json {| schema = "urn:yumlog:atomic-flipcard:v1"; evidence = evidence; attributes = attributes; provenance = provenance |} } })
        for index in 0 .. frames.Length - 1 do
            let path, start = frames[index]
            let finish = if index + 1 < frames.Length then snd frames[index + 1] else media.Duration
            let width, height, colors = palette path
            let ocr = nativeOcr path
            let ocrText, ocrMessage = ocr.Text, ocr.Message
            ocrStatus <- ocrMessage
            let ocrAvailable = ocr.Available
            if not ocrAvailable then unavailableOcrFrames <- unavailableOcrFrames + 1
            if ocrText <> "" then ocrFrames <- ocrFrames + 1
            let speechContext = cues |> Array.filter (fun cue -> cue.Start >= start && cue.Start < min finish (start + 20.)) |> Array.map _.Text |> String.concat " "
            let context = ocrText + " " + speechContext
            let attributes =
                {| ocrText = {| status = (if ocrAvailable then "inferred" elif ocrText = "" then "unavailable" else "partial"); value = ocrText; method = ocrMessage |}
                   ocr = ocr.Evidence; width = measured width; height = measured height; colors = measured colors
                   tags = {| status = "inferred"; value = tags context; method = "OCR and nearby transcript lexical frequency, not object recognition" |}
                   agentAvatars = unknown "Face/avatar identity recognition is not configured."
                   dataflowDiagrams = unknown "Diagram structure recognition is not configured."
                   slides = unknown "This is a retained visual change, not a confirmed slide boundary."
                   icons = unknown "Icon recognition is not configured."
                   font = unknown "Exact typeface cannot be determined from these pixels by this engine." |}
            let evidence = { Path = path; Sha256 = FileHash.sha256 path; StartSeconds = start; EndSeconds = min media.Duration (start + 0.5) }
            addCard "video" "sceneFrame" ("Visual change · " + stamp start) start finish evidence attributes (tags context) "FFmpeg 2 fps scene detector (0.12); 64x36 quantized palette; native-first OCR with explicit CPU fallback" [| "Sub-half-second changes and subtle transitions can be missed."; "Display interval is an index span, not evidence that the image stayed unchanged." |]
            addArtifact "frame" path (Nullable start) (Nullable())
        let groups = cues |> Array.groupBy (fun cue -> int (cue.Start / 30.)) |> Array.sortBy fst
        for _, entries in groups do
            let start = entries[0].Start
            let finish = entries |> Array.map _.End |> Array.max
            let text = entries |> Array.map _.Text |> String.concat " "
            let words = Regex.Matches(text, @"\b[\p{L}\p{N}]+\b").Count
            let speechTags = tags text
            let attributes =
                {| text = measured text; cueCount = measured entries.Length; wordCount = measured words
                   wordsPerMinute = measured (float words * 60. / max 0.001 (finish - start))
                   voice = unknown "No speaker diarization or voice identification was performed."
                   tonality = unknown "No acoustic emotion classifier was run."
                   confidence = unknown "Whisper SRT does not contain calibrated confidence."
                   quality = unknown "No acoustic signal-quality assessment was run."
                   perspective = unknown "Speaker identity and viewpoint require review."
                   agentName = unknown "No speaker-to-agent identity mapping supplied."
                   intent = {| status = "inferred"; value = (if text.Contains('?') then "question-containing speech" else "statement-containing speech"); method = "Punctuation heuristic; not psychological intent" |} |}
            let title = if speechTags.Length = 0 then "Speech · " + stamp start else String.concat " · " (speechTags |> Array.truncate 3)
            addCard "audio" "speech-segment" title start finish { Path = transcript; Sha256 = transcriptHash; StartSeconds = start; EndSeconds = finish } attributes speechTags
                (if reused then "Attached timestamped transcript; lexical grouping into 30-second bins" else "Local Whisper; lexical grouping into 30-second bins")
                [| "Automatic text may misrecognize names and product terms."; "Attached transcripts are caller-supplied; identity with source speech is not automatically verified."; "Words per minute includes pauses; not an acoustic measure." |]
        let attributes =
            {| font = unknown "SRT/VTT carries no reliable source document font."; header = measured (Path.GetFileName(videoPath))
               schema = measured "urn:yumlog:timestamped-transcript:v1"
               fields = measured [| "startSeconds"; "endSeconds"; "text" |]
               format = measured (if reused then (orEmptyIfNull (Path.GetExtension(transcriptPath))).TrimStart('.') else "srt")
               entityName = measured "TranscriptCue"; friendlyName = measured "Timestamped speech cue"
               customerFields = unknown "No customer-specific document fields were supplied."
               cueCount = measured cues.Length |}
        if cues.Length > 0 then
            addCard "document" "transcript-schema" "Transcript cue schema" 0. media.Duration { Path = transcript; Sha256 = transcriptHash; StartSeconds = 0.; EndSeconds = media.Duration }
                attributes [| "transcript"; "schema"; "fields" |] "Schema distilled from actual parsed subtitle cues" [| "This describes the transcript document, not an unseen source document." |]
        let metadataFile = Path.Combine(output, "source-media.json")
        NativeJson.write metadataFile media
        addCard "document" "media-schema" "Recording metadata schema" 0. media.Duration
            { Path = metadataFile; Sha256 = FileHash.sha256 metadataFile; StartSeconds = 0.; EndSeconds = media.Duration }
            {| schema = measured "urn:yumlog:media-info:v1"; fields = measured [| "duration"; "width"; "height"; "videoCodec"; "audioCodec"; "subtitleStreams"; "bytes" |]
               format = measured "json"; entityName = measured "MediaInfo"; friendlyName = measured "Recording metadata"
               font = unknown "Not applicable to JSON data."; header = measured "Recording metadata"; customerFields = unknown "No custom fields supplied." |}
            [| "media"; "schema" |] "FFprobe media properties" [||]
        let documentDirectory = Path.Combine(output, "documents")
        let mutable documentCount = 0
        if Directory.Exists(documentDirectory) then
            for path in Directory.GetFiles(documentDirectory) |> Array.sort do
                let ext = (orEmptyIfNull (Path.GetExtension(path))).ToLowerInvariant()
                if [| ".json"; ".csv"; ".txt"; ".md" |] |> Array.contains ext then
                    if FileInfo(path).Length > 8_000_000L then invalidOp "Attached text documents must be at most 8 MB."
                    let text = File.ReadAllText(path)
                    let rows = text.Replace("\r\n", "\n").Split('\n')
                    let headings = rows |> Array.filter (fun row -> row.TrimStart().StartsWith("#")) |> Array.map (fun row -> row.Trim().TrimStart('#').Trim()) |> Array.truncate 50
                    let fields, fieldTypes =
                        if ext = ".json" then
                            use document = JsonDocument.Parse(text)
                            let sample =
                                if document.RootElement.ValueKind = JsonValueKind.Array && document.RootElement.GetArrayLength() > 0 then document.RootElement[0]
                                else document.RootElement
                            if sample.ValueKind = JsonValueKind.Object then
                                let properties = sample.EnumerateObject() |> Seq.toArray
                                properties |> Array.map _.Name, properties |> Array.map (fun prop -> {| name = prop.Name; jsonKind = string prop.Value.ValueKind |})
                            else [||], [||]
                        elif ext = ".csv" && rows.Length > 0 then
                            let header = Regex.Matches(rows[0], "(?:^|,)(\"(?:[^\"]|\"\")*\"|[^,]*)") |> Seq.map (fun item -> item.Groups[1].Value.Trim().Trim('\"').Replace("\"\"", "\"")) |> Seq.toArray
                            header, header |> Array.map (fun name -> {| name = name; jsonKind = "string (CSV header only)" |})
                        else [| "text"; "headings" |], [| {| name = "text"; jsonKind = "string" |}; {| name = "headings"; jsonKind = "array" |} |]
                    let attributes =
                        {| font = unknown "Plain-text files do not specify reliable font/rendering."
                           header = measured (if headings.Length > 0 then headings[0] else rows |> Array.tryFind (String.IsNullOrWhiteSpace >> not) |> Option.defaultValue "")
                           schema = measured {| fields = fieldTypes; inferenceScope = "First JSON object or CSV header; not validation of every row." |}
                           fields = measured fields; format = measured (ext.TrimStart('.')); entityName = measured (Path.GetFileNameWithoutExtension(path))
                           friendlyName = measured (Path.GetFileName(path)); customerFields = measured fields; headings = measured headings |}
                    let id = "document-" + string documentCount
                    addCard "document" "attached-document-schema" (orEmptyIfNull (Path.GetFileName(path))) 0. media.Duration
                        { Path = path; Sha256 = FileHash.sha256 path; StartSeconds = 0.; EndSeconds = media.Duration }
                        attributes (tags (text.Substring(0, min 50000 text.Length))) "Structure distilled from staged attached document bytes"
                        [| "Document attached to recording; no claim its contents appeared on screen."; "Schema describes sampled structure and must be reviewed before reuse." |]
                    addArtifact "document" path (Nullable()) (Nullable())
                    documentCount <- documentCount + 1
        let schemaPath = Path.Combine(output, "atomic-flipcard.schema.json")
        File.WriteAllText(schemaPath, schema)
        let library =
            {| schema = "urn:yumlog:atomic-library:v1"; version = "1.0"; source = source; durationSeconds = media.Duration
               generatedUtc = DateTimeOffset.UtcNow; cards = cards.ToArray(); cardSchema = "atomic-flipcard.schema.json" |}
        NativeJson.write libraryPath library
        let binCount = int (Math.Ceiling(media.Duration))
        let bins = Array.zeroCreate<int> binCount
        let mark mask (start: float) (finish: float) =
            for bin in max 0 (int start) .. min (binCount - 1) (max (int start) (int (Math.Ceiling(finish)) - 1)) do bins[bin] <- bins[bin] ||| mask
        for _, at in frames do mark 1 at (at + 0.5)
        for cue in cues do mark 2 cue.Start cue.End
        for card in cards do
            if card.Modality = "audio" && card.Tags.Length > 0 then mark 4 card.StartSeconds card.EndSeconds
        mark 8 0. (min 1. media.Duration)
        let runs = ResizeArray<_>()
        let mutable first = 0
        while first < bins.Length do
            let mutable last = first + 1
            while last < bins.Length && bins[last] = bins[first] do last <- last + 1
            runs.Add({| startBin = first; length = last - first; mask = bins[first] |})
            first <- last
        let layersPath = Path.Combine(output, "bitdot-layers.json")
        NativeJson.write layersPath
            {| schema = "urn:yumlog:bitdot-layers:v1"; version = "1.0"; definition = "Yumlog local sparse semantic layer index; one-second occupancy bitmask, run-length encoded. No external bitdot format is implied."
               source = source; durationSeconds = media.Duration; binSeconds = 1; binCount = binCount
               layers = [| {| bit = 1; name = "visual-change" |}; {| bit = 2; name = "speech" |}; {| bit = 4; name = "lexical-tags" |}; {| bit = 8; name = "document-schema" |} |]
               runs = runs.ToArray(); references = cards |> Seq.map (fun card -> {| id = card.Id; modality = card.Modality; startSeconds = card.StartSeconds; endSeconds = card.EndSeconds |}) |> Seq.toArray |}
        let mdkgPath = Path.Combine(output, "semantic.mdkg")
        let p: TextPoint = { X = 0.; Y = 0. }
        let bounds: TextBounds = { TopLeft = p; TopRight = p; BottomRight = p; BottomLeft = p }
        let tick seconds = int64 (Math.Round(seconds * float MovieTimescale))
        // Expiry is an event too: otherwise reconstruction keeps ended cards alive
        // through gaps until the next start. The source timeline is [0, duration).
        let boundaries =
            cards
            |> Seq.collect (fun card -> [ card.StartSeconds; card.EndSeconds ])
            |> Seq.filter (fun at -> at < media.Duration)
            |> Seq.distinct
            |> Seq.sort
            |> Seq.toArray
        use writer = MdkgWriter.Open(mdkgPath)
        writer.AddDefaultLayers()
        for index in 0 .. boundaries.Length - 1 do
            let at = boundaries[index]
            let finish = if index + 1 < boundaries.Length then boundaries[index + 1] else media.Duration
            let nodes: SemanticGraphNode array =
                cards |> Seq.filter (fun card -> card.StartSeconds <= at && card.EndSeconds > at)
                |> Seq.map (fun card ->
                    { Id = card.Id; Kind = card.Kind; Label = card.Title; Confidence = 1.; HasBounds = false; Bounds = bounds
                      FirstPtsTicks = tick card.StartSeconds; LastPtsTicks = tick card.EndSeconds
                      Attributes = [| { Key = "modality"; Value = card.Modality }; { Key = "evidencePath"; Value = card.Evidence.Path }
                                      { Key = "evidenceSha256"; Value = card.Evidence.Sha256 }; { Key = "attributes"; Value = card.Attributes.GetRawText() }
                                      { Key = "confidenceMeaning"; Value = "Structural inclusion weight, not model confidence" } |] }) |> Seq.toArray
            writer.WriteSemanticGraph({ Qpc = 0L; FrameIndex = index; PtsTicks = tick at; DurationTicks = tick finish - tick at
                                        GraphId = "yumlog-atomic-library"; IsKeyFrame = true; KeyFrameNodes = nodes; KeyFrameEdges = [||]
                                        Delta = Producers.emptySemanticGraphDelta() })
        writer.Close()
        let reportPath = Path.Combine(output, "report.json")
        use reader = openReader mdkgPath
        let runbook = MdkgIntel.buildRunbook reader
        let verification = MdkgIntel.verifyRunbook reader runbook
        if not verification.Verified then invalidOp "Generated MDKG structural references failed verification."
        let runbookPath = Path.Combine(output, "semantic-runbook.json")
        NativeJson.write runbookPath runbook
        if FileHash.sha256 videoPath <> source.Sha256 then invalidOp "The source recording changed during processing."
        // AgentCard 3.1 (DarbotLM/ac3.1): kind, version and allowed fields come from the
        // embedded schema; ids, names and requirements from the decimation profile.
        let cardSchema = AgentCard31.schema ()
        let cardProfile = AgentCard31.profile ()
        let agentCardPath = Path.Combine(output, cardProfile.FileName)
        let knowledge : AgentCard31.KnowledgeFile array =
            [| "Atomic library", libraryPath, "Evidence-linked atomic flipcards (urn:yumlog:atomic-library:v1)."
               "Bitdot layers", layersPath, "One-second occupancy layers (urn:yumlog:bitdot-layers:v1)."
               "Semantic runbook", runbookPath, "MDKG runbook with re-resolvable proofs."
               if cues.Length > 0 then "Transcript", transcript, "Timestamped transcript used for speech cards." |]
            |> Array.map (fun (name, path, description) ->
                { AgentCard31.KnowledgeFile.Name = name
                  AgentCard31.KnowledgeFile.Path = path
                  AgentCard31.KnowledgeFile.Sha256 = FileHash.sha256 path
                  AgentCard31.KnowledgeFile.Description = description })
        let topics : AgentCard31.TopicSeed array =
            cards
            |> Seq.groupBy (fun card -> card.Modality)
            |> Seq.sortBy fst
            |> Seq.map (fun (modality, members) ->
                let members : Card array = Seq.toArray members
                let phrases =
                    members
                    |> Array.collect (fun card -> card.Tags)
                    |> Array.countBy id
                    |> Array.sortBy (fun (tag, count) -> -count, tag)
                    |> Array.map fst
                { AgentCard31.TopicSeed.Modality = modality
                  AgentCard31.TopicSeed.CardCount = members.Length
                  AgentCard31.TopicSeed.Phrases = phrases })
            |> Seq.toArray
        let facts =
            [| "generator", "Yumlog Studio semantic decimation"
               "durationSeconds", media.Duration.ToString("R", CultureInfo.InvariantCulture)
               "cardCount", string cards.Count
               "visualFrames", string frames.Length
               "transcriptCues", string cues.Length
               "transcriptSha256", transcriptHash
               "atomicLibrary", orEmptyIfNull (Path.GetFileName(libraryPath)) |]
        AgentCard31.build cardSchema cardProfile videoPath source.Sha256 knowledge topics facts
        |> AgentCard31.write cardSchema agentCardPath
        let complete = audioAvailable && unavailableOcrFrames = 0
        let scope =
            (if audioAvailable then "Entire source decoded for scene changes; available timestamped speech indexed. Sparse indexing does not guarantee recognition of every semantic object."
             else "Visual source decoded and indexed. Audio transcription unavailable: configure local Whisper and model or attach timestamped captions. This is a partial analysis.")
            + (if unavailableOcrFrames > 0 then $" Native OCR unavailable/partial on {unavailableOcrFrames} scene frames; text coverage is incomplete." else "")
        NativeJson.write reportPath
            {| schema = "urn:yumlog:semantic-report:v1"; complete = complete; status = (if complete then "completed" else "partial"); audioStatus = audioStatus; source = source; durationSeconds = media.Duration
               scope = scope
               transcriptEndpointPolicy = "Source bytes retained. Speech endpoints up to 250 ms beyond media duration are clamped in indexed cues; larger drift or starts beyond media are rejected."
               transcriptReused = reused; transcriptCues = cues.Length; visualFrames = frames.Length; audioSegments = groups.Length
               attachedDocuments = documentCount; classicOcrFrames = ocrFrames; classicOcrStatus = ocrStatus; unavailableOcrFrames = unavailableOcrFrames
               agentCard = orEmptyIfNull (Path.GetFileName(agentCardPath)); agentCardSchema = cardSchema.Id
               cardCount = cards.Count; layerRuns = runs.Count; indexedSeconds = binCount; mdkgProofs = verification.TotalProofs
               sourceUnchanged = true
               limitations = [| "No vision-language model, diarization or acoustic emotion model was used; classic Windows OCR is best-effort."
                                "Palette and media properties are measured; tags and question intent are lexical heuristics."
                                "Font, avatar identity, diagrams, icons, tone, confidence, quality and perspective remain unknown."
                                "Document schemas describe transcript/media data and explicitly attached documents; they are not inferred from unseen pixels."
                                "Attached transcript alignment is caller-supplied; hashes record provenance, not truth." |] |}
        if cues.Length > 0 then addArtifact "transcript" transcript (Nullable()) (Nullable())
        addArtifact "atomicLibrary" libraryPath (Nullable()) (Nullable())
        addArtifact "bitdot" layersPath (Nullable()) (Nullable())
        addArtifact "semanticReport" reportPath (Nullable()) (Nullable())
        addArtifact "timedMetadata" mdkgPath (Nullable()) (Nullable())
        addArtifact "runbook" runbookPath (Nullable()) (Nullable())
        addArtifact "schema" schemaPath (Nullable()) (Nullable())
        addArtifact "agentCard" agentCardPath (Nullable()) (Nullable())
        addArtifact "semanticReport" metadataFile (Nullable()) (Nullable())
        { Artifacts = artifacts.ToArray(); LibraryPath = libraryPath; ReportPath = reportPath; CardCount = cards.Count
          Tags = cards |> Seq.collect _.Tags |> Seq.distinct |> Seq.toArray; Text = ""; OcrCharacters = 0
          Status = if complete then "completed" else "partial"
          Message = scope }

    let private staticResult (path: string) (sha256: string) (output: string) modality (entries: (string * string * JsonElement * string array * string) array) extraArtifacts status detail (text: string) =
        let source: Source = { Path = path; Sha256 = sha256 }
        let evidence: Evidence = { Path = path; Sha256 = sha256; StartSeconds = 0.; EndSeconds = 0. }
        let cards =
            entries |> Array.mapi (fun index (kind, title, attributes, cardTags, method) ->
                let provenance =
                    { Method = method; Status = "evidence-linked"
                      Limitations = [| "Lexical keywords are not model confidence; provider observations retain their own provenance."
                                       "Local model review scores are uncalibrated estimates, not measured pixel confidence."
                                       "Zero time bounds denote a static asset, not a recording." |] }
                { Id = $"atom-{modality}-{index + 1}"; Modality = modality; Kind = kind; Title = title
                  StartSeconds = 0.; EndSeconds = 0.; Source = source; Evidence = evidence; Attributes = attributes
                  Tags = cardTags; Provenance = provenance
                  Flipcard = { Front = json {| title = title; modality = modality; tags = cardTags |}
                               Back = json {| evidence = evidence; attributes = attributes; provenance = provenance |} } })
        if FileHash.sha256 path <> sha256 then invalidOp "The source changed during analysis."
        let libraryPath, reportPath = Path.Combine(output, "atomic-library.json"), Path.Combine(output, "report.json")
        let schemaPath, layersPath = Path.Combine(output, "atomic-flipcard.schema.json"), Path.Combine(output, "bitdot-layers.json")
        NativeJson.write libraryPath {| schema = "urn:yumlog:atomic-library:v1"; version = "1.0"; source = source; generatedUtc = DateTimeOffset.UtcNow; cards = cards; cardSchema = "atomic-flipcard.schema.json" |}
        File.WriteAllText(schemaPath, schema)
        NativeJson.write layersPath
            {| schema = "urn:yumlog:static-bitdot-layers:v1"; source = source; modality = modality
               definition = "Static evidence-layer presence, not temporal occupancy or semantic confidence."
               layers = cards |> Array.mapi (fun index card -> {| index = index; name = card.Kind; cardId = card.Id; evidence = card.Evidence |}) |}
        NativeJson.write reportPath
            {| schema = "urn:yumlog:semantic-report:v1"; source = source; pipelineVersion = StudioLibraries.pipelineVersion
               status = status; complete = (status = "completed"); scope = detail; cardCount = cards.Length
               sourceUnchanged = true; audioStatus = "not-applicable"; transcriptStatus = "not-applicable" |}
        let cardSchema, cardProfile = AgentCard31.schema (), AgentCard31.profile ()
        let agentPath = Path.Combine(output, cardProfile.FileName)
        let knowledge: AgentCard31.KnowledgeFile array =
            [| { Name = "Atomic library"; Path = libraryPath; Sha256 = FileHash.sha256 libraryPath; Description = "Static evidence-linked image or text cards." } |]
        let topics: AgentCard31.TopicSeed array =
            [| { Modality = modality; CardCount = cards.Length; Phrases = cards |> Array.collect _.Tags |> Array.distinct } |]
        AgentCard31.build cardSchema cardProfile path sha256 knowledge topics
            [| "modality", modality; "pipelineVersion", StudioLibraries.pipelineVersion; "cardCount", string cards.Length
               "atomicLibrary", orEmptyIfNull (Path.GetFileName(libraryPath)); "status", status |]
        |> AgentCard31.write cardSchema agentPath
        let artifacts =
            Array.append extraArtifacts [| "atomicLibrary", libraryPath; "semanticReport", reportPath; "schema", schemaPath; "bitdot", layersPath; "agentCard", agentPath |]
            |> Array.map (fun (kind, file) -> kind, file, Nullable(), Nullable())
        { Artifacts = artifacts; LibraryPath = libraryPath; ReportPath = reportPath; CardCount = cards.Length; Status = status; Message = detail
          Tags = cards |> Array.collect _.Tags |> Array.distinct
          Text = StudioLibraries.boundedText text; OcrCharacters = text.Length }

    let runImageWithVision path sha256 output (origin: JsonElement) (vision: StudioVision.Analysis option) =
        Directory.CreateDirectory(output) |> ignore
        let features = StudioLibraries.measureImage path
        let ocr =
            match vision with
            | None -> nativeOcr path
            | Some analysis ->
                let evidence = StudioVision.property "ocr" analysis.Receipt
                { Text = StudioVision.text "text" evidence; Evidence = evidence
                  Available = StudioVision.text "status" evidence = "completed"
                  Message = "wingen.image authoritative OCR: " + StudioVision.text "provider" evidence }
        let text, ocrMessage, ocrAvailable = ocr.Text, ocr.Message, ocr.Available
        let ocrPath = Path.Combine(output, "image-text.txt")
        File.WriteAllText(ocrPath, text)
        let lexicalTags = tags ((Path.GetFileNameWithoutExtension(path) |> orEmptyIfNull) + " " + text)
        let metadata =
            json {| width = measured features.Width; height = measured features.Height; bytes = measured (FileInfo(path).Length)
                    sha256 = measured sha256; colors = measured features.Palette
                    luminance = measured features.MeanLuminance; saturation = measured features.MeanSaturation
                    edge = measured features.MeanEdge; edgeDensity = measured features.EdgeDensity
                    imageFrame = measured "First decoded frame; animated/multipage images are not temporally indexed."
                    sampling = measured {| columns = features.SampleColumns; rows = features.SampleRows |}
                    sourceProvenance = origin; vision = vision |> Option.map _.Summary
                    semanticIdentity = unknown "Pixel measurements do not identify concepts; any model interpretations are separate evidence layers." |}
        let lexical =
            json {| ocrText = {| status = (if ocrAvailable then "inferred" elif text <> "" then "partial" else "unavailable"); value = text; method = ocrMessage |}
                    ocr = ocr.Evidence
                    textDensity = {| status = "inferred"; value = float text.Length / (float features.Width * float features.Height); method = "OCR characters per source pixel, not layout coverage" |}
                    tags = {| status = "inferred"; value = lexicalTags; method = "Filename and native OCR lexical frequency" |}
                    filename = measured (Path.GetFileName(path)) |}
        let entries =
            [| yield "image-measurements", "Measured image geometry and sampled pixels", metadata, [||], "Native image decoding and bounded spatial pixel sampling"
               yield "image-text", "Filename and native OCR evidence", lexical, lexicalTags, ocrMessage
               match vision with
               | None -> ()
               | Some analysis ->
                   yield "wingenImage", "wingen.image provider receipt", analysis.Summary, [||], "wingen.image provider policy; no implicit model provisioning"
                   let description = StudioVision.property "description" analysis.Receipt
                   yield "visionDescription", "Windows AI image description", description, tags (StudioVision.text "text" description), "Windows AI ImageDescriptionGenerator; see provider availability and result status"
                   let review = StudioVision.property "review" analysis.Receipt
                   yield "confidenceReview", "Local vision-language evidence review", review, [||], "Local VLM image + tag evidence review; scores are not calibrated"
                   for tag in StudioVision.array "tags" analysis.Receipt do
                       let label = StudioVision.text "label" tag
                       yield "visionTag", label, tag, Array.append [| label |] (tags label) |> Array.distinct,
                             "wingen.image observations and separate local-model review; retain confidence source/model/evidenceIds/calibrated" |]
        let status, detail, extra =
            match vision with
            | Some analysis ->
                StudioVision.text "status" analysis.Receipt,
                "wingen.image analysis " + StudioVision.text "status" analysis.Receipt + ". Provider availability, limitations and uncalibrated review are preserved in the receipt.",
                analysis.Artifacts
            | None ->
                (if ocrAvailable then "completed" else "partial"),
                ("Image measurements and OCR-only analysis. Keywords are lexical, not model review. " + ocrMessage), [||]
        staticResult path sha256 output "image" entries (Array.append [| "ocr", ocrPath |] extra) status detail text

    let runImage path sha256 output origin = runImageWithVision path sha256 output origin None

    let runDocument path sha256 output =
        StudioLibraries.ensureLocal path
        if not (StudioLibraries.textExtensions.Contains(DesktopMedia.extension path)) then invalidOp "Not supported: Office and PDF documents are not parsed."
        if FileInfo(path).Length > 8_000_000L then invalidOp "Text document exceeds the 8 MB native analysis limit."
        Directory.CreateDirectory(output) |> ignore
        let text = File.ReadAllText(path)
        let rows = text.Replace("\r\n", "\n").Split('\n')
        let fields =
            match DesktopMedia.extension path with
            | ".json" ->
                use parsed = JsonDocument.Parse(text)
                let sample = if parsed.RootElement.ValueKind = JsonValueKind.Array && parsed.RootElement.GetArrayLength() > 0 then parsed.RootElement[0] else parsed.RootElement
                if sample.ValueKind = JsonValueKind.Object then
                    sample.EnumerateObject() |> Seq.map (fun p -> {| name = p.Name; valueKind = string p.Value.ValueKind |}) |> Seq.toArray
                else [||]
            | ".csv" ->
                Regex.Matches(rows[0], "(?:^|,)(\"(?:[^\"]|\"\")*\"|[^,]*)")
                |> Seq.map (fun m -> {| name = m.Groups[1].Value.Trim().Trim('"').Replace("\"\"", "\""); valueKind = "CSV header (not inferred row type)" |}) |> Seq.toArray
            | _ -> [| {| name = "text"; valueKind = "string" |} |]
        let evidenceTags = tags ((Path.GetFileNameWithoutExtension(path) |> orEmptyIfNull) + " " + text.Substring(0, min 50000 text.Length))
        let attributes =
            json {| bytes = measured (FileInfo(path).Length); sha256 = measured sha256; fields = measured fields; lines = measured rows.Length
                    format = measured (DesktopMedia.extension path)
                    headings = measured (rows |> Array.filter (fun row -> row.TrimStart().StartsWith("#")) |> Array.truncate 50)
                    tags = {| status = "inferred"; value = evidenceTags; method = "Filename and first 50,000 text characters; lexical frequency" |}
                    scope = measured "JSON first object / CSV header only; not a full schema validation." |}
        let textPath = Path.Combine(output, "document-preview.txt")
        File.WriteAllText(textPath, text.Substring(0, min 160000 text.Length))
        staticResult path sha256 output "document" [| "text-schema", "Native text structure", attributes, evidenceTags, "Native text/JSON parsing, CSV header extraction" |]
            [| "document", textPath |] "completed" "Supported text bytes and sampled structure indexed; no Office/PDF parsing." ""
