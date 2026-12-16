namespace Paperboy.Desktop.Services

open System
open System.Collections.Generic
open System.Diagnostics
open System.Drawing
open System.Drawing.Drawing2D
open System.Drawing.Imaging
open System.IO
open System.Net.Http
open System.Net.Http.Json
open System.Security.Cryptography
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

[<CLIMutable>]
type FoundryPipelineOptions =
    { Endpoint: Uri
      Model: string
      IncludeImageContent: bool
      SampleVideoFrames: bool
      MaxImageBytes: int }

[<CLIMutable>]
type FoundryFileMetadata =
    { Path: string
      MediaKind: string
      Length: int64
      LastWriteTimeUtc: DateTime
      Sha256: string
      Tags: IReadOnlyList<string>
      Classifications: IReadOnlyList<string>
      Summary: string
      RawModelResponse: string
      UsedVisualContent: bool }

and FoundryPipelineResult =
    { CreatedAtUtc: DateTimeOffset
      Endpoint: Uri
      Model: string
      Files: IReadOnlyList<FoundryFileMetadata> }

type private VisualContent =
    { Base64: string
      MediaType: string }

type private ParsedMetadata =
    { Tags: string array
      Classifications: string array
      Summary: string }

[<Sealed>]
type FoundryLocalPipelineService() =
    static let httpClient =
        let client = new HttpClient()
        client.Timeout <- TimeSpan.FromMinutes(4.0)
        client

    static let jsonOptions =
        JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true)

    member this.AnalyzeAsync(
        sourcePaths: seq<string>,
        options: FoundryPipelineOptions,
        ?progress: IProgress<string>,
        ?cancellationToken: CancellationToken
    ) : Task<FoundryPipelineResult> =
        task {
            let cancellationToken = defaultArg cancellationToken CancellationToken.None
            let! model = FoundryLocalPipelineService.ResolveModelIdAsync(options, cancellationToken)
            let options = { options with Model = model }
            let files: FileInfo array =
                FoundryLocalPipelineService.EnumerateSupportedFiles(sourcePaths)
                |> Seq.toArray
            let results = ResizeArray<FoundryFileMetadata>(files.Length)

            for i = 0 to files.Length - 1 do
                let file = files[i]

                match progress with
                | Some reporter ->
                    reporter.Report($"Analyzing {file.Name} ({i + 1}/{files.Length})")
                | _ -> ()

                let! result = this.AnalyzeFileAsync(file, options, cancellationToken)
                results.Add(result)

            return
                { CreatedAtUtc = DateTimeOffset.UtcNow
                  Endpoint = options.Endpoint
                  Model = options.Model
                  Files = results.ToArray() }
        }

    static member private ResolveModelIdAsync(
        options: FoundryPipelineOptions,
        cancellationToken: CancellationToken
    ) : Task<string> =
        task {
            let basePath = options.Endpoint.AbsolutePath.TrimEnd('/')
            let modelsUri = Uri(options.Endpoint, $"{basePath}/models")
            use! response = httpClient.GetAsync(modelsUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            let! body = response.Content.ReadAsStringAsync(cancellationToken)

            if not response.IsSuccessStatusCode then
                raise (
                    InvalidOperationException(
                        $"Foundry model resolution failed ({int response.StatusCode}) at {modelsUri}: {body}"
                    )
                )

            use document = JsonDocument.Parse(body)

            let ids =
                document.RootElement.GetProperty("data").EnumerateArray()
                |> Seq.choose (fun model ->
                    match model.GetProperty("id").GetString() with
                    | null -> None
                    | value when String.IsNullOrWhiteSpace(value) -> None
                    | value -> Some value)
                |> Seq.toArray

            let exact =
                ids
                |> Array.filter (fun id -> id.Equals(options.Model, StringComparison.OrdinalIgnoreCase))

            if exact.Length = 1 then
                return exact[0]
            else
                let aliasMatches =
                    ids
                    |> Array.filter (fun id -> id.StartsWith(options.Model + "-", StringComparison.OrdinalIgnoreCase))

                match aliasMatches.Length with
                | 1 -> return aliasMatches[0]
                | 0 ->
                    return
                        raise
                            (ArgumentException(
                                $"Foundry model '{options.Model}' is not available at {options.Endpoint}."
                            ))
                | _ ->
                    return
                        raise
                            (ArgumentException(
                                "Foundry model alias '"
                                + options.Model
                                + "' is ambiguous; use one of: "
                                + String.Join(", ", aliasMatches)
                                + "."
                            ))
        }

    member _.WriteSidecarAsync(result: FoundryPipelineResult, destinationDirectory: string, ?cancellationToken: CancellationToken) =
        task {
            let cancellationToken = defaultArg cancellationToken CancellationToken.None
            Directory.CreateDirectory(destinationDirectory) |> ignore
            let path = Path.Combine(destinationDirectory, "paperboy-foundry-metadata-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json")
            use stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 64, true)
            do! JsonSerializer.SerializeAsync(stream, result, jsonOptions, cancellationToken)
            return path
        }

    static member ToJson(result: FoundryPipelineResult) =
        JsonSerializer.Serialize(result, jsonOptions)

    member private _.AnalyzeFileAsync(file: FileInfo, options: FoundryPipelineOptions, cancellationToken: CancellationToken) =
        task {
            FoundryLocalPipelineService.EnsureNoReparsePoints(file.FullName)
            let mediaKind = FoundryLocalPipelineService.GetMediaKind(file.Extension)
            let! sha256 = FoundryLocalPipelineService.HashAsync(file.FullName, cancellationToken)
            let! visual = FoundryLocalPipelineService.TryGetVisualContentAsync(file, mediaKind, options, cancellationToken)
            let prompt = FoundryLocalPipelineService.BuildPrompt(file, mediaKind, sha256, visual.IsSome)
            let! raw = FoundryLocalPipelineService.CallResponsesAsync(options.Endpoint, options.Model, prompt, visual, cancellationToken)
            let parsed = FoundryLocalPipelineService.ParseModelResponse(raw)

            return
                { Path = file.FullName
                  MediaKind = mediaKind
                  Length = file.Length
                  LastWriteTimeUtc = file.LastWriteTimeUtc
                  Sha256 = sha256
                  Tags = parsed.Tags
                  Classifications = parsed.Classifications
                  Summary = parsed.Summary
                  RawModelResponse = raw
                  UsedVisualContent = visual.IsSome }
        }

    static member private EnumerateSupportedFiles(sourcePaths: seq<string>) : seq<FileInfo> =
        seq {
            let supported =
                HashSet<string>(
                    [|
                        ".png"; ".jpg"; ".jpeg"; ".gif"; ".bmp"; ".webp"
                        ".mp4"; ".mov"; ".mkv"; ".avi"; ".webm"
                        ".mp3"; ".wav"; ".m4a"; ".flac"; ".aac"
                        ".txt"; ".md"; ".json"; ".csv"; ".log"
                    |],
                    StringComparer.OrdinalIgnoreCase
                )

            let options = EnumerationOptions()
            options.RecurseSubdirectories <- true
            options.AttributesToSkip <- FileAttributes.ReparsePoint

            for sourcePath in sourcePaths |> Seq.map Path.GetFullPath |> Seq.distinctBy (fun path -> path.ToUpperInvariant()) do
                if File.Exists(sourcePath) then
                    FoundryLocalPipelineService.EnsureNoReparsePoints(sourcePath)
                    let file = FileInfo(sourcePath)

                    if supported.Contains(file.Extension) then
                        yield file
                elif Directory.Exists(sourcePath) then
                    FoundryLocalPipelineService.EnsureNoReparsePoints(sourcePath)

                    for path in Directory.EnumerateFiles(sourcePath, "*", options) do
                        let file = FileInfo(path)

                        if supported.Contains(file.Extension) then
                            yield file
        }

    static member EnsureNoReparsePoints(path: string) =
        let mutable current: string | null = Path.GetFullPath(path)

        while not (String.IsNullOrEmpty(current)) do
            match current with
            | null -> ()
            | currentPath ->
                if (File.Exists(currentPath) || Directory.Exists(currentPath))
                   && File.GetAttributes(currentPath).HasFlag(FileAttributes.ReparsePoint) then
                    raise (
                        IOException(
                            $"Linked paths are not permitted for Foundry analysis: {currentPath}"
                        )
                    )

                current <- Path.GetDirectoryName(currentPath)

    static member private GetMediaKind(extension: string) =
        match extension.ToLowerInvariant() with
        | ".png"
        | ".jpg"
        | ".jpeg"
        | ".gif"
        | ".bmp"
        | ".webp" -> "image"
        | ".mp4"
        | ".mov"
        | ".mkv"
        | ".avi"
        | ".webm" -> "video"
        | ".mp3"
        | ".wav"
        | ".m4a"
        | ".flac"
        | ".aac" -> "audio"
        | _ -> "document"

    static member private BuildPrompt(file: FileInfo, mediaKind: string, sha256: string, includesVisual: bool) =
        $"""
        You are Paperboy's offline Foundry Local metadata tagger.
        Return compact JSON only with this shape:
        {{
          "tags": ["short-tag"],
          "classifications": ["category"],
          "summary": "one sentence"
        }}

        File:
        - name: {file.Name}
        - extension: {file.Extension}
        - mediaKind: {mediaKind}
        - bytes: {file.Length}
        - lastWriteTimeUtc: {file.LastWriteTimeUtc:o}
        - sha256: {sha256}
        - visualContentIncluded: {includesVisual}

        Classify the content for offline file routing, search, and bundle metadata.
        """

    static member private TryGetVisualContentAsync(
        file: FileInfo,
        mediaKind: string,
        options: FoundryPipelineOptions,
        cancellationToken: CancellationToken
    ) : Task<VisualContent option> =
        task {
            if not options.IncludeImageContent then
                return None
            elif mediaKind = "image" && file.Length <= int64 options.MaxImageBytes then
                let! bytes = File.ReadAllBytesAsync(file.FullName, cancellationToken)
                let! visual = Task.Run((fun () -> FoundryLocalPipelineService.ResizeImageForInference(bytes)), cancellationToken)
                return Some visual
            elif mediaKind = "video" && options.SampleVideoFrames then
                let ffmpeg = FoundryLocalPipelineService.ResolveFfmpeg()

                let temp = Path.Combine(Path.GetTempPath(), $"paperboy-frame-{Guid.NewGuid():N}.jpg")

                try
                    let psi = ProcessStartInfo()
                    psi.FileName <- ffmpeg
                    psi.UseShellExecute <- false
                    psi.CreateNoWindow <- true
                    psi.RedirectStandardError <- true
                    psi.RedirectStandardOutput <- true
                    psi.ArgumentList.Add("-y")
                    psi.ArgumentList.Add("-ss")
                    psi.ArgumentList.Add("00:00:01")
                    psi.ArgumentList.Add("-i")
                    psi.ArgumentList.Add(file.FullName)
                    psi.ArgumentList.Add("-frames:v")
                    psi.ArgumentList.Add("1")
                    psi.ArgumentList.Add("-vf")
                    psi.ArgumentList.Add("scale='min(512,iw)':-2")
                    psi.ArgumentList.Add(temp)

                    match Process.Start(psi) with
                    | null -> return None
                    | childProcess ->
                        use childProcess = childProcess
                        do! childProcess.WaitForExitAsync(cancellationToken)

                        if childProcess.ExitCode <> 0 || not (File.Exists(temp)) then
                            return None
                        else
                            let! bytes = File.ReadAllBytesAsync(temp, cancellationToken)
                            return Some { Base64 = Convert.ToBase64String(bytes); MediaType = "image/jpeg" }
                finally
                    if File.Exists(temp) then
                        File.Delete(temp)
            else
                return None
        }

    static member private ResizeImageForInference(bytes: byte array) : VisualContent =
        let maxDimension = 256
        let maxPixels = 40_000_000L

        use input = new MemoryStream(bytes, false)
        use source = Image.FromStream(input)

        if int64 source.Width * int64 source.Height > maxPixels then
            raise (InvalidDataException($"Image dimensions {source.Width}x{source.Height} exceed the tagging safety limit."))

        let scale = min 1.0 (float maxDimension / float (max source.Width source.Height))
        let width = max 1 (int (Math.Round(float source.Width * scale)))
        let height = max 1 (int (Math.Round(float source.Height * scale)))

        use thumbnail = new Bitmap(width, height)

        use graphics = Graphics.FromImage(thumbnail)
        graphics.CompositingQuality <- CompositingQuality.HighQuality
        graphics.InterpolationMode <- InterpolationMode.HighQualityBicubic
        graphics.SmoothingMode <- SmoothingMode.HighQuality
        graphics.DrawImage(source, 0, 0, width, height)

        let codec =
            ImageCodecInfo.GetImageDecoders()
            |> Array.find (fun item -> item.FormatID = ImageFormat.Jpeg.Guid)

        use parameters = new EncoderParameters(1)
        parameters.Param[0] <- new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L)

        use output = new MemoryStream()
        thumbnail.Save(output, codec, parameters)

        { Base64 = Convert.ToBase64String(output.ToArray())
          MediaType = "image/jpeg" }

    static member private CallResponsesAsync(
        endpoint: Uri,
        model: string,
        prompt: string,
        visual: VisualContent option,
        cancellationToken: CancellationToken
    ) : Task<string> =
        task {
            let baseUri = endpoint.ToString().TrimEnd('/')
            let url =
                if baseUri.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) then
                    $"{baseUri}/responses"
                else
                    $"{baseUri}/v1/responses"

            let content = JsonArray()
            let textItem = JsonObject()
            textItem["type"] <- JsonValue.Create("input_text")
            textItem["text"] <- JsonValue.Create(prompt)
            content.Add(textItem)

            match visual with
            | Some visualValue ->
                let imageItem = JsonObject()
                imageItem["type"] <- JsonValue.Create("input_image")
                imageItem["image_data"] <- JsonValue.Create(visualValue.Base64)
                imageItem["media_type"] <- JsonValue.Create(visualValue.MediaType)
                content.Add(imageItem)
            | None -> ()

            let request = JsonObject()
            request["model"] <- JsonValue.Create(model)
            request["max_output_tokens"] <- JsonValue.Create(128)
            request["temperature"] <- JsonValue.Create(0)
            let inputItem = JsonObject()
            inputItem["role"] <- JsonValue.Create("user")
            inputItem["content"] <- content
            request["input"] <- JsonArray([| inputItem :> JsonNode |])

            use! response = httpClient.PostAsJsonAsync(url, request, jsonOptions, cancellationToken)
            let! text = response.Content.ReadAsStringAsync(cancellationToken)

            if not response.IsSuccessStatusCode then
                raise (HttpRequestException($"Foundry Local request failed ({int response.StatusCode}): {text}"))

            return FoundryLocalPipelineService.ExtractResponseText(text)
        }

    static member private TryGetString(node: JsonNode | null) : string option =
        match node with
        | :? JsonValue as value ->
            let mutable text: string | null = null

            if value.TryGetValue<string>(&text) then
                match text with
                | null -> None
                | value -> Some value
            else
                None
        | _ -> None

    static member private ExtractResponseText(json: string) : string =
        let node = JsonNode.Parse(json)
        let outputText =
            match node with
            | :? JsonObject as obj ->
                FoundryLocalPipelineService.TryGetString(obj["output_text"])
            | _ -> None

        match outputText with
        | Some value when not (String.IsNullOrWhiteSpace(value)) -> value
        | _ ->
            let texts = ResizeArray<string>()

            let rec walk (node: JsonNode | null) =
                match node with
                | null -> ()
                | :? JsonObject as obj ->
                    match FoundryLocalPipelineService.TryGetString(obj["text"]) with
                    | Some value -> texts.Add(value)
                    | None -> ()

                    for child in obj do
                        walk child.Value
                | :? JsonArray as array ->
                    for child in array do
                        walk child
                | _ -> ()

            walk node

            if texts.Count > 0 then
                texts |> Seq.distinct |> String.concat "\n"
            else
                json

    static member private ParseModelResponse(raw: string) : ParsedMetadata =
        try
            let start = raw.IndexOf('{')
            let ending = raw.LastIndexOf('}')
            let json = if start >= 0 && ending > start then raw.Substring(start, ending - start + 1) else raw

            let node =
                match JsonNode.Parse(json) with
                | :? JsonObject as value -> value
                | _ -> JsonObject()

            { Tags = FoundryLocalPipelineService.ReadStringArray(node, "tags")
              Classifications = FoundryLocalPipelineService.ReadStringArray(node, "classifications")
              Summary =
                FoundryLocalPipelineService.TryGetString(node["summary"])
                |> Option.defaultValue (raw.Trim()) }
        with _ ->
            { Tags = Array.empty
              Classifications = Array.empty
              Summary = raw.Trim() }

    static member private ReadStringArray(
        node: JsonObject | null,
        property: string
    ) : string array =
        match node with
        | null -> Array.empty
        | objectNode ->
            match objectNode.[property] with
            | :? JsonArray as array ->
                array
                |> Seq.choose (fun value ->
                    match FoundryLocalPipelineService.TryGetString(value) with
                    | Some text when not (String.IsNullOrWhiteSpace(text)) -> Some text
                    | _ -> None)
                |> Seq.toArray
            | _ -> Array.empty

    static member private HashAsync(path: string, cancellationToken: CancellationToken) =
        task {
            use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, true)
            let! hash = SHA256.HashDataAsync(stream, cancellationToken)
            return Convert.ToHexString(hash).ToLowerInvariant()
        }

    static member private ResolveFfmpeg() : string =
        let env = Environment.GetEnvironmentVariable("FFMPEG_PATH")

        match env with
        | null -> FoundryLocalPipelineService.ResolveLocal()
        | value when String.IsNullOrWhiteSpace(value) -> FoundryLocalPipelineService.ResolveLocal()
        | value when File.Exists(value) -> value
        | _ -> FoundryLocalPipelineService.ResolveLocal()

    static member private ResolveLocal() : string =
        let local =
            Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".tools", "ffmpeg", "bin", "ffmpeg.exe")
            )

        if File.Exists(local) then
            local
        else
            "ffmpeg"
