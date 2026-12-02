using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using Wingen.Image;

namespace Wingen.Image.Cli;

internal static class SelfTest
{
    internal static async Task<string> RunAsync(CancellationToken token)
    {
        string directory = Path.Combine(Environment.CurrentDirectory, ".wingen-image-selftest-" + Guid.NewGuid().ToString("N"));
        var checks = new List<object>();
        int failures = 0;
        void Check(string name, Action test)
        {
            try { test(); checks.Add(new { name, passed = true, message = "" }); }
            catch (Exception error) { failures++; checks.Add(new { name, passed = false, message = error.Message }); }
        }
        static void Assert(bool condition, string message = "Assertion failed.") { if (!condition) throw new InvalidOperationException(message); }
        static void Refuses(Action operation)
        {
            try { operation(); }
            catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or InvalidOperationException or JsonException) { return; }
            throw new Exception("Unsafe/invalid input was accepted.");
        }
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "source.png");
            using (var bitmap = new Bitmap(9, 9, PixelFormat.Format32bppArgb))
            {
                for (int y = 0; y < 9; y++)
                for (int x = 0; x < 9; x++) bitmap.SetPixel(x, y, x < 8 ? Color.Red : Color.Blue);
                bitmap.Save(path, ImageFormat.Png);
            }
            using var image = await SourceImage.LoadAsync(path, token);
            byte[] original = File.ReadAllBytes(path);
            var tag = new Tag("known", "Visible", "text", new Bounds(1, 1, 8, 8));
            tag.Observations.Add(new("known:observation", "windows-media-ocr", "Visible", "text", tag.Bounds, null, "unmeasured"));
            var atlas = BitdotAtlas.Build(image, 8, [tag], token);
            Check("source-hash", () => Assert(image.Source.Sha256 == Safety.Hash(original)));
            Check("native-dimensions", () => Assert(image.Source.Width == 9 && image.Source.Height == 9));
            Check("all-grid-cells", () => Assert(atlas.Columns == 2 && atlas.Rows == 2 && atlas.Cells.Count == 4));
            Check("edge-cell-area-and-total-coverage", () => Assert(atlas.CoveredPixels == 81 && atlas.Coverage == 1 && atlas.Cells[3].Bounds == new Bounds(8, 8, 1, 1)));
            Check("quantized-red-and-blue", () => Assert(atlas.Cells[0].Rgba.SequenceEqual(new[] { 255, 0, 0, 255 }) && atlas.Cells[1].Rgba.SequenceEqual(new[] { 0, 0, 255, 255 })));
            Check("measured-luminance", () => Assert(Math.Abs(atlas.Cells[0].Luminance - .2126) < .000001 && Math.Abs(atlas.Cells[1].Luminance - .0722) < .000001));
            Check("measured-edge-and-flat-contrast", () => Assert(atlas.Cells[0].Edge > 0 && atlas.Cells[0].LocalContrast == 0));
            Check("dynamic-range-mapping", () => Assert(Math.Abs((Math.Pow(10, atlas.Cells[0].CompressedLuminance) - 1) / 9 - .2126) < .000001));
            Check("all-overlapping-tags", () => Assert(atlas.Cells.All(c => c.TagIds.SequenceEqual(new[] { "known" }))));
            Check("transparent-overlay", () =>
            {
                using var buffer = new MemoryStream(BitdotAtlas.Overlay(atlas, image.Source, []));
                using var overlay = new Bitmap(buffer);
                Assert(overlay.GetPixel(2, 2).A == 0 && overlay.GetPixel(0, 0).A > 0 && overlay.GetPixel(0, 0).A < 255);
            });
            Check("source-not-mutated", () => Assert(File.ReadAllBytes(path).SequenceEqual(original)));
            Check("evaluation-normalizes-pixels-not-physical-dpi", () =>
            {
                string highDpiPath = Path.Combine(directory, "high-dpi.png");
                using (var highDpi = new Bitmap(path))
                {
                    highDpi.SetResolution(144, 144);
                    highDpi.Save(highDpiPath, ImageFormat.Png);
                }
                using var normalized = ImageEvaluation.Load(highDpiPath);
                Assert(normalized.Width == 9 && normalized.Height == 9 &&
                    normalized.GetPixel(0, 0).ToArgb() == Color.Red.ToArgb() &&
                    normalized.GetPixel(8, 8).ToArgb() == Color.Blue.ToArgb());
            });
            Check("valid-loopback", () => Assert(Safety.Endpoint("http://127.0.0.1:9157").IsLoopback && Safety.Endpoint("http://[::1]:11434").IsLoopback));
            foreach (string endpoint in new[] { "https://example.com", "http://example.com", "http://localhost:9157", "http://127.0.0.1:9157/parse", "http://user:pass@127.0.0.1", "http://127.0.0.1?x=1", "http://192.168.1.1" })
                Check("refuse-endpoint-" + endpoint, () => Refuses(() => Safety.Endpoint(endpoint)));
            Check("refuse-cloud-model", () => Refuses(() => Safety.ValidateRequest(new() { LocalModel = "some-model:cloud" })));
            Check("refuse-cell-size-zero", () => Refuses(() => Safety.ValidateRequest(new() { GridCellSize = 0 })));
            Check("refuse-oversize-image", () => Refuses(() => Safety.Dimensions(100001, 1000)));
            Check("cell-bound-calculation", () => Assert(Safety.CellCount(1000, 1000, 1) > Safety.MaxCells));
            Check("refuse-reversed-bounds", () =>
            {
                using var data = JsonDocument.Parse("[0.8,0.1,0.2,0.9]");
                Refuses(() => Safety.NormalizedBounds(data.RootElement, 9, 9, []));
            });
            Check("clipped-bounds-diagnostic", () =>
            {
                using var data = JsonDocument.Parse("[-0.1,0,0.5,1.1]");
                var diagnostics = new List<string>();
                Assert(Safety.NormalizedBounds(data.RootElement, 10, 10, diagnostics) == new Bounds(0, 0, 5, 10) && diagnostics.Count == 1);
            });
            Check("valid-png-decode", () => Assert(Safety.ValidatePng(Convert.ToBase64String(original), 9, 9).SequenceEqual(original)));
            Check("refuse-annotated-size-mismatch", () => Refuses(() => Safety.ValidatePng(Convert.ToBase64String(original), 10, 9)));
            Check("refuse-fake-png", () => Refuses(() => Safety.ValidatePng(Convert.ToBase64String(new byte[24]), 9, 9)));
            Check("null-confidence-not-zero", () =>
            {
                using var json = JsonDocument.Parse(Json.Write(new Word("text", new(0, 0, 1, 1), null, "unmeasured")));
                Assert(json.RootElement.GetProperty("confidence").ValueKind == JsonValueKind.Null && json.RootElement.GetProperty("sourceKind").GetString() == "unmeasured");
            });
            Check("stable-tag-ids", () => Assert(Safety.TagId("ocr", image.Source.Sha256, "text", tag.Bounds) == Safety.TagId("ocr", image.Source.Sha256, "text", tag.Bounds)));
            Check("artifact-create-new-and-hash", () =>
            {
                var writer = new ArtifactWriter(Path.Combine(directory, "out"), path);
                var artifact = writer.Json("ocr", "ocr.json", new { text = "one\ntwo", score = (double?)null });
                Assert(artifact.Sha256 == Safety.Hash(File.ReadAllBytes(artifact.Path)));
                Refuses(() => writer.Json("ocr", "ocr.json", new { text = "overwrite" }));
                Refuses(() => new ArtifactWriter(Path.Combine(directory, "out"), path));
            });
            Check("refuse-overwriting-source", () =>
            {
                string collision = Path.Combine(directory, "image-analysis.json");
                File.WriteAllBytes(collision, original);
                Refuses(() => new ArtifactWriter(directory, collision));
                Assert(File.ReadAllBytes(collision).SequenceEqual(original));
            });
            Check("review-score-is-separate", () =>
            {
                var review = new Review { SourceImageSha256 = image.Source.Sha256, Model = "test-local" };
                using var data = JsonDocument.Parse(Json.Write(new
                {
                    sourceImageSha256 = image.Source.Sha256, description = "Visible text.", reviewSummary = "One visible label.",
                    limitations = Array.Empty<string>(), tags = new[] { new { id = "known", label = "Visible label", role = "text", score = .75, evidenceIds = new[] { "known:observation" }, reason = "The supplied rectangle contains visible text." } }
                }));
                LocalProviders.ValidateReview(data.RootElement, review, [tag], ["known"]);
                Assert(review.AcceptedReviews == 1 && tag.Confidence.Score == .75 && tag.Confidence.Source == "local-model-review"
                    && !tag.Confidence.Calibrated && tag.Observations[0].Score is null
                    && tag.Label == "Visible label" && tag.Observations[0].Label == "Visible");
            });
            Check("reject-review-unknown-id-and-invalid-score", () =>
            {
                var review = new Review { SourceImageSha256 = image.Source.Sha256 };
                var fresh = new Tag("known", "Visible", "text", tag.Bounds);
                fresh.Observations.Add(tag.Observations[0]);
                using var data = JsonDocument.Parse(Json.Write(new
                {
                    sourceImageSha256 = image.Source.Sha256, description = "", reviewSummary = "",
                    limitations = Array.Empty<string>(), tags = new[] {
                        new { id = "invented", label = "fake", role = "button", score = .7, evidenceIds = new[] { "known:observation" }, reason = "Visible shape." },
                        new { id = "known", label = "Visible", role = "text", score = 2.0, evidenceIds = new[] { "known:observation" }, reason = "Visible text." } }
                }));
                LocalProviders.ValidateReview(data.RootElement, review, [fresh], ["known"]);
                Assert(review.AcceptedReviews == 0 && review.ValidationIssues.Count == 2 && review.Status == "partial");
            });
            Check("reject-review-source-mismatch", () =>
            {
                using var data = JsonDocument.Parse("{\"sourceImageSha256\":\"different\"}");
                Refuses(() => LocalProviders.ValidateReview(data.RootElement, new() { SourceImageSha256 = image.Source.Sha256 }, [tag], ["known"]));
            });
            Check("winlm-model-default", () => Assert(new ImageRequest().LocalModel == "winlm-local"
                && new ImageRequest().LocalModelEndpoint == "http://127.0.0.1:8004"));
            Check("review-all-parser-regions-not-first-24", () =>
            {
                var regions = Enumerable.Range(0, 68).Select(i =>
                {
                    var region = new Tag("omni-" + i, "region", "icon", tag.Bounds);
                    region.Observations.Add(new(region.Id + ":observation", "omniparser", region.Label, region.Role, region.Bounds, null, "not-exposed"));
                    return region;
                }).ToList();
                regions.Insert(0, tag);
                var candidates = LocalProviders.ReviewCandidates(regions);
                Assert(candidates.Length == 68 && candidates.All(t => t.Id != "known")
                    && candidates.Chunk(LocalProviders.ReviewBatchSize).Sum(b => b.Length) == 68);
                Assert(LocalProviders.ReviewCandidates([tag]).Single() == tag);
            });
            Check("overview-identity-receipt-and-no-mutation", () =>
            {
                var canonical = image.CanonicalPng();
                var (preview, receipt) = LocalProviders.ReviewOverview(image, canonical);
                Assert(preview.SequenceEqual(canonical) && receipt.PngSha256 == Safety.Hash(preview)
                    && receipt.SourceImageSha256 == image.Source.Sha256 && receipt.Width == 9 && receipt.Height == 9
                    && receipt.CanonicalPngSha256 == Safety.Hash(canonical) && File.ReadAllBytes(path).SequenceEqual(original));
            });
            Check("overview-downscale-is-explicit-and-bounded", () =>
            {
                string largePath = Path.Combine(directory, "large.png");
                using (var large = new Bitmap(3361, 1318)) large.Save(largePath, ImageFormat.Png);
                using var largeSource = SourceImage.LoadAsync(largePath, token).GetAwaiter().GetResult();
                var (preview, receipt) = LocalProviders.ReviewOverview(largeSource, largeSource.CanonicalPng());
                Assert(receipt.Width == 1536 && receipt.Height == 602 && receipt.SourceWidth == 3361
                    && receipt.SourceHeight == 1318 && receipt.Algorithm.Contains("HighQualityBicubic")
                    && Safety.ValidatePng(Convert.ToBase64String(preview), 1536, 602).SequenceEqual(preview));
            });
            Check("review-schema-binds-source-id-and-evidence", () =>
            {
                using var schema = JsonDocument.Parse(Json.Write(LocalProviders.ReviewSchema(image.Source.Sha256, [tag])));
                var properties = schema.RootElement.GetProperty("properties");
                var entry = properties.GetProperty("tags").GetProperty("items").GetProperty("anyOf")[0].GetProperty("properties");
                Assert(properties.GetProperty("sourceImageSha256").GetProperty("const").GetString() == image.Source.Sha256
                    && entry.GetProperty("id").GetProperty("const").GetString() == "known"
                    && entry.GetProperty("evidenceIds").GetProperty("items").GetProperty("enum").GetArrayLength() == 1);
            });
            foreach (string failure in new[] { "duplicate", "foreign-evidence", "hidden-action", "hidden-state", "user-intent" })
                Check("reject-review-" + failure, () =>
                {
                    var target = new Tag("fresh", "Visible", "text", tag.Bounds);
                    target.Observations.Add(new("fresh:observation", "omniparser", "Visible", "text", target.Bounds, null, "not-exposed"));
                    var entry = new
                    {
                        id = "fresh", label = "Visible", role = "text", score = .7,
                        evidenceIds = new[] { failure == "foreign-evidence" ? "known:observation" : "fresh:observation" },
                        reason = failure == "hidden-action" ? "This button opens a hidden account." :
                            failure == "hidden-state" ? "A hidden menu exists." :
                            failure == "user-intent" ? "The user intends to send data." : "Visible text in the region."
                    };
                    using var data = JsonDocument.Parse(Json.Write(new
                    {
                        sourceImageSha256 = image.Source.Sha256, description = "Visible text.", reviewSummary = "Region review.",
                        limitations = Array.Empty<string>(), tags = failure == "duplicate" ? new[] { entry, entry } : new[] { entry }
                    }));
                    var review = new Review { SourceImageSha256 = image.Source.Sha256 };
                    LocalProviders.ValidateReview(data.RootElement, review, [target, tag], ["fresh"]);
                    Assert(review.AcceptedReviews == 0 && review.MissingReviews == 1 && review.MissingTagIds.Single() == "fresh"
                        && review.ValidationIssues.Count > 0 && target.Confidence.Score is null && target.Observations.Count == 1);
                });
            Check("review-eligible-coverage-excludes-ocr-and-visible-action-word-is-not-an-action-claim", () =>
            {
                var target = new Tag("fresh", "Send", "text", tag.Bounds);
                target.Observations.Add(new("fresh:observation", "omniparser", "Send", "text", target.Bounds, null, "not-exposed"));
                using var data = JsonDocument.Parse(Json.Write(new
                {
                    sourceImageSha256 = image.Source.Sha256, description = "Visible text.", reviewSummary = "Region review.",
                    limitations = Array.Empty<string>(), tags = new[] { new { id = "fresh", label = "Send", role = "text", score = .8,
                        evidenceIds = new[] { "fresh:observation" }, reason = "The visible label reads Send." } }
                }));
                var review = new Review { SourceImageSha256 = image.Source.Sha256 };
                LocalProviders.ValidateReview(data.RootElement, review, [target, tag], ["fresh"]);
                Assert(review.AcceptedReviews == 1 && review.MissingReviews == 0 && review.EligibleTagCount == 1 && review.Status == "completed");
            });
            try
            {
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                await LocalProviders.ReviewAsync(image, original, new(), new("local-model-review", "unmeasured"), [tag], cancelled.Token);
                Check("review-cancellation-propagates", () => Assert(false));
            }
            catch (OperationCanceledException) { Check("review-cancellation-propagates", () => Assert(true)); }
            Check("refuse-unknown-cli-arg", () => Refuses(() => Program.Parse(["analyze", "--input", path, "--out", directory, "--unknown"])));
            Check("refuse-duplicate-cli-arg", () => Refuses(() => Program.Parse(["status", "--no-omni", "--no-omni"])));
            Check("refuse-missing-cli-value", () => Refuses(() => Program.Parse(["analyze", "--input", "--out", directory])));
            Check("refuse-provision-from-status", () => Refuses(() => Program.Parse(["status", "--provision-windows-models"])));
            string invalid = await WingenImageRuntime.AnalyzeJsonAsync(new() { InputPath = Path.Combine(directory, "missing.png"), EnableOmniParser = false, EnableLocalReview = false }, token);
            Check("failed-sdk-contract-is-json", () =>
            {
                using var data = JsonDocument.Parse(invalid);
                Assert(data.RootElement.GetProperty("schema").GetString() == "urn:wingen.image:analysis:v1" && data.RootElement.GetProperty("status").GetString() == "failed"
                    && data.RootElement.GetProperty("artifacts").GetArrayLength() == 0);
            });
        }
        finally { Directory.Delete(directory, true); }
        return Json.Write(new { schema = "urn:wingen.image:selftest:v1", status = failures == 0 ? "completed" : "failed", failures, checks, inferenceAttempted = false });
    }
}
