using System.Security.Cryptography;
using System.IO.Compression;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Paperboy.Desktop.Cards;
using Paperboy.Desktop.Services;

namespace Yumlog.Protocols;

public sealed class OperationRegistry
{
    private sealed record Operation(string Name, string Description, JsonObject Schema, Func<JsonObject, CancellationToken, Task<JsonNode>> Execute);
    private readonly Dictionary<string, Operation> operations = new(StringComparer.Ordinal);
    private readonly IConfiguration configuration;
    private readonly Func<string, object> readResource;
    private readonly Func<string, JsonObject, string> getPrompt;
    private readonly JsonNode resources;
    private readonly JsonNode prompts;
    internal NpuEmulatorService Npu { get; }

    public OperationRegistry(IConfiguration configuration, object resources, object prompts,
        Func<string, object> readResource, Func<string, JsonObject, string> getPrompt)
    {
        this.configuration = configuration;
        this.resources = ProtocolJson.Node(resources);
        this.prompts = ProtocolJson.Node(prompts);
        this.readResource = readResource;
        this.getPrompt = getPrompt;
        Npu = new NpuEmulatorService(configuration);
        Add("yumlog.service.status", "Read local service protocol status.", Schema(), (a, c) =>
            Task.FromResult(ProtocolJson.Node(new { status = "ready", service = "yumlog_apim", processId = Environment.ProcessId, utc = DateTimeOffset.UtcNow })));
        Add("yumlog.file.hash", "Compute SHA-256 for a file inside operator-configured allowed roots.", Schema(("path", "string")), HashAsync);
        Add("yumlog.art.frame.read", "Read a JSON ART frame checkpoint inside allowed roots.", Schema(("path", "string")), ReadFrameAsync);
        Add("yumlog.mdkg.write", "Persist a JSON MDKG layer sample under the configured data directory (writes must be enabled).",
            Schema(("layer", "integer"), ("sample", "object")), WriteLayerAsync);
        Add("livetile.widget.render", "Render an Adaptive Card from title and text; no model execution.", Schema(("title", "string"), ("text", "string")),
            (a, c) => Task.FromResult(ProtocolJson.Node(new
            {
                type = "AdaptiveCard", version = "1.5",
                body = new[] { new { type = "TextBlock", text = ProtocolJson.Text(a, "title"), wrap = true }, new { type = "TextBlock", text = ProtocolJson.Text(a, "text"), wrap = true } }
            })));
        Add("widgetstudio.project.validate", "Validate the Widget Studio project's declared tool and route bindings.",
            Schema(("project", "object")), (a, c) => Task.FromResult(ValidateProject(a["project"]!.AsObject())));
        Add("paperboy.bundle.pack", "Pack allowlisted files using Paperboy; writes must be enabled. Output is confined to the data directory.",
            new JsonObject
            {
                ["type"] = "object", ["additionalProperties"] = false,
                ["required"] = new JsonArray("sourcePaths"),
                ["properties"] = new JsonObject { ["sourcePaths"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 100, ["items"] = new JsonObject { ["type"] = "string" } } }
            }, PackAsync);
        Add("paperboy.cards.list", "Read the installed Paperboy Agent Card catalog.", Schema(),
            (a, c) => Task.FromResult(JsonNode.Parse(AgentCardCatalog.Default.ToJson())!));
        Add("paperboy.cards.schema", "Read the installed Paperboy Agent Card schema.", Schema(),
            (a, c) => Task.FromResult(JsonNode.Parse(AgentCardCatalog.Default.SchemaJson)!));
        Add("yumlog.npu.features", "Read NPU emulator features.", Schema(),
            (a, c) => Task.FromResult(ProtocolJson.Node(Npu.Features())));
        Add("yumlog.npu.state", "Read the NPU TextRecognizer state.", Schema(),
            (a, c) => Task.FromResult(ProtocolJson.Node(Npu.State())));
        Add("yumlog.npu.ensureReady", "Probe and advance NPU emulator provisioning state without downloading a worker.", Schema(),
            (a, c) => Task.FromResult(ProtocolJson.Node(Npu.EnsureReady())));
        Add("yumlog.npu.probe", "Probe the local container runtime for the NPU emulator.", Schema(),
            (a, c) => Task.FromResult(ProtocolJson.Node(Npu.Probe())));
        Add("yumlog.npu.models", "Read the NPU emulator model catalog.", Schema(),
            (a, c) => Task.FromResult(ProtocolJson.Node(Npu.Models())));
        Add("yumlog.npu.traces", "Read the NPU emulator trace journal.", Schema(),
            (a, c) => Task.FromResult(ProtocolJson.Node(Npu.Traces())));
        Add("yumlog.npu.recognize", "Run the NPU emulator recognition contract on an image in an allowed root.",
            Schema(("imagePath", "string"), ("mode", "string"), ("trace", "boolean")),
            (a, c) => Task.FromResult(ProtocolJson.Node(Npu.Recognize(a.Deserialize<NpuEmulatorService.RecognizeRequest>(ProtocolJson.Options)
                ?? throw new ProtocolException(-32602, "Invalid NPU recognition request.")))));
        var images = new ImageOperations(configuration, this);
        Add("yumlog.ocr.analyze", "Run shared native-first image OCR on an allowlisted path, with explicit CPU fallback and provider diagnostics. Requires enabled local artifact writes; no OmniParser or model review is requested.",
            Schema(("path", "string")), (a, c) => images.AnalyzeAsync(new JsonObject
            {
                ["path"] = a["path"]!.DeepClone(), ["review"] = false, ["omniParser"] = false
            }, c));
        Add("paperboy.foundry.analyze", "Foundry inference is intentionally not exposed by this service (no outbound model calls).",
            Schema(("path", "string")), (a, c) => throw new ProtocolException(-32004, "Foundry inference is not enabled. Use the separately configured Paperboy host.", 503));
        Add("wingen.image.status", "Read Windows and operator-configured loopback image provider readiness. Does not provision, download, or run inference.",
            Schema(), images.StatusAsync);
        Add("wingen.image.provision", "Explicit Windows OCR/description model provisioning; requires WingenImage:EnableProvisioning and enabled, configured local writes. Invocation is not proof of readiness; inspect result.status and providers.",
            ImageOperations.ProvisionSchema(), images.ProvisionAsync);
        const string imageDescription = "Run the local Wingen.Image SDK with exactly one allowlisted path (up to 32 MiB) or base64 image (up to 512 KiB decoded). Requires enabled, configured local writes. Providers/endpoints/models are operator-controlled; no automatic provisioning. executed means invoked, not fully complete: inspect result.status, providers, limitations and native diagnostics. Source and full result artifacts are retained in the job directory.";
        Add("wingen.image.analyze", imageDescription, ImageOperations.AnalysisSchema(), images.AnalyzeAsync);
        Add("wingen.image.describe", "Describe using the same full analysis and provider-status contract as wingen.image.analyze. " + imageDescription,
            ImageOperations.AnalysisSchema(), images.AnalyzeAsync);
        Add("apim.route.invoke", "Dispatch a registered local route; URLs and recursive dispatch are forbidden.",
            new JsonObject
            {
                ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("route"),
                ["properties"] = new JsonObject
                {
                    ["route"] = new JsonObject { ["type"] = "string" },
                    ["arguments"] = new JsonObject { ["type"] = "object" }
                }
            }, (a, c) => InvokeRouteAsync(ProtocolJson.Text(a, "route"), ProtocolJson.Object(a, "arguments"), c));
    }

    private static JsonObject Schema(params (string Name, string Type)[] fields) => new()
    {
        ["type"] = "object", ["additionalProperties"] = false,
        ["required"] = new JsonArray(fields.Select(f => (JsonNode?)JsonValue.Create(f.Name)).ToArray()),
        ["properties"] = new JsonObject(fields.Select(f => KeyValuePair.Create<string, JsonNode?>(f.Name, new JsonObject { ["type"] = f.Type })))
    };

    private void Add(string name, string description, JsonObject schema, Func<JsonObject, CancellationToken, Task<JsonNode>> execute)
    {
        if (!operations.TryAdd(name, new(name, description, schema, execute)))
            throw new InvalidOperationException($"Duplicate operation: {name}");
    }

    public JsonNode Tools() => ProtocolJson.Node(operations.Values.Select(o => new { name = o.Name, description = o.Description, inputSchema = o.Schema }));
    public static string ExecutionStatus(JsonNode result)
    {
        if (result is JsonObject obj && obj["schema"] is JsonValue schema &&
            schema.TryGetValue<string>(out var name) && name.StartsWith("urn:wingen.image:", StringComparison.Ordinal) &&
            obj["status"] is JsonValue state && state.TryGetValue<string>(out var value))
            return value;
        return "completed";
    }
    public JsonNode Routes() => ProtocolJson.Node(operations.Keys.Where(n => n != "apim.route.invoke")
        .Select(n => new { route = "/api/operations/" + n, method = "POST", acpTool = n, authRequired = true, execution = "local" }));
    public JsonNode Resources() => resources.DeepClone();
    public JsonNode Prompts() => new JsonArray(prompts.AsArray().Select(p => (JsonNode?)new JsonObject
    {
        ["name"] = p!["name"]!.DeepClone(), ["description"] = p["description"]!.DeepClone(),
        ["arguments"] = new JsonArray(p["arguments"]!.AsArray().Select(a => (JsonNode?)new JsonObject { ["name"] = a!.DeepClone(), ["required"] = true }).ToArray())
    }).ToArray());
    public JsonNode ReadResource(string uri)
    {
        if (!resources.AsArray().Any(r => r!["uri"]!.GetValue<string>() == uri))
            throw new ProtocolException(-32002, $"Unknown resource: {uri}", 404);
        return uri switch
        {
            "acp://tools" => new JsonObject { ["tools"] = Tools() },
            "acp://apim/routes" => new JsonObject { ["routes"] = Routes() },
            _ => ProtocolJson.Node(readResource(uri))
        };
    }
    public JsonNode GetPrompt(string name, JsonObject arguments)
    {
        var prompt = prompts.AsArray().FirstOrDefault(p => p!["name"]!.GetValue<string>() == name)
            ?? throw new ProtocolException(-32602, $"Unknown prompt: {name}", 404);
        foreach (var argument in prompt["arguments"]!.AsArray()) ProtocolJson.Text(arguments, argument!.GetValue<string>());
        return ProtocolJson.Node(new { description = prompt["description"]!.GetValue<string>(), messages = new[] { new { role = "user", content = new { type = "text", text = getPrompt(name, arguments) } } } });
    }
    public async Task<JsonNode> InvokeAsync(string name, JsonObject arguments, CancellationToken token)
    {
        if (!operations.TryGetValue(name, out var operation)) throw new ProtocolException(-32601, $"Unknown tool: {name}", 404);
        ValidateArguments(operation.Schema, arguments);
        try { return await operation.Execute(arguments, token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            throw new ProtocolException(-32000, $"Local operation '{name}' failed: {ex.Message}", 500);
        }
    }
    public Task<JsonNode> InvokeRouteAsync(string route, JsonObject arguments, CancellationToken token)
    {
        if (route is "/acp/resources/read") return Task.FromResult(ReadResource(ProtocolJson.Text(arguments, "uri")));
        if (route is "/acp/prompts/get") return Task.FromResult(GetPrompt(ProtocolJson.Text(arguments, "name"), ProtocolJson.Object(arguments, "arguments")));
        if (route is "/acp/tools/call")
        {
            var name = ProtocolJson.Text(arguments, "name");
            if (name == "apim.route.invoke") throw new ProtocolException(-32602, "Recursive route dispatch is not allowed.");
            return InvokeAsync(name, ProtocolJson.Object(arguments, "arguments"), token);
        }
        const string prefix = "/api/operations/";
        if (!route.StartsWith(prefix, StringComparison.Ordinal) || route[prefix.Length..] == "apim.route.invoke")
            throw new ProtocolException(-32602, $"Unknown or recursive route: {route}", 404);
        return InvokeAsync(route[prefix.Length..], arguments, token);
    }
    private static void ValidateArguments(JsonObject schema, JsonObject args)
    {
        foreach (var key in schema["required"]!.AsArray())
            if (!args.ContainsKey(key!.GetValue<string>())) throw new ProtocolException(-32602, $"Missing argument: {key}");
        foreach (var item in args)
        {
            var property = schema["properties"]![item.Key] as JsonObject
                ?? throw new ProtocolException(-32602, $"Unknown argument: {item.Key}");
            var valid = property["type"]!.GetValue<string>() switch
            {
                "string" => item.Value is JsonValue s && s.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text),
                "integer" => item.Value is JsonValue i && i.TryGetValue<int>(out _),
                "boolean" => item.Value is JsonValue b && b.TryGetValue<bool>(out _),
                "object" => item.Value is JsonObject,
                "array" => item.Value is JsonArray array && array.Count is > 0 and <= 100 && array.All(v => v is JsonValue j && j.TryGetValue<string>(out var t) && !string.IsNullOrWhiteSpace(t)),
                _ => false
            };
            if (!valid) throw new ProtocolException(-32602, $"Invalid argument type or value: {item.Key}");
            if (property["enum"] is JsonArray values && !values.Any(v => JsonNode.DeepEquals(v, item.Value)))
                throw new ProtocolException(-32602, $"Unsupported argument value: {item.Key}");
            if (item.Value is JsonValue value)
            {
                if (value.TryGetValue<int>(out var number)
                    && ((property["minimum"] is JsonValue minimum && number < minimum.GetValue<int>())
                        || (property["maximum"] is JsonValue maximum && number > maximum.GetValue<int>())))
                    throw new ProtocolException(-32602, $"Argument is outside its supported range: {item.Key}");
                if (value.TryGetValue<string>(out var text) && property["maxLength"] is JsonValue length && text.Length > length.GetValue<int>())
                    throw new ProtocolException(-32602, $"Argument exceeds its maximum length: {item.Key}");
            }
        }
        if (schema["oneOf"] is JsonArray alternatives
            && alternatives.Count(option => option!["required"]!.AsArray().All(key => args.ContainsKey(key!.GetValue<string>()))) != 1)
            throw new ProtocolException(-32602, "Supply exactly one of path or imageBase64.");
    }
    internal static string AllowedPath(string path, IEnumerable<string> roots, bool directory = false)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0)
            throw new ProtocolException(-32602, "An absolute local path without alternate data streams is required.");
        var full = Path.GetFullPath(path);
        if (!roots.Any(r => full.Equals(Path.GetFullPath(r).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new ProtocolException(-32602, "Path is outside the operator-configured allowed roots.");
        for (var current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new ProtocolException(-32602, "Reparse points are not permitted in allowed paths.");
        if (directory ? !Directory.Exists(full) : !File.Exists(full)) throw new ProtocolException(-32602, "The configured local path does not exist.");
        return full;
    }
    internal string ReadPath(string path) => AllowedPath(path, configuration.GetSection("Protocols:AllowedRoots").Get<string[]>() ?? []);
    private async Task<JsonNode> HashAsync(JsonObject args, CancellationToken token)
    {
        var path = ReadPath(ProtocolJson.Text(args, "path"));
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, token);
        return ProtocolJson.Node(new { path, algorithm = "SHA256", hash = Convert.ToHexStringLower(hash), bytes = stream.Length });
    }
    private async Task<JsonNode> ReadFrameAsync(JsonObject args, CancellationToken token)
    {
        var path = ReadPath(ProtocolJson.Text(args, "path"));
        if (new FileInfo(path).Length > ProtocolJson.MaxBytes) throw new ProtocolException(-32602, "Frame exceeds 1 MiB.");
        return ProtocolJson.Parse(await File.ReadAllTextAsync(path, token));
    }
    internal string WriteDirectory()
    {
        if (!configuration.GetValue<bool>("Protocols:EnableWrites")) throw new ProtocolException(-32003, "Local writes are disabled by the operator.", 403);
        var path = configuration["Protocols:DataDirectory"];
        if (string.IsNullOrWhiteSpace(path)) throw new ProtocolException(-32004, "Protocols:DataDirectory must be configured before enabling writes.", 503);
        return AllowedPath(path, [path], directory: true);
    }
    private async Task<JsonNode> WriteLayerAsync(JsonObject args, CancellationToken token)
    {
        var layer = args["layer"]!.GetValue<int>();
        if (layer is < 1 or > 10) throw new ProtocolException(-32602, "MDKG layer must be in the range 1..10.");
        var path = Path.Combine(WriteDirectory(), $"mdkg-{Guid.NewGuid():N}.json");
        var sample = ProtocolJson.Node(new { schema = "urn:yumlog:mdkg:sample:v1", layer, createdUtc = DateTimeOffset.UtcNow, sample = args["sample"] });
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await System.Text.Json.JsonSerializer.SerializeAsync(file, sample, cancellationToken: token);
        return ProtocolJson.Node(new { path, layer, written = true });
    }
    private JsonNode ValidateProject(JsonObject project)
    {
        var errors = new List<string>();
        if (project["name"] is not JsonValue n || !n.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name)) errors.Add("name is required.");
        if (project["bindings"] is not JsonArray bindings) errors.Add("bindings must be an array.");
        else foreach (var binding in bindings)
        {
            if (binding is not JsonObject b || b["tool"] is not JsonValue t || !t.TryGetValue<string>(out var tool) || !operations.ContainsKey(tool))
                errors.Add("Each binding must identify a registered tool.");
        }
        return ProtocolJson.Node(new { valid = errors.Count == 0, validation = "local-tool-bindings-v1", errors });
    }
    private async Task<JsonNode> PackAsync(JsonObject args, CancellationToken token)
    {
        var output = Path.Combine(WriteDirectory(), $"paperboy-{Guid.NewGuid():N}.paperboy.zip");
        var paths = args["sourcePaths"]!.AsArray().Select(v => ReadPath(v!.GetValue<string>())).ToArray();
        var result = await new PaperboyBundleService().CreateBundleAsync(paths, output, CompressionLevel.Optimal,
            includeHidden: false, overwrite: false, tossDestination: null, cancellationToken: token);
        return ProtocolJson.Node(result);
    }
}
