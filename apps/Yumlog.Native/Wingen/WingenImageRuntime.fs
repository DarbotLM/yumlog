namespace Wingen.Image

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks

[<AbstractClass; Sealed>]
type WingenImageRuntime private () =
    static let snapshot(request: ImageRequest) =
        if isNull (box request) then
            raise (ArgumentNullException("request"))
        ImageRequest(
            InputPath = request.InputPath,
            OutputDirectory = request.OutputDirectory,
            OmniParserEndpoint = request.OmniParserEndpoint,
            LocalModelEndpoint = request.LocalModelEndpoint,
            LocalModel = request.LocalModel,
            EnableOmniParser = request.EnableOmniParser,
            EnableLocalReview = request.EnableLocalReview,
            ProvisionWindowsModels = request.ProvisionWindowsModels,
            GridCellSize = request.GridCellSize)

    static let failureJson(schema: string, error: exn) =
        Json.Write(
            box
                {| schema = schema
                   status = "failed"
                   error =
                       {| ``type`` = error.GetType().Name
                          message = error.Message
                          hresult = sprintf "0x%08X" (uint32 error.HResult) |} |})

    static let addOcrTags(result: Analysis) =
        let source = result.Source |> nonNull
        let ids = HashSet<string>(StringComparer.Ordinal)
        for word in result.Ocr.Lines |> Seq.collect (fun line -> line.Words) do
            if not (word.Bounds.IsValid(source.Width, source.Height)) then
                result.Limitations.Add(
                    "OCR word bounds outside source pixels or with zero area were retained in raw OCR but excluded from spatial tags.")
            elif result.Tags.Count >= Safety.MaxTags then
                result.Limitations.Add("OCR tag limit reached; remaining words are retained only in OCR.")
            else
                let baseId =
                    Safety.TagId("ocr", source.Sha256, word.Text, word.Bounds)
                let mutable id = baseId
                let mutable suffix = 2
                while not (ids.Add(id)) do
                    id <- baseId + "-" + string suffix
                    suffix <- suffix + 1
                let tag = Tag(id, word.Text, "text", word.Bounds)
                let observation =
                    Observation(
                        id + ":observation",
                        result.Ocr.Provider |> Option.ofObj |> Option.defaultValue "",
                        word.Text,
                        "text",
                        word.Bounds,
                        word.Confidence,
                        word.ConfidenceSource)
                tag.Observations.Add(observation)
                tag.Confidence <-
                    Confidence(
                        Nullable<float>(),
                        "unmeasured-semantic-label",
                        null,
                        [| observation.Id |])
                result.Tags.Add(tag)

    static let attachFlipcards(result: Analysis) =
        for tag in result.Tags do
            tag.Flipcard <-
                nonNull (box
                    {| schema = "urn:wingen.image:evidence-flipcard:v1"
                       front =
                           {| id = tag.Id
                              label = tag.Label
                              role = tag.Role
                              bounds = tag.Bounds
                              confidence = tag.Confidence |}
                       back =
                           {| source = result.Source
                              observations = tag.Observations
                              evidenceIds =
                                  tag.Observations
                                  |> Seq.map (fun observation -> observation.Id)
                                  |> Seq.toArray
                              interpretation =
                                  "Provider observations and optional local-model review; a self-reported score is not a calibrated probability."
                              unknown =
                                  [| "hidden UI state"
                                     "actions"
                                     "exact font"
                                     "semantic ground truth" |] |} |})

    static let reflect(result: Analysis) =
        let source = result.Source |> nonNull
        let observations =
            result.Tags
            |> Seq.collect (fun tag -> tag.Observations)
            |> Seq.map (fun observation -> observation.Id)
            |> fun values -> HashSet<string>(values, StringComparer.Ordinal)
        let mutable exactAgreements = 0
        let mutable labelDisagreements = 0
        let mutable spatialCandidates = 0
        let mutable comparisons = 0
        let ocr =
            result.Tags
            |> Seq.filter (fun tag ->
                tag.Observations
                |> Seq.exists (fun observation ->
                    observation.Source = "windows-ai-ocr"
                    || observation.Source = "windows-media-ocr"))
            |> Seq.toArray
        let omni =
            result.Tags
            |> Seq.filter (fun tag ->
                tag.Observations
                |> Seq.exists (fun observation -> observation.Source = "omniparser"))
            |> Seq.toArray
        let reviewed =
            result.Tags
            |> Seq.filter (fun tag ->
                tag.Observations
                |> Seq.exists (fun observation -> observation.Source = "local-model-review"))
            |> Seq.toArray
        let reviewScores =
            reviewed
            |> Array.choose (fun tag -> Option.ofNullable tag.Confidence.Score)
        let reviewChanges =
            reviewed
            |> Array.sumBy (fun tag ->
                let review =
                    tag.Observations
                    |> Seq.tryFind (fun observation -> observation.Source = "local-model-review")
                let original =
                    tag.Observations
                    |> Seq.tryFind (fun observation -> observation.Source <> "local-model-review")
                match review, original with
                | Some review, Some original ->
                    if String.Equals(
                           review.Label.Trim(),
                           original.Label.Trim(),
                           StringComparison.OrdinalIgnoreCase) then
                        0
                    else
                        1
                | _ -> 0)
        let mutable capped = false
        for left in ocr do
            for right in omni do
                if not capped then
                    comparisons <- comparisons + 1
                    if comparisons > 65536 then
                        capped <- true
                    elif left.Bounds.Intersects(right.Bounds) then
                        spatialCandidates <- spatialCandidates + 1
                        if String.Equals(
                               left.Observations[0].Label.Trim(),
                               right.Observations[0].Label.Trim(),
                               StringComparison.OrdinalIgnoreCase) then
                            exactAgreements <- exactAgreements + 1
                        else
                            labelDisagreements <- labelDisagreements + 1
        let atlas =
            match result.Atlas with
            | :? Atlas as atlas -> Some atlas
            | _ -> None
        nonNull (box
            {| boundsValid =
                   result.Tags |> Seq.forall (fun tag -> tag.Bounds.IsValid(source.Width, source.Height))
               sourceHash = source.Sha256
               sourceFileUnchanged = true
               sourceHashValidated =
                   (if result.Review.AcceptedReviews = 0 then
                        Nullable<bool>()
                    else
                        Nullable<bool>(result.Review.SourceImageSha256 = source.Sha256))
               scoreValidity =
                   result.Tags
                   |> Seq.forall (fun tag ->
                       not tag.Confidence.Score.HasValue
                       || (Double.IsFinite(tag.Confidence.Score.Value)
                           && tag.Confidence.Score.Value >= 0.0
                           && tag.Confidence.Score.Value <= 1.0))
               evidenceIdsValid =
                   result.Tags
                   |> Seq.forall (fun tag ->
                       tag.Confidence.EvidenceIds |> Array.forall observations.Contains)
               missingReviews = result.Review.MissingReviews
               unsupportedClaims =
                   {| check =
                       "unknown IDs, invalid/foreign evidence IDs, nonfinite/out-of-range scores, and conservative hidden-state/action phrase checks"
                      validationIssues = result.Review.ValidationIssues
                      semanticTruthVerified = false |}
               providerAgreement =
                   {| method =
                       "overlapping OCR and OmniParser bounds with case-insensitive exact text equality; disagreement can reflect different granularity"
                      spatialCandidates = spatialCandidates
                      exactAgreements = exactAgreements
                      labelDisagreements = labelDisagreements
                      comparisonsCapped = capped
                      reviewLabelAgreements =
                          result.Tags
                          |> Seq.filter (fun tag ->
                              tag.Observations
                              |> Seq.exists (fun observation ->
                                  observation.Source = "local-model-review"
                                  && String.Equals(
                                      observation.Label,
                                      tag.Observations[0].Label,
                                      StringComparison.OrdinalIgnoreCase)))
                          |> Seq.length
                      calibratedAccuracy = Nullable<float>() |}
               providerComparison =
                   {| ocrWordRegions = ocr.Length
                      omniParserRegions = omni.Length
                      localModelReviews = reviewed.Length
                      localModelTargetMode = result.Review.TargetMode
                      localModelReviewCoverage =
                          (if result.Review.EligibleTagCount = 0 then
                               Nullable<float>()
                           else
                               Nullable<float>(
                                   float result.Review.AcceptedReviews
                                   / float result.Review.EligibleTagCount))
                      localModelUnreviewedOcr = result.Review.UnreviewedOcrCount
                      reviewLabelChanges = reviewChanges
                      highConfidenceVagueReviews =
                          reviewed
                          |> Array.filter (fun tag ->
                              tag.Confidence.Score.HasValue
                              && tag.Confidence.Score.Value >= 0.8
                              && tag.Observations
                                 |> Seq.exists (fun observation ->
                                     observation.Source = "local-model-review"
                                     && LocalProviders.IsVagueReviewLabel(observation.Label)))
                          |> Array.length
                      localReviewScoreAverage =
                          (if reviewScores.Length = 0 then Nullable<float>() else Nullable<float>(Array.average reviewScores))
                      localReviewScoreMinimum =
                          (if reviewScores.Length = 0 then Nullable<float>() else Nullable<float>(Array.min reviewScores))
                      localReviewScoreMaximum =
                          (if reviewScores.Length = 0 then Nullable<float>() else Nullable<float>(Array.max reviewScores))
                      omniExposedScores =
                          omni
                          |> Array.sumBy (fun tag ->
                              tag.Observations
                              |> Seq.filter (fun observation ->
                                  observation.Source = "omniparser"
                                  && observation.Score.HasValue)
                              |> Seq.length)
                      calibratedAccuracy = Nullable<float>()
                      recommendation =
                          "Use native OCR for exact text evidence, OmniParser for region bounds/roles, and local-model review only for an uncalibrated semantic second opinion." |}
               atlasCoverage = atlas |> Option.map (fun value -> value.Coverage) |> Option.toNullable
               atlasSourceHashValid =
                   (match atlas with
                    | None -> Nullable<bool>()
                    | Some value -> Nullable<bool>(value.SourceImageSha256 = source.Sha256))
               nativeProviderFailuresPreserved = true
               persistedManifestExcludesOwnArtifact = true
               reconstruction =
                   "Approximate cell palette; no pixel-perfect, lossless, HDR recovery or semantic accuracy claim." |})

    static member StatusJsonAsync(request: ImageRequest, token: CancellationToken) : Task<string> =
        task {
            try
                let request = snapshot(request)
                Safety.ValidateRequest(request)
                token.ThrowIfCancellationRequested()
                let runtime = WindowsRuntime.Identity()
                let providers =
                    ResizeArray<Provider>(
                        [| WindowsProviders.Status(false)
                           WindowsProviders.Status(true) |])
                let! local =
                    Task.WhenAll(
                        LocalProviders.StatusAsync(request, false, token),
                        LocalProviders.StatusAsync(request, true, token))
                providers.AddRange(local)
                let cpu = Provider("windows-media-ocr", "unmeasured")
                try
                    let engine =
                        Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages()
                    if isNull engine then
                        cpu.Status <- "blocked"
                        cpu.Message <- "No installed OCR language."
                    else
                        cpu.Status <- "ready"
                        cpu.Message <-
                            $"Native CPU OCR language {engine.RecognizerLanguage.LanguageTag}; maximum tile dimension {Windows.Media.Ocr.OcrEngine.MaxImageDimension}. No NPU/GPU claim."
                with error ->
                    cpu.Fail(error)
                providers.Add(cpu)
                return
                    Json.Write(
                        box
                            {| schema = "urn:wingen.image:status:v1"
                               status =
                                   if providers
                                      |> Seq.forall (fun provider ->
                                          provider.Status = "ready" || provider.Status = "disabled") then
                                       "ready"
                                   else
                                       "partial"
                               runtime = runtime
                               providers = providers
                               provisioningAttempted = false
                               limits =
                                   {| imageBytes = Safety.MaxBytes
                                      imagePixels = Safety.MaxPixels
                                      atlasCells = Safety.MaxCells
                                      ocrTiles = 64
                                      localRequestSeconds = 180
                                      localReviewTotalSeconds = 600
                                      localReviewBatchSeconds = 120
                                      localReviewBatchTags = LocalProviders.ReviewBatchSize |}
                               limitations =
                                   [| "Readiness is reported exactly; NotReady does not imply unsupported hardware."
                                      "Local model inventory is not proof of successful inference. No models are downloaded by status." |] |})
            with error ->
                return failureJson("urn:wingen.image:status:v1", error)
        }

    static member StatusJsonAsync(request: ImageRequest) =
        WingenImageRuntime.StatusJsonAsync(request, CancellationToken.None)

    static member ProvisionJsonAsync(feature: string, token: CancellationToken) : Task<string> =
        task {
            try
                if not (Array.contains feature [| "ocr"; "description"; "all" |]) then
                    raise (ArgumentException("Feature must be ocr, description, or all."))
                token.ThrowIfCancellationRequested()
                let runtime = WindowsRuntime.Identity()
                let providers = ResizeArray<Provider>()
                if feature = "ocr" || feature = "all" then
                    let! provider = WindowsProviders.ProvisionAsync(false, token)
                    providers.Add(provider)
                if feature = "description" || feature = "all" then
                    let! provider = WindowsProviders.ProvisionAsync(true, token)
                    providers.Add(provider)
                return
                    Json.Write(
                        box
                            {| schema = "urn:wingen.image:provision:v1"
                               status =
                                   if providers |> Seq.forall (fun provider -> provider.Status = "ready") then
                                       "completed"
                                   elif providers |> Seq.exists (fun provider -> provider.Status = "ready") then
                                       "partial"
                                   else
                                       "failed"
                               feature = feature
                               runtime = runtime
                               providers = providers
                               limitations =
                                   [| "Only the documented EnsureReadyAsync path is used. OS policy, Store state, package identity and hardware gates are not bypassed." |] |})
            with error ->
                return failureJson("urn:wingen.image:provision:v1", error)
        }

    static member ProvisionJsonAsync(feature: string) =
        WingenImageRuntime.ProvisionJsonAsync(feature, CancellationToken.None)

    static member AnalyzeJsonAsync(request: ImageRequest, token: CancellationToken) : Task<string> =
        task {
            let result = Analysis()
            try
                let request = snapshot(request)
                Safety.ValidateRequest(request)
                token.ThrowIfCancellationRequested()
                let! loaded = SourceImage.LoadAsync(request.InputPath, token)
                use image = loaded
                result.Source <- image.Source
                if Safety.CellCount(image.Source.Width, image.Source.Height, request.GridCellSize)
                   > int64 Safety.MaxCells then
                    raise (
                        InvalidDataException(
                            "Atlas exceeds 262144 cells. Specify a larger GridCellSize; source pixels are never silently omitted."))
                let writer =
                    if String.IsNullOrWhiteSpace(request.OutputDirectory) then
                        None
                    else
                        Some(
                            ArtifactWriter(
                                request.OutputDirectory,
                                image.Source.Path))
                result.Runtime <- WindowsRuntime.Identity() :> obj
                result.Limitations.Add(
                    "Only the first raster frame is analyzed; EXIF orientation is not applied. Coordinates address decoded source pixels.")
                let! native =
                    if request.ProvisionWindowsModels then
                        WindowsProviders.ProvisionAsync(false, token)
                    else
                        Task.FromResult(WindowsProviders.Status(false))
                let! description =
                    if request.ProvisionWindowsModels then
                        WindowsProviders.ProvisionAsync(true, token)
                    else
                        Task.FromResult(WindowsProviders.Status(true))
                result.Providers.Add(native)
                result.Providers.Add(description)
                let! nativeOcr =
                    WindowsProviders.OcrAsync(
                        image,
                        native,
                        false,
                        result.Limitations,
                        token)
                result.Ocr <- nativeOcr
                let classic = Provider("windows-media-ocr", "unmeasured")
                result.Providers.Add(classic)
                if native.Status <> "completed" then
                    token.ThrowIfCancellationRequested()
                    let! fallback =
                        WindowsProviders.OcrAsync(
                            image,
                            classic,
                            true,
                            result.Limitations,
                            token)
                    if fallback.Status = "completed" || fallback.Lines.Count > 0 then
                        result.Ocr <- fallback
                    result.Limitations.Add(
                        "Windows AI OCR did not complete; CPU fallback does not change the Windows AI provider's blocked/failed state.")
                else
                    classic.Status <- "disabled"
                    classic.Message <-
                        "Fallback not needed because Windows AI OCR completed."
                addOcrTags(result)
                token.ThrowIfCancellationRequested()
                let! imageDescription =
                    WindowsProviders.DescribeAsync(image, description, token)
                result.Description <- imageDescription
                if description.Status <> "completed" then
                    result.Limitations.Add(
                        "Windows AI ImageDescription did not complete. Local-review description, if any, remains a separate inferred source.")
                let omniProvider = Provider("omniparser", "not-exposed")
                let reviewProvider =
                    Provider("local-model-review", "uncalibrated-self-reported-score", request.LocalModel)
                result.Providers.Add(omniProvider)
                result.Providers.Add(reviewProvider)
                let png =
                    if request.EnableOmniParser || request.EnableLocalReview then
                        image.CanonicalPng()
                    else
                        Array.empty<byte>
                let! omni =
                    LocalProviders.ParseAsync(
                        image,
                        png,
                        request,
                        omniProvider,
                        result.Tags,
                        token)
                token.ThrowIfCancellationRequested()
                let! review, reviewRaw =
                    LocalProviders.ReviewAsync(
                        image,
                        png,
                        request,
                        reviewProvider,
                        result.Tags,
                        token)
                result.Review <- review
                result.Limitations.AddRange(omni.Diagnostics)
                attachFlipcards(result)
                let atlasProvider = Provider("bitdot-atlas", "measured-pixel-grid")
                result.Providers.Add(atlasProvider)
                let clock = Diagnostics.Stopwatch.StartNew()
                try
                    result.Atlas <-
                        BitdotAtlas.Build(image, request.GridCellSize, result.Tags, token) :> obj
                    atlasProvider.Status <- "completed"
                    atlasProvider.Message <-
                        "All source pixels measured; edge cells retain exact clipped source bounds. Coverage is geometric, not semantic accuracy."
                with error ->
                    atlasProvider.Fail(error)
                    result.Limitations.Add(error.Message)
                atlasProvider.DurationMs <- clock.ElapsedMilliseconds
                use original = File.OpenRead(image.Source.Path)
                let! currentHashBytes = SHA256.HashDataAsync(original, token)
                let currentHash = Convert.ToHexStringLower(currentHashBytes)
                if not (currentHash.Equals(image.Source.Sha256, StringComparison.Ordinal)) then
                    raise (
                        InvalidDataException(
                            "The source file changed during image analysis; its receipt is not accepted as current."))
                result.Reflection <- reflect(result)
                result.Status <-
                    if result.Providers
                       |> Seq.forall (fun provider ->
                           provider.Status = "completed" || provider.Status = "disabled") then
                        "completed"
                    elif result.Providers
                         |> Seq.exists (fun provider ->
                             provider.Status = "completed" || provider.Status = "partial") then
                        "partial"
                    else
                        "failed"
                match writer with
                | None -> ()
                | Some writer ->
                    token.ThrowIfCancellationRequested()
                    result.Artifacts.Add(
                        writer.Json(
                            "ocr",
                            "ocr.json",
                            box
                                {| schema = "urn:wingen.image:ocr:v1"
                                   source = result.Source
                                   selected = result.Ocr
                                   native = nativeOcr
                                   providers = [| native; classic |] |}))
                    result.Artifacts.Add(
                        writer.Json(
                            "visionDescription",
                            "description.json",
                            box
                                {| schema = "urn:wingen.image:description:v1"
                                   source = result.Source
                                   description = result.Description
                                   localReviewDescription = review.Description
                                   providers = [| description; reviewProvider |] |}))
                    result.Artifacts.Add(
                        writer.Json(
                            "visionTags",
                            "omniparser.json",
                            box
                                {| source = result.Source
                                   provider = omniProvider
                                   parse = omni
                                   tags = result.Tags |}))
                    match omni.AnnotatedPng with
                    | null -> ()
                    | annotated ->
                        result.Artifacts.Add(
                            writer.Bytes("visionTags", "omniparser-annotated.png", annotated))
                    result.Artifacts.Add(
                        writer.Json(
                            "confidenceReview",
                            "review.json",
                            box
                                {| review = review
                                   provider = reviewProvider
                                   source = result.Source |}))
                    match review.OverviewPng with
                    | null -> ()
                    | overview ->
                        result.Artifacts.Add(
                            writer.Bytes("confidenceReviewInput", "review-overview.png", overview))
                    if reviewRaw.HasValue then
                        result.Artifacts.Add(
                            writer.Json(
                                "confidenceReview",
                                "review-raw.json",
                                box
                                    {| schema = "urn:wingen.image:local-review-raw:v1"
                                       source = result.Source
                                       endpoint = request.LocalModelEndpoint
                                       model = request.LocalModel
                                       promptVersion = LocalProviders.PromptVersion
                                       inputEncoding =
                                           "explicit review-input transforms; OCR/OmniParser inputs remain full resolution"
                                       inputs = review.Inputs
                                       batches = review.Batches
                                       response = reviewRaw.Value |}))
                    match result.Atlas with
                    | :? Atlas as atlas ->
                        result.Artifacts.Add(
                            writer.Json("bitdotAtlas", "bitdotatlas.json", box atlas))
                        result.Artifacts.Add(
                            writer.Bytes(
                                "atlasOverlay",
                                "transparentoverlay.png",
                                BitdotAtlas.Overlay(atlas, image.Source, result.Tags)))
                        result.Artifacts.Add(
                            writer.Json(
                                "uiContext",
                                "UIreconstructioncontext.json",
                                BitdotAtlas.Context(atlas, image.Source, result.Tags)))
                    | _ -> ()
                    result.Artifacts.Add(
                        writer.Json("wingenImage", "image-analysis.json", box result))
            with error ->
                result.Status <- "failed"
                result.Error <-
                    nonNull (box
                        {| ``type`` = error.GetType().Name
                           message = error.Message
                           hresult = sprintf "0x%08X" (uint32 error.HResult) |})
                result.Limitations.Add(
                    if error :? OperationCanceledException then
                        "Analysis cancelled; any already written artifacts are retained and listed."
                    else
                        error.Message)
            return Json.Write(result)
        }

    static member AnalyzeJsonAsync(request: ImageRequest) =
        WingenImageRuntime.AnalyzeJsonAsync(request, CancellationToken.None)
