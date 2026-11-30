namespace Wingen.Image;

public static class WingenImageRuntime
{
    public static async Task<string> StatusJsonAsync(ImageRequest request, CancellationToken token = default)
    {
        try
        {
            request = Snapshot(request);
            Safety.ValidateRequest(request);
            token.ThrowIfCancellationRequested();
            var runtime = WindowsRuntime.Identity;
            var providers = new List<Provider> { WindowsProviders.Status(false), WindowsProviders.Status(true) };
            providers.AddRange(await Task.WhenAll(LocalProviders.StatusAsync(request, false, token),
                LocalProviders.StatusAsync(request, true, token)).ConfigureAwait(false));
            var cpu = new Provider("windows-media-ocr", "unmeasured");
            try
            {
                var engine = Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
                cpu.Status = engine is null ? "blocked" : "ready";
                cpu.Message = engine is null ? "No installed OCR language." :
                    $"Native CPU OCR language {engine.RecognizerLanguage.LanguageTag}; maximum tile dimension {Windows.Media.Ocr.OcrEngine.MaxImageDimension}. No NPU/GPU claim.";
            }
            catch (Exception error) { cpu.Fail(error); }
            providers.Add(cpu);
            return Json.Write(new
            {
                schema = "urn:wingen.image:status:v1",
                status = providers.All(p => p.Status is "ready" or "disabled") ? "ready" : "partial",
                runtime,
                providers,
                provisioningAttempted = false,
                limits = new { imageBytes = Safety.MaxBytes, imagePixels = Safety.MaxPixels, atlasCells = Safety.MaxCells, ocrTiles = 64,
                    localRequestSeconds = 180, localReviewTotalSeconds = 600, localReviewBatchSeconds = 120, localReviewBatchTags = LocalProviders.ReviewBatchSize },
                limitations = new[] { "Readiness is reported exactly; NotReady does not imply unsupported hardware.", "Local model inventory is not proof of successful inference. No models are downloaded by status." }
            });
        }
        catch (Exception error) { return FailureJson("urn:wingen.image:status:v1", error); }
    }

    public static async Task<string> ProvisionJsonAsync(string feature, CancellationToken token = default)
    {
        try
        {
            if (feature is not ("ocr" or "description" or "all")) throw new ArgumentException("Feature must be ocr, description, or all.");
            token.ThrowIfCancellationRequested();
            var runtime = WindowsRuntime.Identity;
            var providers = new List<Provider>();
            if (feature is "ocr" or "all") providers.Add(await WindowsProviders.ProvisionAsync(false, token).ConfigureAwait(false));
            if (feature is "description" or "all") providers.Add(await WindowsProviders.ProvisionAsync(true, token).ConfigureAwait(false));
            return Json.Write(new
            {
                schema = "urn:wingen.image:provision:v1",
                status = providers.All(p => p.Status == "ready") ? "completed" : providers.Any(p => p.Status == "ready") ? "partial" : "failed",
                feature, runtime, providers,
                limitations = new[] { "Only the documented EnsureReadyAsync path is used. OS policy, Store state, package identity and hardware gates are not bypassed." }
            });
        }
        catch (Exception error) { return FailureJson("urn:wingen.image:provision:v1", error); }
    }

    public static async Task<string> AnalyzeJsonAsync(ImageRequest request, CancellationToken token = default)
    {
        var result = new Analysis();
        try
        {
            request = Snapshot(request);
            Safety.ValidateRequest(request);
            token.ThrowIfCancellationRequested();
            using var image = await SourceImage.LoadAsync(request.InputPath, token).ConfigureAwait(false);
            result.Source = image.Source;
            if (Safety.CellCount(image.Source.Width, image.Source.Height, request.GridCellSize) > Safety.MaxCells)
                throw new InvalidDataException("Atlas exceeds 262144 cells. Specify a larger GridCellSize; source pixels are never silently omitted.");
            var writer = string.IsNullOrWhiteSpace(request.OutputDirectory) ? null : new ArtifactWriter(request.OutputDirectory, image.Source.Path);
            result.Runtime = WindowsRuntime.Identity;
            result.Limitations.Add("Only the first raster frame is analyzed; EXIF orientation is not applied. Coordinates address decoded source pixels.");
            var native = request.ProvisionWindowsModels
                ? await WindowsProviders.ProvisionAsync(false, token).ConfigureAwait(false) : WindowsProviders.Status(false);
            var description = request.ProvisionWindowsModels
                ? await WindowsProviders.ProvisionAsync(true, token).ConfigureAwait(false) : WindowsProviders.Status(true);
            result.Providers.Add(native);
            result.Providers.Add(description);
            var nativeOcr = await WindowsProviders.OcrAsync(image, native, false, result.Limitations, token).ConfigureAwait(false);
            result.Ocr = nativeOcr;
            var classic = new Provider("windows-media-ocr", "unmeasured");
            result.Providers.Add(classic);
            if (native.Status != "completed")
            {
                token.ThrowIfCancellationRequested();
                var fallback = await WindowsProviders.OcrAsync(image, classic, true, result.Limitations, token).ConfigureAwait(false);
                if (fallback.Status == "completed" || fallback.Lines.Count > 0) result.Ocr = fallback;
                result.Limitations.Add("Windows AI OCR did not complete; CPU fallback does not change the Windows AI provider's blocked/failed state.");
            }
            else { classic.Status = "disabled"; classic.Message = "Fallback not needed because Windows AI OCR completed."; }
            AddOcrTags(result);
            token.ThrowIfCancellationRequested();
            result.Description = await WindowsProviders.DescribeAsync(image, description, token).ConfigureAwait(false);
            if (description.Status != "completed") result.Limitations.Add("Windows AI ImageDescription did not complete. Local-review description, if any, remains a separate inferred source.");
            var omniProvider = new Provider("omniparser", "not-exposed");
            var reviewProvider = new Provider("local-model-review", "uncalibrated-self-reported-score", request.LocalModel);
            result.Providers.Add(omniProvider);
            result.Providers.Add(reviewProvider);
            byte[] png = request.EnableOmniParser || request.EnableLocalReview ? image.CanonicalPng() : [];
            var omni = await LocalProviders.ParseAsync(image, png, request, omniProvider, result.Tags, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var (review, reviewRaw) = await LocalProviders.ReviewAsync(image, png, request, reviewProvider, result.Tags, token).ConfigureAwait(false);
            result.Review = review;
            result.Limitations.AddRange(omni.Diagnostics);
            AttachFlipcards(result);
            var atlasProvider = new Provider("bitdot-atlas", "measured-pixel-grid");
            result.Providers.Add(atlasProvider);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                result.Atlas = BitdotAtlas.Build(image, request.GridCellSize, result.Tags, token);
                atlasProvider.Status = "completed";
                atlasProvider.Message = "All source pixels measured; edge cells retain exact clipped source bounds. Coverage is geometric, not semantic accuracy.";
            }
            catch (Exception error) { atlasProvider.Fail(error); result.Limitations.Add(error.Message); }
            atlasProvider.DurationMs = clock.ElapsedMilliseconds;
            await using (var original = File.OpenRead(image.Source.Path))
            {
                var currentHash = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(original, token).ConfigureAwait(false));
                if (!currentHash.Equals(image.Source.Sha256, StringComparison.Ordinal))
                    throw new InvalidDataException("The source file changed during image analysis; its receipt is not accepted as current.");
            }
            result.Reflection = Reflect(result);
            result.Status = result.Providers.All(p => p.Status is "completed" or "disabled") ? "completed" :
                result.Providers.Any(p => p.Status is "completed" or "partial") ? "partial" : "failed";
            if (writer is not null)
            {
                token.ThrowIfCancellationRequested();
                result.Artifacts.Add(writer.Json("ocr", "ocr.json", new { schema = "urn:wingen.image:ocr:v1", source = result.Source, selected = result.Ocr, native = nativeOcr, providers = new[] { native, classic } }));
                result.Artifacts.Add(writer.Json("visionDescription", "description.json", new { schema = "urn:wingen.image:description:v1", source = result.Source, description = result.Description, localReviewDescription = review.Description, providers = new[] { description, reviewProvider } }));
                result.Artifacts.Add(writer.Json("visionTags", "omniparser.json", new { source = result.Source, provider = omniProvider, parse = omni, tags = result.Tags }));
                if (omni.AnnotatedPng is not null) result.Artifacts.Add(writer.Bytes("visionTags", "omniparser-annotated.png", omni.AnnotatedPng));
                result.Artifacts.Add(writer.Json("confidenceReview", "review.json", new { review, provider = reviewProvider, source = result.Source }));
                if (review.OverviewPng is not null) result.Artifacts.Add(writer.Bytes("confidenceReviewInput", "review-overview.png", review.OverviewPng));
                if (reviewRaw.HasValue) result.Artifacts.Add(writer.Json("confidenceReview", "review-raw.json", new
                {
                    schema = "urn:wingen.image:local-review-raw:v1", source = result.Source,
                    endpoint = request.LocalModelEndpoint, model = request.LocalModel, promptVersion = LocalProviders.PromptVersion,
                    inputEncoding = "explicit review-input transforms; OCR/OmniParser inputs remain full resolution",
                    inputs = review.Inputs, batches = review.Batches, response = reviewRaw.Value
                }));
                if (result.Atlas is not null)
                {
                    result.Artifacts.Add(writer.Json("bitdotAtlas", "bitdotatlas.json", result.Atlas));
                    result.Artifacts.Add(writer.Bytes("atlasOverlay", "transparentoverlay.png", BitdotAtlas.Overlay(result.Atlas, image.Source, result.Tags)));
                    result.Artifacts.Add(writer.Json("uiContext", "UIreconstructioncontext.json", BitdotAtlas.Context(result.Atlas, image.Source, result.Tags)));
                }
                // A manifest cannot contain its own final hash. The persisted manifest omits only its self-entry.
                result.Artifacts.Add(writer.Json("wingenImage", "image-analysis.json", result));
            }
        }
        catch (Exception error)
        {
            result.Status = "failed";
            result.Error = new { type = error.GetType().Name, message = error.Message, hresult = $"0x{error.HResult:X8}" };
            result.Limitations.Add(error is OperationCanceledException ? "Analysis cancelled; any already written artifacts are retained and listed." : error.Message);
        }
        return Json.Write(result);
    }

    private static void AddOcrTags(Analysis result)
    {
        var source = result.Source!;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in result.Ocr.Lines.SelectMany(line => line.Words))
        {
            if (!word.Bounds.IsValid(source.Width, source.Height))
            {
                result.Limitations.Add("OCR word bounds outside source pixels or with zero area were retained in raw OCR but excluded from spatial tags.");
                continue;
            }
            if (result.Tags.Count >= Safety.MaxTags)
            {
                result.Limitations.Add("OCR tag limit reached; remaining words are retained only in OCR.");
                break;
            }
            string id = Safety.TagId("ocr", source.Sha256, word.Text, word.Bounds);
            string baseId = id;
            for (int suffix = 2; !ids.Add(id); suffix++) id = baseId + "-" + suffix;
            var tag = new Tag(id, word.Text, "text", word.Bounds);
            var observation = new Observation(id + ":observation", result.Ocr.Provider!, word.Text, "text", word.Bounds,
                word.Confidence, word.ConfidenceSource);
            tag.Observations.Add(observation);
            tag.Confidence = new(null, "unmeasured-semantic-label", null, [observation.Id]);
            result.Tags.Add(tag);
        }
    }

    private static void AttachFlipcards(Analysis result)
    {
        foreach (var tag in result.Tags)
            tag.Flipcard = new
            {
                schema = "urn:wingen.image:evidence-flipcard:v1",
                front = new { tag.Id, tag.Label, tag.Role, tag.Bounds, tag.Confidence },
                back = new
                {
                    source = result.Source, observations = tag.Observations,
                    evidenceIds = tag.Observations.Select(o => o.Id).ToArray(),
                    interpretation = "Provider observations and optional local-model review; a self-reported score is not a calibrated probability.",
                    unknown = new[] { "hidden UI state", "actions", "exact font", "semantic ground truth" }
                }
            };
    }

    private static object Reflect(Analysis result)
    {
        var source = result.Source!;
        var observations = result.Tags.SelectMany(t => t.Observations).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        int exactAgreements = 0, labelDisagreements = 0, spatialCandidates = 0, comparisons = 0;
        var ocr = result.Tags.Where(t => t.Observations.Any(o => o.Source is "windows-ai-ocr" or "windows-media-ocr")).ToArray();
        var omni = result.Tags.Where(t => t.Observations.Any(o => o.Source == "omniparser")).ToArray();
        var reviewed = result.Tags.Where(t => t.Observations.Any(o => o.Source == "local-model-review")).ToArray();
        var reviewScores = reviewed.Select(t => t.Confidence.Score).Where(score => score.HasValue).Select(score => score!.Value).ToArray();
        var reviewChanges = reviewed.Count(t =>
            t.Observations.FirstOrDefault(o => o.Source == "local-model-review") is { } review &&
            t.Observations.FirstOrDefault(o => o.Source != "local-model-review") is { } original &&
            !string.Equals(review.Label.Trim(), original.Label.Trim(), StringComparison.OrdinalIgnoreCase));
        bool capped = false;
        foreach (var a in ocr)
        {
            foreach (var b in omni)
            {
                if (++comparisons > 65536) { capped = true; break; }
                if (!a.Bounds.Intersects(b.Bounds)) continue;
                spatialCandidates++;
                if (string.Equals(a.Observations[0].Label.Trim(), b.Observations[0].Label.Trim(), StringComparison.OrdinalIgnoreCase)) exactAgreements++;
                else labelDisagreements++;
            }
            if (capped) break;
        }
        return new
        {
            boundsValid = result.Tags.All(t => t.Bounds.IsValid(source.Width, source.Height)),
            sourceHash = source.Sha256,
            sourceFileUnchanged = true,
            sourceHashValidated = result.Review.AcceptedReviews == 0 ? (bool?)null : result.Review.SourceImageSha256 == source.Sha256,
            scoreValidity = result.Tags.All(t => t.Confidence.Score is null || double.IsFinite(t.Confidence.Score.Value) && t.Confidence.Score >= 0 && t.Confidence.Score <= 1),
            evidenceIdsValid = result.Tags.All(t => t.Confidence.EvidenceIds.All(observations.Contains)),
            missingReviews = result.Review.MissingReviews,
            unsupportedClaims = new
            {
                check = "unknown IDs, invalid/foreign evidence IDs, nonfinite/out-of-range scores, and conservative hidden-state/action phrase checks",
                validationIssues = result.Review.ValidationIssues,
                semanticTruthVerified = false
            },
            providerAgreement = new
            {
                method = "overlapping OCR and OmniParser bounds with case-insensitive exact text equality; disagreement can reflect different granularity",
                spatialCandidates, exactAgreements, labelDisagreements, comparisonsCapped = capped,
                reviewLabelAgreements = result.Tags.Count(t => t.Observations.Any(o => o.Source == "local-model-review" && string.Equals(o.Label, t.Observations[0].Label, StringComparison.OrdinalIgnoreCase))),
                calibratedAccuracy = (double?)null
            },
            providerComparison = new
            {
                ocrWordRegions = ocr.Length,
                omniParserRegions = omni.Length,
                localModelReviews = reviewed.Length,
                localModelTargetMode = result.Review.TargetMode,
                localModelReviewCoverage = result.Review.EligibleTagCount == 0 ? (double?)null :
                    (double)result.Review.AcceptedReviews / result.Review.EligibleTagCount,
                localModelUnreviewedOcr = result.Review.UnreviewedOcrCount,
                reviewLabelChanges = reviewChanges,
                highConfidenceVagueReviews = reviewed.Count(t =>
                    t.Confidence.Score >= 0.8 &&
                    t.Observations.FirstOrDefault(o => o.Source == "local-model-review") is { } review &&
                    LocalProviders.IsVagueReviewLabel(review.Label)),
                localReviewScoreAverage = reviewScores.Length == 0 ? (double?)null : reviewScores.Average(),
                localReviewScoreMinimum = reviewScores.Length == 0 ? (double?)null : reviewScores.Min(),
                localReviewScoreMaximum = reviewScores.Length == 0 ? (double?)null : reviewScores.Max(),
                omniExposedScores = omni.Sum(t => t.Observations.Count(o => o.Source == "omniparser" && o.Score.HasValue)),
                calibratedAccuracy = (double?)null,
                recommendation = "Use native OCR for exact text evidence, OmniParser for region bounds/roles, and local-model review only for an uncalibrated semantic second opinion."
            },
            atlasCoverage = result.Atlas?.Coverage,
            atlasSourceHashValid = result.Atlas is null ? (bool?)null : result.Atlas.SourceImageSha256 == source.Sha256,
            nativeProviderFailuresPreserved = true,
            persistedManifestExcludesOwnArtifact = true,
            reconstruction = "Approximate cell palette; no pixel-perfect, lossless, HDR recovery or semantic accuracy claim."
        };
    }

    private static ImageRequest Snapshot(ImageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new()
        {
            InputPath = request.InputPath, OutputDirectory = request.OutputDirectory,
            OmniParserEndpoint = request.OmniParserEndpoint, LocalModelEndpoint = request.LocalModelEndpoint, LocalModel = request.LocalModel,
            EnableOmniParser = request.EnableOmniParser, EnableLocalReview = request.EnableLocalReview,
            ProvisionWindowsModels = request.ProvisionWindowsModels, GridCellSize = request.GridCellSize
        };
    }

    private static string FailureJson(string schema, Exception error) => Json.Write(new
    {
        schema, status = "failed", error = new { type = error.GetType().Name, message = error.Message, hresult = $"0x{error.HResult:X8}" }
    });
}
