namespace Paperboy.Desktop.Mcp

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Net
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Net.Http.Headers

#nowarn "3511" // The recursive framing loop intentionally uses the dynamic resumable-state fallback.

type private PaperboySseResult
    (
        messages: IReadOnlyCollection<JsonObject>,
        status: int,
        options: JsonSerializerOptions
    ) =
    interface IResult with
        member _.ExecuteAsync(httpContext: HttpContext) =
            task {
                httpContext.Response.StatusCode <- status
                httpContext.Response.ContentType <- "text/event-stream"
                httpContext.Response.Headers.CacheControl <- "no-cache, no-transform"

                for message in messages do
                    do! httpContext.Response.WriteAsync("event: message\n", httpContext.RequestAborted)

                    for line in message.ToJsonString(options).Replace("\r", "").Split('\n') do
                        do! httpContext.Response.WriteAsync($"data: {line}\n", httpContext.RequestAborted)

                    do! httpContext.Response.WriteAsync("\n", httpContext.RequestAborted)
            }

[<AbstractClass; Sealed>]
type PaperboyMcpHttpHost private () =
    static let json = "application/json"
    static let sse = "text/event-stream"
    static let versionHeader = "MCP-Protocol-Version"
    static let keepalive = TimeSpan.FromSeconds(15.0)
    static let jsonMedia = MediaTypeHeaderValue.Parse("application/json; charset=utf-8")
    static let sseMedia = MediaTypeHeaderValue.Parse("text/event-stream; charset=utf-8")
    static let documentOptions = JsonDocumentOptions(AllowDuplicateProperties = false)
    static let jsonOptions = JsonSerializerOptions(JsonSerializerDefaults.Web)
    static let streams = ConcurrentDictionary<string, Channel<JsonObject>>(StringComparer.Ordinal)

    static member DefaultUrl = "http://127.0.0.1:5117"

    static member RunAsync(args: string array, ?cancellationToken: CancellationToken) =
        task {
            let cancellationToken = defaultArg cancellationToken CancellationToken.None
            let url = defaultArg (PaperboyMcpHttpHost.ArgumentValue(args, "--url")) PaperboyMcpHttpHost.DefaultUrl
            let origin = Uri(url)

            if not origin.IsLoopback || origin.Scheme <> Uri.UriSchemeHttp then
                raise (ArgumentException("The MCP HTTP transport must bind to an HTTP loopback origin."))

            let builder = WebApplication.CreateSlimBuilder(args)
            builder.Services.ConfigureHttpJsonOptions(fun options -> options.SerializerOptions.PropertyNamingPolicy <- JsonNamingPolicy.CamelCase) |> ignore
            builder.WebHost.UseUrls(url) |> ignore
            builder.WebHost.ConfigureKestrel(fun options -> options.Limits.MaxRequestBodySize <- Nullable 12582912L) |> ignore

            let app = builder.Build()
            app.Use(Func<HttpContext, Func<Task>, Task>(fun context next -> PaperboyMcpHttpHost.RequireLocalOriginAsync(context, RequestDelegate(fun _ -> next.Invoke())))) |> ignore

            app.MapGet("/health", Func<IResult>(fun () -> Results.Ok({| service = "Paperboy.MCP"; status = "healthy"; transports = [| "stdio"; "streamable-http"; "sse"; "stateless" |]; agentPluginVersion = "1.0"; utc = DateTimeOffset.UtcNow |}))) |> ignore
            app.MapPost("/mcp", Func<HttpContext, Task<IResult>>(PaperboyMcpHttpHost.HandleStreamablePostAsync)) |> ignore
            app.MapGet("/mcp", Func<HttpContext, Task>(PaperboyMcpHttpHost.HandleStreamableSseAsync)) |> ignore
            app.MapGet("/sse", Func<HttpContext, Task>(PaperboyMcpHttpHost.HandleLegacySseAsync)) |> ignore
            app.MapPost("/message", Func<HttpContext, Task<IResult>>(PaperboyMcpHttpHost.HandleLegacyMessageAsync)) |> ignore
            app.MapGet("/.well-known/ai-plugin.json", Func<IResult>(fun () -> Results.Json(PaperboyMcpHttpHost.AgentPlugin(origin)))) |> ignore
            app.MapGet("/agent-plugin/v1", Func<IResult>(fun () -> Results.Json(PaperboyMcpHttpHost.AgentPlugin(origin)))) |> ignore
            app.MapGet("/openapi.json", Func<IResult>(fun () -> Results.Json(PaperboyMcpHttpHost.OpenApi(origin)))) |> ignore
            app.MapPost("/api/tag", Func<HttpContext, Task<IResult>>(PaperboyMcpHttpHost.HandleTagAsync)) |> ignore

            Console.Error.WriteLine($"[Paperboy.Mcp] HTTP transports listening on {url}")
            Console.Error.WriteLine($"[Paperboy.Mcp] Streamable: {url}/mcp")
            Console.Error.WriteLine($"[Paperboy.Mcp] SSE: {url}/sse")

            do! app.RunAsync(cancellationToken)
        }

    static member private RequireLocalOriginAsync(context: HttpContext, next: RequestDelegate) =
        task {
            let request = context.Request
            if not (PaperboyMcpHttpHost.IsLoopbackHost(request.Host.Host)) then
                context.Response.StatusCode <- StatusCodes.Status403Forbidden
                do! context.Response.WriteAsJsonAsync({| error = "loopback-only" |}, context.RequestAborted)
            else
                if request.Headers.ContainsKey("Origin") then
                    let origins = request.Headers.["Origin"]
                    let mutable target = Unchecked.defaultof<Uri>
                    let okTarget = Uri.TryCreate($"{request.Scheme}://{request.Host}", UriKind.Absolute, &target)

                    let allowed =
                        origins.Count = 1
                        && okTarget
                        && (String.Equals(origins[0], target.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
                            || (target.IsDefaultPort && String.Equals(origins[0], $"{target.Scheme}://{target.Host}:{target.Port}", StringComparison.OrdinalIgnoreCase)))

                    if not allowed then
                        context.Response.StatusCode <- StatusCodes.Status403Forbidden
                        do! context.Response.WriteAsJsonAsync({| error = "foreign-origin" |}, context.RequestAborted)
                    else
                        do! next.Invoke(context)
                else
                    do! next.Invoke(context)
        }

    static member private Negotiate(
        request: HttpRequest,
        jsonEnabled: bool,
        sseEnabled: bool
    ) : string | null =
        if request.Headers.Accept.Count = 0 then
            if jsonEnabled then json else sse
        else
            let headers =
                ResizeArray<string>(
                    request.Headers.Accept
                    |> Seq.map (fun value ->
                        match value with
                        | null -> ""
                        | value -> value)
                )

            match MediaTypeHeaderValue.TryParseStrictList(headers) with
            | true, (NonNull ranges) ->
                let score (offer: MediaTypeHeaderValue) =
                    let best =
                        ranges
                        |> Seq.filter (fun (range: MediaTypeHeaderValue) -> offer.IsSubsetOf(range))
                        |> Seq.sortByDescending (fun (range: MediaTypeHeaderValue) ->
                            let specificity =
                                if range.MatchesAllTypes then 0
                                elif range.MatchesAllSubTypes then 1
                                else 2

                            let parameterCount =
                                range.Parameters
                                |> Seq.takeWhile (fun parameter ->
                                    not (
                                        parameter.Name.Equals(
                                            "q",
                                            StringComparison.OrdinalIgnoreCase
                                        )
                                    ))
                                |> Seq.length

                            specificity, parameterCount, range.Quality |> Option.ofNullable |> Option.defaultValue 1.0
                        )
                        |> Seq.tryHead

                    match best with
                    | None -> 0.0, 0
                    | Some range ->
                        let quality =
                            if range.Quality.HasValue then
                                range.Quality.Value
                            elif
                                range.Parameters
                                |> Seq.exists (fun parameter ->
                                    parameter.Name.Equals(
                                        "q",
                                        StringComparison.OrdinalIgnoreCase
                                    ))
                            then
                                0.0
                            else
                                1.0

                        let quality =
                            if quality >= 0.0 && quality <= 1.0 then quality else 0.0

                        let specificity =
                            if range.MatchesAllTypes then 0
                            elif range.MatchesAllSubTypes then 1
                            else 2

                        quality, specificity

                let jsonQuality, jsonSpecificity =
                    if jsonEnabled then score jsonMedia else 0.0, 0

                let sseQuality, sseSpecificity =
                    if sseEnabled then score sseMedia else 0.0, 0

                let sseWins =
                    sseQuality > 0.0
                    && (sseQuality > jsonQuality
                        || (sseQuality = jsonQuality && sseSpecificity > jsonSpecificity)
                        || (sseQuality = jsonQuality
                            && sseSpecificity = jsonSpecificity
                            && sseSpecificity = 2))

                if sseWins then
                    sse
                elif jsonQuality > 0.0 then
                    json
                else
                    null
            | _ -> null

    static member private HasSupportedVersion(request: HttpRequest) =
        if not (request.Headers.ContainsKey(versionHeader)) then
            true
        else
            let versions = request.Headers[versionHeader]
            versions.Count = 1
            && match versions[0] with
               | null -> false
               | version -> PaperboyMcpServer.SupportsProtocolVersion(version)

    static member private HandleStreamablePostAsync(context: HttpContext) =
        task {
            match PaperboyMcpHttpHost.Negotiate(context.Request, true, true) with
            | null -> return Results.StatusCode(StatusCodes.Status406NotAcceptable)
            | media when not (PaperboyMcpHttpHost.HasSupportedVersion(context.Request)) ->
                return PaperboyMcpHttpHost.RpcError(media, -32600, "Unsupported MCP-Protocol-Version.")
            | media when not (context.Request.HasJsonContentType()) ->
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType)
            | media -> return! PaperboyMcpHttpHost.ReadRpcAsync(context, media, null)
        }

    static member private HandleStreamableSseAsync(context: HttpContext) =
        task {
            if not (PaperboyMcpHttpHost.HasSupportedVersion(context.Request)) then
                context.Response.StatusCode <- StatusCodes.Status400BadRequest
            elif PaperboyMcpHttpHost.AcceptsStream(context) then
                do! PaperboyMcpHttpHost.PumpSseAsync(context, None, None)
        }

    static member private AcceptsStream(context: HttpContext) =
        if not (isNull (PaperboyMcpHttpHost.Negotiate(context.Request, false, true))) then true
        else context.Response.StatusCode <- StatusCodes.Status406NotAcceptable; false

    static member private HandleLegacySseAsync(context: HttpContext) =
        task {
            if PaperboyMcpHttpHost.AcceptsStream(context) then
                let sessionId = Guid.NewGuid().ToString("N")
                let stream = Channel.CreateBounded<JsonObject>(BoundedChannelOptions(64, FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false))
                streams[sessionId] <- stream
                try
                    let endpoint = $"/message?sessionId={Uri.EscapeDataString(sessionId)}"
                    do! PaperboyMcpHttpHost.PumpSseAsync(context, Some stream.Reader, Some endpoint)
                finally
                    streams.TryRemove(sessionId) |> ignore
                    stream.Writer.TryComplete() |> ignore
        }

    static member private HandleLegacyMessageAsync(context: HttpContext) =
        task {
            let sessionId = context.Request.Query["sessionId"].ToString()
            let mutable stream = Unchecked.defaultof<Channel<JsonObject>>
            if String.IsNullOrWhiteSpace(sessionId) || not (streams.TryGetValue(sessionId, &stream)) then
                return Results.BadRequest({| error = "invalid-session" |})
            else
                return! PaperboyMcpHttpHost.ReadRpcAsync(context, json, stream.Writer)
        }

    static member private RpcError(media: string, code: int, message: string) =
        let error = PaperboyMcpServer.Error(null, code, message)
        if media = sse then
            PaperboySseResult([| error |], 400, jsonOptions) :> IResult
        else
            Results.Json(error, statusCode = 400)

    static member private ReadRpcAsync(
        context: HttpContext,
        media: string,
        writer: ChannelWriter<JsonObject> | null
    ) : Task<IResult> =
        task {
            if context.Request.ContentLength.HasValue && context.Request.ContentLength.Value > 10485760L then
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge)
            else
                let token = context.RequestAborted
                let! document = PaperboyMcpHttpHost.ReadDocumentAsync(context)
                match document with
                | None -> return PaperboyMcpHttpHost.RpcError(media, -32700, "Parse error.")
                | Some document ->
                    use document = document
                    let root = document.RootElement
                    let batch = root.ValueKind = JsonValueKind.Array
                    if batch && root.GetArrayLength() = 0 then
                        return PaperboyMcpHttpHost.RpcError(media, -32600, "Empty JSON-RPC batch.")
                    else
                        let responses = ResizeArray<JsonObject>()
                        let items: JsonElement array =
                            if batch then
                                root.EnumerateArray() |> Seq.toArray
                            else
                                [| root |]
                        let mutable invalidSingleRequest = false

                        for element in items do
                            token.ThrowIfCancellationRequested()
                            if not (PaperboyMcpHttpHost.IsRpcRequest(element)) then
                                if batch then
                                    responses.Add(PaperboyMcpServer.Error(null, -32600, "Invalid JSON-RPC request."))
                                else
                                    invalidSingleRequest <- true
                            else
                                match JsonObject.Create(element) with
                                | null -> responses.Add(PaperboyMcpServer.Error(null, -32600, "Invalid JSON-RPC request."))
                                | message ->
                                    let! response = PaperboyMcpServer.HandleJsonRpcAsync(message, token)
                                    if message.ContainsKey("id") then
                                        match response with
                                        | Some value -> responses.Add(value)
                                        | None -> ()

                        if invalidSingleRequest then
                            return PaperboyMcpHttpHost.RpcError(media, -32600, "Invalid JSON-RPC request.")
                        elif responses.Count = 0 then
                            return Results.StatusCode(StatusCodes.Status202Accepted)
                        elif isNull writer then
                            if media = sse then
                                return PaperboySseResult(responses, 200, jsonOptions) :> IResult
                            elif batch then
                                return Results.Json(responses.ToArray())
                            else
                                return Results.Json(responses[0])
                        else
                            use deadline = CancellationTokenSource.CreateLinkedTokenSource(token)
                            deadline.CancelAfter(keepalive)
                            try
                                match writer with
                                | null -> invalidOp "SSE writer was not initialized."
                                | channelWriter ->
                                    for response in responses do
                                        do! channelWriter.WriteAsync(response, deadline.Token).AsTask()
                                return Results.Accepted()
                            with
                            | :? ChannelClosedException -> return Results.BadRequest({| error = "invalid-session" |})
                            | :? OperationCanceledException when not token.IsCancellationRequested -> return Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
        }

    static member private ReadDocumentAsync(context: HttpContext) : Task<JsonDocument option> =
        task {
            try
                let! document =
                    JsonDocument.ParseAsync(
                        context.Request.Body,
                        documentOptions,
                        context.RequestAborted
                    )

                let rec validateStrings (element: JsonElement) =
                    match element.ValueKind with
                    | JsonValueKind.String ->
                        element.GetString() |> ignore
                    | JsonValueKind.Array ->
                        for item in element.EnumerateArray() do
                            validateStrings item
                    | JsonValueKind.Object ->
                        for property in element.EnumerateObject() do
                            property.Name |> ignore
                            validateStrings property.Value
                    | _ -> ()

                validateStrings document.RootElement
                return Some document
            with
            | :? JsonException
            | :? InvalidOperationException -> return None
        }

    static member private IsRpcRequest(element: JsonElement) =
        let validVersion, version = element.TryGetProperty("jsonrpc")
        let validMethod, method = element.TryGetProperty("method")
        let validId, id = element.TryGetProperty("id")
        let validParameters, parameters = element.TryGetProperty("params")

        element.ValueKind = JsonValueKind.Object
        && validVersion
        && version.ValueKind = JsonValueKind.String
        && version.ValueEquals("2.0")
        && validMethod
        && method.ValueKind = JsonValueKind.String
        && not (String.IsNullOrWhiteSpace(method.GetString()))
        && (not validId || id.ValueKind = JsonValueKind.Number || id.ValueKind = JsonValueKind.String)
        && (not validParameters || parameters.ValueKind = JsonValueKind.Object)

    static member private HandleTagAsync(context: HttpContext) =
        task {
            if isNull (PaperboyMcpHttpHost.Negotiate(context.Request, true, false)) then
                return Results.StatusCode(StatusCodes.Status406NotAcceptable)
            elif not (isNull context.Request.ContentType) && not (context.Request.HasJsonContentType()) then
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType)
            else
                let! document = PaperboyMcpHttpHost.ReadDocumentAsync(context)
                match document with
                | None -> return PaperboyMcpHttpHost.RpcError(json, -32700, "Parse error.")
                | Some document ->
                    use document = document
                    if document.RootElement.ValueKind <> JsonValueKind.Object then
                        return PaperboyMcpHttpHost.RpcError(json, -32602, "Tagging arguments must be a JSON object.")
                    else
                        match JsonObject.Create(document.RootElement) with
                        | null ->
                            return PaperboyMcpHttpHost.RpcError(json, -32600, "Invalid JSON-RPC request.")
                        | arguments ->
                            let request = PaperboyMcpHttpHost.ToolRequest("paperboy.foundryLocal.analyze", arguments)
                            let! response = PaperboyMcpServer.HandleJsonRpcAsync(request, context.RequestAborted)
                            return
                                match response with
                                | Some value -> Results.Json(value)
                                | None -> Results.StatusCode(StatusCodes.Status202Accepted)
        }

    static member private PumpSseAsync(context: HttpContext, reader: ChannelReader<JsonObject> option, endpoint: string option) =
        task {
            let response = context.Response
            response.ContentType <- sse
            response.Headers.CacheControl <- "no-cache, no-transform"
            response.Headers.Connection <- "keep-alive"
            response.Headers["X-Accel-Buffering"] <- "no"
            do! response.Body.FlushAsync(context.RequestAborted)

            match endpoint with
            | Some endpointValue when not (String.IsNullOrWhiteSpace(endpointValue)) ->
                do! PaperboyMcpHttpHost.WriteSseAsync(response, "endpoint", endpointValue, context.RequestAborted)
            | _ -> ()

            let token = context.RequestAborted
            while not token.IsCancellationRequested do
                match reader with
                | None ->
                    do! Task.Delay(keepalive, token)
                    do! response.WriteAsync(": keepalive\n\n", token)
                    do! response.Body.FlushAsync(token)
                | Some readerValue ->
                    use idle = CancellationTokenSource.CreateLinkedTokenSource(token)
                    idle.CancelAfter(keepalive)
                    try
                        let! canRead = readerValue.WaitToReadAsync(idle.Token).AsTask()
                        if not canRead then
                            return ()
                        else
                            let mutable message = Unchecked.defaultof<JsonObject>
                            if readerValue.TryRead(&message) then
                                do! PaperboyMcpHttpHost.WriteSseAsync(response, "message", message.ToJsonString(jsonOptions), token)
                    with
                    | :? OperationCanceledException when idle.IsCancellationRequested && not token.IsCancellationRequested ->
                        do! response.WriteAsync(": keepalive\n\n", token)
                        do! response.Body.FlushAsync(token)
        }

    static member private WriteSseAsync(response: HttpResponse, eventName: string, data: string, cancellationToken: CancellationToken) =
        task {
            do! response.WriteAsync($"event: {eventName}\n", cancellationToken)
            for line in data.Replace("\r", "").Split('\n') do
                do! response.WriteAsync($"data: {line}\n", cancellationToken)
            do! response.WriteAsync("\n", cancellationToken)
            do! response.Body.FlushAsync(cancellationToken)
        }

    static member private ToolRequest(name: string, arguments: JsonObject) =
        let parameters = JsonObject()
        parameters["name"] <- JsonValue.Create(name)
        parameters["arguments"] <- arguments
        let request = JsonObject()
        request["jsonrpc"] <- JsonValue.Create("2.0")
        request["id"] <- JsonValue.Create(Guid.NewGuid().ToString("N"))
        request["method"] <- JsonValue.Create("tools/call")
        request["params"] <- parameters
        request

    static member private AgentPlugin(origin: Uri) =
        {| schema_version = "v1"
           name_for_human = "Yumlog Paperboy"
           name_for_model = "yumlog_paperboy"
           description_for_human = "Read-only local media analysis, bundle inspection, and Agent Card discovery."
           description_for_model = "Use HTTP to inspect bundles and Agent Cards or analyze allowlisted files with Foundry Local. HTTP does not package bundles, write sidecars, or invoke extensions. Check both JSON-RPC error and result.isError before reporting success."
           auth = {| ``type`` = "none" |}
           api = {| ``type`` = "openapi"; url = $"{origin.GetLeftPart(UriPartial.Authority)}/openapi.json" |}
           capabilities = {| mcp = [| "streamable-http"; "sse"; "stdio"; "stateless" |]
                             pipeline = [| "file-hash"; "media-classification"; "tagging" |]
                             http = {| readOnly = true; tools = PaperboyMcpServer.HttpToolNames; streamable = "/mcp"; legacyStream = "/sse"; legacyMessage = "/message?sessionId={sessionId}" |}
                             stdio = "Separate process transport with the full tool catalog, including bundle writes and extension invocation." |} |}

    static member private OpenApi(origin: Uri) =
        let document =
            match JsonNode.Parse(
                    """{
  "openapi": "3.1.0",
  "info": {
    "title": "Yumlog Paperboy Agent API",
    "version": "1.0.0",
    "description": "Loopback Agent Plugin 1.0. HTTP exposes read-only tools; use tools/list for the allowlist. Bundle writes, sidecar output and extension invocation are not HTTP operations. Browser Origin, when present, must match the request origin."
  },
  "servers": [{ "url": "__PAPERBOY_ORIGIN__" }],
  "paths": {
    "/api/tag": {
      "post": {
        "operationId": "tagYumlogMedia",
        "summary": "Analyze allowlisted files with loopback Foundry Local without writing a sidecar",
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "type": "object",
                "required": ["sourcePaths", "model"],
                "properties": {
                  "sourcePaths": { "type": "array", "items": { "type": "string" } },
                  "model": { "type": "string" },
                  "endpoint": { "type": "string", "default": "http://127.0.0.1:52495/v1" },
                  "includeImageContent": { "type": "boolean", "default": true },
                  "sampleVideoFrames": { "type": "boolean", "default": true },
                  "maxImageBytes": { "type": "integer", "default": 2000000 }
                }
              }
            }
          }
        },
        "responses": {
          "200": {
            "description": "JSON-RPC envelope: result.content on success, result.isError or error on failure.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          },
          "400": {
            "description": "Malformed JSON or non-object body.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          },
          "406": { "description": "JSON is not acceptable." },
          "413": { "description": "Request body too large." },
          "415": { "description": "Expected a JSON content type." },
          "403": {
            "description": "Non-loopback Host or foreign browser Origin.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          }
        }
      }
    },
    "/mcp": {
      "post": {
        "operationId": "mcpJsonRpc",
        "summary": "Send a read-only MCP request, notification or compatibility batch",
        "parameters": [{
          "name": "MCP-Protocol-Version",
          "in": "header",
          "required": false,
          "description": "Optional for compatibility; if supplied it must be a supported version. initialize negotiates via params.protocolVersion.",
          "schema": { "type": "string", "enum": ["2025-06-18", "2025-03-26", "2024-11-05"] }
        }],
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "oneOf": [
                  {
                    "type": "object",
                    "required": ["jsonrpc", "method"],
                    "properties": {
                      "jsonrpc": { "const": "2.0" },
                      "method": { "type": "string", "minLength": 1 },
                      "id": { "type": ["string", "number"] },
                      "params": { "type": "object" }
                    }
                  },
                  {
                    "type": "array",
                    "minItems": 1,
                    "items": {
                      "type": "object",
                      "required": ["jsonrpc", "method"],
                      "properties": {
                        "jsonrpc": { "const": "2.0" },
                        "method": { "type": "string", "minLength": 1 },
                        "id": { "type": ["string", "number"] },
                        "params": { "type": "object" }
                      }
                    }
                  }
                ]
              }
            }
          }
        },
        "responses": {
          "200": {
            "description": "JSON-RPC result or error; JSON batches return an array. SSE returns a message event per reply.",
            "content": {
              "application/json": { "schema": { "type": ["object", "array"] } },
              "text/event-stream": { "schema": { "type": "string" } }
            }
          },
          "202": { "description": "No reply (notification); empty body." },
          "400": {
            "description": "Parse error, invalid request, empty batch or unsupported version header.",
            "content": {
              "application/json": { "schema": { "type": ["object", "array"] } },
              "text/event-stream": { "schema": { "type": "string" } }
            }
          },
          "406": { "description": "Neither JSON nor SSE is acceptable." },
          "413": { "description": "Request body too large." },
          "415": { "description": "Expected a JSON content type." },
          "403": {
            "description": "Non-loopback Host or foreign browser Origin.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          }
        }
      },
      "get": {
        "operationId": "mcpEventStream",
        "summary": "Open a stateless keepalive stream; POST replies are not routed here",
        "parameters": [{
          "name": "MCP-Protocol-Version",
          "in": "header",
          "required": false,
          "description": "Optional for compatibility; if supplied it must be a supported version. initialize negotiates via params.protocolVersion.",
          "schema": { "type": "string", "enum": ["2025-06-18", "2025-03-26", "2024-11-05"] }
        }],
        "responses": {
          "200": {
            "description": "SSE keepalive comments until disconnect.",
            "content": { "text/event-stream": { "schema": { "type": "string" } } }
          },
          "400": { "description": "Unsupported version header." },
          "406": { "description": "SSE is not acceptable." },
          "403": {
            "description": "Non-loopback Host or foreign browser Origin.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          }
        }
      }
    },
    "/sse": {
      "get": {
        "operationId": "legacyMcpSse",
        "summary": "Legacy MCP SSE endpoint with POST /message",
        "responses": {
          "200": {
            "description": "First endpoint event supplies a session-specific POST URL. Subsequent message events carry JSON-RPC replies.",
            "content": { "text/event-stream": { "schema": { "type": "string" } } }
          },
          "406": { "description": "SSE is not acceptable." },
          "403": {
            "description": "Non-loopback Host or foreign browser Origin.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          }
        }
      }
    },
    "/message": {
      "post": {
        "operationId": "legacyMcpMessage",
        "summary": "Send JSON-RPC to the session announced by GET /sse",
        "parameters": [{
          "name": "sessionId",
          "in": "query",
          "required": true,
          "schema": { "type": "string" }
        }],
        "requestBody": {
          "required": true,
          "content": {
            "application/json": {
              "schema": {
                "oneOf": [
                  {
                    "type": "object",
                    "required": ["jsonrpc", "method"],
                    "properties": {
                      "jsonrpc": { "const": "2.0" },
                      "method": { "type": "string", "minLength": 1 },
                      "id": { "type": ["string", "number"] },
                      "params": { "type": "object" }
                    }
                  },
                  {
                    "type": "array",
                    "minItems": 1,
                    "items": {
                      "type": "object",
                      "required": ["jsonrpc", "method"],
                      "properties": {
                        "jsonrpc": { "const": "2.0" },
                        "method": { "type": "string", "minLength": 1 },
                        "id": { "type": ["string", "number"] },
                        "params": { "type": "object" }
                      }
                    }
                  }
                ]
              }
            }
          }
        },
        "responses": {
          "202": { "description": "Accepted. Replies, if any, go to the session stream, not this body." },
          "400": {
            "description": "Invalid or expired session, malformed JSON, invalid request or empty batch.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          },
          "413": { "description": "Request body too large." },
          "503": { "description": "Session queue remained full; not all replies were queued." },
          "403": {
            "description": "Non-loopback Host or foreign browser Origin.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          }
        }
      }
    },
    "/health": {
      "get": {
        "operationId": "paperboyHealth",
        "summary": "Paperboy MCP transport health",
        "responses": {
          "200": {
            "description": "Service name, health status, transports, plugin version and UTC time.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          },
          "403": {
            "description": "Non-loopback Host or foreign browser Origin.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          }
        }
      }
    },
    "/.well-known/ai-plugin.json": {
      "get": {
        "operationId": "paperboyPluginManifest",
        "summary": "Agent Plugin 1.0 manifest",
        "responses": {
          "200": {
            "description": "Agent Plugin 1.0 manifest",
            "content": { "application/json": { "schema": { "type": "object" } } }
          },
          "403": {
            "description": "Non-loopback Host or foreign browser Origin.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          }
        }
      }
    },
    "/agent-plugin/v1": {
      "get": {
        "operationId": "paperboyPluginManifestAlias",
        "summary": "Agent Plugin 1.0 manifest alias",
        "responses": {
          "200": {
            "description": "Agent Plugin 1.0 manifest alias",
            "content": { "application/json": { "schema": { "type": "object" } } }
          },
          "403": {
            "description": "Non-loopback Host or foreign browser Origin.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          }
        }
      }
    },
    "/openapi.json": {
      "get": {
        "operationId": "paperboyOpenApi",
        "summary": "OpenAPI document",
        "responses": {
          "200": {
            "description": "OpenAPI document",
            "content": { "application/json": { "schema": { "type": "object" } } }
          },
          "403": {
            "description": "Non-loopback Host or foreign browser Origin.",
            "content": { "application/json": { "schema": { "type": "object" } } }
          }
        }
      }
    }
  }
}"""
                ) with
            | :? JsonObject as value -> value
            | _ -> invalidOp "The Paperboy OpenAPI template is not a JSON object."

        match document.["servers"] with
        | :? JsonArray as servers ->
            match servers.[0] with
            | :? JsonObject as server ->
                server.["url"] <- JsonValue.Create(origin.GetLeftPart(UriPartial.Authority))
            | _ -> invalidOp "The Paperboy OpenAPI servers entry is not a JSON object."
        | _ -> invalidOp "The Paperboy OpenAPI servers value is not a JSON array."

        document

    static member private IsLoopbackHost(host: string) =
        String.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || ((Uri.CheckHostName(host) = UriHostNameType.IPv4 || Uri.CheckHostName(host) = UriHostNameType.IPv6)
            && let mutable address = Unchecked.defaultof<IPAddress> in IPAddress.TryParse(host, &address) && IPAddress.IsLoopback(address))

    static member private ArgumentValue(args: string array, name: string) =
        let mutable value = None
        for index in 0 .. args.Length - 2 do
            if value.IsNone && String.Equals(args[index], name, StringComparison.OrdinalIgnoreCase) then
                value <- Some args[index + 1]
        value
