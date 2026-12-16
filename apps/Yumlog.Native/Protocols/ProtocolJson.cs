using System.Text.Json;
using System.Text.Json.Nodes;
using System.Reflection;

namespace Yumlog.Protocols;

internal sealed class ProtocolException(int code, string message, int status = 400) : Exception(message)
{
    public int Code { get; } = code;
    public int Status { get; } = status;
}

internal static class ProtocolJson
{
    public const int MaxBytes = 1024 * 1024;
    public static string Version { get; } = typeof(ProtocolJson).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value, Options)!;
    public static JsonObject Result(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result.DeepClone()
    };
    public static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = ValidId(id)?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };
    private static JsonNode? ValidId(JsonNode? id) =>
        id is JsonValue value && (value.TryGetValue<string>(out _) || value.TryGetValue<long>(out _)) ? id : null;
    public static string Text(JsonObject obj, string name, bool required = true)
    {
        if (obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
            return text;
        if (!required && obj[name] is null) return "";
        throw new ProtocolException(-32602, $"'{name}' must be a non-empty string.");
    }
    public static JsonObject Object(JsonObject obj, string name) =>
        obj[name] is null ? new() : obj[name] as JsonObject
            ?? throw new ProtocolException(-32602, $"'{name}' must be an object.");

    public static JsonObject Parse(string text)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 64 });
        ValidateStrings(doc.RootElement);
        return JsonNode.Parse(doc.RootElement.GetRawText()) as JsonObject
            ?? throw new ProtocolException(-32600, "Expected one JSON object, not a batch.");
    }
    private static void ValidateStrings(JsonElement element)
    {
        try
        {
            if (element.ValueKind == JsonValueKind.String) _ = element.GetString();
            else if (element.ValueKind == JsonValueKind.Object)
                foreach (var property in element.EnumerateObject()) { _ = property.Name; ValidateStrings(property.Value); }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) ValidateStrings(item);
        }
        catch (InvalidOperationException) { throw new JsonException("Invalid Unicode in JSON."); }
    }

    public static void ValidateRequest(JsonObject request)
    {
        if (request["jsonrpc"] is not JsonValue v || !v.TryGetValue<string>(out var version) || version != "2.0"
            || request["method"] is not JsonValue method || !method.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name)
            || (request.ContainsKey("id") && ValidId(request["id"]) is null)
            || (request.ContainsKey("params") && request["params"] is not JsonObject))
            throw new ProtocolException(-32600, "Invalid JSON-RPC 2.0 request.");
    }
}
