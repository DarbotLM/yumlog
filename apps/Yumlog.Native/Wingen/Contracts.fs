namespace Wingen.Image

open System
open System.Collections.Generic
open System.Text.Json
open System.Text.Json.Serialization

module internal WingenConstants =
    [<Literal>]
    let PromptVersion = "wingen-image-review-v3-separated-evidence"

    [<Literal>]
    let ReviewBatchSize = 8

module internal Json =
    let Options =
        JsonSerializerOptions(
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never)

    let Write<'T>(value: 'T) =
        JsonSerializer.Serialize(value, Options)

[<Sealed>]
type ImageRequest() =
    member val InputPath = "" with get, set
    member val OutputDirectory: string = Unchecked.defaultof<string> with get, set
    member val OmniParserEndpoint = "http://127.0.0.1:9157" with get, set
    member val LocalModelEndpoint = "http://127.0.0.1:8004" with get, set
    member val LocalModel = "winlm-local" with get, set
    member val EnableOmniParser = true with get, set
    member val EnableLocalReview = true with get, set
    member val ProvisionWindowsModels = false with get, set
    member val GridCellSize = 8 with get, set

[<Sealed>]
type Provider(id: string, confidenceKind: string, model: string | null) =
    new(id: string, confidenceKind: string) = Provider(id, confidenceKind, null)

    member val Id = id with get, set
    member val Status = "not-run" with get, set
    member val Model = model with get, set
    member val Message = "" with get, set
    member val Hresult: string | null = null with get, set
    member val DurationMs = 0L with get, set
    member val ConfidenceKind = confidenceKind with get, set
    member val ReadyState: string | null = null with get, set
    member val Provisioning: obj | null = null with get, set
    member val ResultStatus: string | null = null with get, set

    member this.Fail(error: exn) =
        this.Status <-
            match error with
            | :? OperationCanceledException
            | :? TimeoutException -> "timeout"
            | _ -> "failed"
        this.Message <- error.Message
        this.Hresult <- sprintf "0x%08X" (uint32 error.HResult)

[<Sealed>]
type Source(path: string, sha256: string, width: int, height: int) =
    member _.Path = path
    member _.Sha256 = sha256
    member _.Width = width
    member _.Height = height

[<Sealed>]
type Bounds(x: float, y: float, width: float, height: float) =
    member _.X = x
    member _.Y = y
    member _.Width = width
    member _.Height = height

    member this.IsValid(imageWidth: int, imageHeight: int) =
        Double.IsFinite(x)
        && Double.IsFinite(y)
        && Double.IsFinite(width)
        && Double.IsFinite(height)
        && x >= 0.0
        && y >= 0.0
        && width > 0.0
        && height > 0.0
        && x + width <= float imageWidth + 0.001
        && y + height <= float imageHeight + 0.001

    member this.Intersects(other: Bounds) =
        x < other.X + other.Width
        && x + width > other.X
        && y < other.Y + other.Height
        && y + height > other.Y

    override this.Equals(value: obj) =
        match value with
        | :? Bounds as other ->
            x = other.X && y = other.Y && width = other.Width && height = other.Height
        | _ -> false

    override _.GetHashCode() =
        HashCode.Combine(x, y, width, height)

    interface IEquatable<Bounds> with
        member this.Equals(other: Bounds | null) =
            match other with
            | null -> false
            | value -> x = value.X && y = value.Y && width = value.Width && height = value.Height

[<CLIMutable>]
type ProviderError =
    { Message: string
      Hresult: string }

[<CLIMutable>]
type ProvisioningReceipt =
    { Status: string
      PackageInstallationFailed: bool
      ErrorDisplayText: string | null
      Error: ProviderError | null
      ExtendedError: ProviderError | null }

[<Sealed>]
type Word
    (
        text: string,
        bounds: Bounds,
        confidence: Nullable<float>,
        confidenceSource: string,
        quadrilateral: obj | null
    ) =
    new(text: string, bounds: Bounds, confidence: Nullable<float>, confidenceSource: string) =
        Word(text, bounds, confidence, confidenceSource, null)

    member _.Text = text
    member _.Bounds = bounds
    member _.Confidence = confidence
    member _.ConfidenceSource = confidenceSource
    member _.Quadrilateral = quadrilateral
    member _.SourceKind = if confidence.HasValue then "provider-measured" else "unmeasured"

[<Sealed>]
type OcrLine(text: string, words: ResizeArray<Word>) =
    member _.Text = text
    member _.Words = words

[<Sealed>]
type Ocr() =
    member val Provider: string | null = null with get, set
    member val Status = "unavailable" with get, set
    member val Text = "" with get, set
    member val Lines = ResizeArray<OcrLine>() with get, set
    member val TextAngle = Nullable<float>() with get, set
    member val TileCount = 0 with get, set

[<Sealed>]
type Description() =
    member val Provider = "windows-ai-description" with get, set
    member val Model: string | null = null with get, set
    member val Text = "" with get, set
    member val Status = "unavailable" with get, set
    member val ResultStatus: string | null = null with get, set

[<Sealed>]
type Confidence(score: Nullable<float>, source: string, model: string | null, evidenceIds: string array, calibrated: bool) =
    new(score: Nullable<float>, source: string, model: string | null, evidenceIds: string array) =
        Confidence(score, source, model, evidenceIds, false)

    member _.Score = score
    member _.Source = source
    member _.Model = model
    member _.EvidenceIds = evidenceIds
    member _.Calibrated = calibrated

[<Sealed>]
type Observation
    (
        id: string,
        source: string,
        label: string,
        role: string,
        bounds: Bounds,
        score: Nullable<float>,
        confidenceSource: string,
        model: string | null,
        reason: string | null,
        evidenceIds: string array | null,
        interactivity: Nullable<bool>,
        upstreamSource: string | null
    ) =
    new
        (
            id: string,
            source: string,
            label: string,
            role: string,
            bounds: Bounds,
            score: Nullable<float>,
            confidenceSource: string
        ) =
        Observation(id, source, label, role, bounds, score, confidenceSource, null, null, null, Nullable<bool>(), null)

    new
        (
            id: string,
            source: string,
            label: string,
            role: string,
            bounds: Bounds,
            score: Nullable<float>,
            confidenceSource: string,
            model: string | null,
            reason: string | null,
            evidenceIds: string array | null
        ) =
        Observation(id, source, label, role, bounds, score, confidenceSource, model, reason, evidenceIds, Nullable<bool>(), null)

    member _.Id = id
    member _.Source = source
    member _.Label = label
    member _.Role = role
    member _.Bounds = bounds
    member _.Score = score
    member _.ConfidenceSource = confidenceSource
    member _.Model = model
    member _.Reason = reason
    member _.EvidenceIds = evidenceIds
    member _.Interactivity = interactivity
    member _.UpstreamSource = upstreamSource
    member _.Calibrated = false

[<Sealed>]
type Tag(id: string, label: string, role: string, bounds: Bounds) =
    member val Id = id with get, set
    member val Label = label with get, set
    member val Role = role with get, set
    member val Bounds = bounds with get, set
    member val Confidence = Confidence(Nullable<float>(), "unmeasured", null, Array.empty) with get, set
    member val Observations = ResizeArray<Observation>() with get, set
    member val Flipcard: obj | null = null with get, set

[<Sealed>]
type ReviewInput
    (
        kind: string,
        sourceImageSha256: string,
        canonicalPngSha256: string,
        sourceWidth: int,
        sourceHeight: int,
        width: int,
        height: int,
        algorithm: string,
        pngSha256: string,
        artifactName: string
    ) =
    member _.Kind = kind
    member _.SourceImageSha256 = sourceImageSha256
    member _.CanonicalPngSha256 = canonicalPngSha256
    member _.SourceWidth = sourceWidth
    member _.SourceHeight = sourceHeight
    member _.Width = width
    member _.Height = height
    member _.Algorithm = algorithm
    member _.PngSha256 = pngSha256
    member _.ArtifactName = artifactName

[<Sealed>]
type ReviewBatch() =
    member val Index = 0 with get, set
    member val SourceImageSha256 = "" with get, set
    member val InputPngSha256 = "" with get, set
    member val RequestedTagIds = Array.empty<string> with get, set
    member val MissingTagIds = Array.empty<string> with get, set
    member val AcceptedReviews = 0 with get, set
    member val Status = "not-run" with get, set
    member val DurationMs = 0L with get, set
    member val ModelTotalDurationNs = Nullable<int64>() with get, set
    member val PromptTokens = Nullable<int>() with get, set
    member val OutputTokens = Nullable<int>() with get, set
    member val DoneReason: string | null = null with get, set
    member val Description = "" with get, set
    member val Summary = "" with get, set
    member val ValidationIssues = ResizeArray<string>() with get, set
    member val Limitations = ResizeArray<string>() with get, set

[<Sealed>]
type Review() =
    member val Status = "not-run" with get, set
    member val Model = "" with get, set
    member val Source = "local-model-review" with get, set
    member val Endpoint = "" with get, set
    member _.Calibrated = false
    member val SourceImageSha256 = "" with get, set
    member val PromptVersion = WingenConstants.PromptVersion with get, set
    member val Description = "" with get, set
    member val Summary = "" with get, set
    member val Limitations = ResizeArray<string>() with get, set
    member val ValidationIssues = ResizeArray<string>() with get, set
    member val AcceptedReviews = 0 with get, set
    member val MissingReviews = 0 with get, set
    member val RequestedTagIds = Array.empty<string> with get, set
    member val TargetMode = "no-observations" with get, set
    member val EligibleTagCount = 0 with get, set
    member this.AcceptedEligibleCount = this.AcceptedReviews
    member this.MissingEligibleCount = this.MissingReviews
    member val MissingTagIds = Array.empty<string> with get, set
    member val UnreviewedOcrCount = 0 with get, set
    member _.BatchSize = WingenConstants.ReviewBatchSize
    member _.TotalBudgetSeconds = 600
    member _.BatchBudgetSeconds = 120
    member val Inputs = ResizeArray<ReviewInput>() with get, set
    member val Batches = ResizeArray<ReviewBatch>() with get, set
    member val OverviewPng: byte[] | null = null with get, set

[<Sealed>]
type Artifact(kind: string, path: string, sha256: string) =
    member _.Kind = kind
    member _.Path = path
    member _.Sha256 = sha256

[<Sealed>]
type Analysis() =
    member _.Schema = "urn:wingen.image:analysis:v1"
    member val Status = "failed" with get, set
    member val Source: Source | null = null with get, set
    member val Runtime: obj | null = null with get, set
    member val Providers = ResizeArray<Provider>() with get, set
    member val Ocr = Ocr() with get, set
    member val Description = Description() with get, set
    member val Tags = ResizeArray<Tag>() with get, set
    member val Review = Review() with get, set
    member val Atlas: obj | null = null with get, set
    member val Artifacts = ResizeArray<Artifact>() with get, set
    member val Limitations = ResizeArray<string>() with get, set
    member val Reflection: obj | null = null with get, set
    member val Error: obj | null = null with get, set
