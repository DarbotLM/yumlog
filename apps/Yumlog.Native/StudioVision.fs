namespace Yumlog.Native

open System
open System.IO
open System.Net
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Wingen.Image
open Yumlog.Native.Mdkg

/// The SDK owns provider execution and confidence provenance; Studio only indexes its receipt.
module StudioVision =
    let defaultMode folderMode = if folderMode = "isolated" then "ocr" else "vision"
    let defaultOmniParserEndpoint = "http://127.0.0.1:5118/omniparser"
    let defaultLocalVisionEndpoint = "http://127.0.0.1:5118/ollama"
    let defaultModel = "qwen3-vl:2b-instruct"

    let validateMode mode =
        if mode <> "ocr" && mode <> "vision" then invalidArg "imageAnalysisMode" "Image analysis mode must be 'ocr' or 'vision'."
        mode

    let validateEndpoint name (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, parsed ->
            let uri = nonNull parsed
            let permittedPath =
                uri.AbsolutePath = "/"
                || (name = "omniParserEndpoint" && uri.AbsolutePath.TrimEnd('/') = "/omniparser")
                || (name = "localVisionEndpoint" && uri.AbsolutePath.TrimEnd('/') = "/ollama")
            if uri.Scheme <> "http" || uri.UserInfo <> "" || uri.Query <> "" || uri.Fragment <> "" || not permittedPath then
                invalidArg name "Use an HTTP loopback IP origin, optionally with the Yumlog /omniparser or /ollama facade path."
            match IPAddress.TryParse(uri.Host.Trim('[', ']')) with
            | true, address when IPAddress.IsLoopback(nonNull address) ->
                uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/')
            | _ -> invalidArg name "Use an HTTP loopback IP origin, not a DNS name or remote host."
        | _ -> invalidArg name "Use an HTTP loopback IP URL without credentials, query or fragment."

    let validateModel (value: string) =
        if String.IsNullOrWhiteSpace value || value.Length > 256 || Seq.exists Char.IsControl value
           || value.Contains("cloud", StringComparison.OrdinalIgnoreCase) then
            invalidArg "visionModel" "Use a nonempty local model identifier of at most 256 characters; cloud models are not allowed."
        value

    let request mode omni local model =
        let vision = validateMode mode = "vision"
        ImageRequest(OmniParserEndpoint = validateEndpoint "omniParserEndpoint" omni,
                     LocalModelEndpoint = validateEndpoint "localVisionEndpoint" local,
                     LocalModel = validateModel model, EnableOmniParser = vision, EnableLocalReview = vision,
                     ProvisionWindowsModels = false)

    let fingerprint mode omni local model =
        let request = request mode omni local model
        let policy = String.Join("|", [| "studio-vision-v1"; "native-first-no-provisioning-cpu-tiled"; mode;
                                        request.OmniParserEndpoint; request.LocalModelEndpoint; request.LocalModel;
                                        (typeof<ImageRequest>.Assembly.ManifestModule.ModuleVersionId.ToString()) |])
        Encoding.UTF8.GetBytes(policy) |> SHA256.HashData |> Convert.ToHexStringLower

    let property name (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Object ->
            match value.TryGetProperty(name: string) with true, item -> item | _ -> JsonSerializer.SerializeToElement(null: obj | null)
        | _ -> JsonSerializer.SerializeToElement(null: obj | null)

    let text name value =
        let item = property name value
        if item.ValueKind = JsonValueKind.String then item.GetString() |> orEmptyIfNull else ""

    let array name value =
        let item = property name value
        if item.ValueKind = JsonValueKind.Array then item.EnumerateArray() |> Seq.toArray else [||]

    let private invoke (seconds: float) (operation: CancellationToken -> Task<string>) =
        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(seconds))
        let raw = (operation cancellation.Token).WaitAsync(TimeSpan.FromSeconds(seconds + 5.)).GetAwaiter().GetResult()
        use document = JsonDocument.Parse(raw)
        document.RootElement.Clone()

    let status request = invoke 30. (fun token -> WingenImageRuntime.StatusJsonAsync(request, token))

    let provision feature =
        if not (Array.contains feature [| "ocr"; "description"; "all" |]) then
            invalidArg "feature" "Vision feature must be 'ocr', 'description' or 'all'."
        invoke 180. (fun token -> WingenImageRuntime.ProvisionJsonAsync(feature, token))

    type Analysis =
        { Receipt: JsonElement
          Summary: JsonElement
          AnalysisPath: string
          Artifacts: (string * string) array }

    let analyze (request: ImageRequest) path sha256 output =
        StudioLibraries.ensureLocal path
        if FileHash.sha256 path <> sha256 then invalidOp "The source changed before vision analysis."
        request.InputPath <- path
        request.OutputDirectory <- output
        let receipt = invoke 720. (fun token -> WingenImageRuntime.AnalyzeJsonAsync(request, token))
        if text "schema" receipt <> "urn:wingen.image:analysis:v1" then invalidOp "Unknown wingen.image analysis schema."
        if not (Array.contains (text "status" receipt) [| "completed"; "partial"; "failed" |]) then
            invalidOp "Invalid wingen.image analysis status."
        if FileHash.sha256 path <> sha256 then invalidOp "The source changed during vision analysis."
        let source = property "source" receipt
        if source.ValueKind <> JsonValueKind.Null && text "sha256" source <> sha256 then
            invalidOp "wingen.image receipt source hash does not match the selected image."
        let artifacts =
            array "artifacts" receipt |> Array.map (fun entry ->
                let file = Path.GetFullPath(text "path" entry)
                let prefix = Path.GetFullPath(output).TrimEnd('\\') + "\\"
                if not (file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) || not (File.Exists(file)) then
                    invalidOp "wingen.image artifact is missing or outside its analysis directory."
                if FileHash.sha256 file <> text "sha256" entry then invalidOp "wingen.image artifact hash verification failed."
                text "kind" entry, file)
        let analysisPath = Path.Combine(output, "studio-wingen-analysis.json")
        let staging = analysisPath + ".writing"
        try
            File.WriteAllText(staging, receipt.GetRawText())
            File.Move(staging, analysisPath, true)
        finally
            File.Delete(staging)
        let atlas = property "atlas" receipt
        let atlasSummary =
            if atlas.ValueKind <> JsonValueKind.Object then atlas
            else
                let values = Collections.Generic.Dictionary<string, JsonElement>()
                for item in atlas.EnumerateObject() do
                    if item.Name <> "cells" && item.Name <> "regions" then values[item.Name] <- item.Value
                values["cellCount"] <- JsonSerializer.SerializeToElement((array "cells" atlas).Length)
                values["regionCount"] <- JsonSerializer.SerializeToElement((array "regions" atlas).Length)
                values["artifacts"] <-
                    array "artifacts" receipt |> Array.filter (fun entry ->
                        Array.contains (text "kind" entry) [| "bitdotAtlas"; "atlasOverlay"; "uiContext" |])
                    |> fun entries -> JsonSerializer.SerializeToElement(entries, NativeJson.options)
                JsonSerializer.SerializeToElement(values, NativeJson.options)
        let summary =
            JsonSerializer.SerializeToElement(
                {| schema = text "schema" receipt; status = text "status" receipt; source = source
                   providers = property "providers" receipt; description = property "description" receipt
                   tags = property "tags" receipt; review = property "review" receipt; atlas = atlasSummary
                   limitations = property "limitations" receipt; reflection = property "reflection" receipt
                   analysisPath = analysisPath |}, NativeJson.options)
        { Receipt = receipt; Summary = summary; AnalysisPath = analysisPath
          Artifacts = Array.append [| "wingenImage", analysisPath |] artifacts |> Array.distinctBy snd }

    let cachedSummary (metadata: string) =
        if String.IsNullOrWhiteSpace metadata then None
        else
            try
                use parsed = JsonDocument.Parse(metadata)
                if text "schema" parsed.RootElement = "urn:wingen.image:analysis:v1" then Some(parsed.RootElement.Clone()) else None
            with :? JsonException -> None
