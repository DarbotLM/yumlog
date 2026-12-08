namespace Yumlog.Native

open System
open System.IO
open System.Net
open System.Text.Json.Nodes
open System.Threading
open Microsoft.Extensions.Configuration
open Wingen.Image

type internal ProtocolImages(configuration: IConfiguration, readPath: string -> string, writeDirectory: unit -> string) =
    static let maxUploadBytes = 512 * 1024
    static let maxFileBytes = 32 * 1024 * 1024
    static let maxBase64Characters = ((maxUploadBytes + 2) / 3) * 4
    let result json =
        match JsonNode.Parse(json: string) with
        | :? JsonObject as value -> value
        | _ -> raise (ProtocolException(-32000, "Wingen.Image returned an invalid result object.", 502))
    let endpoint name fallback =
        let value = configuration[$"WingenImage:{name}"] |> Option.ofObj |> Option.defaultValue fallback
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, (NonNull uri) when uri.Scheme = "http" && uri.UserInfo.Length = 0 && uri.Query.Length = 0 && uri.Fragment.Length = 0 && uri.AbsolutePath = "/" ->
            match IPAddress.TryParse(uri.Host.Trim('[', ']')) with
            | true, (NonNull address) when IPAddress.IsLoopback address -> uri.AbsoluteUri.TrimEnd('/')
            | _ -> raise (ProtocolException(-32004, $"WingenImage:{name} must be an HTTP loopback IP origin without credentials, path, query or fragment.", 503))
        | _ -> raise (ProtocolException(-32004, $"WingenImage:{name} must be an HTTP loopback IP origin without credentials, path, query or fragment.", 503))
    let request () =
        let model = configuration["WingenImage:LocalModel"] |> Option.ofObj |> Option.defaultValue "winlm-local"
        if String.IsNullOrWhiteSpace model || model.Length > 256 || Seq.exists Char.IsControl model || model.Contains("cloud", StringComparison.OrdinalIgnoreCase) then
            raise (ProtocolException(-32004, "WingenImage:LocalModel must identify an installed local, non-cloud model.", 503))
        ImageRequest(OmniParserEndpoint = endpoint "OmniParserEndpoint" "http://127.0.0.1:9157",
                     LocalModelEndpoint = endpoint "LocalModelEndpoint" "http://127.0.0.1:8004", LocalModel = model,
                     EnableOmniParser = configuration.GetValue("WingenImage:EnableOmniParser", true),
                     EnableLocalReview = configuration.GetValue("WingenImage:EnableLocalReview", true), ProvisionWindowsModels = false)
    let providerEnabled (args: JsonObject) (name: string) enabled =
        match args[name] with
        | null -> enabled
        | value ->
            let requested = value.GetValue<bool>()
            if requested && not enabled then
                raise (ProtocolException(-32004, $"The '{name}' provider is disabled in operator WingenImage configuration.", 503))
            requested
    let createDirectory parent name =
        let path = Path.Combine(parent, name)
        if not (Directory.Exists path) then Directory.CreateDirectory(path) |> ignore
        ProtocolPaths.AllowedPath(path, [parent], true)
    static member MaxUploadBytes = maxUploadBytes
    static member MaxFileBytes = maxFileBytes
    static member ProvisionSchema() =
        ProtocolJson.Parse """{"type":"object","additionalProperties":false,"required":["feature"],"properties":{"feature":{"type":"string","enum":["ocr","description","all"]}}}"""
    static member AnalysisSchema() =
        let schema = ProtocolJson.Parse """{"type":"object","additionalProperties":false,"required":[],"oneOf":[{"required":["path"]},{"required":["imageBase64"]}],"properties":{"path":{"type":"string","description":"Absolute file inside Protocols:AllowedRoots, readable by the service account; up to 32 MiB."},"imageBase64":{"type":"string","contentEncoding":"base64","description":"Canonical base64 raster image, no data URI or whitespace; at most 512 KiB decoded. SDK validates the actual image format."},"fileName":{"type":"string","maxLength":128,"description":"Optional upload display basename only; never used as a storage path. Only valid with imageBase64."},"gridCellSize":{"type":"integer","minimum":1,"maximum":1024,"default":8},"review":{"type":"boolean","description":"May disable local review; cannot enable an operator-disabled provider. Defaults to operator policy."},"omniParser":{"type":"boolean","description":"May disable OmniParser; cannot enable an operator-disabled provider. Defaults to operator policy."}}}"""
        (nonNull (nonNull schema["properties"]).["imageBase64"])["maxLength"] <- ProtocolJson.Node maxBase64Characters
        schema
    member _.StatusAsync(_: JsonObject, token: CancellationToken) = task {
        let! json = WingenImageRuntime.StatusJsonAsync(request(), token)
        let value = result json
        value["servicePolicy"] <- ProtocolJson.Node
            {| enableProvisioning = configuration.GetValue("WingenImage:EnableProvisioning", false)
               enableWrites = configuration.GetValue("Protocols:EnableWrites", false)
               dataDirectoryConfigured = not (String.IsNullOrWhiteSpace configuration["Protocols:DataDirectory"])
               maxUploadBytes = maxUploadBytes; maxFileBytes = maxFileBytes
               maxRequestBytes = ProtocolJson.MaxBytes; automaticProvisioning = false |}
        return value :> JsonNode
    }
    member _.ProvisionAsync(args: JsonObject, token: CancellationToken) = task {
        if not (configuration.GetValue("WingenImage:EnableProvisioning", false)) then
            raise (ProtocolException(-32003, "Windows model provisioning is disabled by the operator (WingenImage:EnableProvisioning).", 403))
        writeDirectory() |> ignore
        let! json = WingenImageRuntime.ProvisionJsonAsync((nonNull args["feature"]).GetValue<string>(), token)
        return result json :> JsonNode
    }
    member _.AnalyzeAsync(args: JsonObject, token: CancellationToken) = task {
        let dataDirectory = writeDirectory()
        let request = request()
        request.GridCellSize <- ProtocolJson.TryValue<int> args["gridCellSize"] |> Option.defaultValue 8
        request.EnableLocalReview <- providerEnabled args "review" request.EnableLocalReview
        request.EnableOmniParser <- providerEnabled args "omniParser" request.EnableOmniParser
        let fileName = ProtocolJson.TryValue<string> args["fileName"]
        match fileName with
        | Some name when args.ContainsKey("path") || name = "." || name = ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Seq.exists Char.IsControl name || name.EndsWith('.') || name.EndsWith(' ') ->
            raise (ProtocolException(-32602, "fileName must be a display basename without path characters, and is only valid with imageBase64."))
        | _ -> ()
        let mutable inputPath = ""
        let mutable upload: byte array option = None
        if args.ContainsKey("path") then
            inputPath <- readPath ((nonNull args["path"]).GetValue<string>())
            if FileInfo(inputPath).Length > int64 maxFileBytes then raise (ProtocolException(-32602, "Input image exceeds 32 MiB."))
        else
            let encoded = (nonNull args["imageBase64"]).GetValue<string>()
            if encoded.Length > maxBase64Characters then raise (ProtocolException(-32602, "imageBase64 exceeds the 512 KiB decoded upload limit."))
            let bytes =
                try Convert.FromBase64String encoded
                with :? FormatException -> raise (ProtocolException(-32602, "imageBase64 must be canonical base64, without a data URI or whitespace."))
            if bytes.Length = 0 || bytes.Length > maxUploadBytes || Convert.ToBase64String(bytes) <> encoded then
                raise (ProtocolException(-32602, "imageBase64 must be canonical base64, without whitespace, and contain 1..524288 decoded bytes."))
            upload <- Some bytes
        token.ThrowIfCancellationRequested()
        let imageRoot = createDirectory dataDirectory "WingenImage"
        let jobId = Guid.NewGuid().ToString("N")
        let jobDirectory = createDirectory imageRoot jobId
        match upload with
        | Some bytes ->
            inputPath <- Path.Combine(createDirectory jobDirectory "source", "input.png")
            use file = new FileStream(inputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)
            do! file.WriteAsync(ReadOnlyMemory bytes, token)
        | None -> ()
        request.InputPath <- inputPath
        request.OutputDirectory <- createDirectory jobDirectory "result"
        let! json = WingenImageRuntime.AnalyzeJsonAsync(request, token)
        let value = result json
        value["job"] <- ProtocolJson.Node
            {| id = jobId; sourceKind = (if upload.IsSome then "upload" else "allowed-path")
               inputPath = inputPath; fileName = (fileName |> Option.toObj); outputDirectory = request.OutputDirectory |}
        return value :> JsonNode
    }
