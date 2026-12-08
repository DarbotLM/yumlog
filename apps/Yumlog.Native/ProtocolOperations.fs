namespace Yumlog.Native

open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
open Paperboy.Desktop.Cards
open Paperboy.Desktop.Services

type private ProtocolOperation =
    { Name: string; Description: string; Schema: JsonObject
      Execute: JsonObject * CancellationToken -> Task<JsonNode> }

type internal OperationRegistry(configuration: IConfiguration, resourceCatalog: obj, promptCatalog: obj,
                                readResource: Func<string, obj>, getPrompt: Func<string, JsonObject, string>) as this =
    let operations = Dictionary<string, ProtocolOperation>(StringComparer.Ordinal)
    let resources = ProtocolJson.Node resourceCatalog
    let prompts = ProtocolJson.Node promptCatalog
    let schema (fields: (string * string) list) =
        let properties = JsonObject()
        for name, kind in fields do properties[name] <- ProtocolJson.Node {| ``type`` = kind |}
        ProtocolJson.ObjectOf
            [ "type", ProtocolJson.Node "object"
              "additionalProperties", ProtocolJson.Node false
              "required", ProtocolJson.Node (fields |> List.map fst)
              "properties", properties ]
    let add name description inputSchema execute =
        if not (operations.TryAdd(name, { Name = name; Description = description; Schema = inputSchema; Execute = execute })) then
            invalidOp $"Duplicate operation: {name}"
    let images = ProtocolImages(configuration, this.ReadPath, this.WriteDirectory)
    do
        add "yumlog.service.status" "Read local service protocol status." (schema []) (fun _ ->
            Task.FromResult(ProtocolJson.Node {| status = "ready"; service = "yumlog_apim"; processId = Environment.ProcessId; utc = DateTimeOffset.UtcNow |}))
        add "yumlog.file.hash" "Compute SHA-256 for a file inside operator-configured allowed roots." (schema ["path", "string"]) this.HashAsync
        add "yumlog.art.frame.read" "Read a JSON ART frame checkpoint inside allowed roots." (schema ["path", "string"]) this.ReadFrameAsync
        add "yumlog.mdkg.write" "Persist a JSON MDKG layer sample under the configured data directory (writes must be enabled)." (schema ["layer", "integer"; "sample", "object"]) this.WriteLayerAsync
        add "livetile.widget.render" "Render an Adaptive Card from title and text; no model execution." (schema ["title", "string"; "text", "string"]) (fun (args, _) ->
            Task.FromResult(ProtocolJson.Node
                {| ``type`` = "AdaptiveCard"; version = "1.5"
                   body = [| {| ``type`` = "TextBlock"; text = ProtocolJson.Text(args, "title"); wrap = true |}
                             {| ``type`` = "TextBlock"; text = ProtocolJson.Text(args, "text"); wrap = true |} |] |}))
        add "widgetstudio.project.validate" "Validate the Widget Studio project's declared tool and route bindings." (schema ["project", "object"]) (fun (args, _) ->
            Task.FromResult(this.ValidateProject((nonNull args["project"]).AsObject())))
        add "paperboy.bundle.pack" "Pack allowlisted files using Paperboy; writes must be enabled. Output is confined to the data directory."
            (ProtocolJson.Parse """{"type":"object","additionalProperties":false,"required":["sourcePaths"],"properties":{"sourcePaths":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"string"}}}}""") this.PackAsync
        add "paperboy.cards.list" "Read the installed Paperboy Agent Card catalog." (schema []) (fun _ -> Task.FromResult(JsonNode.Parse(AgentCardCatalog.Default.ToJson()) |> nonNull))
        add "paperboy.cards.schema" "Read the installed Paperboy Agent Card schema." (schema []) (fun _ -> Task.FromResult(JsonNode.Parse(AgentCardCatalog.Default.SchemaJson) |> nonNull))
        add "yumlog.ocr.analyze" "Run shared native-first image OCR on an allowlisted path, with explicit CPU fallback and provider diagnostics. Requires enabled local artifact writes; no OmniParser or model review is requested."
            (schema ["path", "string"]) (fun (args, token) ->
                images.AnalyzeAsync(ProtocolJson.ObjectOf ["path", ProtocolJson.Clone args["path"]; "review", ProtocolJson.Node false; "omniParser", ProtocolJson.Node false], token))
        add "paperboy.foundry.analyze" "Foundry inference is intentionally not exposed by this service (no outbound model calls)." (schema ["path", "string"]) (fun _ ->
            raise (ProtocolException(-32004, "Foundry inference is not enabled. Use the separately configured Paperboy host.", 503)))
        add "wingen.image.status" "Read Windows and operator-configured loopback image provider readiness. Does not provision, download, or run inference." (schema []) images.StatusAsync
        add "wingen.image.provision" "Explicit Windows OCR/description model provisioning; requires WingenImage:EnableProvisioning and enabled, configured local writes. Invocation is not proof of readiness; inspect result.status and providers."
            (ProtocolImages.ProvisionSchema()) images.ProvisionAsync
        let imageDescription = "Run the local Wingen.Image SDK with exactly one allowlisted path (up to 32 MiB) or base64 image (up to 512 KiB decoded). Requires enabled, configured local writes. Providers/endpoints/models are operator-controlled; no automatic provisioning. executed means invoked, not fully complete: inspect result.status, providers, limitations and native diagnostics. Source and full result artifacts are retained in the job directory."
        add "wingen.image.analyze" imageDescription (ProtocolImages.AnalysisSchema()) images.AnalyzeAsync
        add "wingen.image.describe" ("Describe using the same full analysis and provider-status contract as wingen.image.analyze. " + imageDescription) (ProtocolImages.AnalysisSchema()) images.AnalyzeAsync
        add "apim.route.invoke" "Dispatch a registered local route; URLs and recursive dispatch are forbidden."
            (ProtocolJson.Parse """{"type":"object","additionalProperties":false,"required":["route"],"properties":{"route":{"type":"string"},"arguments":{"type":"object"}}}""")
            (fun (args, token) -> this.InvokeRouteAsync(ProtocolJson.Text(args, "route"), ProtocolJson.Object(args, "arguments"), token))

    member _.Tools() = operations.Values |> Seq.map (fun op -> {| name = op.Name; description = op.Description; inputSchema = op.Schema |}) |> Seq.toArray |> ProtocolJson.Node
    static member ExecutionStatus(result: JsonNode) =
        match result with
        | :? JsonObject as value ->
            match ProtocolJson.TryValue<string> value["schema"], ProtocolJson.TryValue<string> value["status"] with
            | Some schema, Some state when schema.StartsWith("urn:wingen.image:", StringComparison.Ordinal) -> state
            | _ -> "completed"
        | _ -> "completed"
    member _.Routes() =
        operations.Keys |> Seq.filter ((<>) "apim.route.invoke")
        |> Seq.map (fun name -> {| route = "/api/operations/" + name; method = "POST"; acpTool = name; authRequired = true; execution = "local" |})
        |> Seq.toArray |> ProtocolJson.Node
    member _.Resources() = resources.DeepClone()
    member _.Prompts() =
        prompts.AsArray() |> Seq.map (fun item ->
            let prompt = nonNull item
            let arguments = (nonNull prompt["arguments"]).AsArray() |> Seq.map (fun arg ->
                ProtocolJson.ObjectOf ["name", ProtocolJson.Clone arg; "required", ProtocolJson.Node true] :> JsonNode)
            ProtocolJson.ObjectOf ["name", ProtocolJson.Clone prompt["name"]; "description", ProtocolJson.Clone prompt["description"]
                                   "arguments", ProtocolJson.ArrayOf arguments] :> JsonNode)
        |> ProtocolJson.ArrayOf :> JsonNode
    member _.ReadResource(uri: string) =
        if not (resources.AsArray() |> Seq.exists (fun resource -> (nonNull (nonNull resource).["uri"]).GetValue<string>() = uri)) then
            raise (ProtocolException(-32002, $"Unknown resource: {uri}", 404))
        match uri with
        | "acp://tools" -> ProtocolJson.ObjectOf ["tools", this.Tools()] :> JsonNode
        | "acp://apim/routes" -> ProtocolJson.ObjectOf ["routes", this.Routes()] :> JsonNode
        | _ -> ProtocolJson.Node(readResource.Invoke uri)
    member _.GetPrompt(name: string, arguments: JsonObject) =
        let prompt = prompts.AsArray() |> Seq.tryFind (fun prompt -> (nonNull (nonNull prompt).["name"]).GetValue<string>() = name)
                     |> Option.map nonNull |> Option.defaultWith (fun () -> raise (ProtocolException(-32602, $"Unknown prompt: {name}", 404)))
        for arg in (nonNull prompt["arguments"]).AsArray() do ProtocolJson.Text(arguments, (nonNull arg).GetValue<string>()) |> ignore
        ProtocolJson.Node {| description = (nonNull prompt["description"]).GetValue<string>()
                             messages = [| {| role = "user"; content = {| ``type`` = "text"; text = getPrompt.Invoke(name, arguments) |} |} |] |}
    member _.InvokeAsync(name: string, arguments: JsonObject, token: CancellationToken) = task {
        let operation =
            match operations.TryGetValue name with
            | true, operation -> operation
            | _ -> raise (ProtocolException(-32601, $"Unknown tool: {name}", 404))
        OperationRegistry.ValidateArguments(operation.Schema, arguments)
        try return! operation.Execute(arguments, token)
        with
        | :? IOException as ex -> return raise (ProtocolException(-32000, $"Local operation '{name}' failed: {ex.Message}", 500))
        | :? UnauthorizedAccessException as ex -> return raise (ProtocolException(-32000, $"Local operation '{name}' failed: {ex.Message}", 500))
        | :? JsonException as ex -> return raise (ProtocolException(-32000, $"Local operation '{name}' failed: {ex.Message}", 500))
        | :? InvalidOperationException as ex -> return raise (ProtocolException(-32000, $"Local operation '{name}' failed: {ex.Message}", 500))
    }
    member _.InvokeRouteAsync(route: string, arguments: JsonObject, token: CancellationToken) =
        match route with
        | "/acp/resources/read" -> Task.FromResult(this.ReadResource(ProtocolJson.Text(arguments, "uri")))
        | "/acp/prompts/get" -> Task.FromResult(this.GetPrompt(ProtocolJson.Text(arguments, "name"), ProtocolJson.Object(arguments, "arguments")))
        | "/acp/tools/call" ->
            let name = ProtocolJson.Text(arguments, "name")
            if name = "apim.route.invoke" then raise (ProtocolException(-32602, "Recursive route dispatch is not allowed."))
            this.InvokeAsync(name, ProtocolJson.Object(arguments, "arguments"), token)
        | _ ->
            let prefix = "/api/operations/"
            if not (route.StartsWith(prefix, StringComparison.Ordinal)) || route[prefix.Length..] = "apim.route.invoke" then
                raise (ProtocolException(-32602, $"Unknown or recursive route: {route}", 404))
            this.InvokeAsync(route[prefix.Length..], arguments, token)
    static member private ValidateArguments(schema: JsonObject, args: JsonObject) =
        for key in (nonNull schema["required"]).AsArray() do
            if not (args.ContainsKey((nonNull key).GetValue<string>())) then raise (ProtocolException(-32602, $"Missing argument: {key}"))
        for item in args do
            let property =
                match (nonNull schema["properties"])[item.Key] with
                | :? JsonObject as value -> value
                | _ -> raise (ProtocolException(-32602, $"Unknown argument: {item.Key}"))
            let valid =
                match (nonNull property["type"]).GetValue<string>() with
                | "string" -> ProtocolJson.TryValue<string> item.Value |> Option.exists (String.IsNullOrWhiteSpace >> not)
                | "integer" -> (ProtocolJson.TryValue<int> item.Value).IsSome
                | "boolean" -> (ProtocolJson.TryValue<bool> item.Value).IsSome
                | "object" -> item.Value :? JsonObject
                | "array" ->
                    match item.Value with
                    | :? JsonArray as array -> array.Count > 0 && array.Count <= 100 && (array |> Seq.forall (fun v -> ProtocolJson.TryValue<string> v |> Option.exists (String.IsNullOrWhiteSpace >> not)))
                    | _ -> false
                | _ -> false
            if not valid then raise (ProtocolException(-32602, $"Invalid argument type or value: {item.Key}"))
            match property["enum"] with
            | :? JsonArray as values when not (values |> Seq.exists (fun v -> JsonNode.DeepEquals(v, item.Value))) ->
                raise (ProtocolException(-32602, $"Unsupported argument value: {item.Key}"))
            | _ -> ()
            match ProtocolJson.TryValue<int> item.Value with
            | Some number when (ProtocolJson.TryValue<int> property["minimum"] |> Option.exists (fun minimum -> number < minimum))
                               || (ProtocolJson.TryValue<int> property["maximum"] |> Option.exists (fun maximum -> number > maximum)) ->
                raise (ProtocolException(-32602, $"Argument is outside its supported range: {item.Key}"))
            | _ -> ()
            match ProtocolJson.TryValue<string> item.Value, ProtocolJson.TryValue<int> property["maxLength"] with
            | Some text, Some length when text.Length > length -> raise (ProtocolException(-32602, $"Argument exceeds its maximum length: {item.Key}"))
            | _ -> ()
        match schema["oneOf"] with
        | :? JsonArray as alternatives ->
            let matches = alternatives |> Seq.filter (fun alternative -> (nonNull (nonNull alternative).["required"]).AsArray() |> Seq.forall (fun key -> args.ContainsKey((nonNull key).GetValue<string>()))) |> Seq.length
            if matches <> 1 then raise (ProtocolException(-32602, "Supply exactly one of path or imageBase64."))
        | _ -> ()
    member private _.ReadPath(path: string) =
        let roots = configuration.GetSection("Protocols:AllowedRoots").Get<string array>() |> Option.ofObj |> Option.defaultValue [||]
        ProtocolPaths.AllowedPath(path, roots, false)
    member private _.WriteDirectory() =
        if not (configuration.GetValue("Protocols:EnableWrites", false)) then raise (ProtocolException(-32003, "Local writes are disabled by the operator.", 403))
        let path = configuration["Protocols:DataDirectory"]
        if String.IsNullOrWhiteSpace path then raise (ProtocolException(-32004, "Protocols:DataDirectory must be configured before enabling writes.", 503))
        let path = nonNull path
        ProtocolPaths.AllowedPath(path, [path], true)
    member private _.HashAsync(args: JsonObject, token: CancellationToken) = task {
        let path = this.ReadPath(ProtocolJson.Text(args, "path"))
        use stream = File.OpenRead path
        let! hash = SHA256.HashDataAsync(stream, token)
        return ProtocolJson.Node {| path = path; algorithm = "SHA256"; hash = Convert.ToHexStringLower hash; bytes = stream.Length |}
    }
    member private _.ReadFrameAsync(args: JsonObject, token: CancellationToken) = task {
        let path = this.ReadPath(ProtocolJson.Text(args, "path"))
        if FileInfo(path).Length > int64 ProtocolJson.MaxBytes then raise (ProtocolException(-32602, "Frame exceeds 1 MiB."))
        let! text = File.ReadAllTextAsync(path, token)
        return ProtocolJson.Parse text :> JsonNode
    }
    member private _.WriteLayerAsync(args: JsonObject, token: CancellationToken) = task {
        let layer = (nonNull args["layer"]).GetValue<int>()
        if layer < 1 || layer > 10 then raise (ProtocolException(-32602, "MDKG layer must be in the range 1..10."))
        let path = Path.Combine(this.WriteDirectory(), $"mdkg-{Guid.NewGuid():N}.json")
        let sample = ProtocolJson.Node {| schema = "urn:yumlog:mdkg:sample:v1"; layer = layer; createdUtc = DateTimeOffset.UtcNow; sample = args["sample"] |}
        use file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
        do! JsonSerializer.SerializeAsync(file, sample, cancellationToken = token)
        return ProtocolJson.Node {| path = path; layer = layer; written = true |}
    }
    member private _.ValidateProject(project: JsonObject) =
        let errors = ResizeArray<string>()
        if ProtocolJson.TryValue<string> project["name"] |> Option.forall String.IsNullOrWhiteSpace then errors.Add("name is required.")
        match project["bindings"] with
        | :? JsonArray as bindings ->
            for binding in bindings do
                match binding with
                | :? JsonObject as value when ProtocolJson.TryValue<string> value["tool"] |> Option.exists operations.ContainsKey -> ()
                | _ -> errors.Add("Each binding must identify a registered tool.")
        | _ -> errors.Add("bindings must be an array.")
        ProtocolJson.Node {| valid = errors.Count = 0; validation = "local-tool-bindings-v1"; errors = errors.ToArray() |}
    member private _.PackAsync(args: JsonObject, token: CancellationToken) = task {
        let output = Path.Combine(this.WriteDirectory(), $"paperboy-{Guid.NewGuid():N}.paperboy.zip")
        let paths = (nonNull args["sourcePaths"]).AsArray() |> Seq.map (fun v -> this.ReadPath((nonNull v).GetValue<string>())) |> Seq.toArray
        let! result = PaperboyBundleService().CreateBundleAsync(paths, output, CompressionLevel.Optimal, includeHidden = false,
                                                               overwrite = false, tossDestination = null, cancellationToken = token)
        return ProtocolJson.Node result
    }
