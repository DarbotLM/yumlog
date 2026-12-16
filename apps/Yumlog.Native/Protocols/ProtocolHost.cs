using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Net.Http.Headers;

namespace Yumlog.Protocols;

public sealed class ProtocolHost
{
    private sealed class EventStream
    {
        public Channel<JsonObject> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<JsonObject>(64);
        public int Reader;
    }
    private readonly ConcurrentDictionary<string, EventStream> streams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, EventStream> acpStreams = new(StringComparer.Ordinal);
    private readonly WebApplication app;
    private readonly OperationRegistry operations;
    private readonly AcpBridge bridge;
    private static readonly string[] McpVersions = ["2025-06-18", "2025-03-26"];
    private static readonly string[] ConnectionMcpVersions = ["2024-11-05", .. McpVersions];

    private ProtocolHost(WebApplication app, OperationRegistry operations)
    {
        this.app = app;
        this.operations = operations;
        bridge = app.Services.GetRequiredService<AcpBridge>();
    }
    public static void Configure(WebApplicationBuilder builder)
    {
        var urls = builder.Configuration["urls"] ?? "http://127.0.0.1:5118";
        foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (!Uri.TryCreate(url, UriKind.Absolute, out var origin) || !LocalHost(origin.Host) || origin.Scheme != "http"
                || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.UserInfo.Length != 0)
                throw new InvalidOperationException("APIM must bind exclusively to HTTP loopback origins.");
        if (builder.Configuration.GetSection("Kestrel:Endpoints").Exists())
            throw new InvalidOperationException("Use --urls for APIM bindings; Kestrel endpoint overrides are not allowed.");
        builder.WebHost.UseUrls(urls);
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = ProtocolJson.MaxBytes);
        builder.Services.AddSingleton<AcpBridge>();
        builder.Services.AddHostedService(p => p.GetRequiredService<AcpBridge>());
        if (builder.Configuration.GetValue<bool>("Service:StopOnStdinClose"))
            builder.Services.AddHostedService<StdinLifetime>();
    }

    internal sealed class StdinLifetime(IHostApplicationLifetime lifetime) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (await Console.In.ReadLineAsync(stoppingToken) is not null) { }
            lifetime.StopApplication();
        }
    }
    public static void Map(WebApplication app, OperationRegistry operations)
    {
        var host = new ProtocolHost(app, operations);
        app.Use(host.GuardAsync);
        app.MapPost("/mcp", (HttpContext context) => host.McpAsync(context));
        app.MapGet("/mcp", () => Results.StatusCode(405));
        app.MapDelete("/mcp", () => Results.StatusCode(405));
        app.MapGet("/sse", (HttpContext context) => host.ConnectionStreamAsync(context));
        app.MapPost("/message", (Delegate)host.ConnectionPostAsync);
        app.MapPost("/acp", (HttpContext context) => host.AcpAsync(context));
        app.MapPost("/activity", (HttpContext context) => host.ActivityAsync(context));
        app.MapDelete("/acp", (Delegate)host.CloseAcpAsync);
        app.MapGet("/acp/events", (HttpContext context) => host.AcpStreamAsync(context));
        app.MapGet("/protocols", () => Results.Json(new
        {
            yumlog_acp = new { protocol = "Agent Client Protocol", protocolVersion = 1, stdio = "--acp --runtime NAME", httpBridge = "/acp", events = "/acp/events", connectionHeader = "X-Yumlog-ACP-Connection", defaultPermission = "deny", configuredRuntimes = app.Configuration.GetSection("Acp:Runtimes").GetChildren().Select(s => s.Key) },
            yumlog_apim = new { routes = "/apim/routes", invocation = "/apim/routes/invoke", tools = operations.Tools() },
            yumlog_plugin = new { manifest = "/.well-known/ai-plugin.json", schema = "OpenAI plugin manifest v1 compatibility", openapi = "/openapi.json" },
            yumlog_activity = new { endpoint = "/activity", transport = "http", operationBinding = "channelData.operation", argumentBinding = "channelData.arguments", responseType = "message" },
            unified_backends = new object[]
            {
                new { name = "foundry_local", root = "/foundry_local", health = "/foundry_local/_yumlog/health" },
                new { name = "ollama", root = "/ollama", health = "/ollama/_yumlog/health" },
                new { name = "omniparser", root = "/omniparser", health = "/omniparser/_yumlog/health" },
                new { name = "flowchart", root = "/flowchart", health = "/flowchart/api/runtime-config" },
                new { name = "memlm", root = "/memlm", health = "/memlm/health/live" }
            },
            local_surfaces = new object[]
            {
                new { name = "flowchart", root = "/flowchart", api = "/flowchart/api", health = "/flowchart/api/runtime-config" },
                new { name = "memlm", root = "/memlm", swagger = "/memlm/swagger/index.html", health = "/memlm/health/ready" }
            },
            wingen_image = new { operations = new[] { "wingen.image.status", "wingen.image.provision", "wingen.image.analyze", "wingen.image.describe" }, runtime = "Wingen.Image.Core", providers = "Windows native APIs and operator-configured loopback services only", automaticProvisioning = false, maxUploadBytes = ImageOperations.MaxUploadBytes, maxFileBytes = ImageOperations.MaxFileBytes, resultContract = "executed means invoked; inspect result.status, providers and native diagnostics, including partial or blocked outcomes" },
            mcp = new { protocolVersions = McpVersions, stateless = "/mcp", responseFormats = new[] { "application/json", "text/event-stream" }, connectionSse = "/sse", connectionMessage = "/message", connectionProtocolVersions = ConnectionMcpVersions, requiresSessionId = false },
            adaptive_context = "The /acp/resources, /acp/tools and /acp/prompts envelopes are Adaptive Context APIs and are distinct from Agent Client Protocol."
        }));
        app.MapGet("/.well-known/ai-plugin.json", (HttpContext ctx) => Results.Json(host.Plugin(ctx)));
        app.MapGet("/agent-plugin/v1", (HttpContext ctx) => Results.Json(host.Plugin(ctx)));
        app.MapGet("/openapi.json", (HttpContext ctx) => Results.Json(host.OpenApi(ctx)));
        app.MapGet("/plugin/logo.svg", () => Results.Text("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"64\" height=\"64\"><rect width=\"64\" height=\"64\" rx=\"8\" fill=\"#184848\"/><text x=\"16\" y=\"46\" fill=\"white\" font-size=\"42\">Y</text></svg>", "image/svg+xml"));
        app.MapGet("/plugin/legal", () => Results.Text("Yumlog local API. Operations run as the configured Windows service account. Only use with trusted local clients. Repository license: https://github.com/DarbotLM/yumlog ."));
        app.MapGet("/npu-emulator", () => NpuUiFile("index.html", "text/html"));
        app.MapGet("/npu-emulator/index.html", () => NpuUiFile("index.html", "text/html"));
        app.MapGet("/npu-emulator/main.js", () => NpuUiFile("main.js", "text/javascript"));
        app.MapGet("/npu-emulator/styles.css", () => NpuUiFile("styles.css", "text/css"));
        app.MapPost("/api/operations/{name}", async (HttpContext ctx, string name) =>
        {
            var args = await ReadAsync(ctx);
            var result = await operations.InvokeAsync(name, args, ctx.RequestAborted);
            var status = OperationRegistry.ExecutionStatus(result);
            return Results.Json(new { name, executed = true, status, result }, statusCode: status == "failed" ? 422 : 200);
        });
    }
    private static bool LocalHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
    private string? ApiKey => Environment.GetEnvironmentVariable("YUMLOG_APIM_API_KEY") is { Length: > 0 } key ? key : app.Configuration["Auth:ApiKey"];
    private bool Authorized(HttpContext ctx)
    {
        if (string.IsNullOrEmpty(ApiKey)) return true;
        var bearer = ctx.Request.Headers.Authorization.ToString();
        return EqualKey(ctx.Request.Headers["X-Yumlog-APIM-Key"].ToString(), ApiKey)
            || (bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && EqualKey(bearer[7..], ApiKey));
    }
    private static bool EqualKey(string candidate, string expected) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(candidate)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
    private async Task GuardAsync(HttpContext ctx, RequestDelegate next)
    {
        if (!LocalHost(ctx.Request.Host.Host) || ctx.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address))
        {
            ctx.Response.StatusCode = 403;
            await ctx.Response.WriteAsJsonAsync(new { error = "loopback-only" }, ctx.RequestAborted);
            return;
        }
        if (ctx.Request.Headers.TryGetValue("Origin", out var origins)
            && (origins.Count != 1 || !string.Equals(origins[0], $"{ctx.Request.Scheme}://{ctx.Request.Host}", StringComparison.OrdinalIgnoreCase)))
        {
            ctx.Response.StatusCode = 403;
            await ctx.Response.WriteAsJsonAsync(new { error = "foreign-origin" }, ctx.RequestAborted);
            return;
        }
        var path = ctx.Request.Path.Value ?? "";
        var providerPath = path.StartsWith("/omniparser", StringComparison.Ordinal)
            || path.StartsWith("/ollama", StringComparison.Ordinal)
            || path.StartsWith("/foundry_local", StringComparison.Ordinal);
        var publicPath = providerPath || LocalWebSurfaceProxy.IsPublicPath(path)
            || path is "/" or "/health" or "/ready" or "/readiness" or "/version"
            or "/.well-known/ai-plugin.json" or "/agent-plugin/v1" or "/openapi.json" or "/plugin/logo.svg"
            or "/plugin/legal" or "/npu-emulator" or "/npu-emulator/index.html"
            or "/npu-emulator/main.js" or "/npu-emulator/styles.css";
        var adaptivePost = ctx.Request.Method == "POST" && path is "/acp/resources/read" or "/acp/tools/call" or "/acp/prompts/get" or "/apim/routes/invoke";
        if (!publicPath && !adaptivePost && !Authorized(ctx))
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "unauthorized" }, ctx.RequestAborted);
            return;
        }
        var originalAbort = ctx.RequestAborted;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(originalAbort, app.Lifetime.ApplicationStopping);
        ctx.RequestAborted = lifetime.Token;
        try { await next(ctx); }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested || app.Lifetime.ApplicationStopping.IsCancellationRequested) { }
        catch (Exception ex) when (!ctx.Response.HasStarted && ex is ProtocolException or JsonException or ArgumentException or IOException)
        {
            ctx.Response.StatusCode = ex is ProtocolException p ? p.Status : 400;
            await ctx.Response.WriteAsJsonAsync(new { error = new { code = ex is ProtocolException e ? e.Code : -32602, message = ex.Message } }, ctx.RequestAborted);
        }
        finally { ctx.RequestAborted = originalAbort; }
    }
    private static async Task<JsonObject> ReadAsync(HttpContext ctx)
    {
        if (!ctx.Request.HasJsonContentType()) throw new ProtocolException(-32600, "Content-Type must be application/json.", 415);
        using var reader = new StreamReader(ctx.Request.Body, new UTF8Encoding(false, true));
        try { return ProtocolJson.Parse(await reader.ReadToEndAsync(ctx.RequestAborted)); }
        catch (DecoderFallbackException) { throw new ProtocolException(-32700, "Invalid UTF-8 request body."); }
    }

    private async Task ActivityAsync(HttpContext ctx)
    {
        var activity = await ReadAsync(ctx);
        if (ProtocolJson.Text(activity, "type") != "message")
            throw new ProtocolException(-32602, "Only message activities can invoke Yumlog operations.");
        var channelData = ProtocolJson.Object(activity, "channelData");
        var operation = ProtocolJson.Text(channelData, "operation");
        var arguments = ProtocolJson.Object(channelData, "arguments");
        var result = await operations.InvokeAsync(operation, arguments, ctx.RequestAborted);
        var response = new JsonObject
        {
            ["type"] = "message",
            ["id"] = Guid.NewGuid().ToString("N"),
            ["timestamp"] = DateTimeOffset.UtcNow,
            ["serviceUrl"] = $"{ctx.Request.Scheme}://{ctx.Request.Host}",
            ["channelId"] = activity["channelId"]?.DeepClone() ?? "directline",
            ["from"] = new JsonObject { ["id"] = "yumlog-native", ["name"] = "Yumlog" },
            ["recipient"] = activity["from"]?.DeepClone(),
            ["conversation"] = activity["conversation"]?.DeepClone(),
            ["replyToId"] = activity["id"]?.DeepClone(),
            ["text"] = JsonSerializer.Serialize(
                new
                {
                    operation,
                    executed = true,
                    status = OperationRegistry.ExecutionStatus(result),
                    result
                }),
            ["channelData"] = new JsonObject
            {
                ["operation"] = operation,
                ["result"] = result.DeepClone()
            }
        };
        await ctx.Response.WriteAsJsonAsync(response, ctx.RequestAborted);
    }

    private static IResult NpuUiFile(string name, string contentType)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "NpuEmulator", "ui", name);
        return File.Exists(path)
            ? Results.File(path, contentType)
            : Results.NotFound(new { error = "npu-emulator-ui-missing", path });
    }
    private static string? Negotiate(HttpRequest request)
    {
        if (request.Headers.Accept.Count == 0) return "application/json";
        if (!MediaTypeHeaderValue.TryParseStrictList(request.Headers.Accept, out var ranges)) return null;
        double Score(string media)
        {
            var offer = MediaTypeHeaderValue.Parse(media);
            var range = ranges.Where(offer.IsSubsetOf)
                .OrderByDescending(r => r.MatchesAllTypes ? 0 : r.MatchesAllSubTypes ? 1 : 2)
                .ThenByDescending(r => r.Quality ?? 1).FirstOrDefault();
            return range is null ? 0 : range.Quality ?? 1;
        }
        var json = Score("application/json");
        var sse = Score("text/event-stream");
        return sse > 0 && sse >= json ? "text/event-stream" : json > 0 ? "application/json" : null;
    }
    private async Task McpAsync(HttpContext ctx)
    {
        var media = Negotiate(ctx.Request);
        if (media is null) { ctx.Response.StatusCode = 406; return; }
        JsonObject? request = null;
        JsonObject? response;
        try
        {
            if (ctx.Request.Headers.TryGetValue("MCP-Protocol-Version", out var versions) && (versions.Count != 1 || !McpVersions.Contains(versions[0])))
                throw new ProtocolException(-32600, "Unsupported MCP-Protocol-Version.");
            request = await ReadAsync(ctx);
            ProtocolJson.ValidateRequest(request);
            response = await McpDispatchAsync(request, ctx.RequestAborted);
        }
        catch (Exception ex) when (ex is ProtocolException or JsonException)
        {
            ctx.Response.StatusCode = ex is ProtocolException p ? p.Status : 400;
            response = ProtocolJson.Error(request?["id"], ex is ProtocolException e ? e.Code : -32700, ex.Message);
        }
        if (response is null) { ctx.Response.StatusCode = 202; return; }
        if (media == "text/event-stream")
        {
            ctx.Response.ContentType = media;
            ctx.Response.Headers.CacheControl = "no-cache, no-transform";
            await WriteEventAsync(ctx, "message", response.ToJsonString(), ctx.RequestAborted);
        }
        else await ctx.Response.WriteAsJsonAsync(response, ctx.RequestAborted);
    }
    private async Task<JsonObject?> McpDispatchAsync(JsonObject request, CancellationToken token, bool connectionRouted = false)
    {
        if (!request.ContainsKey("id")) return null;
        var args = ProtocolJson.Object(request, "params");
        JsonNode result;
        switch (ProtocolJson.Text(request, "method"))
        {
            case "initialize":
                var version = ProtocolJson.Text(args, "protocolVersion");
                var supported = connectionRouted ? ConnectionMcpVersions : McpVersions;
                result = ProtocolJson.Node(new
                {
                    protocolVersion = supported.Contains(version) ? version : supported[0],
                    serverInfo = new { name = "yumlog_apim", version = ProtocolJson.Version },
                    capabilities = new { tools = new { listChanged = false }, resources = new { subscribe = false, listChanged = false }, prompts = new { listChanged = false } }
                });
                break;
            case "ping": result = new JsonObject(); break;
            case "tools/list": result = new JsonObject { ["tools"] = operations.Tools() }; break;
            case "resources/list": result = new JsonObject { ["resources"] = operations.Resources() }; break;
            case "prompts/list": result = new JsonObject { ["prompts"] = operations.Prompts() }; break;
            case "resources/read":
                var uri = ProtocolJson.Text(args, "uri");
                result = ProtocolJson.Node(new { contents = new[] { new { uri, mimeType = "application/json", text = operations.ReadResource(uri).ToJsonString() } } });
                break;
            case "prompts/get": result = operations.GetPrompt(ProtocolJson.Text(args, "name"), ProtocolJson.Object(args, "arguments")); break;
            case "tools/call":
                try
                {
                    var value = await operations.InvokeAsync(ProtocolJson.Text(args, "name"), ProtocolJson.Object(args, "arguments"), token);
                    result = ProtocolJson.Node(new { content = new[] { new { type = "text", text = value.ToJsonString() } }, isError = OperationRegistry.ExecutionStatus(value) == "failed" });
                }
                catch (ProtocolException ex) when (ex.Code is not (-32602 or -32601))
                {
                    result = ProtocolJson.Node(new { content = new[] { new { type = "text", text = ex.Message } }, isError = true });
                }
                break;
            default: throw new ProtocolException(-32601, "Unknown MCP method.");
        }
        return ProtocolJson.Result(request["id"], result);
    }
    private async Task ConnectionStreamAsync(HttpContext ctx)
    {
        if (Negotiate(ctx.Request) != "text/event-stream") { ctx.Response.StatusCode = 406; return; }
        string id;
        var stream = new EventStream();
        lock (streams)
        {
            if (streams.Count >= 64) throw new ProtocolException(-32000, "SSE connection limit reached.", 429);
            id = Guid.NewGuid().ToString("N");
            streams[id] = stream;
        }
        try { await PumpAsync(ctx, stream, $"/message?sessionId={id}"); }
        finally { streams.TryRemove(id, out _); stream.Channel.Writer.TryComplete(); }
    }
    private async Task<IResult> ConnectionPostAsync(HttpContext ctx)
    {
        if (!streams.TryGetValue(ctx.Request.Query["sessionId"].ToString(), out var stream)) throw new ProtocolException(-32002, "Unknown connection-routed SSE session.", 404);
        JsonObject? request = null;
        JsonObject? response;
        try
        {
            request = await ReadAsync(ctx);
            ProtocolJson.ValidateRequest(request);
            response = await McpDispatchAsync(request, ctx.RequestAborted, connectionRouted: true);
        }
        catch (Exception ex) when (ex is ProtocolException or JsonException)
        {
            response = ProtocolJson.Error(request?["id"], ex is ProtocolException p ? p.Code : -32700, ex.Message);
        }
        if (response is not null && !stream.Channel.Writer.TryWrite(response))
            throw new ProtocolException(-32000, "SSE connection is closed or backpressured.", 503);
        return Results.StatusCode(202);
    }
    private async Task AcpAsync(HttpContext ctx)
    {
        JsonObject? request = null;
        AcpConnection? connection = null;
        var created = false;
        try
        {
            request = await ReadAsync(ctx);
            ProtocolJson.ValidateRequest(request);
            if (ProtocolJson.Text(request, "method") == "initialize")
            {
                if (!request.ContainsKey("id")) { ctx.Response.StatusCode = 202; return; }
                if (ctx.Request.Headers.ContainsKey("X-Yumlog-ACP-Connection")) throw new ProtocolException(-32600, "Initialize must not supply an existing ACP connection header.");
                var runtime = app.Configuration["Acp:DefaultRuntime"] ?? "";
                var meta = ProtocolJson.Object(ProtocolJson.Object(request, "params"), "_meta");
                if (meta.ContainsKey("yumlog.runtime")) runtime = ProtocolJson.Text(meta, "yumlog.runtime");
                var events = new EventStream();
                connection = bridge.Create(runtime, message =>
                {
                    if (!events.Channel.Writer.TryWrite(message)) throw new IOException("ACP event stream overflow; read /acp/events.");
                    return Task.CompletedTask;
                });
                created = true;
                acpStreams[connection.Id] = events;
                var connectionId = connection.Id;
                connection.Closed += () =>
                {
                    if (acpStreams.TryRemove(connectionId, out var closed)) closed.Channel.Writer.TryComplete();
                };
            }
            else connection = bridge.Get(ctx.Request.Headers["X-Yumlog-ACP-Connection"].ToString());
            var result = await connection.HandleAsync(request, ctx.RequestAborted);
            if (!request.ContainsKey("id")) { ctx.Response.StatusCode = 202; return; }
            ctx.Response.Headers["X-Yumlog-ACP-Connection"] = connection.Id;
            await ctx.Response.WriteAsJsonAsync(ProtocolJson.Result(request["id"], result), ctx.RequestAborted);
        }
        catch (Exception ex) when (ex is ProtocolException or JsonException or IOException)
        {
            if (created && connection is not null)
            {
                acpStreams.TryRemove(connection.Id, out _);
                await bridge.RemoveAsync(connection.Id);
            }
            ctx.Response.StatusCode = ex is ProtocolException p ? p.Status : 400;
            await ctx.Response.WriteAsJsonAsync(ProtocolJson.Error(request?["id"], ex is ProtocolException e ? e.Code : -32700, ex.Message), ctx.RequestAborted);
        }
    }
    private async Task<IResult> CloseAcpAsync(HttpContext ctx)
    {
        var id = ctx.Request.Headers["X-Yumlog-ACP-Connection"].ToString();
        _ = bridge.Get(id);
        if (acpStreams.TryRemove(id, out var stream)) stream.Channel.Writer.TryComplete();
        await bridge.RemoveAsync(id);
        return Results.NoContent();
    }
    private async Task AcpStreamAsync(HttpContext ctx)
    {
        var id = ctx.Request.Headers["X-Yumlog-ACP-Connection"].ToString();
        _ = bridge.Get(id);
        if (!acpStreams.TryGetValue(id, out var stream)) throw new ProtocolException(-32002, "Unknown ACP event connection.", 404);
        if (Interlocked.CompareExchange(ref stream.Reader, 1, 0) != 0) throw new ProtocolException(-32600, "Only one event reader is allowed per ACP connection.", 409);
        try { await PumpAsync(ctx, stream, null); }
        finally
        {
            acpStreams.TryRemove(id, out _);
            stream.Channel.Writer.TryComplete();
            await bridge.RemoveAsync(id);
        }
    }
    private async Task PumpAsync(HttpContext ctx, EventStream stream, string? endpoint)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, app.Lifetime.ApplicationStopping);
        var token = lifetime.Token;
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache, no-transform";
        await ctx.Response.WriteAsync(": connected\n\n", token);
        if (endpoint is not null) await WriteEventAsync(ctx, "endpoint", endpoint, token);
        await ctx.Response.Body.FlushAsync(token);
        while (!token.IsCancellationRequested)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                if (!await stream.Channel.Reader.WaitToReadAsync(idle.Token)) break;
                while (stream.Channel.Reader.TryRead(out var message)) await WriteEventAsync(ctx, "message", message.ToJsonString(), token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                await ctx.Response.WriteAsync(": keepalive\n\n", token);
                await ctx.Response.Body.FlushAsync(token);
            }
        }
    }
    private static async Task WriteEventAsync(HttpContext ctx, string name, string data, CancellationToken token)
    {
        await ctx.Response.WriteAsync($"event: {name}\ndata: {data}\n\n", token);
        await ctx.Response.Body.FlushAsync(token);
    }
    private JsonNode Plugin(HttpContext ctx)
    {
        var origin = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
        return ProtocolJson.Node(new
        {
            schema_version = "v1", name_for_human = "Yumlog Local Agent Plugin", name_for_model = "yumlog_plugin",
            description_for_human = "Local Yumlog operations, MCP resources, and Windows service diagnostics.",
            description_for_model = "Use documented local operations. executed means invoked: inspect status, providers, limitations and isError before reporting success. wingen.image provides native-first OCR, image description and configured local parser/model review; native Windows eligibility failures remain visible. Review scores are uncalibrated. The separate Foundry backend requires configuration. Never infer that ACP authentication succeeded.",
            auth = string.IsNullOrEmpty(ApiKey) ? (object)new { type = "none" } : new { type = "user_http", authorization_type = "bearer" },
            api = new { type = "openapi", url = origin + "/openapi.json" },
            logo_url = origin + "/plugin/logo.svg",
            contact_email = app.Configuration["Plugin:ContactEmail"] ?? "operator@localhost",
            legal_info_url = origin + "/plugin/legal"
        });
    }
    private JsonNode OpenApi(HttpContext ctx)
    {
        var paths = new JsonObject();
        foreach (var tool in operations.Tools().AsArray())
        {
            var name = tool!["name"]!.GetValue<string>();
            paths["/api/operations/" + name] = new JsonObject
            {
                ["post"] = new JsonObject
                {
                    ["operationId"] = name.Replace('.', '_'),
                    ["summary"] = tool["description"]!.DeepClone(),
                    ["requestBody"] = new JsonObject
                    {
                        ["required"] = true,
                        ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = tool["inputSchema"]!.DeepClone() } }
                    },
                    ["responses"] = ProtocolJson.Node(new Dictionary<string, object>
                    {
                        ["200"] = new { description = "Operation executed; response contains executed:true and result." },
                        ["400"] = new { description = "Invalid arguments." }, ["401"] = new { description = "API key required." },
                        ["403"] = new { description = "Origin, host, or write policy denied." },
                        ["404"] = new { description = "Unknown operation or route." }, ["503"] = new { description = "Backend unavailable or not configured." }
                    })
                }
            };
        }
        return new JsonObject
        {
            ["openapi"] = "3.1.0", ["info"] = ProtocolJson.Node(new { title = "Yumlog Agent Plugin API", version = ProtocolJson.Version }),
            ["servers"] = ProtocolJson.Node(new[] { new { url = $"{ctx.Request.Scheme}://{ctx.Request.Host}" } }),
            ["paths"] = paths,
            ["components"] = new JsonObject { ["securitySchemes"] = new JsonObject { ["bearerAuth"] = new JsonObject { ["type"] = "http", ["scheme"] = "bearer" } } },
            ["security"] = string.IsNullOrEmpty(ApiKey) ? new JsonArray() : new JsonArray(new JsonObject { ["bearerAuth"] = new JsonArray() })
        };
    }
}
