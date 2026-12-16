using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Wingen.Image;

namespace Yumlog.Protocols;

internal sealed class ImageOperations(IConfiguration configuration, OperationRegistry registry)
{
    internal const int MaxUploadBytes = 512 * 1024;
    internal const int MaxFileBytes = 32 * 1024 * 1024;
    private const int MaxBase64Characters = ((MaxUploadBytes + 2) / 3) * 4;

    internal static JsonObject ProvisionSchema() => new()
    {
        ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("feature"),
        ["properties"] = new JsonObject
        {
            ["feature"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("ocr", "description", "all") }
        }
    };

    internal static JsonObject AnalysisSchema() => new()
    {
        ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray(),
        ["oneOf"] = new JsonArray(
            new JsonObject { ["required"] = new JsonArray("path") },
            new JsonObject { ["required"] = new JsonArray("imageBase64") }),
        ["properties"] = new JsonObject
        {
            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Absolute file inside Protocols:AllowedRoots, readable by the service account; up to 32 MiB." },
            ["imageBase64"] = new JsonObject
            {
                ["type"] = "string", ["maxLength"] = MaxBase64Characters, ["contentEncoding"] = "base64",
                ["description"] = "Canonical base64 raster image, no data URI or whitespace; at most 512 KiB decoded. SDK validates the actual image format."
            },
            ["fileName"] = new JsonObject { ["type"] = "string", ["maxLength"] = 128, ["description"] = "Optional upload display basename only; never used as a storage path. Only valid with imageBase64." },
            ["gridCellSize"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 1024, ["default"] = 8 },
            ["review"] = new JsonObject { ["type"] = "boolean", ["description"] = "May disable local review; cannot enable an operator-disabled provider. Defaults to operator policy." },
            ["omniParser"] = new JsonObject { ["type"] = "boolean", ["description"] = "May disable OmniParser; cannot enable an operator-disabled provider. Defaults to operator policy." }
        }
    };

    internal async Task<JsonNode> StatusAsync(JsonObject args, CancellationToken token)
    {
        var result = Result(await WingenImageRuntime.StatusJsonAsync(Request(), token));
        result["servicePolicy"] = ProtocolJson.Node(new
        {
            enableProvisioning = configuration.GetValue<bool>("WingenImage:EnableProvisioning"),
            enableWrites = configuration.GetValue<bool>("Protocols:EnableWrites"),
            dataDirectoryConfigured = !string.IsNullOrWhiteSpace(configuration["Protocols:DataDirectory"]),
            maxUploadBytes = MaxUploadBytes, maxFileBytes = MaxFileBytes, maxRequestBytes = ProtocolJson.MaxBytes,
            automaticProvisioning = false
        });
        return result;
    }

    internal async Task<JsonNode> ProvisionAsync(JsonObject args, CancellationToken token)
    {
        if (!configuration.GetValue<bool>("WingenImage:EnableProvisioning"))
            throw new ProtocolException(-32003, "Windows model provisioning is disabled by the operator (WingenImage:EnableProvisioning).", 403);
        _ = registry.WriteDirectory();
        return Result(await WingenImageRuntime.ProvisionJsonAsync(args["feature"]!.GetValue<string>(), token));
    }

    internal async Task<JsonNode> AnalyzeAsync(JsonObject args, CancellationToken token)
    {
        var dataDirectory = registry.WriteDirectory();
        var request = Request();
        request.GridCellSize = args["gridCellSize"]?.GetValue<int>() ?? 8;
        request.EnableLocalReview = ProviderEnabled(args, "review", request.EnableLocalReview);
        request.EnableOmniParser = ProviderEnabled(args, "omniParser", request.EnableOmniParser);
        var fileName = args["fileName"]?.GetValue<string>();
        if (fileName is not null && (args.ContainsKey("path") || fileName is "." or ".."
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || fileName.Any(char.IsControl)
            || fileName.EndsWith('.') || fileName.EndsWith(' ')))
            throw new ProtocolException(-32602, "fileName must be a display basename without path characters, and is only valid with imageBase64.");

        string? inputPath = null;
        byte[]? upload = null;
        if (args.ContainsKey("path"))
        {
            inputPath = registry.ReadPath(args["path"]!.GetValue<string>());
            if (new FileInfo(inputPath).Length > MaxFileBytes)
                throw new ProtocolException(-32602, "Input image exceeds 32 MiB.");
        }
        else
        {
            var encoded = args["imageBase64"]!.GetValue<string>();
            if (encoded.Length > MaxBase64Characters)
                throw new ProtocolException(-32602, "imageBase64 exceeds the 512 KiB decoded upload limit.");
            try { upload = Convert.FromBase64String(encoded); }
            catch (FormatException) { throw new ProtocolException(-32602, "imageBase64 must be canonical base64, without a data URI or whitespace."); }
            if (upload.Length == 0 || upload.Length > MaxUploadBytes || Convert.ToBase64String(upload) != encoded)
                throw new ProtocolException(-32602, "imageBase64 must be canonical base64, without whitespace, and contain 1..524288 decoded bytes.");
        }

        token.ThrowIfCancellationRequested();
        var imageRoot = CreateDirectory(dataDirectory, "WingenImage");
        var jobId = Guid.NewGuid().ToString("N");
        var jobDirectory = CreateDirectory(imageRoot, jobId);
        if (upload is not null)
        {
            // Fixed storage names preserve the original bytes; format detection belongs to the SDK.
            inputPath = Path.Combine(CreateDirectory(jobDirectory, "source"), "input.png");
            await using var file = new FileStream(inputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await file.WriteAsync(upload, token);
        }
        request.InputPath = inputPath!;
        request.OutputDirectory = CreateDirectory(jobDirectory, "result");
        var result = Result(await WingenImageRuntime.AnalyzeJsonAsync(request, token));
        result["job"] = ProtocolJson.Node(new
        {
            id = jobId, sourceKind = upload is null ? "allowed-path" : "upload",
            inputPath, fileName, outputDirectory = request.OutputDirectory
        });
        return result;
    }

    private static bool ProviderEnabled(JsonObject args, string name, bool enabled)
    {
        if (args[name] is null) return enabled;
        var requested = args[name]!.GetValue<bool>();
        if (requested && !enabled)
            throw new ProtocolException(-32004, $"The '{name}' provider is disabled in operator WingenImage configuration.", 503);
        return requested;
    }

    private ImageRequest Request()
    {
        var model = configuration["WingenImage:LocalModel"] ?? "qwen3-vl:2b-instruct";
        if (string.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(char.IsControl)
            || model.Contains("cloud", StringComparison.OrdinalIgnoreCase))
            throw new ProtocolException(-32004, "WingenImage:LocalModel must identify an installed local, non-cloud model.", 503);
        return new ImageRequest
        {
            OmniParserEndpoint = Endpoint("OmniParserEndpoint", "http://127.0.0.1:5118/omniparser"),
            LocalModelEndpoint = Endpoint("LocalModelEndpoint", "http://127.0.0.1:5118/ollama"),
            LocalModel = model,
            EnableOmniParser = configuration.GetValue("WingenImage:EnableOmniParser", true),
            EnableLocalReview = configuration.GetValue("WingenImage:EnableLocalReview", true),
            ProvisionWindowsModels = false
        };
    }

    private string Endpoint(string name, string fallback)
    {
        var value = configuration[$"WingenImage:{name}"] ?? fallback;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            throw new ProtocolException(-32004, $"WingenImage:{name} must be an HTTP loopback IP origin, optionally with the Yumlog facade path, without credentials, query or fragment.", 503);
        var permittedPath = (name == "OmniParserEndpoint" && uri.AbsolutePath.TrimEnd('/') == "/omniparser")
            || (name == "LocalModelEndpoint" && uri.AbsolutePath.TrimEnd('/') == "/ollama")
            || uri.AbsolutePath == "/";
        if (uri.Scheme != "http"
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || !permittedPath
            || !IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) || !IPAddress.IsLoopback(address))
            throw new ProtocolException(-32004, $"WingenImage:{name} must be an HTTP loopback IP origin, optionally with the Yumlog facade path, without credentials, query or fragment.", 503);
        return uri.AbsoluteUri.TrimEnd('/');
    }

    private static string CreateDirectory(string parent, string name)
    {
        var path = Path.Combine(parent, name);
        if (Directory.Exists(path)) return OperationRegistry.AllowedPath(path, [parent], directory: true);
        Directory.CreateDirectory(path);
        return OperationRegistry.AllowedPath(path, [parent], directory: true);
    }

    // Keep SDK status, providers, native diagnostics and full artifact references unchanged.
    private static JsonObject Result(string json) => JsonNode.Parse(json) as JsonObject
        ?? throw new ProtocolException(-32000, "Wingen.Image returned an invalid result object.", 502);
}
