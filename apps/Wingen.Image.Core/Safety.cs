using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Wingen.Image;

internal static class Safety
{
    internal const int MaxBytes = 32 * 1024 * 1024;
    internal const long MaxPixels = 100_000_000;
    internal const int MaxCells = 262144;
    internal const int MaxTags = 8192;
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string TagId(string provider, string sha, string label, Bounds bounds) =>
        provider + "-" + Hash(Encoding.UTF8.GetBytes(Json.Write(new { sha, label, bounds })))[..20];

    internal static Uri Endpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme != "http" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || uri.AbsolutePath.TrimEnd('/') is not ("" or "/omniparser" or "/ollama")
            || !IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address)
            || !IPAddress.IsLoopback(address))
            throw new ArgumentException("Endpoints must be HTTP loopback IP origins, optionally using the Yumlog /omniparser or /ollama facade path; DNS names, credentials, other paths and redirects are not accepted.");
        var builder = new UriBuilder(uri)
        {
            Path = uri.AbsolutePath.TrimEnd('/') + "/"
        };
        return builder.Uri;
    }

    internal static void ValidateRequest(ImageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.GridCellSize < 1 || request.GridCellSize > 1024)
            throw new ArgumentException("GridCellSize must be between 1 and 1024.");
        Endpoint(request.OmniParserEndpoint);
        Endpoint(request.LocalModelEndpoint);
        if (string.IsNullOrWhiteSpace(request.LocalModel) || request.LocalModel.Length > 256 || request.LocalModel.Any(char.IsControl))
            throw new ArgumentException("LocalModel must be a nonempty local model identifier of at most 256 characters.");
        // Ollama can route explicitly cloud-marked model names remotely; never request those.
        if (request.LocalModel.Contains("cloud", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Cloud model identifiers are not allowed.");
    }

    internal static long CellCount(int width, int height, int size) =>
        ((long)width + size - 1) / size * (((long)height + size - 1) / size);

    internal static void Dimensions(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels)
            throw new InvalidDataException("Image exceeds the 100-megapixel limit or has invalid dimensions.");
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[65536];
        while (true)
        {
            int count = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (count == 0) break;
            if (buffer.Length + count > maximum) throw new InvalidDataException($"Payload exceeds {maximum} bytes.");
            await buffer.WriteAsync(chunk.AsMemory(0, count), token).ConfigureAwait(false);
        }
        return buffer.ToArray();
    }

    internal static async Task<JsonDocument> HttpJsonAsync(Uri endpoint, string path, object? body,
        int maxBytes, CancellationToken token)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri(endpoint, path));
        if (body is not null) request.Content = new StringContent(Json.Write(body), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400) throw new HttpRequestException("Loopback service redirect refused.");
        if (!response.IsSuccessStatusCode)
        {
            string detail = "";
            try
            {
                using var errorBody = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                detail = Encoding.UTF8.GetString(await ReadBoundedAsync(errorBody, 16384, token).ConfigureAwait(false));
            }
            catch (InvalidDataException) { detail = "Service error body exceeds the 16 KiB diagnostic limit."; }
            throw new HttpRequestException($"Loopback service returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {detail}", null, response.StatusCode);
        }
        if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("Service response exceeds the size limit.");
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return JsonDocument.Parse(await ReadBoundedAsync(stream, maxBytes, token).ConfigureAwait(false),
            new JsonDocumentOptions { MaxDepth = 48 });
    }

    internal static Bounds NormalizedBounds(JsonElement box, int width, int height, List<string> diagnostics)
    {
        if (box.ValueKind != JsonValueKind.Array || box.GetArrayLength() != 4) throw new InvalidDataException("bbox must contain four normalized coordinates.");
        var v = box.EnumerateArray().Select(e => e.GetDouble()).ToArray();
        if (v.Any(n => !double.IsFinite(n)) || v[2] <= v[0] || v[3] <= v[1])
            throw new InvalidDataException("bbox coordinates must be finite and ordered.");
        if (v.Any(n => n < 0 || n > 1))
        {
            diagnostics.Add("OmniParser bbox outside [0,1] clipped to the source image.");
            v = v.Select(n => Math.Clamp(n, 0, 1)).ToArray();
        }
        var bounds = new Bounds(v[0] * width, v[1] * height, (v[2] - v[0]) * width, (v[3] - v[1]) * height);
        if (!bounds.IsValid(width, height)) throw new InvalidDataException("bbox has no valid source-pixel area after clipping.");
        return bounds;
    }

    internal static string Text(JsonElement element, string property, int maximum = 16384)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Missing or invalid string '{property}'.");
        var text = value.GetString()!;
        if (text.Length > maximum) throw new InvalidDataException($"'{property}' exceeds the {maximum}-character limit.");
        return text;
    }

    internal static byte[] ValidatePng(string encoded, int expectedWidth, int expectedHeight)
    {
        if (encoded.Length > MaxBytes * 4L / 3 + 4) throw new InvalidDataException("Annotated PNG exceeds 32 MiB.");
        byte[] bytes = Convert.FromBase64String(encoded);
        if (bytes.Length < 24 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException("Annotated image is not PNG.");
        int width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        int height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        Dimensions(width, height);
        if (width != expectedWidth || height != expectedHeight)
            throw new InvalidDataException("Annotated PNG dimensions do not match the source image.");
        using var stream = new MemoryStream(bytes, false);
        using var image = System.Drawing.Image.FromStream(stream, false, true);
        using var decoded = new Bitmap(image);
        return bytes;
    }
}

internal sealed class SourceImage : IDisposable
{
    private readonly MemoryStream stream;
    private readonly System.Drawing.Image image;
    internal byte[] Bytes { get; }
    internal Bitmap Bitmap { get; }
    internal Source Source { get; }
    private SourceImage(string path, byte[] bytes)
    {
        Bytes = bytes;
        stream = new(bytes, false);
        image = System.Drawing.Image.FromStream(stream, false, true);
        try
        {
            Safety.Dimensions(image.Width, image.Height);
            if (image.RawFormat.Guid != ImageFormat.Png.Guid && image.RawFormat.Guid != ImageFormat.Jpeg.Guid
                && image.RawFormat.Guid != ImageFormat.Bmp.Guid && image.RawFormat.Guid != ImageFormat.Gif.Guid
                && image.RawFormat.Guid != ImageFormat.Tiff.Guid)
                throw new InvalidDataException("Only raster PNG, JPEG, BMP, GIF and TIFF images are supported.");
            Bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(Bitmap))
            {
                graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                graphics.DrawImage(image, new Rectangle(0, 0, image.Width, image.Height), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
            }
            Source = new(path, Safety.Hash(bytes), image.Width, image.Height);
        }
        catch { image.Dispose(); stream.Dispose(); throw; }
    }
    internal static async Task<SourceImage> LoadAsync(string path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("InputPath is required.");
        path = Path.GetFullPath(path);
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (file.Length > Safety.MaxBytes) throw new InvalidDataException("Input image exceeds 32 MiB.");
        return new SourceImage(path, await Safety.ReadBoundedAsync(file, Safety.MaxBytes, token).ConfigureAwait(false));
    }
    internal byte[] CanonicalPng()
    {
        using var output = new MemoryStream();
        Bitmap.Save(output, ImageFormat.Png);
        if (output.Length > Safety.MaxBytes) throw new InvalidDataException("Canonical inference image exceeds 32 MiB.");
        return output.ToArray();
    }
    public void Dispose() { Bitmap.Dispose(); image.Dispose(); stream.Dispose(); }
}

internal sealed class ArtifactWriter
{
    private readonly string directory;
    private readonly string source;
    internal static readonly string[] Names =
    [
        "image-analysis.json", "ocr.json", "description.json", "omniparser.json", "omniparser-annotated.png",
        "review.json", "review-raw.json", "review-overview.png", "bitdotatlas.json", "transparentoverlay.png", "UIreconstructioncontext.json"
    ];
    internal ArtifactWriter(string output, string input)
    {
        directory = Path.GetFullPath(output);
        source = Path.GetFullPath(input);
        for (var entry = new DirectoryInfo(directory); entry is not null; entry = entry.Parent)
            if (entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0 &&
                !CloudPaths.IsResidentCloudDirectory(entry.FullName, entry.Attributes))
                throw new IOException("Output through links or unavailable cloud directories is refused.");
        foreach (var name in Names)
        {
            string path = Path.Combine(directory, name);
            if (string.Equals(path, source, StringComparison.OrdinalIgnoreCase) || File.Exists(path) || Directory.Exists(path))
                throw new IOException($"Refusing to overwrite an existing artifact or input: {path}. Use a fresh output directory.");
        }
    }
    internal Artifact Json(string kind, string name, object value) => Bytes(kind, name, Encoding.UTF8.GetBytes(Wingen.Image.Json.Write(value)));
    internal Artifact Bytes(string kind, string name, byte[] bytes)
    {
        if (!Names.Contains(name, StringComparer.Ordinal)) throw new ArgumentException("Unknown artifact name.");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        if (string.Equals(path, source, StringComparison.OrdinalIgnoreCase)) throw new IOException("Cannot overwrite source.");
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) output.Write(bytes);
        return new(kind, path, Safety.Hash(bytes));
    }
}
