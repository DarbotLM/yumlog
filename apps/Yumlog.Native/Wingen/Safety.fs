namespace Wingen.Image

open System
open System.Buffers.Binary
open System.Drawing
open System.Drawing.Imaging
open System.IO
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module internal Safety =
    [<Literal>]
    let MaxBytes = 32 * 1024 * 1024

    [<Literal>]
    let MaxPixels = 100_000_000L

    [<Literal>]
    let MaxCells = 262144

    [<Literal>]
    let MaxTags = 8192

    let Hash(bytes: byte array) =
        Convert.ToHexStringLower(SHA256.HashData(bytes))

    let TagId(provider: string, sha: string, label: string, bounds: Bounds) =
        provider
        + "-"
        + Hash(Encoding.UTF8.GetBytes(Json.Write({| sha = sha; label = label; bounds = bounds |}))).Substring(0, 20)

    let Endpoint(endpoint: string) =
        let valid =
            match Uri.TryCreate(endpoint, UriKind.Absolute) with
            | true, (NonNull uri) ->
                let address =
                    match IPAddress.TryParse(uri.Host.Trim([| '['; ']' |])) with
                    | true, (NonNull value) -> Some value
                    | _ -> None

                uri.Scheme = "http"
                && uri.UserInfo.Length = 0
                && uri.Query.Length = 0
                && uri.Fragment.Length = 0
                && uri.AbsolutePath = "/"
                && Option.exists IPAddress.IsLoopback address
            | _ -> false

        if not valid then
            raise (
                ArgumentException(
                    "Endpoints must be plain HTTP loopback IP origins (e.g. http://127.0.0.1:8004); DNS names, credentials, paths and redirects are not accepted."))

        Uri(endpoint, UriKind.Absolute)

    let ValidateRequest(request: ImageRequest) =
        if isNull (box request) then
            raise (ArgumentNullException("request"))
        if request.GridCellSize < 1 || request.GridCellSize > 1024 then
            raise (ArgumentException("GridCellSize must be between 1 and 1024."))
        Endpoint(request.OmniParserEndpoint) |> ignore
        Endpoint(request.LocalModelEndpoint) |> ignore
        if String.IsNullOrWhiteSpace(request.LocalModel)
           || request.LocalModel.Length > 256
           || Seq.exists Char.IsControl request.LocalModel then
            raise (ArgumentException("LocalModel must be a nonempty local model identifier of at most 256 characters."))
        if request.LocalModel.Contains("cloud", StringComparison.OrdinalIgnoreCase) then
            raise (ArgumentException("Cloud model identifiers are not allowed."))

    let CellCount(width: int, height: int, size: int) =
        ((int64 width + int64 size - 1L) / int64 size)
        * ((int64 height + int64 size - 1L) / int64 size)

    let Dimensions(width: int, height: int) =
        if width <= 0 || height <= 0 || int64 width * int64 height > MaxPixels then
            raise (InvalidDataException("Image exceeds the 100-megapixel limit or has invalid dimensions."))

    let ReadBoundedAsync(stream: Stream, maximum: int, token: CancellationToken) : Task<byte array> =
        task {
            use buffer = new MemoryStream()
            let chunk = Array.zeroCreate<byte> 65536
            let mutable completed = false
            while not completed do
                let! count = stream.ReadAsync(Memory<byte>(chunk), token)
                if count = 0 then
                    completed <- true
                else
                    if buffer.Length + int64 count > int64 maximum then
                        raise (InvalidDataException($"Payload exceeds {maximum} bytes."))
                    do! buffer.WriteAsync(ReadOnlyMemory(chunk, 0, count), token)
            return buffer.ToArray()
        }

    let HttpJsonAsync(endpoint: Uri, path: string, body: obj | null, maxBytes: int, token: CancellationToken) : Task<JsonDocument> =
        task {
            use handler =
                new HttpClientHandler(AllowAutoRedirect = false, UseProxy = false, UseCookies = false)
            use client = new HttpClient(handler)
            client.Timeout <- Timeout.InfiniteTimeSpan
            use request =
                new HttpRequestMessage(
                    (if isNull body then HttpMethod.Get else HttpMethod.Post),
                    Uri(endpoint, path))
            if not (isNull body) then
                request.Content <- new StringContent(Json.Write(body), Encoding.UTF8, "application/json")
            use! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            if int response.StatusCode >= 300 && int response.StatusCode < 400 then
                raise (HttpRequestException("Loopback service redirect refused."))
            if not response.IsSuccessStatusCode then
                let mutable detail = ""
                try
                    use! errorBody = response.Content.ReadAsStreamAsync(token)
                    let! bytes = ReadBoundedAsync(errorBody, 16384, token)
                    detail <- Encoding.UTF8.GetString(bytes)
                with :? InvalidDataException ->
                    detail <- "Service error body exceeds the 16 KiB diagnostic limit."
                raise (
                    HttpRequestException(
                        $"Loopback service returned HTTP {int response.StatusCode} ({response.ReasonPhrase}). {detail}",
                        null,
                        response.StatusCode))
            match response.Content.Headers.ContentLength with
            | length when length.HasValue && length.Value > int64 maxBytes ->
                raise (InvalidDataException("Service response exceeds the size limit."))
            | _ -> ()
            use! stream = response.Content.ReadAsStreamAsync(token)
            let! bytes = ReadBoundedAsync(stream, maxBytes, token)
            return JsonDocument.Parse(bytes, JsonDocumentOptions(MaxDepth = 48))
        }

    let NormalizedBounds(box: JsonElement, width: int, height: int, diagnostics: ResizeArray<string>) =
        if box.ValueKind <> JsonValueKind.Array || box.GetArrayLength() <> 4 then
            raise (InvalidDataException("bbox must contain four normalized coordinates."))
        let values = box.EnumerateArray() |> Seq.map (fun value -> value.GetDouble()) |> Seq.toArray
        if values |> Array.exists (Double.IsFinite >> not) || values[2] <= values[0] || values[3] <= values[1] then
            raise (InvalidDataException("bbox coordinates must be finite and ordered."))
        let values =
            if values |> Array.exists (fun value -> value < 0.0 || value > 1.0) then
                diagnostics.Add("OmniParser bbox outside [0,1] clipped to the source image.")
                values |> Array.map (fun value -> Math.Clamp(value, 0.0, 1.0))
            else
                values
        let bounds =
            Bounds(
                values[0] * float width,
                values[1] * float height,
                (values[2] - values[0]) * float width,
                (values[3] - values[1]) * float height)
        if not (bounds.IsValid(width, height)) then
            raise (InvalidDataException("bbox has no valid source-pixel area after clipping."))
        bounds

    let Text(element: JsonElement, property: string, maximum: int) =
        let mutable value = Unchecked.defaultof<JsonElement>
        if not (element.TryGetProperty(property, &value)) || value.ValueKind <> JsonValueKind.String then
            raise (InvalidDataException($"Missing or invalid string '{property}'."))
        let text = value.GetString() |> Option.ofObj |> Option.defaultValue ""
        if text.Length > maximum then
            raise (InvalidDataException($"'{property}' exceeds the {maximum}-character limit."))
        text

    let ValidatePng(encoded: string, expectedWidth: int, expectedHeight: int) =
        if int64 encoded.Length > int64 MaxBytes * 4L / 3L + 4L then
            raise (InvalidDataException("Annotated PNG exceeds 32 MiB."))
        let bytes = Convert.FromBase64String(encoded)
        let signature = [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
        if bytes.Length < 24 || not (bytes.AsSpan(0, 8).SequenceEqual(signature)) then
            raise (InvalidDataException("Annotated image is not PNG."))
        let width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4))
        let height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4))
        Dimensions(width, height)
        if width <> expectedWidth || height <> expectedHeight then
            raise (InvalidDataException("Annotated PNG dimensions do not match the source image."))
        use stream = new MemoryStream(bytes, false)
        use image = Image.FromStream(stream, false, true)
        use decoded = new Bitmap(image)
        bytes

[<Sealed>]
type internal SourceImage private (path: string, bytes: byte array) =
    let stream = new MemoryStream(bytes, false)
    let image = Image.FromStream(stream, false, true)
    let bitmap =
        try
            Safety.Dimensions(image.Width, image.Height)
            if image.RawFormat.Guid <> ImageFormat.Png.Guid
               && image.RawFormat.Guid <> ImageFormat.Jpeg.Guid
               && image.RawFormat.Guid <> ImageFormat.Bmp.Guid
               && image.RawFormat.Guid <> ImageFormat.Gif.Guid
               && image.RawFormat.Guid <> ImageFormat.Tiff.Guid then
                raise (InvalidDataException("Only raster PNG, JPEG, BMP, GIF and TIFF images are supported."))
            let value = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb)
            use graphics = Graphics.FromImage(value)
            graphics.CompositingMode <- Drawing2D.CompositingMode.SourceCopy
            graphics.DrawImage(
                image,
                Rectangle(0, 0, image.Width, image.Height),
                0.0f,
                0.0f,
                float32 image.Width,
                float32 image.Height,
                GraphicsUnit.Pixel)
            value
        with _ ->
            image.Dispose()
            stream.Dispose()
            reraise()

    let source = Source(path, Safety.Hash(bytes), image.Width, image.Height)

    member _.Bytes = bytes
    member _.Bitmap = bitmap
    member _.Source = source

    static member LoadAsync(path: string, token: CancellationToken) : Task<SourceImage> =
        task {
            if String.IsNullOrWhiteSpace(path) then
                raise (ArgumentException("InputPath is required."))
            let fullPath = Path.GetFullPath(path)
            use file =
                new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true)
            if file.Length > int64 Safety.MaxBytes then
                raise (InvalidDataException("Input image exceeds 32 MiB."))
            let! bytes = Safety.ReadBoundedAsync(file, Safety.MaxBytes, token)
            return new SourceImage(fullPath, bytes)
        }

    member _.CanonicalPng() =
        use output = new MemoryStream()
        bitmap.Save(output, ImageFormat.Png)
        if output.Length > int64 Safety.MaxBytes then
            raise (InvalidDataException("Canonical inference image exceeds 32 MiB."))
        output.ToArray()

    interface IDisposable with
        member _.Dispose() =
            bitmap.Dispose()
            image.Dispose()
            stream.Dispose()

[<Sealed>]
type internal ArtifactWriter(output: string, input: string) =
    static let names =
        [| "image-analysis.json"
           "ocr.json"
           "description.json"
           "omniparser.json"
           "omniparser-annotated.png"
           "review.json"
           "review-raw.json"
           "review-overview.png"
           "bitdotatlas.json"
           "transparentoverlay.png"
           "UIreconstructioncontext.json" |]

    let directory = Path.GetFullPath(output)
    let source = Path.GetFullPath(input)

    do
        let mutable entry: DirectoryInfo | null = DirectoryInfo(directory)
        while not (isNull entry) do
            let current = nonNull entry
            if current.Exists
               && current.Attributes.HasFlag(FileAttributes.ReparsePoint)
               && not (CloudPaths.IsResidentCloudDirectory(current.FullName, current.Attributes)) then
                raise (IOException("Output through links or unavailable cloud directories is refused."))
            entry <- current.Parent

        for name in names do
            let path = Path.Combine(directory, name)
            if String.Equals(path, source, StringComparison.OrdinalIgnoreCase) || File.Exists(path) || Directory.Exists(path) then
                raise (IOException($"Refusing to overwrite an existing artifact or input: {path}. Use a fresh output directory."))

    static member Names = names

    member this.Json<'T>(kind: string, name: string, value: 'T) : Artifact =
        this.Bytes(kind, name, Encoding.UTF8.GetBytes(Json.Write(value)))

    member _.Bytes(kind: string, name: string, bytes: byte array) =
        if not (Array.contains name names) then
            invalidArg "name" "Unknown artifact name."
        Directory.CreateDirectory(directory) |> ignore
        let path = Path.Combine(directory, name)
        if String.Equals(path, source, StringComparison.OrdinalIgnoreCase) then
            raise (IOException("Cannot overwrite source."))
        use file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
        file.Write(bytes, 0, bytes.Length)
        Artifact(kind, path, Safety.Hash(bytes))
