namespace Yumlog.Native

open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Text.Json
open System.Text.Json.Nodes

type internal ProtocolException(code: int, message: string, ?status: int) =
    inherit Exception(message)
    member _.Code = code
    member _.Status = defaultArg status 400

module internal ProtocolJson =
    [<Literal>]
    let MaxBytes = 1024 * 1024
    let Options = JsonSerializerOptions(JsonSerializerDefaults.Web)
    let Version = (Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>() |> nonNull).InformationalVersion.Split('+')[0]
    let Node value = JsonSerializer.SerializeToNode(value, Options) |> nonNull
    let ObjectOf (fields: (string * (JsonNode | null)) list) =
        JsonObject(fields |> Seq.map (fun (key, value) -> KeyValuePair(key, value)))
    let ArrayOf (values: seq<JsonNode | null>) = JsonArray(values |> Seq.toArray)
    let Clone (value: JsonNode | null) : JsonNode | null =
        match value with null -> null | node -> node.DeepClone()
    let TryValue<'T> (value: JsonNode | null) : 'T option =
        match value with
        | :? JsonValue as scalar ->
            let mutable result = Unchecked.defaultof<'T>
            if scalar.TryGetValue<'T>(&result) then Some result else None
        | _ -> None
    let Text (value: JsonObject, name: string) =
        match TryValue<string> value[name] with
        | Some text when not (String.IsNullOrWhiteSpace text) -> text
        | _ -> raise (ProtocolException(-32602, $"'{name}' must be a non-empty string."))
    let Object (value: JsonObject, name: string) =
        match value[name] with
        | null -> JsonObject()
        | :? JsonObject as result -> result
        | _ -> raise (ProtocolException(-32602, $"'{name}' must be an object."))
    let private ValidId value =
        match TryValue<string> value, TryValue<int64> value with
        | Some _, _ | _, Some _ -> Clone value
        | _ -> null
    let Result (id: JsonNode | null, result: JsonNode) =
        ObjectOf ["jsonrpc", Node "2.0"; "id", Clone id; "result", result.DeepClone()]
    let Error (id: JsonNode | null, code: int, message: string) =
        ObjectOf ["jsonrpc", Node "2.0"; "id", ValidId id; "error", Node {| code = code; message = message |}]
    let rec private ValidateStrings (element: JsonElement) =
        try
            match element.ValueKind with
            | JsonValueKind.String -> element.GetString() |> ignore
            | JsonValueKind.Object ->
                for property in element.EnumerateObject() do
                    property.Name |> ignore
                    ValidateStrings property.Value
            | JsonValueKind.Array -> for item in element.EnumerateArray() do ValidateStrings item
            | _ -> ()
        with :? InvalidOperationException -> raise (JsonException("Invalid Unicode in JSON."))
    let Parse (text: string) =
        use doc = JsonDocument.Parse(text, JsonDocumentOptions(AllowDuplicateProperties = false, MaxDepth = 64))
        ValidateStrings doc.RootElement
        match JsonNode.Parse(doc.RootElement.GetRawText()) with
        | :? JsonObject as result -> result
        | _ -> raise (ProtocolException(-32600, "Expected one JSON object, not a batch."))
    let ValidateRequest (request: JsonObject) =
        if TryValue<string> request["jsonrpc"] <> Some "2.0"
           || (TryValue<string> request["method"] |> Option.forall String.IsNullOrWhiteSpace)
           || (request.ContainsKey("id") && isNull (ValidId request["id"]))
           || (request.ContainsKey("params") && not (request["params"] :? JsonObject)) then
            raise (ProtocolException(-32600, "Invalid JSON-RPC 2.0 request."))

module internal ProtocolPaths =
    let AllowedPath (path: string, roots: seq<string>, directory: bool) =
        if not (Path.IsPathFullyQualified path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0 then
            raise (ProtocolException(-32602, "An absolute local path without alternate data streams is required."))
        let full = Path.GetFullPath path
        if not (roots |> Seq.exists (fun root ->
            full.Equals(Path.GetFullPath(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath root) + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) then
            raise (ProtocolException(-32602, "Path is outside the operator-configured allowed roots."))
        let mutable current = full
        while not (String.IsNullOrEmpty current) do
            if (File.Exists current || Directory.Exists current) && (File.GetAttributes current).HasFlag(FileAttributes.ReparsePoint) then
                raise (ProtocolException(-32602, "Reparse points are not permitted in allowed paths."))
            current <- Path.GetDirectoryName current |> orEmptyIfNull
        if not (if directory then Directory.Exists full else File.Exists full) then
            raise (ProtocolException(-32602, "The configured local path does not exist."))
        full
