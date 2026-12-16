using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace Yumlog.Protocols;

public static class LocalWebSurfaceProxy
{
    private static readonly string[] HopByHop =
    [
        "connection", "keep-alive", "proxy-authenticate", "proxy-authorization",
        "te", "trailer", "transfer-encoding", "upgrade"
    ];

    private static readonly string[] Methods =
    [
        HttpMethods.Get, HttpMethods.Head, HttpMethods.Post, HttpMethods.Put,
        HttpMethods.Patch, HttpMethods.Delete, HttpMethods.Options
    ];

    public static void Map(WebApplication app)
    {
        var flowchartApi = Origin(app.Configuration, "Backends:FlowchartApi:Origin", "http://127.0.0.1:3001");
        var memLm = Origin(app.Configuration, "Backends:MemLm:Origin", "http://127.0.0.1:5093");
        var flowchartRoot = Path.Combine(AppContext.BaseDirectory, "FlowchartUI");
        if (!Directory.Exists(flowchartRoot))
            throw new InvalidOperationException($"Embedded Flowchart UI was not found: {flowchartRoot}");
        var flowchartFiles = new PhysicalFileProvider(flowchartRoot);
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        app.UseDefaultFiles(new DefaultFilesOptions
        {
            FileProvider = flowchartFiles,
            RequestPath = "/flowchart"
        });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = flowchartFiles,
            RequestPath = "/flowchart",
            ServeUnknownFileTypes = false
        });

        app.MapGet(
            "/flowchart/api/runtime-config",
            () => Results.Json(new
            {
                features = new { bringYourOwnAI = false },
                ai = new
                {
                    model = "gpt-6-astra",
                    apiFormat = "responses",
                    deployment = "qwen3-0.6b-generic-cpu:4",
                    configured = true,
                    provider = "foundry_local",
                    endpoint = "/foundry_local/v1"
                }
            }));
        app.MapPost(
            "/flowchart/api/openai",
            (HttpContext context) => ForwardFlowchartAiAsync(client, context));
        app.MapMethods(
            "/flowchart/api/{**suffix}",
            Methods,
            (HttpContext context) =>
            {
                var suffix = context.Request.RouteValues["suffix"]?.ToString() ?? "";
                return ForwardAsync(client, context, flowchartApi, "/api/" + suffix, "flowchart-api");
            });

        app.MapMethods(
            "/memlm",
            Methods,
            (HttpContext context) => ForwardAsync(client, context, memLm, "/swagger/index.html", "memlm", RewriteMemoryResponseAsync));
        app.MapMethods(
            "/memlm/{**suffix}",
            Methods,
            (HttpContext context) =>
            {
                var suffix = context.Request.RouteValues["suffix"]?.ToString();
                var path = string.IsNullOrEmpty(suffix) ? "/swagger/index.html" : "/" + suffix;
                return ForwardAsync(client, context, memLm, path, "memlm", RewriteMemoryResponseAsync);
            });

        app.Lifetime.ApplicationStopped.Register(() =>
        {
            client.Dispose();
            flowchartFiles.Dispose();
        });
    }

    public static bool IsPublicPath(string path) =>
        path.StartsWith("/flowchart", StringComparison.Ordinal)
        || path.StartsWith("/memlm", StringComparison.Ordinal);

    private static bool IsPath(string path, string prefix) =>
        path.Equals(prefix, StringComparison.Ordinal)
        || path.StartsWith(prefix + "/", StringComparison.Ordinal);

    private static Uri Origin(IConfiguration configuration, string key, string fallback)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
            value = fallback;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var origin)
            || origin.Scheme != Uri.UriSchemeHttp
            || !IsLoopback(origin.Host)
            || origin.AbsolutePath != "/"
            || !string.IsNullOrEmpty(origin.UserInfo)
            || !string.IsNullOrEmpty(origin.Query)
            || !string.IsNullOrEmpty(origin.Fragment))
        {
            throw new InvalidOperationException($"{key} must be an HTTP loopback origin without credentials, path, query, or fragment.");
        }

        return origin;
    }

    private static bool IsLoopback(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

    private static async Task<IResult> ForwardFlowchartAiAsync(HttpClient client, HttpContext context)
    {
        JsonObject envelope;
        try
        {
            var body = JsonNode.Parse(await new StreamReader(context.Request.Body, Encoding.UTF8).ReadToEndAsync(context.RequestAborted));
            envelope = body as JsonObject
         ?? throw new JsonException("The Flowchart AI request body must be an object.");
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            return Results.Json(new { error = new { code = "invalid_request", message = error.Message } }, statusCode: 400);
        }

        if (envelope["body"] is not JsonObject payload)
            return Results.Json(new { error = new { code = "invalid_request", message = "body is required." } }, statusCode: 400);
        var model = payload["model"]?.GetValue<string>() ?? "qwen3-0.6b-generic-cpu:4";
        var sourceMessages = payload["messages"] as JsonArray ?? payload["input"] as JsonArray;
        if (sourceMessages is null)
            return Results.Json(new { error = new { code = "invalid_request", message = "input or messages is required." } }, statusCode: 400);

        var messages = new JsonArray(sourceMessages.Select(ConvertMessage).ToArray());
        var request = new JsonObject
        {
            ["model"] = model,
            ["messages"] = messages,
            ["stream"] = false
        };
        var maxTokens = payload["max_output_tokens"]?.GetValue<int?>()
            ?? payload["max_completion_tokens"]?.GetValue<int?>()
            ?? payload["max_tokens"]?.GetValue<int?>();
        if (maxTokens is > 0) request["max_tokens"] = maxTokens;

        var target = new UriBuilder(context.Request.Scheme, context.Request.Host.Host, context.Request.Host.Port ?? 5118)
        {
            Path = "/foundry_local/v1/chat/completions"
        }.Uri;
        using var upstreamRequest = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json")
        };
        using var response = await client.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        var responseBody = await response.Content.ReadAsStringAsync(context.RequestAborted);
        if (!response.IsSuccessStatusCode)
            return Results.Text(responseBody, response.Content.Headers.ContentType?.ToString() ?? "application/json", statusCode: (int)response.StatusCode);

        var completion = JsonNode.Parse(responseBody) as JsonObject;
        var message = completion?["choices"]?[0]?["message"] as JsonObject;
        var text = message?["content"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(text))
            text = message?["reasoning_content"]?.GetValue<string>() ?? "";
        var usage = completion?["usage"] as JsonObject;
        var converted = new JsonObject
        {
            ["id"] = completion?["id"]?.DeepClone() ?? JsonValue.Create(Guid.NewGuid().ToString("n")),
            ["object"] = "response",
            ["model"] = model,
            ["output_text"] = text,
            ["output"] = new JsonArray(new JsonObject
            {
         ["type"] = "message",
         ["role"] = "assistant",
         ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text })
            }),
            ["usage"] = new JsonObject
            {
         ["input_tokens"] = usage?["prompt_tokens"]?.DeepClone() ?? JsonValue.Create(0),
         ["output_tokens"] = usage?["completion_tokens"]?.DeepClone() ?? JsonValue.Create(0),
         ["total_tokens"] = usage?["total_tokens"]?.DeepClone() ?? JsonValue.Create(0)
            }
        };
        return Results.Text(converted.ToJsonString(), "application/json; charset=utf-8");
    }

    private static JsonObject ConvertMessage(JsonNode? value)
    {
        var message = value as JsonObject
            ?? throw new JsonException("Flowchart messages must be objects.");
        var converted = message.DeepClone().AsObject();
        if (converted["content"] is JsonArray parts)
        {
            var content = new JsonArray();
            foreach (var part in parts)
            {
         if (part is not JsonObject item) continue;
         if (item["type"]?.GetValue<string>() == "input_text")
             content.Add(new JsonObject { ["type"] = "text", ["text"] = item["text"]?.DeepClone() });
         else if (item["type"]?.GetValue<string>() == "input_image")
             content.Add(new JsonObject
             {
                 ["type"] = "image_url",
                 ["image_url"] = new JsonObject { ["url"] = item["image_url"]?.DeepClone() }
             });
         else
             content.Add(item.DeepClone());
            }
            converted["content"] = content;
        }
        return converted;
    }

    private static async Task<IResult> ForwardAsync(
        HttpClient client,
        HttpContext context,
        Uri origin,
        string path,
        string surface,
        Func<HttpResponseMessage, HttpResponse, CancellationToken, Task<bool>>? rewrite = null)
    {
        var target = new UriBuilder(origin)
        {
            Path = path,
            Query = context.Request.QueryString.HasValue
                ? context.Request.QueryString.Value![1..]
                : ""
        };
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target.Uri);
        if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0)
            request.Content = new StreamContent(context.Request.Body);
        CopyRequestHeaders(context.Request, request);

        try
        {
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;
            CopyResponseHeaders(response, context.Response);
            if (context.Request.Method == HttpMethods.Head)
                return Results.Empty;

            if (rewrite is not null && await rewrite(response, context.Response, context.RequestAborted))
                return Results.Empty;

            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
            return Results.Empty;
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(
                new { error = "backend-timeout", surface },
                statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (HttpRequestException error)
        {
            return Results.Json(
                new { error = "backend-unavailable", surface, message = error.Message },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static void CopyRequestHeaders(HttpRequest source, HttpRequestMessage target)
    {
        foreach (var header in source.Headers)
        {
            if (HopByHop.Contains(header.Key, StringComparer.OrdinalIgnoreCase)
                || header.Key.Equals("host", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("content-length", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("accept-encoding", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!target.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray())
                && target.Content is not null)
            {
                target.Content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
        }
    }

    private static void CopyResponseHeaders(HttpResponseMessage source, HttpResponse target)
    {
        foreach (var header in source.Headers)
        {
            if (HopByHop.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
                continue;
            var values = header.Value.ToArray();
            if (header.Key.Equals("location", StringComparison.OrdinalIgnoreCase)
                && values.Length == 1
                && values[0].StartsWith("/swagger", StringComparison.Ordinal))
            {
                values[0] = "/memlm" + values[0];
            }
            target.Headers[header.Key] = new StringValues(values);
        }
        foreach (var header in source.Content.Headers)
        {
            if (!HopByHop.Contains(header.Key, StringComparer.OrdinalIgnoreCase)
                && !header.Key.Equals("content-length", StringComparison.OrdinalIgnoreCase))
            {
                target.Headers[header.Key] = new StringValues(header.Value.ToArray());
            }
        }
    }

    private static async Task<bool> RewriteMemoryResponseAsync(
        HttpResponseMessage source,
        HttpResponse target,
        CancellationToken cancellationToken)
    {
        var mediaType = source.Content.Headers.ContentType?.MediaType;
        if (mediaType is not "text/html" and not "application/javascript" and not "text/javascript" and not "application/json")
            return false;

        var content = await source.Content.ReadAsStringAsync(cancellationToken);
        if (source.RequestMessage?.RequestUri?.AbsolutePath == "/openapi/v1.json")
        {
            var document = JsonNode.Parse(content) as JsonObject;
            if (document is null)
                return false;
            document["servers"] = new JsonArray(new JsonObject { ["url"] = "/memlm" });
            content = document.ToJsonString();
            target.ContentType = "application/json; charset=utf-8";
        }
        else
        {
            content = content.Replace("\"/openapi/v1.json\"", "\"/memlm/openapi/v1.json\"", StringComparison.Ordinal);
        }

        target.Headers.ContentLength = Encoding.UTF8.GetByteCount(content);
        await target.WriteAsync(content, cancellationToken);
        return true;
    }
}
