using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wingen.Image.Cli;

internal static class ImageEvaluation
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private sealed record RectangleD(double X, double Y, double Width, double Height);

    internal static string Run(IReadOnlyDictionary<string, string> options)
    {
        string input = Path.GetFullPath(options["--input"]);
        string output = Path.GetFullPath(options["--out"]);
        string referencePath = Path.GetFullPath(options["--reference"]);
        string analysisPath = Path.GetFullPath(options["--analysis"]);
        using var reference = JsonDocument.Parse(File.ReadAllText(referencePath));
        using var analysis = JsonDocument.Parse(File.ReadAllText(analysisPath));
        string hash;
        using (var stream = File.OpenRead(input)) hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!hash.Equals(reference.RootElement.GetProperty("source").GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase) ||
            !hash.Equals(analysis.RootElement.GetProperty("source").GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Reference, analysis and evaluation input must identify the same source hash.");
        using var original = Load(input);
        var source = analysis.RootElement.GetProperty("source");
        if (source.GetProperty("width").GetInt32() != original.Width || source.GetProperty("height").GetInt32() != original.Height)
            throw new InvalidDataException("Analysis dimensions do not match the source.");
        var atlasFile = analysis.RootElement.GetProperty("artifacts").EnumerateArray().First(a => a.GetProperty("kind").GetString() == "bitdotAtlas").GetProperty("path").GetString()!;
        var prefix = Path.GetDirectoryName(analysisPath)!.TrimEnd('\\') + "\\";
        if (!Path.GetFullPath(atlasFile).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Atlas artifact must remain beside the supplied analysis.");
        using var atlas = JsonDocument.Parse(File.ReadAllText(atlasFile));
        var cells = atlas.RootElement.GetProperty("cells").EnumerateArray().ToArray();
        if (cells.Length is 0 or > 262144) throw new InvalidDataException("Atlas cell count is outside its documented bound.");
        using var reconstruction = new Bitmap(original.Width, original.Height, PixelFormat.Format32bppArgb);
        var covered = new bool[checked(original.Width * original.Height)];
        long overlap = 0, coveredPixels = 0;
        using (var graphics = Graphics.FromImage(reconstruction))
        {
            graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            graphics.Clear(Color.Transparent);
            foreach (var cell in cells)
            {
                var b = Bounds(cell.GetProperty("bounds"));
                if (b.X != (int)b.X || b.Y != (int)b.Y || b.Width != (int)b.Width || b.Height != (int)b.Height ||
                    b.X < 0 || b.Y < 0 || b.Width <= 0 || b.Height <= 0 || b.X + b.Width > original.Width || b.Y + b.Height > original.Height)
                    throw new InvalidDataException("Invalid atlas cell bounds.");
                var color = cell.GetProperty("rgba").EnumerateArray().Select(c => c.GetInt32()).ToArray();
                if (color.Length != 4 || color.Any(c => c is < 0 or > 255)) throw new InvalidDataException("Invalid atlas RGBA tuple.");
                using var brush = new SolidBrush(Color.FromArgb(color[3], color[0], color[1], color[2]));
                graphics.FillRectangle(brush, (int)b.X, (int)b.Y, (int)b.Width, (int)b.Height);
                for (int y = (int)b.Y; y < b.Y + b.Height; y++)
                for (int x = (int)b.X; x < b.X + b.Width; x++)
                {
                    int i = y * original.Width + x;
                    if (covered[i]) overlap++;
                    else { covered[i] = true; coveredPixels++; }
                }
            }
        }
        string ocr = Normalize(analysis.RootElement.GetProperty("ocr").GetProperty("text").GetString() ?? "");
        var phrases = reference.RootElement.GetProperty("regions").EnumerateArray()
            .SelectMany(r => r.GetProperty("visibleText").EnumerateArray().Select(t => t.GetString()!))
            .Where(text => !text.Contains('[')).Select(Normalize).Where(text => text.Length > 0).Distinct().ToArray();
        var tags = analysis.RootElement.GetProperty("tags").EnumerateArray().ToArray();
        var observations = tags.SelectMany(tag => tag.GetProperty("observations").EnumerateArray()).ToArray();
        var textEvidence = new[]
        {
            new { provider = analysis.RootElement.GetProperty("ocr").GetProperty("provider").GetString() ?? "unknown", text = ocr },
            new { provider = "omniparser-text-observations", text = Normalize(string.Join(" ", observations.Where(o => o.GetProperty("source").GetString() == "omniparser" && o.GetProperty("role").GetString() == "text").Select(o => o.GetProperty("label").GetString()))) },
            new { provider = "local-model-reviewed-labels", text = Normalize(string.Join(" ", observations.Where(o => o.GetProperty("source").GetString() == "local-model-review").Select(o => o.GetProperty("label").GetString()))) }
        }.Select(item => new
        {
            item.provider, matchedPhrases = phrases.Count(item.text.Contains), expectedPhrases = phrases.Length,
            phraseRecall = phrases.Length == 0 ? (double?)null : (double)phrases.Count(item.text.Contains) / phrases.Length,
            meaning = "Reference phrase presence in this evidence channel; not calibrated confidence, OCR character accuracy or geometric correctness."
        }).ToArray();
        var geometry = reference.RootElement.GetProperty("regions").EnumerateArray().Select(region =>
        {
            var expected = Bounds(region.GetProperty("bounds"));
            var matches = tags.Select(tag => new
            {
                id = tag.GetProperty("id").GetString(),
                label = tag.GetProperty("label").GetString(),
                iou = IoU(expected, Bounds(tag.GetProperty("bounds")))
            }).OrderByDescending(item => item.iou).ToArray();
            return new
            {
                id = region.GetProperty("id").GetString(), role = region.GetProperty("role").GetString(),
                bestTagId = matches.FirstOrDefault()?.id, bestLabel = matches.FirstOrDefault()?.label,
                bestIou = matches.FirstOrDefault()?.iou ?? 0
            };
        }).ToArray();
        var comparisons = new Dictionary<string, object> { ["bitdotReconstruction"] = Pixels(original, reconstruction) };
        if (options.TryGetValue("--hevc", out var decodedPath))
        {
            using var decoded = Load(decodedPath);
            comparisons["nativeHevcDecoded"] = Pixels(original, decoded);
            if (options.TryGetValue("--hevc-analysis", out var decodedAnalysisPath))
            {
                using var decodedAnalysis = JsonDocument.Parse(File.ReadAllText(decodedAnalysisPath));
                using var decodedFile = File.OpenRead(decodedPath);
                string decodedHash = Convert.ToHexStringLower(SHA256.HashData(decodedFile));
                if (!decodedHash.Equals(decodedAnalysis.RootElement.GetProperty("source").GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Decoded-frame analysis belongs to a different image.");
                string left = analysis.RootElement.GetProperty("ocr").GetProperty("text").GetString() ?? "";
                string right = decodedAnalysis.RootElement.GetProperty("ocr").GetProperty("text").GetString() ?? "";
                int distance = EditDistance(left, right);
                comparisons["hevcOcr"] = new
                {
                    originalProvider = analysis.RootElement.GetProperty("ocr").GetProperty("provider").GetString(),
                    decodedProvider = decodedAnalysis.RootElement.GetProperty("ocr").GetProperty("provider").GetString(),
                    originalCharacters = left.Length, decodedCharacters = right.Length, editDistance = distance,
                    relativeCharacterDifference = left.Length == 0 ? (double?)null : (double)distance / left.Length,
                    exactTextEqual = left == right,
                    meaning = "Difference relative to the original image's OCR output, not ground-truth recognition accuracy."
                };
            }
        }
        Directory.CreateDirectory(output);
        var reconstructionPath = Path.Combine(output, "bitdot-reconstruction.png");
        var resultPath = Path.Combine(output, "evaluation.json");
        if (File.Exists(reconstructionPath) || File.Exists(resultPath)) throw new IOException("Evaluation output exists; choose a fresh directory.");
        reconstruction.Save(reconstructionPath, ImageFormat.Png);
        var result = new
        {
            schema = "urn:wingen.image:evaluation:v1", status = "completed",
            source = new { path = input, sha256 = hash, width = original.Width, height = original.Height },
            reference = new { path = referencePath, kind = "independent assistant visual annotation; approximate, not certified human ground truth", regions = geometry.Length },
            atlas = new { cells = cells.Length, coveredPixels, coverage = (double)coveredPixels / covered.Length, overlappingPixels = overlap, missingPixels = covered.Length - coveredPixels },
            ocr = new
            {
                provider = analysis.RootElement.GetProperty("ocr").GetProperty("provider").GetString(),
                expectedPhrases = phrases.Length, matchedPhrases = phrases.Count(ocr.Contains),
                phraseRecall = phrases.Length == 0 ? (double?)null : (double)phrases.Count(ocr.Contains) / phrases.Length,
                missingPhrases = phrases.Where(p => !ocr.Contains(p)).ToArray(),
                method = "Normalized substring recall against unbracketed reference phrases; not character accuracy or semantic truth."
            },
            geometry = new { meanBestIou = geometry.Length == 0 ? 0 : geometry.Average(g => g.bestIou), regionsAtIouHalf = geometry.Count(g => g.bestIou >= .5), rows = geometry },
            comparisons, textEvidence, providerStatus = analysis.RootElement.GetProperty("providers").Clone(),
            confidenceReview = analysis.RootElement.GetProperty("review").Clone(),
            reconstructionPath,
            reflection = new
            {
                fullPixelCoverage = coveredPixels == covered.Length && overlap == 0,
                preciseReconstructionProven = false,
                limitations = new[]
                {
                    "Grid coverage is not semantic coverage. Reference bounds are approximate and nested regions differ from parser granularity.",
                    "A fixed quantized bitdot grid loses sub-cell detail; fonts, actions and hidden UI state are not reconstructed.",
                    "HEVC metrics compare decoded RGB channels only, independently from tag/description quality.",
                    "Local-model scores are uncalibrated support ratings; this evaluation does not turn them into probabilities."
                }
            }
        };
        string json = JsonSerializer.Serialize(result, Options);
        File.WriteAllText(resultPath, json);
        return JsonSerializer.Serialize(new { schema = result.schema, status = "completed", evaluationPath = resultPath, reconstructionPath, result.atlas, result.ocr, result.comparisons }, Options);
    }

    private static RectangleD Bounds(JsonElement b) => new(b.GetProperty("x").GetDouble(), b.GetProperty("y").GetDouble(), b.GetProperty("width").GetDouble(), b.GetProperty("height").GetDouble());
    private static string Normalize(string value) => Regex.Replace(value.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();
    private static int EditDistance(string left, string right)
    {
        if (left.Length > 16384 || right.Length > 16384) throw new InvalidDataException("OCR comparison exceeds the 16,384-character evaluation limit.");
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        var current = new int[right.Length + 1];
        for (int i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= right.Length; j++)
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + (left[i - 1] == right[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }
    private static double IoU(RectangleD a, RectangleD b)
    {
        double intersection = Math.Max(0, Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X)) *
                              Math.Max(0, Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y));
        double union = a.Width * a.Height + b.Width * b.Height - intersection;
        return union > 0 ? intersection / union : 0;
    }
    internal static Bitmap Load(string path)
    {
        using var source = System.Drawing.Image.FromFile(path);
        if ((long)source.Width * source.Height > 100_000_000) throw new InvalidDataException("Image exceeds evaluation limit.");
        var bitmap = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
        // DrawImageUnscaled uses physical DPI; explicit pixel units prevent 144-DPI screenshots
        // from being resampled differently from 96-DPI codec output.
        graphics.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height),
            0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
        return bitmap;
    }
    private static byte[] Bytes(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[checked(bitmap.Width * bitmap.Height * 4)];
            for (int y = 0; y < bitmap.Height; y++) Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * bitmap.Width * 4, bitmap.Width * 4);
            return bytes;
        }
        finally { bitmap.UnlockBits(data); }
    }
    private static object Pixels(Bitmap a, Bitmap b)
    {
        if (a.Width != b.Width || a.Height != b.Height) throw new InvalidDataException("Comparison dimensions differ; implicit resizing is forbidden.");
        var left = Bytes(a); var right = Bytes(b);
        long absolute = 0, squared = 0, changed = 0;
        int maximum = 0;
        for (int i = 0; i < left.Length; i += 4)
        {
            bool differs = false;
            for (int c = 0; c < 3; c++)
            {
                int delta = Math.Abs(left[i + c] - right[i + c]);
                absolute += delta; squared += delta * delta; maximum = Math.Max(maximum, delta); differs |= delta != 0;
            }
            if (differs) changed++;
        }
        long channels = (long)a.Width * a.Height * 3;
        double mse = (double)squared / channels;
        return new { rgbMae = (double)absolute / channels, rgbMse = mse, maxChannelDifference = maximum, changedPixels = changed, pixelExact = squared == 0, psnrDb = mse == 0 ? (double?)null : 10 * Math.Log10(255 * 255 / mse), infinitePsnr = mse == 0, alphaCompared = false };
    }
}
