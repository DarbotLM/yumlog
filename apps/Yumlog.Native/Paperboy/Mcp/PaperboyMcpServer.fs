namespace Paperboy.Desktop.Mcp

open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Net.Http
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Paperboy.Desktop.Capabilities
open Paperboy.Desktop.Cards
open Paperboy.Desktop.Services

#nowarn "3391" // JsonNode's documented string-to-node conversion keeps MCP payloads concise.

type private PaperboyMessageFraming =
    | Auto
    | ContentLength
    | Ndjson

type private PaperboyStdioMessage =
    { Message: JsonObject
      Framing: PaperboyMessageFraming }

type private AcpCapabilityResource =
    { Uri: string
      Name: string
      MimeType: string
      Id: string
      SchemaUri: string
      Codec: string
      Description: string }

[<AbstractClass; Sealed>]
type PaperboyMcpServer private () =
    static let maxContentLength = 10 * 1024 * 1024
    static let foundryHealthTimeout = TimeSpan.FromSeconds(5.0)

    static let supportedMcpMethods =
        [| "initialize"
           "ping"
           "notifications/initialized"
           "notifications/cancelled"
           "notifications/progress"
           "tools/list"
           "tools/call"
           "resources/list"
           "resources/read"
           "prompts/list"
           "prompts/get" |]

    static let acpCapabilityResources =
        [| { Uri = "paperboy://acp/capabilities"
             Name = "Paperboy ACP Capability Status"
             MimeType = "application/json"
             Id = "paperboy-acp-capabilities"
             SchemaUri = "urn:yumlog:paperboy:acp-capabilities:v1"
             Codec =
                 "application/vnd.yumlog.paperboy.acp-capabilities+json;version=1"
             Description =
                 "Paperboy MCP ACP forwarding capability manifest. Forwarding is stubbed until the APIM bridge contract is connected." }
           { Uri = "paperboy://acp/context"
             Name = "Yumlog ACP Context Contract"
             MimeType = "application/json"
             Id = "acp-context"
             SchemaUri = "urn:yumlog:mdkg:layer:acp-context:v1"
             Codec = "application/vnd.yumlog.mdkg.acp-context+json;version=1"
             Description =
                 "Adaptive Context Protocol envelopes for agents, apps, runtime schemas, and contextual payloads." }
           { Uri = "paperboy://apim/trace"
             Name = "Yumlog APIM Trace Contract"
             MimeType = "application/json"
             Id = "apim-trace"
             SchemaUri = "urn:yumlog:mdkg:layer:apim-trace:v1"
             Codec = "application/vnd.yumlog.mdkg.apim-trace+json;version=1"
             Description =
                 "Azure API Management operation, policy, route, and backend trace metadata aligned to semantic graph nodes." }
           { Uri = "paperboy://acp/forwarding"
             Name = "Paperboy ACP Forwarding Hook"
             MimeType = "application/json"
             Id = "paperboy-acp-forwarding-hook"
             SchemaUri = "urn:yumlog:paperboy:acp-forwarding-hook:v1"
             Codec =
                 "application/vnd.yumlog.paperboy.acp-forwarding-hook+json;version=1"
             Description =
                 "Disabled Paperboy MCP to APIM ACP forwarding hook prepared for APIM service connection." } |]

    static let jsonOptions =
        let options = JsonSerializerOptions()
        options.PropertyNamingPolicy <- JsonNamingPolicy.CamelCase
        options.WriteIndented <- false
        options

    static let healthClient =
        let client = new HttpClient()
        client.Timeout <- foundryHealthTimeout
        client

    static let capabilities = PaperboyCapabilityRegistry.Shared
    static let capabilityInvoker = PaperboyCapabilityInvoker()

    static let protocolVersions =
        [| "2025-06-18"; "2025-03-26"; "2024-11-05" |]

    static member internal HttpToolNames =
        PaperboyMcpToolCatalog.ReadOnlyHttpToolNames
        |> Seq.sortBy id
        |> Seq.toArray

    static member ProtocolVersions : IReadOnlyList<string> =
        protocolVersions :> IReadOnlyList<string>

    static member SupportsProtocolVersion(version: string | null) =
        match version with
        | null -> false
        | value -> protocolVersions |> Array.contains value

    static member BuiltInToolDescriptors() =
        PaperboyMcpToolCatalog.BuiltInToolDescriptors()

    static member ResourceUris() : IReadOnlyList<string> =
        [| yield "paperboy://cards"
           yield "paperboy://cards/schema"
           yield "paperboy://cards/video-schema"
           yield "paperboy://capabilities"
           yield "paperboy://extensions"
           yield "paperboy://extensions/schema"
           yield! acpCapabilityResources |> Array.map _.Uri |]
        :> IReadOnlyList<string>

    static member PromptNames() : IReadOnlyList<string> =
        [| "paperboy.bundle.analyze"
           "paperboy.foundry.strategy"
           "paperboy.livetile.plan" |]
        :> IReadOnlyList<string>

    static member RunAsync(input, output, args) =
        PaperboyMcpServer.RunAsync(
            input,
            output,
            args,
            CancellationToken.None
        )

    static member RunAsync(
        input: Stream,
        output: Stream,
        args: string array,
        cancellationToken: CancellationToken
    ) : Task =
        task {
            use writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen = true)
            writer.AutoFlush <- true
            writer.NewLine <- "\n"
            let bundleService = PaperboyBundleService()
            let foundry = FoundryLocalPipelineService()
            let modelManager = PaperboyModelManagerService()
            let cards = AgentCardCatalog.Default
            PaperboyMcpServer.Log("Paperboy MCP server started.")

            let initialFraming =
                if
                    args
                    |> Array.exists (fun arg ->
                        arg.Equals("--ndjson", StringComparison.OrdinalIgnoreCase))
                then
                    Ndjson
                elif
                    args
                    |> Array.exists (fun arg ->
                        arg.Equals("--content-length", StringComparison.OrdinalIgnoreCase))
                then
                    ContentLength
                else
                    Auto

            let mutable framing = initialFraming
            let mutable running = true

            while running && not cancellationToken.IsCancellationRequested do
                let! message =
                    PaperboyMcpServer.ReadMessageAsync(input, cancellationToken)

                match message with
                | None -> running <- false
                | Some message ->
                    if framing = Auto then
                        framing <- message.Framing

                    let! response =
                        PaperboyMcpServer.HandleRequestAsync(
                            message.Message,
                            bundleService,
                            foundry,
                            modelManager,
                            cards,
                            cancellationToken,
                            false
                        )

                    match response with
                    | Some response ->
                        do!
                            PaperboyMcpServer.WriteMessageAsync(
                                writer,
                                response,
                                framing,
                                cancellationToken
                            )
                    | None -> ()
        }

    static member HandleJsonRpcAsync(request: JsonObject) =
        PaperboyMcpServer.HandleJsonRpcAsync(
            request,
            CancellationToken.None,
            true
        )

    static member HandleJsonRpcAsync(
        request: JsonObject,
        cancellationToken: CancellationToken
    ) =
        PaperboyMcpServer.HandleJsonRpcAsync(request, cancellationToken, true)

    static member HandleJsonRpcAsync(
        request: JsonObject,
        cancellationToken: CancellationToken,
        readOnlyHttp: bool
    ) : Task<JsonObject option> =
        PaperboyMcpServer.HandleRequestAsync(
            request,
            PaperboyBundleService(),
            FoundryLocalPipelineService(),
            PaperboyModelManagerService(),
            AgentCardCatalog.Default,
            cancellationToken,
            readOnlyHttp
        )

    static member private ObjectOrNull(node: JsonNode | null) : JsonObject | null =
        match node with
        | :? JsonObject as value -> value
        | _ -> null

    static member private CloneId(id: JsonNode | null) : JsonNode | null =
        match id with
        | null -> null
        | value -> value.DeepClone()

    static member internal Error(id: JsonNode | null, code: int, message: string) =
        let error = JsonObject()
        error.["code"] <- code
        error.["message"] <- message
        let response = JsonObject()
        response.["jsonrpc"] <- "2.0"
        response.["id"] <- PaperboyMcpServer.CloneId(id)
        response.["error"] <- error
        response

    static member private HandleRequestAsync(
        request: JsonObject,
        bundleService: PaperboyBundleService,
        foundry: FoundryLocalPipelineService,
        modelManager: PaperboyModelManagerService,
        cards: AgentCardCatalog,
        cancellationToken: CancellationToken,
        readOnlyHttp: bool
    ) : Task<JsonObject option> =
        task {
            let id: JsonNode | null =
                match request.["id"] with
                | null -> null
                | value -> value.DeepClone()

            let method =
                match request.["method"] with
                | null -> ""
                | value -> value.GetValue<string>()

            PaperboyMcpServer.Log($"Handling method {method}.")

            try
                match method with
                | "ping" ->
                    return
                        if isNull id then
                            None
                        else
                            Some(PaperboyMcpServer.Response(id, JsonObject()))
                | "initialize" ->
                    let serverInfo = JsonObject()
                    serverInfo.["name"] <- "paperboy"
                    serverInfo.["version"] <- PaperboyMcpServer.ServerVersion()
                    let tools = JsonObject()
                    tools.["listChanged"] <- false
                    let resources = JsonObject()
                    resources.["subscribe"] <- false
                    resources.["listChanged"] <- false
                    let prompts = JsonObject()
                    prompts.["listChanged"] <- false
                    let experimental = JsonObject()
                    experimental.["paperboy"] <- PaperboyMcpServer.AcpCapabilityMetadata()
                    let serverCapabilities = JsonObject()
                    serverCapabilities.["tools"] <- tools
                    serverCapabilities.["resources"] <- resources
                    serverCapabilities.["prompts"] <- prompts
                    serverCapabilities.["experimental"] <- experimental
                    let result = JsonObject()
                    result.["protocolVersion"] <- PaperboyMcpServer.NegotiatedProtocolVersion(request)
                    result.["serverInfo"] <- serverInfo
                    result.["capabilities"] <- serverCapabilities
                    return Some(PaperboyMcpServer.Response(id, result))
                | "notifications/initialized"
                | "notifications/cancelled"
                | "notifications/progress" -> return None
                | "tools/list" ->
                    let result = JsonObject()
                    result.["tools"] <- PaperboyMcpToolCatalog.ToolList(readOnlyHttp)
                    return Some(PaperboyMcpServer.Response(id, result))
                | "resources/list" ->
                    let result = JsonObject()
                    result.["resources"] <- PaperboyMcpServer.ResourceList()
                    return Some(PaperboyMcpServer.Response(id, result))
                | "resources/read" ->
                    return
                        Some(
                            PaperboyMcpServer.HandleResourceRead(
                                id,
                                PaperboyMcpServer.ObjectOrNull(request.["params"]),
                                cards
                            )
                        )
                | "prompts/list" ->
                    let result = JsonObject()
                    result.["prompts"] <- PaperboyMcpServer.PromptList()
                    return Some(PaperboyMcpServer.Response(id, result))
                | "prompts/get" ->
                    return
                        Some(
                            PaperboyMcpServer.HandlePromptGet(
                                id,
                                PaperboyMcpServer.ObjectOrNull(request.["params"])
                            )
                        )
                | "tools/call" ->
                    let! response =
                        PaperboyMcpServer.HandleMcpToolCallAsync(
                            id,
                            PaperboyMcpServer.ObjectOrNull(request.["params"]),
                            bundleService,
                            foundry,
                            modelManager,
                            cards,
                            cancellationToken,
                            readOnlyHttp
                        )

                    return Some response
                | _ ->
                    return
                        if isNull id then
                            None
                        else
                            Some(PaperboyMcpServer.Error(id, -32601, $"Unsupported method: {method}"))
            with
            | :? ArgumentException as ex ->
                return Some(PaperboyMcpServer.Error(id, -32602, ex.Message))
            | :? InvalidOperationException as ex ->
                return Some(PaperboyMcpServer.Error(id, -32603, ex.Message))
            | ex ->
                PaperboyMcpServer.Log($"Unhandled MCP error: {ex}")
                return Some(PaperboyMcpServer.Error(id, -32000, ex.Message))
        }

    static member private HandleMcpToolCallAsync(
        id: JsonNode | null,
        parameters: JsonObject | null,
        bundleService: PaperboyBundleService,
        foundry: FoundryLocalPipelineService,
        modelManager: PaperboyModelManagerService,
        cards: AgentCardCatalog,
        cancellationToken: CancellationToken,
        readOnlyHttp: bool
    ) : Task<JsonObject> =
        task {
            try
                return!
                    PaperboyMcpServer.HandleToolCallAsync(
                        id,
                        parameters,
                        bundleService,
                        foundry,
                        modelManager,
                        cards,
                        cancellationToken,
                        readOnlyHttp
                    )
            with
            | :? ArgumentException as ex -> return! Task.FromException<JsonObject>(ex)
            | ex ->
                return PaperboyMcpServer.ToolErrorResponse(id, ex.Message)
        }

    static member private HandleToolCallAsync(
        id: JsonNode | null,
        parameters: JsonObject | null,
        bundleService: PaperboyBundleService,
        foundry: FoundryLocalPipelineService,
        modelManager: PaperboyModelManagerService,
        cards: AgentCardCatalog,
        cancellationToken: CancellationToken,
        readOnlyHttp: bool
    ) : Task<JsonObject> =
        task {
            let name =
                match parameters with
                | null -> ""
                | value ->
                    match value.["name"] with
                    | null -> ""
                    | node -> node.GetValue<string>()

            let args =
                match parameters with
                | null -> JsonObject()
                | value ->
                    match PaperboyMcpServer.ObjectOrNull(value.["arguments"]) with
                    | null -> JsonObject()
                    | arguments -> arguments

            if readOnlyHttp && not (PaperboyMcpToolCatalog.ReadOnlyHttpToolNames.Contains(name)) then
                invalidArg
                    "name"
                    $"Tool '{name}' is not exposed through the read-only HTTP transport."

            if
                readOnlyHttp
                && name = "paperboy.foundryLocal.analyze"
            then
                args.Remove("outputDirectory") |> ignore
                PaperboyMcpServer.ValidateReadOnlyTagArguments(args)

            match name with
            | "paperboy.bundle.pack" ->
                let! text =
                    PaperboyMcpServer.PackAsync(args, bundleService, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.bundle.inspect" ->
                let! text =
                    PaperboyMcpServer.InspectAsync(args, bundleService, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.bundle.verify" ->
                let! text =
                    PaperboyMcpServer.VerifyAsync(args, bundleService, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.bundle.unpack" ->
                let! text =
                    PaperboyMcpServer.UnpackAsync(args, bundleService, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.bundle.toss" ->
                let! text =
                    PaperboyMcpServer.TossAsync(args, bundleService, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.foundryLocal.analyze" ->
                let! text =
                    PaperboyMcpServer.AnalyzeFoundryAsync(args, foundry, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.foundryLocal.modelCards" ->
                return PaperboyMcpServer.ContentResponse(id, cards.FoundryModelCardsJson())
            | "paperboy.pmm.info" ->
                let! text =
                    PaperboyMcpServer.PmmInfoAsync(args, modelManager, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.pmm.download" ->
                let! text =
                    PaperboyMcpServer.PmmDownloadAsync(args, modelManager, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.pmm.load" ->
                let! text =
                    PaperboyMcpServer.PmmLoadAsync(args, modelManager, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.pmm.cacheList" ->
                let! text =
                    PaperboyMcpServer.PmmCacheListAsync(args, modelManager, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.pmm.run" ->
                let! text =
                    PaperboyMcpServer.PmmRunAsync(args, modelManager, cancellationToken)

                return PaperboyMcpServer.ContentResponse(id, text)
            | "paperboy.cards.list" ->
                return
                    PaperboyMcpServer.ContentResponse(
                        id,
                        PaperboyMcpServer.CardsJson(args, cards)
                    )
            | "paperboy.cards.schema" ->
                return PaperboyMcpServer.ContentResponse(id, cards.SchemaJson)
            | "paperboy.cards.videoSchema" ->
                return PaperboyMcpServer.ContentResponse(id, cards.VideoSchemaJson)
            | "paperboy.capabilities.list" ->
                return
                    PaperboyMcpServer.ContentResponse(
                        id,
                        PaperboyMcpServer.CapabilityListJson(args)
                    )
            | "paperboy.extensions.list" ->
                return
                    PaperboyMcpServer.ContentResponse(
                        id,
                        PaperboyMcpServer.ExtensionListJson(args)
                    )
            | "paperboy.extensions.describe" ->
                return
                    PaperboyMcpServer.ContentResponse(
                        id,
                        PaperboyMcpServer.ExtensionDescribeJson(args)
                    )
            | "paperboy.extensions.invoke" ->
                let! text = PaperboyMcpServer.ExtensionInvokeAsync(args, cancellationToken)
                return PaperboyMcpServer.ContentResponse(id, text)
            | _ ->
                return PaperboyMcpServer.Error(id, -32602, $"Unknown tool: {name}")
        }

    static member private CardsJson(args, cards: AgentCardCatalog) =
        let includeExtensions =
            args.["includeExtensions"]
            |> Option.ofObj
            |> Option.map _.GetValue<bool>()
            |> Option.defaultValue false

        if not includeExtensions then
            cards.ToJson()
        else
            cards.WithAdditionalCards(capabilities.Index.ExtensionCards).ToJson()

    static member private CapabilityListJson(args: JsonObject) =
        if
            args.["refresh"]
            |> Option.ofObj
            |> Option.map _.GetValue<bool>()
            |> Option.defaultValue false
        then
            capabilities.Refresh() |> ignore

        let current = capabilities.Index
        let kind =
            args.["kind"]
            |> Option.ofObj
            |> Option.map _.GetValue<string>()
            |> Option.toObj

        let tag =
            args.["tag"]
            |> Option.ofObj
            |> Option.map _.GetValue<string>()
            |> Option.toObj

        let includeBuiltIn =
            args.["includeBuiltIn"]
            |> Option.ofObj
            |> Option.map _.GetValue<bool>()
            |> Option.defaultValue true

        let matches = capabilities.Query(kind, tag, includeBuiltIn)

        PaperboyCapabilityRegistry.Serialize(
            {| SchemaVersion = current.SchemaVersion
               Schema = current.Schema
               GeneratedAtUtc = current.GeneratedAtUtc
               Roots = current.Roots
               Policy = current.Policy
               Filter = {| Kind = kind; Tag = tag; IncludeBuiltIn = includeBuiltIn |}
               Count = matches.Count
               Capabilities = matches
               Diagnostics = current.Diagnostics |}
        )

    static member private ExtensionListJson(args: JsonObject) =
        if
            args.["refresh"]
            |> Option.ofObj
            |> Option.map _.GetValue<bool>()
            |> Option.defaultValue false
        then
            capabilities.Refresh() |> ignore

        capabilities.ExtensionsJson()

    static member private ExtensionDescribeJson(args: JsonObject) =
        let id = PaperboyMcpServer.Required(args, "id")

        let extension =
            capabilities.FindExtension(id)
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidArg "id" $"Unknown extension id: {id}")

        let capabilityEntries =
            capabilities.Index.Capabilities
            |> Array.filter (fun value ->
                String.Equals(
                    value.ExtensionId,
                    extension.Id,
                    StringComparison.OrdinalIgnoreCase
                ))

        let cardEntries =
            capabilities.Index.ExtensionCards
            |> Array.filter (fun value ->
                extension.CardIds
                |> Array.exists (fun cardId ->
                    String.Equals(cardId, value.Id, StringComparison.OrdinalIgnoreCase)))

        PaperboyCapabilityRegistry.Serialize(
            {| Extension = extension
               Capabilities = capabilityEntries
               Cards = cardEntries
               Policy = capabilities.Index.Policy |}
        )

    static member private ExtensionInvokeAsync(args: JsonObject, cancellationToken) =
        task {
            let capabilityId = PaperboyMcpServer.Required(args, "capabilityId")

            let entry =
                capabilities.FindCapability(capabilityId)
                |> Option.ofObj
                |> Option.defaultWith (fun () ->
                    invalidArg "capabilityId" $"Unknown capability id: {capabilityId}")

            if
                String.Equals(
                    entry.Transport,
                    PaperboyCapabilityTransports.BuiltIn,
                    StringComparison.OrdinalIgnoreCase
                )
            then
                invalidArg
                    "capabilityId"
                    $"Capability '{capabilityId}' is a built-in Paperboy tool. Call it directly with tools/call."

            let invocationArguments =
                match args.["arguments"] with
                | null -> JsonObject()
                | node ->
                    match node.DeepClone() with
                    | :? JsonObject as value -> value
                    | _ -> invalidArg "arguments" "arguments must be a JSON object."

            let timeout =
                args.["timeoutSeconds"]
                |> Option.ofObj
                |> Option.map _.GetValue<int>()
                |> Option.toNullable

            let! result =
                capabilityInvoker.InvokeAsync(
                    entry,
                    invocationArguments,
                    timeout,
                    cancellationToken
                )

            return PaperboyCapabilityRegistry.Serialize(result)
        }

    static member private PackAsync(args, service: PaperboyBundleService, token) =
        task {
            let sourcePaths =
                args.["sourcePaths"]
                |> Option.ofObj
                |> Option.map _.AsArray()
                |> Option.map (
                    Seq.choose (fun value ->
                        value
                        |> Option.ofObj
                        |> Option.map _.GetValue<string>())
                    >> Seq.map (fun path ->
                        PaperboyMcpServer.ValidatePath(path, "sourcePaths"))
                    >> Seq.filter (String.IsNullOrWhiteSpace >> not)
                    >> Seq.toArray
                )
                |> Option.defaultWith (fun () -> invalidArg "sourcePaths" "sourcePaths is required.")

            let outputPath =
                PaperboyMcpServer.ValidatePath(
                    PaperboyMcpServer.Required(args, "outputPath"),
                    "outputPath"
                )

            let compression =
                args.["compressionLevel"]
                |> Option.ofObj
                |> Option.map _.GetValue<string>()
                |> Option.defaultValue "Optimal"
                |> PaperboyMcpServer.ParseCompression

            let includeHidden =
                args.["includeHidden"]
                |> Option.ofObj
                |> Option.map _.GetValue<bool>()
                |> Option.defaultValue false

            let overwrite =
                args.["overwrite"]
                |> Option.ofObj
                |> Option.map _.GetValue<bool>()
                |> Option.defaultValue true

            let tossTo =
                args.["tossTo"]
                |> Option.ofObj
                |> Option.map _.GetValue<string>()
                |> Option.toObj

            let! result =
                service.CreateBundleAsync(
                    sourcePaths,
                    outputPath,
                    compression,
                    includeHidden,
                    overwrite,
                    tossTo,
                    Unchecked.defaultof<IProgress<BundleProgress>>,
                    token
                )

            return JsonSerializer.Serialize(result, jsonOptions)
        }

    static member private InspectAsync(args, service: PaperboyBundleService, token) =
        task {
            let bundlePath =
                PaperboyMcpServer.ValidatePath(
                    PaperboyMcpServer.Required(args, "bundlePath"),
                    "bundlePath"
                )

            let! manifest = service.ReadManifestAsync(bundlePath, token)
            return JsonSerializer.Serialize(manifest, jsonOptions)
        }

    static member private VerifyAsync(args, service: PaperboyBundleService, token) =
        task {
            let bundlePath =
                PaperboyMcpServer.ValidatePath(
                    PaperboyMcpServer.Required(args, "bundlePath"),
                    "bundlePath"
                )

            let! verification = service.VerifyBundleAsync(bundlePath, token)
            return JsonSerializer.Serialize(verification, jsonOptions)
        }

    static member private UnpackAsync(args, service: PaperboyBundleService, token) =
        task {
            let bundlePath =
                PaperboyMcpServer.ValidatePath(
                    PaperboyMcpServer.Required(args, "bundlePath"),
                    "bundlePath"
                )

            let destination =
                PaperboyMcpServer.ValidatePath(
                    PaperboyMcpServer.Required(args, "destination"),
                    "destination"
                )

            let overwrite =
                args.["overwrite"]
                |> Option.ofObj
                |> Option.map _.GetValue<bool>()
                |> Option.defaultValue true

            let! result = service.ExtractBundleAsync(bundlePath, destination, overwrite, token)
            return JsonSerializer.Serialize(result, jsonOptions)
        }

    static member private TossAsync(args, service: PaperboyBundleService, token) =
        task {
            let bundlePath =
                PaperboyMcpServer.ValidatePath(
                    PaperboyMcpServer.Required(args, "bundlePath"),
                    "bundlePath"
                )

            let destination =
                PaperboyMcpServer.ValidatePath(
                    PaperboyMcpServer.Required(args, "destination"),
                    "destination"
                )

            let overwrite =
                args.["overwrite"]
                |> Option.ofObj
                |> Option.map _.GetValue<bool>()
                |> Option.defaultValue true

            let! tossed = service.TossBundleAsync(bundlePath, destination, overwrite, token)
            return JsonSerializer.Serialize({| TossedTo = tossed |}, jsonOptions)
        }

    static member private AnalyzeFoundryAsync(
        args,
        foundry: FoundryLocalPipelineService,
        token
    ) =
        task {
            let sourcePaths =
                args.["sourcePaths"]
                |> Option.ofObj
                |> Option.map _.AsArray()
                |> Option.map (
                    Seq.choose (fun value ->
                        value
                        |> Option.ofObj
                        |> Option.map _.GetValue<string>())
                    >> Seq.map (fun path ->
                        PaperboyMcpServer.ValidatePath(path, "sourcePaths"))
                    >> Seq.filter (String.IsNullOrWhiteSpace >> not)
                    >> Seq.toArray
                )
                |> Option.defaultWith (fun () -> invalidArg "sourcePaths" "sourcePaths is required.")

            let endpointText =
                args.["endpoint"]
                |> Option.ofObj
                |> Option.map _.GetValue<string>()
                |> Option.defaultValue "http://127.0.0.1:52495/v1"

            let model = PaperboyMcpServer.Required(args, "model")

            let includeImages =
                args.["includeImageContent"]
                |> Option.ofObj
                |> Option.map _.GetValue<bool>()
                |> Option.defaultValue true

            let sampleVideoFrames =
                args.["sampleVideoFrames"]
                |> Option.ofObj
                |> Option.map _.GetValue<bool>()
                |> Option.defaultValue true

            let maxImageBytes =
                args.["maxImageBytes"]
                |> Option.ofObj
                |> Option.map _.GetValue<int>()
                |> Option.defaultValue 2_000_000

            let outputDirectory =
                args.["outputDirectory"]
                |> Option.ofObj
                |> Option.map (fun node ->
                    PaperboyMcpServer.ValidatePath(
                        node.GetValue<string>(),
                        "outputDirectory"
                    ))
                |> Option.toObj

            let endpoint = Uri(endpointText)
            do! PaperboyMcpServer.EnsureFoundryEndpointHealthyAsync(endpoint, token)

            let! result =
                foundry.AnalyzeAsync(
                    sourcePaths,
                    { Endpoint = endpoint
                      Model = model
                      IncludeImageContent = includeImages
                      SampleVideoFrames = sampleVideoFrames
                      MaxImageBytes = maxImageBytes },
                    Unchecked.defaultof<IProgress<string>>,
                    token
                )

            let mutable sidecar: string | null = null

            match outputDirectory with
            | null -> ()
            | directory when String.IsNullOrWhiteSpace(directory) -> ()
            | directory ->
                let! written = foundry.WriteSidecarAsync(result, directory, token)
                sidecar <- written

            return JsonSerializer.Serialize({| Result = result; Sidecar = sidecar |}, jsonOptions)
        }

    static member private PmmInfoAsync(args, modelManager: PaperboyModelManagerService, token) =
        task {
            PaperboyMcpServer.ConfigurePmm(args, modelManager)
            let! result = modelManager.ModelInfoAsync(PaperboyMcpServer.Required(args, "model"), token)
            return JsonSerializer.Serialize(result, jsonOptions)
        }

    static member private PmmDownloadAsync(
        args,
        modelManager: PaperboyModelManagerService,
        token
    ) =
        task {
            PaperboyMcpServer.ConfigurePmm(args, modelManager)
            let! result = modelManager.DownloadModelAsync(PaperboyMcpServer.Required(args, "model"), token)
            return JsonSerializer.Serialize(result, jsonOptions)
        }

    static member private PmmLoadAsync(args, modelManager: PaperboyModelManagerService, token) =
        task {
            PaperboyMcpServer.ConfigurePmm(args, modelManager)
            let! result = modelManager.LoadModelAsync(PaperboyMcpServer.Required(args, "model"), token)
            return JsonSerializer.Serialize(result, jsonOptions)
        }

    static member private PmmCacheListAsync(
        args,
        modelManager: PaperboyModelManagerService,
        token
    ) =
        task {
            PaperboyMcpServer.ConfigurePmm(args, modelManager)
            let! result = modelManager.CacheListAsync(token)
            return JsonSerializer.Serialize(result, jsonOptions)
        }

    static member private PmmRunAsync(args, modelManager: PaperboyModelManagerService, token) =
        task {
            PaperboyMcpServer.ConfigurePmm(args, modelManager)

            let prompt =
                args.["prompt"]
                |> Option.ofObj
                |> Option.map _.GetValue<string>()
                |> Option.defaultValue "Describe Paperboy model delivery in one sentence."

            let! result =
                modelManager.RunPromptAsync(
                    PaperboyMcpServer.Required(args, "model"),
                    prompt,
                    token
                )

            return JsonSerializer.Serialize(result, jsonOptions)
        }

    static member private ConfigurePmm(args: JsonObject, modelManager: PaperboyModelManagerService) =
        modelManager.CliPath <-
            args.["cliPath"]
            |> Option.ofObj
            |> Option.map _.GetValue<string>()
            |> Option.defaultValue "foundry"

        modelManager.Device <-
            args.["device"]
            |> Option.ofObj
            |> Option.map _.GetValue<string>()
            |> Option.defaultValue "Auto"

    static member private Required(args: JsonObject, property) =
        args.[property]
        |> Option.ofObj
        |> Option.map _.GetValue<string>()
        |> Option.defaultWith (fun () -> invalidArg property $"{property} is required.")

    static member private ValidatePath(path: string, property: string) =
        if String.IsNullOrWhiteSpace(path) then
            invalidArg property $"{property} must not be empty."

        if path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 then
            invalidArg property $"{property} contains invalid path characters."

        Path.GetFullPath(path)

    static member private ValidateReadOnlyTagArguments(args: JsonObject) =
        let endpointText =
            args.["endpoint"]
            |> Option.ofObj
            |> Option.map _.GetValue<string>()
            |> Option.defaultValue "http://127.0.0.1:52495/v1"

        match Uri.TryCreate(endpointText, UriKind.Absolute) with
        | true, value ->
            match value with
            | null ->
                invalidArg "endpoint" "HTTP tagging requires a loopback HTTP Foundry endpoint."
            | endpoint when
                endpoint.IsLoopback
                && String.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                -> ()
            | _ ->
                invalidArg "endpoint" "HTTP tagging requires a loopback HTTP Foundry endpoint."
        | _ ->
            invalidArg "endpoint" "HTTP tagging requires a loopback HTTP Foundry endpoint."

        let roots =
            ResizeArray<string>(
                [| Path.Combine(
                       Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                       "Yumlog Native"
                   )
                   Path.Combine(
                       Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                       "Yumlog Projects"
                   )
                   Path.Combine(
                       Environment.GetFolderPath(
                           Environment.SpecialFolder.LocalApplicationData
                       ),
                       "DarbotLabs",
                       "Yumlog",
                       "Studio"
                   ) |]
            )

        match Environment.GetEnvironmentVariable("YUMLOG_AGENT_ALLOWED_ROOTS") with
        | null -> ()
        | configured when String.IsNullOrWhiteSpace(configured) -> ()
        | configured ->
            configured.Split(
                ';',
                StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries
            )
            |> Array.iter roots.Add

        let normalizedRoots =
            roots
            |> Seq.map Path.GetFullPath
            |> Seq.map Path.TrimEndingDirectorySeparator
            |> Seq.toArray

        let paths =
            args.["sourcePaths"]
            |> Option.ofObj
            |> Option.map _.AsArray()
            |> Option.map (
                Seq.choose (fun node ->
                    node
                    |> Option.ofObj
                    |> Option.map _.GetValue<string>())
                >> Seq.filter (String.IsNullOrWhiteSpace >> not)
                >> Seq.map (fun path ->
                    PaperboyMcpServer.ValidatePath(path, "sourcePaths"))
                >> Seq.toArray
            )
            |> Option.defaultValue Array.empty

        if paths.Length = 0 then
            invalidArg "sourcePaths" "sourcePaths is required."

        for path in paths do
            let allowed =
                normalizedRoots
                |> Array.exists (fun root ->
                    path.Equals(root, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(
                        root + string Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase
                    ))

            if not allowed then
                invalidArg
                    "sourcePaths"
                    $"Path is outside an allowed Yumlog agent root: {path}"

            if not (File.Exists(path)) && not (Directory.Exists(path)) then
                invalidArg "sourcePaths" $"Source path does not exist: {path}"

            try
                FoundryLocalPipelineService.EnsureNoReparsePoints(path)
            with :? IOException as ex ->
                invalidArg "sourcePaths" ex.Message

        args.["sourcePaths"] <-
            JsonArray(paths |> Array.map (fun path -> JsonValue.Create(path) :> JsonNode))

    static member private ParseCompression(value: string) =
        match value with
        | "Fastest" -> CompressionLevel.Fastest
        | "NoCompression" -> CompressionLevel.NoCompression
        | "SmallestSize" -> CompressionLevel.SmallestSize
        | _ -> CompressionLevel.Optimal

    static member private ResourceList() =
        let resources = JsonArray()

        let add uri name mimeType description =
            let value = JsonObject()
            value.["uri"] <- uri
            value.["name"] <- name
            value.["mimeType"] <- mimeType

            if not (isNull description) then
                value.["description"] <- description

            resources.Add(value)

        add "paperboy://cards" "Paperboy Agent Cards" "application/json" null
        add
            "paperboy://cards/schema"
            "Paperboy Agent Card Schema"
            "application/schema+json"
            null

        add
            "paperboy://cards/video-schema"
            "Paperboy Video Agent Card Schema"
            "application/schema+json"
            null

        add
            "paperboy://capabilities"
            "Paperboy Capability Index"
            "application/json"
            "Built-in MCP tools plus capabilities contributed by discovered extensions, connectors, skills, and workflows."

        add
            "paperboy://extensions"
            "Paperboy Extension Packages"
            "application/json"
            "Discovered Paperboy extension manifests, discovery roots, invocation policy, and diagnostics."

        add
            "paperboy://extensions/schema"
            "Paperboy Extension Manifest Schema"
            "application/schema+json"
            "JSON schema for *.extension.json Paperboy capability manifests."

        for capability in acpCapabilityResources do
            add capability.Uri capability.Name capability.MimeType capability.Description

        resources

    static member private HandleResourceRead(
        id: JsonNode | null,
        parameters: JsonObject | null,
        cards: AgentCardCatalog
    ) =
        let uri =
            match parameters with
            | null -> invalidArg "uri" "uri is required."
            | value ->
                match value.["uri"] with
                | null -> invalidArg "uri" "uri is required."
                | node -> node.GetValue<string>()

        let capability =
            acpCapabilityResources
            |> Array.tryFind (fun value -> value.Uri = uri)

        let mimeType, text =
            match uri, capability with
            | "paperboy://cards", _ -> "application/json", cards.ToJson()
            | "paperboy://cards/schema", _ -> "application/schema+json", cards.SchemaJson
            | "paperboy://cards/video-schema", _ -> "application/schema+json", cards.VideoSchemaJson
            | "paperboy://capabilities", _ -> "application/json", capabilities.IndexJson()
            | "paperboy://extensions", _ -> "application/json", capabilities.ExtensionsJson()
            | "paperboy://extensions/schema", _ ->
                "application/schema+json", PaperboyExtensionSchema.Json
            | _, Some value -> value.MimeType, PaperboyMcpServer.AcpCapabilityJson(value)
            | _ -> invalidArg "uri" $"Unsupported resource URI: {uri}"

        let content = JsonObject()
        content.["uri"] <- uri
        content.["mimeType"] <- mimeType
        content.["text"] <- text
        let result = JsonObject()
        result.["contents"] <- JsonArray([| content :> JsonNode |])
        PaperboyMcpServer.Response(id, result)

    static member private AcpCapabilityJson(capability: AcpCapabilityResource) =
        let isManifest = capability.Uri = "paperboy://acp/capabilities"
        let isForwardingHook = capability.Uri = "paperboy://acp/forwarding"

        let payload =
            {| Status = "not-yet-connected"
               Connected = false
               Capability =
                   {| Id = capability.Id
                      Name = capability.Name
                      ResourceUri = capability.Uri
                      SchemaUri = capability.SchemaUri
                      Codec = capability.Codec
                      Description = capability.Description |}
               Forwarding =
                   {| Enabled = false
                      Mode = "disabled"
                      ToolCallHook = isForwardingHook
                      Reason =
                          "APIM ACP forwarding is intentionally not active until the APIM service provides endpoint, auth, and payload contract bindings." |}
               Contracts =
                   let value: obj | null =
                       if isManifest then
                           acpCapabilityResources
                           |> Array.filter (fun value ->
                               value.Uri <> "paperboy://acp/capabilities")
                           |> Array.map (fun value ->
                               {| Id = value.Id
                                  ResourceUri = value.Uri
                                  SchemaUri = value.SchemaUri
                                  Codec = value.Codec
                                  Description = value.Description
                                  Status = "not-yet-connected" |})
                           |> box
                       else
                           null

                   value
               Handoff =
                   {| ApimServiceAgent =
                          "Connect APIM route/backend URL, authentication policy, and ACP envelope mapping before enabling forwarding."
                      VerificationAgent =
                          "Keep MCP initialize, tools/list, tools/call, resources/list, resources/read, prompts/list, and prompts/get smoke coverage green." |}
               Mcp = PaperboyMcpServer.AcpCapabilityMetadata() |}

        JsonSerializer.Serialize(payload, jsonOptions)

    static member private AcpCapabilityMetadata() =
        let value = JsonObject()
        value.["server"] <- "paperboy"
        value.["protocolVersion"] <- "2024-11-05"
        value.["status"] <- "not-yet-connected"

        value.["supportedMethods"] <-
            JsonArray(supportedMcpMethods |> Array.map PaperboyMcpToolCatalog.stringNode)

        value.["resourceUris"] <-
            JsonArray(
                PaperboyMcpServer.ResourceUris()
                |> Seq.map PaperboyMcpToolCatalog.stringNode
                |> Seq.toArray
            )

        value.["promptNames"] <-
            JsonArray(
                PaperboyMcpServer.PromptNames()
                |> Seq.map PaperboyMcpToolCatalog.stringNode
                |> Seq.toArray
            )

        let acpResources = JsonArray()

        for resource in acpCapabilityResources do
            let item = JsonObject()
            item.["uri"] <- resource.Uri
            item.["id"] <- resource.Id
            item.["schemaUri"] <- resource.SchemaUri
            item.["codec"] <- resource.Codec
            item.["description"] <- resource.Description
            acpResources.Add(item)

        value.["acpResources"] <- acpResources
        value.["extensions"] <- PaperboyMcpServer.ExtensionCapabilityMetadata()
        value

    static member private ExtensionCapabilityMetadata() =
        let metadata = JsonObject()
        metadata.["schemaVersion"] <- PaperboyExtensionManifest.CurrentSchemaVersion
        metadata.["schemaUri"] <- PaperboyExtensionManifest.SchemaUri
        metadata.["manifestPattern"] <- PaperboyCapabilityRegistry.ManifestSearchPattern
        metadata.["rootsVariable"] <- PaperboyCapabilityEnvironment.RootsVariable
        metadata.["allowInvokeVariable"] <- PaperboyCapabilityEnvironment.AllowInvokeVariable

        try
            let current = capabilities.Index

            metadata.["roots"] <-
                JsonArray(current.Roots |> Array.map PaperboyMcpToolCatalog.stringNode)

            metadata.["discovered"] <- current.Extensions.Length
            metadata.["capabilityCount"] <- current.Capabilities.Length
            metadata.["externalInvocationAllowed"] <- current.Policy.AllowExternalInvocation
            metadata.["diagnosticCount"] <- current.Diagnostics.Length
        with ex ->
            PaperboyMcpServer.Log($"Extension discovery failed: {ex}")
            metadata.["status"] <- "discovery-failed"
            metadata.["error"] <- ex.Message

        metadata

    static member private PromptList() =
        let list = JsonArray()
        list.Add(PaperboyMcpServer.Prompt("paperboy.bundle.analyze", "Analyze Paperboy bundle contents and suggest metadata tagging.", JsonArray([| PaperboyMcpServer.PromptArgument("bundlePath", "Path to the Paperboy bundle.", true) :> JsonNode |])))
        list.Add(PaperboyMcpServer.Prompt("paperboy.foundry.strategy", "Suggest Foundry Local models for analyzing a bundle's media types.", JsonArray([| PaperboyMcpServer.PromptArgument("mediaKinds", "Comma-separated media kinds such as image, video, audio, document.", false) :> JsonNode |])))
        list.Add(PaperboyMcpServer.Prompt("paperboy.livetile.plan", "Plan adaptive LiveTile metadata, actions, and refresh cadence for a payload.", JsonArray([| PaperboyMcpServer.PromptArgument("payloadDescription", "Payload or workflow description.", true) :> JsonNode |])))
        list

    static member private Prompt(name, description, arguments: JsonArray) =
        let prompt = JsonObject()
        prompt.["name"] <- name
        prompt.["description"] <- description
        prompt.["arguments"] <- arguments
        prompt

    static member private PromptArgument(name, description, required) =
        let argument = JsonObject()
        argument.["name"] <- name
        argument.["description"] <- description
        argument.["required"] <- required
        argument

    static member private HandlePromptGet(
        id: JsonNode | null,
        parameters: JsonObject | null
    ) =
        let name =
            match parameters with
            | null -> invalidArg "name" "name is required."
            | value ->
                match value.["name"] with
                | null -> invalidArg "name" "name is required."
                | node -> node.GetValue<string>()

        let args =
            match parameters with
            | null -> JsonObject()
            | value ->
                match PaperboyMcpServer.ObjectOrNull(value.["arguments"]) with
                | null -> JsonObject()
                | arguments -> arguments

        let message =
            match name with
            | "paperboy.bundle.analyze" ->
                let bundlePath =
                    args.["bundlePath"]
                    |> Option.ofObj
                    |> Option.map _.GetValue<string>()
                    |> Option.defaultValue "<bundlePath>"

                $"Analyze the Paperboy bundle at {bundlePath} and propose tags, classifications, summary fields, and follow-up actions."
            | "paperboy.foundry.strategy" ->
                let mediaKinds =
                    args.["mediaKinds"]
                    |> Option.ofObj
                    |> Option.map _.GetValue<string>()
                    |> Option.defaultValue "image, video, audio, document"

                $"Recommend Foundry Local models and routing strategy for media kinds: {mediaKinds}."
            | "paperboy.livetile.plan" ->
                let payload =
                    args.["payloadDescription"]
                    |> Option.ofObj
                    |> Option.map _.GetValue<string>()
                    |> Option.defaultValue "<payloadDescription>"

                $"Design an adaptive LiveTile card schema, refresh cadence, APIM route, and agent actions for: {payload}."
            | _ -> invalidArg "name" $"Unsupported prompt: {name}"

        let description =
            let prompt =
                PaperboyMcpServer.PromptList()
                |> Seq.cast<JsonObject>
                |> Seq.find (fun prompt ->
                    match prompt.["name"] with
                    | null -> false
                    | node -> node.GetValue<string>() = name)

            match prompt.["description"] with
            | null -> invalidOp "Paperboy prompt description is missing."
            | node -> node.DeepClone()

        let result = JsonObject()
        result.["description"] <- description
        result.["messages"] <- JsonArray([| PaperboyMcpServer.PromptMessage(message) :> JsonNode |])
        PaperboyMcpServer.Response(id, result)

    static member private PromptMessage(text) =
        let content = JsonObject()
        content.["type"] <- "text"
        content.["text"] <- text
        let message = JsonObject()
        message.["role"] <- "user"
        message.["content"] <- content
        message

    static member private ContentResponse(
        id: JsonNode | null,
        text: string
    ) =
        let content = JsonObject()
        content.["type"] <- "text"
        content.["text"] <- text
        let result = JsonObject()
        result.["content"] <- JsonArray([| content :> JsonNode |])
        PaperboyMcpServer.Response(id, result)

    static member private ToolErrorResponse(
        id: JsonNode | null,
        message: string
    ) =
        let content = JsonObject()
        content.["type"] <- "text"
        content.["text"] <- message
        let result = JsonObject()
        result.["content"] <- JsonArray([| content :> JsonNode |])
        result.["isError"] <- true
        PaperboyMcpServer.Response(id, result)

    static member private Response(id: JsonNode | null, result: JsonObject) =
        let response = JsonObject()
        response.["jsonrpc"] <- "2.0"
        response.["id"] <- PaperboyMcpServer.CloneId(id)
        response.["result"] <- result
        response

    static member private ReadMessageAsync(
        stream: Stream,
        token: CancellationToken
    ) : Task<PaperboyStdioMessage option> =
        task {
            let! line = PaperboyMcpServer.ReadAsciiLineAsync(stream, token)

            match line with
            | null -> return None
            | firstLine when firstLine.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) ->
                let mutable length = 0

                if
                    not (
                        Int32.TryParse(
                            firstLine.Substring("Content-Length:".Length).Trim(),
                            &length
                        )
                    )
                    || length <= 0
                    || length > maxContentLength
                then
                    raise (
                        InvalidOperationException(
                            $"Invalid Content-Length. Maximum is {maxContentLength} bytes."
                        )
                    )

                let mutable readingHeaders = true
                let mutable headerResult: PaperboyStdioMessage option = None

                while readingHeaders && headerResult.IsNone do
                    let! next = PaperboyMcpServer.ReadAsciiLineAsync(stream, token)

                    match next with
                    | null ->
                        headerResult <- Some(Unchecked.defaultof<PaperboyStdioMessage>)
                    | header -> readingHeaders <- not (String.IsNullOrEmpty(header))

                if headerResult.IsSome then
                    raise (
                        InvalidOperationException(
                            "Unexpected end of stream while reading MCP headers."
                        )
                    )

                let buffer = Array.zeroCreate<byte> length
                let mutable read = 0
                let mutable prematureEnd = false

                while read < length && not prematureEnd do
                    let! count =
                        stream.ReadAsync(
                            buffer.AsMemory(read, length - read),
                            token
                        )

                    if count = 0 then
                        prematureEnd <- true
                    else
                        read <- read + count

                if prematureEnd then
                    raise (
                        InvalidOperationException(
                            $"Expected {length} message bytes but read {read}."
                        )
                    )

                match JsonNode.Parse(buffer) with
                | :? JsonObject as message ->
                    return Some { Message = message; Framing = ContentLength }
                | _ ->
                    return raise (InvalidOperationException("MCP message must be a JSON object."))
            | firstLine when String.IsNullOrWhiteSpace(firstLine) ->
                return! PaperboyMcpServer.ReadMessageAsync(stream, token)
            | jsonLine ->
                match JsonNode.Parse(jsonLine) with
                | :? JsonObject as message ->
                    return Some { Message = message; Framing = Ndjson }
                | _ ->
                    return raise (InvalidOperationException("MCP NDJSON message must be a JSON object."))
        }

    static member private ReadAsciiLineAsync(
        stream: Stream,
        token: CancellationToken
    ) : Task<string | null> =
        task {
            use buffer = new MemoryStream()
            let mutable previous = -1
            let mutable complete = false
            let mutable result: string | null = null

            while not complete && buffer.Length <= int64 maxContentLength do
                let bytes = Array.zeroCreate<byte> 1
                let! read = stream.ReadAsync(bytes, token)

                if read = 0 then
                    complete <- true
                    result <- if buffer.Length = 0L then null else Encoding.UTF8.GetString(buffer.ToArray())
                else
                    let current = int bytes.[0]

                    if current = int '\n' then
                        let bytes = buffer.ToArray()
                        let prefixLength =
                            if previous = int '\r' then
                                max 0 (bytes.Length - 1)
                            else
                                bytes.Length

                        result <-
                            Encoding.UTF8.GetString(
                                bytes,
                                0,
                                prefixLength
                            )

                        complete <- true
                    else
                        buffer.WriteByte(bytes.[0])
                        previous <- current

            if not complete then
                invalidOp
                    $"MCP input line exceeds the {maxContentLength} byte limit."

            return result
        }

    static member private EnsureFoundryEndpointHealthyAsync(endpoint: Uri, token) =
        task {
            let healthUri =
                Uri(endpoint, endpoint.AbsolutePath.TrimEnd('/') + "/models")

            try
                use request = new HttpRequestMessage(HttpMethod.Get, healthUri)

                use! response =
                    healthClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        token
                    )

                if not response.IsSuccessStatusCode then
                    invalidOp
                        $"Foundry endpoint {endpoint} returned HTTP {int response.StatusCode} from {healthUri}."
            with
            | :? TaskCanceledException as ex when not token.IsCancellationRequested ->
                raise (
                    InvalidOperationException(
                        $"Foundry endpoint {endpoint} did not respond within {foundryHealthTimeout.TotalSeconds:N0} seconds.",
                        ex
                    )
                )
            | :? HttpRequestException as ex ->
                raise (
                    InvalidOperationException(
                        $"Foundry endpoint unreachable at {endpoint}. Ensure Foundry Local is running.",
                        ex
                    )
                )
        }

    static member private NegotiatedProtocolVersion(request: JsonObject) =
        let requested: string | null =
            match PaperboyMcpServer.ObjectOrNull(request.["params"]) with
            | null -> null
            | parameters ->
                match parameters.["protocolVersion"] with
                | null -> null
                | value -> value.GetValue<string>()

        match requested with
        | value when not (isNull value) && PaperboyMcpServer.SupportsProtocolVersion(value) ->
            value
        | _ -> "2024-11-05"

    static member private ServerVersion() =
        match typeof<PaperboyMcpServer>.Assembly.GetName().Version with
        | null -> "0.4.0"
        | version -> $"{version.Major}.{version.Minor}.{version.Build}"

    static member private Log(message: string) =
        if Environment.GetEnvironmentVariable("PAPERBOY_DEBUG") = "1" then
            Console.Error.WriteLine($"[{DateTime.UtcNow:O}] {message}")

    static member private WriteMessageAsync(
        writer: StreamWriter,
        response: JsonObject,
        framing: PaperboyMessageFraming,
        cancellationToken: CancellationToken
    ) =
        task {
            let json = response.ToJsonString(jsonOptions)

            if framing = ContentLength then
                let byteLength = Encoding.UTF8.GetByteCount(json)
                do! writer.WriteAsync($"Content-Length: {byteLength}\r\n\r\n")

            do! writer.WriteAsync(json.AsMemory(), cancellationToken)

            if framing = Ndjson then
                do! writer.WriteAsync("\n")

            do! writer.FlushAsync(cancellationToken)
        }
