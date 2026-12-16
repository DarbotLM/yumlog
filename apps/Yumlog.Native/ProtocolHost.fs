namespace Yumlog.Native

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Net
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Primitives
open Microsoft.Net.Http.Headers

type private ProtocolEventStream() =
    let channel = Channel.CreateBounded<JsonObject>(64)
    let mutable reader = 0
    member _.Channel = channel
    member _.ClaimReader() = Interlocked.CompareExchange(&reader, 1, 0) = 0

type private ProtocolStdinLifetime(lifetime: IHostApplicationLifetime) =
    inherit BackgroundService()
    override _.ExecuteAsync(stoppingToken: CancellationToken) = task {
        let mutable reading = true
        while reading do
            let! line = Console.In.ReadLineAsync(stoppingToken)
            reading <- not (isNull line)
        lifetime.StopApplication()
    }

type internal ProtocolHost private (app: WebApplication, operations: OperationRegistry) as this =
    static let mcpVersions = [| "2025-06-18"; "2025-03-26" |]
    static let legacyMcpVersions = Array.append [| "2024-11-05" |] mcpVersions
    let streams = ConcurrentDictionary<string, ProtocolEventStream>(StringComparer.Ordinal)
    let acpStreams = ConcurrentDictionary<string, ProtocolEventStream>(StringComparer.Ordinal)
    let bridge = app.Services.GetRequiredService<AcpBridge>()
    static member private LocalHost(host: string) =
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (match IPAddress.TryParse(host.Trim('[', ']')) with true, (NonNull address) -> IPAddress.IsLoopback address | _ -> false)
    member private _.ApiKey =
        match Environment.GetEnvironmentVariable("YUMLOG_APIM_API_KEY") with
        | key when not (String.IsNullOrEmpty key) -> key
        | _ -> app.Configuration["Auth:ApiKey"]
    static member private EqualKey(candidate: string, expected: string) =
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes candidate), SHA256.HashData(Encoding.UTF8.GetBytes expected))
    member private _.Authorized(ctx: HttpContext) =
        let key = this.ApiKey
        if String.IsNullOrEmpty key then true
        else
            let key = nonNull key
            let bearer = ctx.Request.Headers.Authorization.ToString()
            ProtocolHost.EqualKey(ctx.Request.Headers["X-Yumlog-APIM-Key"].ToString(), key)
            || (bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && ProtocolHost.EqualKey(bearer[7..], key))
    member private _.GuardAsync(ctx: HttpContext, next: RequestDelegate) = task {
        let remote = ctx.Connection.RemoteIpAddress
        let hasOrigin, origins = ctx.Request.Headers.TryGetValue "Origin"
        if not (ProtocolHost.LocalHost ctx.Request.Host.Host) || (match remote with null -> true | address -> not (IPAddress.IsLoopback address)) then
            ctx.Response.StatusCode <- 403
            do! ctx.Response.WriteAsJsonAsync({| error = "loopback-only" |}, ctx.RequestAborted)
        elif hasOrigin && (origins.Count <> 1 || not (String.Equals(origins[0], $"{ctx.Request.Scheme}://{ctx.Request.Host}", StringComparison.OrdinalIgnoreCase))) then
            ctx.Response.StatusCode <- 403
            do! ctx.Response.WriteAsJsonAsync({| error = "foreign-origin" |}, ctx.RequestAborted)
        else
            let path = ctx.Request.Path.Value |> orEmptyIfNull
            let publicPath = List.contains path ["/"; "/health"; "/ready"; "/readiness"; "/version"; "/bitnet"; "/wingen"; "/.well-known/ai-plugin.json"; "/agent-plugin/v1"; "/openapi.json"; "/plugin/logo.svg"; "/plugin/legal"]
            let legacyPost = ctx.Request.Method = "POST" && List.contains path ["/acp/resources/read"; "/acp/tools/call"; "/acp/prompts/get"; "/apim/routes/invoke"]
            if not publicPath && not legacyPost && not (this.Authorized ctx) then
                ctx.Response.StatusCode <- 401
                do! ctx.Response.WriteAsJsonAsync({| error = "unauthorized" |}, ctx.RequestAborted)
            else
                let originalAbort = ctx.RequestAborted
                use lifetime = CancellationTokenSource.CreateLinkedTokenSource(originalAbort, app.Lifetime.ApplicationStopping)
                ctx.RequestAborted <- lifetime.Token
                try
                    try do! next.Invoke ctx
                    with
                    | :? OperationCanceledException when ctx.RequestAborted.IsCancellationRequested || app.Lifetime.ApplicationStopping.IsCancellationRequested -> ()
                    | ex when not ctx.Response.HasStarted && ((ex :? ProtocolException) || (ex :? JsonException) || (ex :? ArgumentException) || (ex :? IOException)) ->
                        let code, status = match ex with :? ProtocolException as error -> error.Code, error.Status | _ -> -32602, 400
                        ctx.Response.StatusCode <- status
                        do! ctx.Response.WriteAsJsonAsync({| error = {| code = code; message = ex.Message |} |}, ctx.RequestAborted)
                finally ctx.RequestAborted <- originalAbort
    }
    static member private ReadAsync(ctx: HttpContext) = task {
        if not (ctx.Request.HasJsonContentType()) then raise (ProtocolException(-32600, "Content-Type must be application/json.", 415))
        use reader = new StreamReader(ctx.Request.Body, UTF8Encoding(false, true))
        try
            let! text = reader.ReadToEndAsync(ctx.RequestAborted)
            return ProtocolJson.Parse text
        with :? DecoderFallbackException -> return raise (ProtocolException(-32700, "Invalid UTF-8 request body."))
    }
    static member private Negotiate(request: HttpRequest) =
        if request.Headers.Accept.Count = 0 then Some "application/json"
        else
            let headers = ResizeArray<string>(request.Headers.Accept |> Seq.map orEmptyIfNull)
            match MediaTypeHeaderValue.TryParseStrictList(headers) with
            | true, (NonNull ranges) ->
                let score (media: string) =
                    let offer = MediaTypeHeaderValue.Parse(StringSegment media)
                    ranges |> Seq.filter offer.IsSubsetOf
                    |> Seq.sortByDescending (fun range -> (if range.MatchesAllTypes then 0 elif range.MatchesAllSubTypes then 1 else 2), range.Quality.GetValueOrDefault(1.0))
                    |> Seq.tryHead |> Option.map (fun range -> range.Quality.GetValueOrDefault(1.0)) |> Option.defaultValue 0.0
                let json, sse = score "application/json", score "text/event-stream"
                if sse > 0.0 && sse >= json then Some "text/event-stream" elif json > 0.0 then Some "application/json" else None
            | _ -> None
    member private _.McpDispatchAsync(request: JsonObject, token: CancellationToken, legacy: bool) : Task<JsonObject option> = task {
        if not (request.ContainsKey "id") then return None
        else
            let args = ProtocolJson.Object(request, "params")
            let! result = task {
                match ProtocolJson.Text(request, "method") with
                | "initialize" ->
                    let version = ProtocolJson.Text(args, "protocolVersion")
                    let supported = if legacy then legacyMcpVersions else mcpVersions
                    return ProtocolJson.Node {| protocolVersion = (if Array.contains version supported then version else supported[0])
                                                serverInfo = {| name = "yumlog_apim"; version = ProtocolJson.Version |}
                                                capabilities = {| tools = {| listChanged = false |}; resources = {| subscribe = false; listChanged = false |}; prompts = {| listChanged = false |} |} |}
                | "ping" -> return JsonObject() :> JsonNode
                | "tools/list" -> return ProtocolJson.ObjectOf ["tools", operations.Tools()] :> JsonNode
                | "resources/list" -> return ProtocolJson.ObjectOf ["resources", operations.Resources()] :> JsonNode
                | "prompts/list" -> return ProtocolJson.ObjectOf ["prompts", operations.Prompts()] :> JsonNode
                | "resources/read" ->
                    let uri = ProtocolJson.Text(args, "uri")
                    return ProtocolJson.Node {| contents = [| {| uri = uri; mimeType = "application/json"; text = operations.ReadResource(uri).ToJsonString() |} |] |}
                | "prompts/get" -> return operations.GetPrompt(ProtocolJson.Text(args, "name"), ProtocolJson.Object(args, "arguments"))
                | "tools/call" ->
                    try
                        let! value = operations.InvokeAsync(ProtocolJson.Text(args, "name"), ProtocolJson.Object(args, "arguments"), token)
                        return ProtocolJson.Node {| content = [| {| ``type`` = "text"; text = value.ToJsonString() |} |]; isError = OperationRegistry.ExecutionStatus(value) = "failed" |}
                    with :? ProtocolException as ex when ex.Code <> -32602 && ex.Code <> -32601 ->
                        return ProtocolJson.Node {| content = [| {| ``type`` = "text"; text = ex.Message |} |]; isError = true |}
                | _ -> return raise (ProtocolException(-32601, "Unknown MCP method."))
            }
            return Some (ProtocolJson.Result(request["id"], result))
    }
    static member private WriteEventAsync(ctx: HttpContext, name: string, data: string, token: CancellationToken) = task {
        do! ctx.Response.WriteAsync($"event: {name}\ndata: {data}\n\n", token)
        do! ctx.Response.Body.FlushAsync(token)
    }
    member private _.McpAsync(ctx: HttpContext) = task {
        match ProtocolHost.Negotiate ctx.Request with
        | None -> ctx.Response.StatusCode <- 406
        | Some media ->
            let mutable request: JsonObject option = None
            let! response = task {
                try
                    let supplied, versions = ctx.Request.Headers.TryGetValue "MCP-Protocol-Version"
                    if supplied && (versions.Count <> 1 || not (Array.contains versions[0] mcpVersions)) then raise (ProtocolException(-32600, "Unsupported MCP-Protocol-Version."))
                    let! parsed = ProtocolHost.ReadAsync ctx
                    request <- Some parsed
                    ProtocolJson.ValidateRequest parsed
                    return! this.McpDispatchAsync(parsed, ctx.RequestAborted, false)
                with
                | ex when (ex :? ProtocolException) || (ex :? JsonException) ->
                    let code, status = match ex with :? ProtocolException as error -> error.Code, error.Status | _ -> -32700, 400
                    ctx.Response.StatusCode <- status
                    return Some (ProtocolJson.Error(request |> Option.map (fun r -> r["id"]) |> Option.defaultValue null, code, ex.Message))
            }
            match response with
            | None -> ctx.Response.StatusCode <- 202
            | Some response when media = "text/event-stream" ->
                ctx.Response.ContentType <- media
                ctx.Response.Headers.CacheControl <- "no-cache, no-transform"
                do! ProtocolHost.WriteEventAsync(ctx, "message", response.ToJsonString(), ctx.RequestAborted)
            | Some response -> do! ctx.Response.WriteAsJsonAsync(response, ctx.RequestAborted)
    }
    member private _.PumpAsync(ctx: HttpContext, stream: ProtocolEventStream, endpoint: string option) = task {
        use lifetime = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, app.Lifetime.ApplicationStopping)
        let token = lifetime.Token
        ctx.Response.ContentType <- "text/event-stream"
        ctx.Response.Headers.CacheControl <- "no-cache, no-transform"
        do! ctx.Response.WriteAsync(": connected\n\n", token)
        match endpoint with
        | Some value -> do! ProtocolHost.WriteEventAsync(ctx, "endpoint", value, token)
        | None -> ()
        do! ctx.Response.Body.FlushAsync(token)
        let mutable reading = true
        while reading && not token.IsCancellationRequested do
            use idle = CancellationTokenSource.CreateLinkedTokenSource(token)
            idle.CancelAfter(TimeSpan.FromSeconds(15.0))
            try
                let! available = stream.Channel.Reader.WaitToReadAsync(idle.Token)
                if not available then reading <- false
                else
                    let mutable draining = true
                    while draining do
                        match stream.Channel.Reader.TryRead() with
                        | true, message -> do! ProtocolHost.WriteEventAsync(ctx, "message", message.ToJsonString(), token)
                        | _ -> draining <- false
            with :? OperationCanceledException when not token.IsCancellationRequested ->
                do! ctx.Response.WriteAsync(": keepalive\n\n", token)
                do! ctx.Response.Body.FlushAsync(token)
    }
    member private _.LegacyStreamAsync(ctx: HttpContext) = task {
        if ProtocolHost.Negotiate ctx.Request <> Some "text/event-stream" then ctx.Response.StatusCode <- 406
        else
            let stream = ProtocolEventStream()
            let id = lock streams (fun () ->
                if streams.Count >= 64 then raise (ProtocolException(-32000, "SSE connection limit reached.", 429))
                let id = Guid.NewGuid().ToString("N")
                streams[id] <- stream
                id)
            try do! this.PumpAsync(ctx, stream, Some $"/message?sessionId={id}")
            finally
                streams.TryRemove id |> ignore
                stream.Channel.Writer.TryComplete() |> ignore
    }
    member private _.LegacyPostAsync(ctx: HttpContext) : Task<IResult> = task {
        let stream = match streams.TryGetValue(ctx.Request.Query["sessionId"].ToString()) with true, value -> value | _ -> raise (ProtocolException(-32002, "Unknown legacy SSE connection.", 404))
        let mutable request: JsonObject option = None
        let! response = task {
            try
                let! parsed = ProtocolHost.ReadAsync ctx
                request <- Some parsed
                ProtocolJson.ValidateRequest parsed
                return! this.McpDispatchAsync(parsed, ctx.RequestAborted, true)
            with
            | ex when (ex :? ProtocolException) || (ex :? JsonException) ->
                let code = match ex with :? ProtocolException as error -> error.Code | _ -> -32700
                return Some (ProtocolJson.Error(request |> Option.map (fun r -> r["id"]) |> Option.defaultValue null, code, ex.Message))
        }
        if response |> Option.exists (fun response -> not (stream.Channel.Writer.TryWrite response)) then raise (ProtocolException(-32000, "SSE connection is closed or backpressured.", 503))
        return Results.StatusCode(202)
    }
    member private _.AcpAsync(ctx: HttpContext) = task {
        let mutable request: JsonObject option = None
        let mutable created: AcpConnection option = None
        try
            let! parsed = ProtocolHost.ReadAsync ctx
            request <- Some parsed
            ProtocolJson.ValidateRequest parsed
            let initialize = ProtocolJson.Text(parsed, "method") = "initialize"
            if initialize && not (parsed.ContainsKey "id") then ctx.Response.StatusCode <- 202
            else
                let connection =
                    if initialize then
                        if ctx.Request.Headers.ContainsKey "X-Yumlog-ACP-Connection" then raise (ProtocolException(-32600, "Initialize must not supply an existing ACP connection header."))
                        let mutable runtime = app.Configuration["Acp:DefaultRuntime"] |> orEmptyIfNull
                        let meta = ProtocolJson.Object(ProtocolJson.Object(parsed, "params"), "_meta")
                        if meta.ContainsKey "yumlog.runtime" then runtime <- ProtocolJson.Text(meta, "yumlog.runtime")
                        let events = ProtocolEventStream()
                        let connection = bridge.Create(runtime, Func<JsonObject, Task>(fun message ->
                            if not (events.Channel.Writer.TryWrite message) then raise (IOException("ACP event stream overflow; read /acp/events."))
                            Task.CompletedTask))
                        created <- Some connection
                        acpStreams[connection.Id] <- events
                        let id = connection.Id
                        connection.Closed.Add(fun () ->
                            match acpStreams.TryRemove id with true, stream -> stream.Channel.Writer.TryComplete() |> ignore | _ -> ())
                        connection
                    else bridge.Get(ctx.Request.Headers["X-Yumlog-ACP-Connection"].ToString())
                let! result = connection.HandleAsync(parsed, ctx.RequestAborted)
                if not (parsed.ContainsKey "id") then ctx.Response.StatusCode <- 202
                else
                    ctx.Response.Headers["X-Yumlog-ACP-Connection"] <- connection.Id
                    do! ctx.Response.WriteAsJsonAsync(ProtocolJson.Result(parsed["id"], result), ctx.RequestAborted)
        with
        | ex when (ex :? ProtocolException) || (ex :? JsonException) || (ex :? IOException) ->
            match created with
            | Some connection ->
                acpStreams.TryRemove connection.Id |> ignore
                do! bridge.RemoveAsync(connection.Id)
            | None -> ()
            let code, status = match ex with :? ProtocolException as error -> error.Code, error.Status | _ -> -32700, 400
            ctx.Response.StatusCode <- status
            do! ctx.Response.WriteAsJsonAsync(ProtocolJson.Error(request |> Option.map (fun r -> r["id"]) |> Option.defaultValue null, code, ex.Message), ctx.RequestAborted)
    }
    member private _.CloseAcpAsync(ctx: HttpContext) : Task<IResult> = task {
        let id = ctx.Request.Headers["X-Yumlog-ACP-Connection"].ToString()
        bridge.Get(id) |> ignore
        match acpStreams.TryRemove id with true, stream -> stream.Channel.Writer.TryComplete() |> ignore | _ -> ()
        do! bridge.RemoveAsync(id)
        return Results.NoContent()
    }
    member private _.AcpStreamAsync(ctx: HttpContext) = task {
        let id = ctx.Request.Headers["X-Yumlog-ACP-Connection"].ToString()
        bridge.Get(id) |> ignore
        let stream = match acpStreams.TryGetValue id with true, stream -> stream | _ -> raise (ProtocolException(-32002, "Unknown ACP event connection.", 404))
        if not (stream.ClaimReader()) then raise (ProtocolException(-32600, "Only one event reader is allowed per ACP connection.", 409))
        try do! this.PumpAsync(ctx, stream, None)
        with ex ->
            acpStreams.TryRemove id |> ignore
            stream.Channel.Writer.TryComplete() |> ignore
            do! bridge.RemoveAsync(id)
            return raise ex
        acpStreams.TryRemove id |> ignore
        stream.Channel.Writer.TryComplete() |> ignore
        do! bridge.RemoveAsync(id)
    }
    member private _.Plugin(ctx: HttpContext) =
        let origin = $"{ctx.Request.Scheme}://{ctx.Request.Host}"
        ProtocolJson.Node {| schema_version = "v1"; name_for_human = "Yumlog Local Agent Plugin"; name_for_model = "yumlog_plugin"
                             description_for_human = "Local Yumlog operations, MCP resources, and Windows service diagnostics."
                             description_for_model = "Use documented local operations. executed means invoked: inspect status, providers, limitations and isError before reporting success. wingen.image provides native-first OCR, image description and configured local parser/model review; native Windows eligibility failures remain visible. Review scores are uncalibrated. The separate Foundry backend requires configuration. Never infer that ACP authentication succeeded."
                             auth = (if String.IsNullOrEmpty this.ApiKey then box {| ``type`` = "none" |} else box {| ``type`` = "user_http"; authorization_type = "bearer" |})
                             api = {| ``type`` = "openapi"; url = origin + "/openapi.json" |}; logo_url = origin + "/plugin/logo.svg"
                             contact_email = app.Configuration["Plugin:ContactEmail"] |> Option.ofObj |> Option.defaultValue "operator@localhost"
                             legal_info_url = origin + "/plugin/legal" |}
    member private _.OpenApi(ctx: HttpContext) =
        let paths = JsonObject()
        for value in operations.Tools().AsArray() do
            let tool = nonNull value
            let name = (nonNull tool["name"]).GetValue<string>()
            let responses = ProtocolJson.ObjectOf (["200", "Operation executed; response contains executed:true and result."
                                                    "400", "Invalid arguments."; "401", "API key required."; "403", "Origin, host, or write policy denied."
                                                    "404", "Unknown operation or route."; "503", "Backend unavailable or not configured."]
                                                   |> List.map (fun (status, description) -> status, (ProtocolJson.Node {| description = description |} : JsonNode | null)))
            paths["/api/operations/" + name] <- ProtocolJson.ObjectOf ["post", ProtocolJson.ObjectOf [
                "operationId", ProtocolJson.Node(name.Replace('.', '_')); "summary", ProtocolJson.Clone tool["description"]
                "requestBody", ProtocolJson.ObjectOf ["required", ProtocolJson.Node true; "content", ProtocolJson.ObjectOf ["application/json", ProtocolJson.ObjectOf ["schema", ProtocolJson.Clone tool["inputSchema"]]]]
                "responses", responses]]
        ProtocolJson.ObjectOf ["openapi", ProtocolJson.Node "3.1.0"; "info", ProtocolJson.Node {| title = "Yumlog Agent Plugin API"; version = ProtocolJson.Version |}
                               "servers", ProtocolJson.Node [| {| url = $"{ctx.Request.Scheme}://{ctx.Request.Host}" |} |]; "paths", paths
                               "components", ProtocolJson.Parse """{"securitySchemes":{"bearerAuth":{"type":"http","scheme":"bearer"}}}"""
                               "security", (if String.IsNullOrEmpty this.ApiKey then JsonArray() else ProtocolJson.ArrayOf [ProtocolJson.ObjectOf ["bearerAuth", JsonArray()]] )]
    static member Configure(builder: WebApplicationBuilder) =
        let urls = builder.Configuration["urls"] |> Option.ofObj |> Option.defaultValue "http://127.0.0.1:5118"
        for url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries) do
            match Uri.TryCreate(url, UriKind.Absolute) with
            | true, (NonNull origin) when ProtocolHost.LocalHost origin.Host && origin.Scheme = "http" && origin.AbsolutePath = "/" && origin.Query.Length = 0 && origin.Fragment.Length = 0 && origin.UserInfo.Length = 0 -> ()
            | _ -> invalidOp "APIM must bind exclusively to HTTP loopback origins."
        if builder.Configuration.GetSection("Kestrel:Endpoints").Exists() then invalidOp "Use --urls for APIM bindings; Kestrel endpoint overrides are not allowed."
        builder.WebHost.UseUrls(urls) |> ignore
        builder.WebHost.ConfigureKestrel(fun options -> options.Limits.MaxRequestBodySize <- Nullable(int64 ProtocolJson.MaxBytes)) |> ignore
        builder.Services.AddSingleton<AcpBridge>() |> ignore
        builder.Services.AddHostedService<AcpBridge>(fun provider -> provider.GetRequiredService<AcpBridge>()) |> ignore
        if builder.Configuration.GetValue("Service:StopOnStdinClose", false) then builder.Services.AddHostedService<ProtocolStdinLifetime>() |> ignore
    static member Map(app: WebApplication, operations: OperationRegistry) =
        let host = ProtocolHost(app, operations)
        app.Use(Func<HttpContext, RequestDelegate, Task>(fun ctx next -> host.GuardAsync(ctx, next))) |> ignore
        app.MapPost("/mcp", Func<HttpContext, Task>(fun ctx -> host.McpAsync ctx)) |> ignore
        app.MapGet("/mcp", Func<IResult>(fun () -> Results.StatusCode(405))) |> ignore
        app.MapDelete("/mcp", Func<IResult>(fun () -> Results.StatusCode(405))) |> ignore
        app.MapGet("/sse", Func<HttpContext, Task>(fun ctx -> host.LegacyStreamAsync ctx)) |> ignore
        app.MapPost("/message", Func<HttpContext, Task<IResult>>(host.LegacyPostAsync)) |> ignore
        app.MapPost("/acp", Func<HttpContext, Task>(fun ctx -> host.AcpAsync ctx)) |> ignore
        app.MapDelete("/acp", Func<HttpContext, Task<IResult>>(host.CloseAcpAsync)) |> ignore
        app.MapGet("/acp/events", Func<HttpContext, Task>(fun ctx -> host.AcpStreamAsync ctx)) |> ignore
        app.MapPost("/activity", Func<HttpContext, Task<IResult>>(fun ctx -> task {
            let! activity = ProtocolHost.ReadAsync ctx
            if ProtocolJson.Text(activity, "type") <> "message" then
                raise (ProtocolException(-32602, "Only message activities can invoke Yumlog operations."))
            let channel = ProtocolJson.Object(activity, "channelData")
            let operation = ProtocolJson.Text(channel, "operation")
            let arguments = ProtocolJson.Object(channel, "arguments")
            let! result = operations.InvokeAsync(operation, arguments, ctx.RequestAborted)
            let reply = {| operation = operation; executed = true; status = OperationRegistry.ExecutionStatus result; result = result |}
            return Results.Json(
                {| ``type`` = "message"
                   id = Guid.NewGuid().ToString("N")
                   timestamp = DateTimeOffset.UtcNow
                   serviceUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}"
                   channelId = ProtocolJson.TryValue<string> activity["channelId"] |> Option.defaultValue "directline"
                   ``from`` = {| id = "yumlog-native"; name = "Yumlog" |}
                   recipient = activity["from"]
                   conversation = activity["conversation"]
                   replyToId = activity["id"]
                   text = JsonSerializer.Serialize(reply, ProtocolJson.Options)
                   channelData = {| operation = operation; result = result |} |})
        })) |> ignore
        app.MapGet("/protocols", Func<IResult>(fun () -> Results.Json({|
            yumlog_activity = {| endpoint = "/activity"; transport = "http"; operationBinding = "channelData.operation"; argumentBinding = "channelData.arguments"; responseType = "message" |}
            yumlog_acp = {| protocol = "Agent Client Protocol"; protocolVersion = 1; stdio = "--acp --runtime NAME"; httpBridge = "/acp"; events = "/acp/events"
                            connectionHeader = "X-Yumlog-ACP-Connection"; defaultPermission = "deny"
                            configuredRuntimes = app.Configuration.GetSection("Acp:Runtimes").GetChildren() |> Seq.map (fun section -> section.Key) |> Seq.toArray |}
            yumlog_apim = {| routes = "/apim/routes"; invocation = "/apim/routes/invoke"; tools = operations.Tools() |}
            yumlog_plugin = {| manifest = "/.well-known/ai-plugin.json"; schema = "OpenAI plugin manifest v1 compatibility"; openapi = "/openapi.json" |}
            wingen_image = {| operations = [| "wingen.image.status"; "wingen.image.provision"; "wingen.image.analyze"; "wingen.image.describe" |]
                              runtime = "wingen.image"; providers = "Windows native APIs and operator-configured loopback services only"; automaticProvisioning = false
                              maxUploadBytes = ProtocolImages.MaxUploadBytes; maxFileBytes = ProtocolImages.MaxFileBytes
                              resultContract = "executed means invoked; inspect result.status, providers and native diagnostics, including partial or blocked outcomes" |}
            mcp = {| protocolVersions = mcpVersions; stateless = "/mcp"; responseFormats = [| "application/json"; "text/event-stream" |]; legacySse = "/sse"
                     legacyMessage = "/message"; legacyProtocolVersions = legacyMcpVersions; requiresSessionId = false |}
            legacy = "The /acp/resources, /acp/tools and /acp/prompts envelopes are retained legacy Adaptive Context APIs, not Agent Client Protocol." |}))) |> ignore
        app.MapGet("/.well-known/ai-plugin.json", Func<HttpContext, IResult>(fun ctx -> Results.Json(host.Plugin ctx))) |> ignore
        app.MapGet("/agent-plugin/v1", Func<HttpContext, IResult>(fun ctx -> Results.Json(host.Plugin ctx))) |> ignore
        app.MapGet("/openapi.json", Func<HttpContext, IResult>(fun ctx -> Results.Json(host.OpenApi ctx))) |> ignore
        app.MapGet("/plugin/logo.svg", Func<IResult>(fun () -> Results.Text("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"64\" height=\"64\"><rect width=\"64\" height=\"64\" rx=\"8\" fill=\"#184848\"/><text x=\"16\" y=\"46\" fill=\"white\" font-size=\"42\">Y</text></svg>", "image/svg+xml"))) |> ignore
        app.MapGet("/plugin/legal", Func<IResult>(fun () -> Results.Text("Yumlog local API. Operations run as the configured Windows service account. Only use with trusted local clients. Repository license: https://github.com/DarbotLM/yumlog ."))) |> ignore
        app.MapPost("/api/operations/{name}", Func<HttpContext, string, Task<IResult>>(fun ctx name -> task {
            let! args = ProtocolHost.ReadAsync ctx
            let! result = operations.InvokeAsync(name, args, ctx.RequestAborted)
            let status = OperationRegistry.ExecutionStatus result
            return Results.Json({| name = name; executed = true; status = status; result = result |}, statusCode = Nullable(if status = "failed" then 422 else 200))
        })) |> ignore
