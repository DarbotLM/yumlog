using System.Drawing;
using System.Drawing.Imaging;

namespace Wingen.Image;

internal sealed class AtlasCell(int column, int row, Bounds bounds, int[] rgba, double luminance,
    double contrast, double edge, double compressedLuminance)
{
    public int Column { get; set; } = column;
    public int Row { get; set; } = row;
    public Bounds Bounds { get; set; } = bounds;
    public int[] Rgba { get; set; } = rgba;
    public double Luminance { get; set; } = luminance;
    public double LocalContrast { get; set; } = contrast;
    public double Edge { get; set; } = edge;
    public double CompressedLuminance { get; set; } = compressedLuminance;
    public List<string> TagIds { get; set; } = [];
}
internal sealed class Atlas
{
    public string Schema => "urn:wingen.image:bitdot-atlas:v1";
    public string SourceImageSha256 { get; set; } = "";
    public int CellSize { get; set; }
    public int Columns { get; set; }
    public int Rows { get; set; }
    public long CoveredPixels { get; set; }
    public double Coverage { get; set; }
    public string CoverageKind => "geometric-source-pixel-coverage-not-semantic-accuracy";
    public object Axes { get; } = new { x = "source pixels, left to right", y = "source pixels, top to bottom", origin = "top-left", orientation = "first decoded frame, EXIF orientation not applied" };
    public object Encoding { get; } = new
    {
        method = "native-pixel-grid-average-v1",
        rgba = "RGBA channel means quantized to nearest multiple of 8, clamped to 0..255; alpha is measured separately",
        luminance = "mean (0.2126*R+0.7152*G+0.0722*B)/255 on encoded sRGB bytes; not physical HDR luminance",
        localContrast = "cell maximum minus minimum encoded-byte luminance",
        edge = "mean absolute luminance difference to right/down source neighbors (including cell boundaries)",
        dynamicRangeCompression = "log(1+9*luminance)/log(10); inverse=(10^value-1)/9",
        terminology = "An inverse-HDR semantic-image view means this explicitly reversible display-luminance mapping plus evidence layers, not recovered HDR or a time-frequency transform.",
        reconstruction = "Approximate cell palette reconstruction; not pixel-perfect and not a codec-quality claim."
    };
    public string[] MetadataLayers => ["pixelMeasurements", "providerObservations", "localModelReview", "evidenceFlipcards"];
    public List<AtlasCell> Cells { get; set; } = [];
    public object[] Regions { get; set; } = [];
    public object[] Palette { get; set; } = [];
}

internal static class BitdotAtlas
{
    private static double Luma(byte b, byte g, byte r) => (.2126 * r + .7152 * g + .0722 * b) / 255;
    private static int Quantize(double channel) => Math.Clamp((int)Math.Round(channel / 8, MidpointRounding.AwayFromZero) * 8, 0, 255);
    internal static unsafe Atlas Build(SourceImage image, int cellSize, IReadOnlyList<Tag> tags, CancellationToken token)
    {
        int width = image.Source.Width, height = image.Source.Height;
        if (cellSize is < 1 or > 1024 || Safety.CellCount(width, height, cellSize) > Safety.MaxCells)
            throw new InvalidDataException("Atlas exceeds 262144 cells. Specify a larger GridCellSize (1..1024); cells are never silently dropped.");
        var atlas = new Atlas
        {
            SourceImageSha256 = image.Source.Sha256, CellSize = cellSize,
            Columns = (width + cellSize - 1) / cellSize, Rows = (height + cellSize - 1) / cellSize
        };
        var pixels = image.Bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var palette = new Dictionary<string, (int[] Rgba, long Pixels)>();
        try
        {
            for (int gy = 0; gy < atlas.Rows; gy++)
            {
                token.ThrowIfCancellationRequested();
                for (int gx = 0; gx < atlas.Columns; gx++)
                {
                    int x = gx * cellSize, y = gy * cellSize, w = Math.Min(cellSize, width - x), h = Math.Min(cellSize, height - y);
                    long count = (long)w * h;
                    double sr = 0, sg = 0, sb = 0, sa = 0, sl = 0, lo = 1, hi = 0, se = 0;
                    long edges = 0;
                    for (int yy = y; yy < y + h; yy++)
                    {
                        byte* line = (byte*)pixels.Scan0 + yy * pixels.Stride;
                        for (int xx = x; xx < x + w; xx++)
                        {
                            byte* p = line + xx * 4;
                            sb += p[0]; sg += p[1]; sr += p[2]; sa += p[3];
                            double l = Luma(p[0], p[1], p[2]);
                            sl += l; lo = Math.Min(lo, l); hi = Math.Max(hi, l);
                            if (xx + 1 < width) { se += Math.Abs(l - Luma(p[4], p[5], p[6])); edges++; }
                            if (yy + 1 < height)
                            {
                                byte* q = p + pixels.Stride;
                                se += Math.Abs(l - Luma(q[0], q[1], q[2])); edges++;
                            }
                        }
                    }
                    int[] rgba = [Quantize(sr / count), Quantize(sg / count), Quantize(sb / count), Quantize(sa / count)];
                    double mean = sl / count;
                    atlas.Cells.Add(new(gx, gy, new(x, y, w, h), rgba, Math.Round(mean, 6), Math.Round(hi - lo, 6),
                        Math.Round(edges > 0 ? se / edges : 0, 6), Math.Round(Math.Log(1 + 9 * mean) / Math.Log(10), 6)));
                    atlas.CoveredPixels += count;
                    string key = string.Join(",", rgba);
                    palette.TryGetValue(key, out var previous);
                    palette[key] = (rgba, previous.Pixels + count);
                }
            }
        }
        finally { image.Bitmap.UnlockBits(pixels); }
        long overlapCount = 0;
        foreach (var tag in tags)
        {
            token.ThrowIfCancellationRequested();
            if (!tag.Bounds.IsValid(width, height)) continue;
            int firstX = (int)tag.Bounds.X / cellSize, firstY = (int)tag.Bounds.Y / cellSize;
            int lastX = Math.Min(atlas.Columns - 1, (int)Math.Ceiling((tag.Bounds.X + tag.Bounds.Width) / cellSize) - 1);
            int lastY = Math.Min(atlas.Rows - 1, (int)Math.Ceiling((tag.Bounds.Y + tag.Bounds.Height) / cellSize) - 1);
            overlapCount += (long)(lastX - firstX + 1) * (lastY - firstY + 1);
            if (overlapCount > 2_000_000) throw new InvalidDataException("Atlas tag-cell overlaps exceed the two-million-reference safety limit.");
            for (int y = firstY; y <= lastY; y++)
            for (int x = firstX; x <= lastX; x++) atlas.Cells[y * atlas.Columns + x].TagIds.Add(tag.Id);
        }
        atlas.Coverage = (double)atlas.CoveredPixels / ((long)width * height);
        atlas.Palette = palette.OrderByDescending(pair => pair.Value.Pixels).ThenBy(pair => pair.Key, StringComparer.Ordinal).Take(32)
            .Select(pair => (object)new { rgba = pair.Value.Rgba, pixels = pair.Value.Pixels, fraction = (double)pair.Value.Pixels / atlas.CoveredPixels }).ToArray();
        atlas.Regions = tags.Select(tag => (object)new { tag.Id, tag.Label, tag.Role, tag.Bounds, tag.Confidence, observationIds = tag.Observations.Select(o => o.Id).ToArray() }).ToArray();
        return atlas;
    }

    internal static byte[] Overlay(Atlas atlas, Source source, IReadOnlyList<Tag> tags)
    {
        using var bitmap = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Transparent);
            using var grid = new Pen(Color.FromArgb(48, 80, 190, 255), 1);
            using var region = new Pen(Color.FromArgb(180, 255, 170, 35), 1);
            for (int x = 0; x < source.Width; x += atlas.CellSize) graphics.DrawLine(grid, x, 0, x, source.Height - 1);
            for (int y = 0; y < source.Height; y += atlas.CellSize) graphics.DrawLine(grid, 0, y, source.Width - 1, y);
            graphics.DrawRectangle(grid, 0, 0, source.Width - 1, source.Height - 1);
            foreach (var tag in tags)
            {
                var b = tag.Bounds;
                graphics.DrawRectangle(region, (float)b.X, (float)b.Y, (float)Math.Max(0, b.Width - 1), (float)Math.Max(0, b.Height - 1));
            }
        }
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    internal static object Context(Atlas atlas, Source source, IReadOnlyList<Tag> tags) => new
    {
        schema = "urn:wingen.image:ui-reconstruction-context:v1",
        source,
        atlasSchema = atlas.Schema,
        atlasArtifact = "bitdotatlas.json",
        axes = atlas.Axes,
        encoding = atlas.Encoding,
        canvas = new { width = source.Width, height = source.Height, background = "transparent" },
        rendering = "Fill each source-pixel bounds rectangle with its RGBA cell mean. Regions and flipcards are evidence annotations, not fabricated UI controls or actions.",
        cellTupleFields = new[] { "x", "y", "width", "height", "r", "g", "b", "a" },
        grid = atlas.Cells.Select(c => new[] { (int)c.Bounds.X, (int)c.Bounds.Y, (int)c.Bounds.Width, (int)c.Bounds.Height, c.Rgba[0], c.Rgba[1], c.Rgba[2], c.Rgba[3] }).ToArray(),
        palette = atlas.Palette,
        regions = atlas.Regions,
        flipcards = tags.Select(tag => tag.Flipcard).ToArray(),
        limitations = new[] { "Approximate quantized spatial reconstruction; not pixel-perfect.", "Inferred roles, text and descriptions do not establish hidden UI state, intent or executable actions." }
    };
}
