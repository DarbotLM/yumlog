using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wingen.Image;

public sealed class ImageRequest
{
    public string InputPath { get; set; } = "";
    public string? OutputDirectory { get; set; }
    public string OmniParserEndpoint { get; set; } = "http://127.0.0.1:5118/omniparser";
    public string LocalModelEndpoint { get; set; } = "http://127.0.0.1:5118/ollama";
    public string LocalModel { get; set; } = "qwen3-vl:2b-instruct";
    public bool EnableOmniParser { get; set; } = true;
    public bool EnableLocalReview { get; set; } = true;
    public bool ProvisionWindowsModels { get; set; }
    public int GridCellSize { get; set; } = 8;
}

internal static class Json
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };
    internal static string Write(object value) => JsonSerializer.Serialize(value, Options);
}

internal sealed class Provider(string id, string confidenceKind, string? model = null)
{
    public string Id { get; set; } = id;
    public string Status { get; set; } = "not-run";
    public string? Model { get; set; } = model;
    public string Message { get; set; } = "";
    public string? Hresult { get; set; }
    public long DurationMs { get; set; }
    public string ConfidenceKind { get; set; } = confidenceKind;
    public string? ReadyState { get; set; }
    public object? Provisioning { get; set; }
    public string? ResultStatus { get; set; }
    internal void Fail(Exception error)
    {
        Status = error is OperationCanceledException or TimeoutException ? "timeout" : "failed";
        Message = error.Message;
        Hresult = $"0x{error.HResult:X8}";
    }
}

internal sealed record Source(string Path, string Sha256, int Width, int Height);
internal sealed record Bounds(double X, double Y, double Width, double Height)
{
    internal bool IsValid(int width, int height) =>
        double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Width) && double.IsFinite(Height)
        && X >= 0 && Y >= 0 && Width > 0 && Height > 0 && X + Width <= width + .001 && Y + Height <= height + .001;
    internal bool Intersects(Bounds other) =>
        X < other.X + other.Width && X + Width > other.X && Y < other.Y + other.Height && Y + Height > other.Y;
}
internal sealed record Word(string Text, Bounds Bounds, double? Confidence, string ConfidenceSource, object? Quadrilateral = null)
{
    public string SourceKind => Confidence.HasValue ? "provider-measured" : "unmeasured";
}
internal sealed record OcrLine(string Text, List<Word> Words);
internal sealed class Ocr
{
    public string? Provider { get; set; }
    public string Status { get; set; } = "unavailable";
    public string Text { get; set; } = "";
    public List<OcrLine> Lines { get; set; } = [];
    public double? TextAngle { get; set; }
    public int TileCount { get; set; }
}
internal sealed class Description
{
    public string Provider { get; set; } = "windows-ai-description";
    public string? Model { get; set; }
    public string Text { get; set; } = "";
    public string Status { get; set; } = "unavailable";
    public string? ResultStatus { get; set; }
}
internal sealed record Confidence(double? Score, string Source, string? Model, string[] EvidenceIds, bool Calibrated = false);
internal sealed record Observation(string Id, string Source, string Label, string Role, Bounds Bounds,
    double? Score, string ConfidenceSource, string? Model = null, string? Reason = null, string[]? EvidenceIds = null,
    bool? Interactivity = null, string? UpstreamSource = null)
{
    public bool Calibrated => false;
}
internal sealed class Tag(string id, string label, string role, Bounds bounds)
{
    public string Id { get; set; } = id;
    public string Label { get; set; } = label;
    public string Role { get; set; } = role;
    public Bounds Bounds { get; set; } = bounds;
    public Confidence Confidence { get; set; } = new(null, "unmeasured", null, []);
    public List<Observation> Observations { get; set; } = [];
    public object? Flipcard { get; set; }
}
internal sealed class Review
{
    public string Status { get; set; } = "not-run";
    public string Model { get; set; } = "";
    public string Source { get; set; } = "local-model-review";
    public string Endpoint { get; set; } = "";
    public bool Calibrated => false;
    public string SourceImageSha256 { get; set; } = "";
    public string PromptVersion { get; set; } = LocalProviders.PromptVersion;
    public string Description { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<string> Limitations { get; set; } = [];
    public List<string> ValidationIssues { get; set; } = [];
    public int AcceptedReviews { get; set; }
    public int MissingReviews { get; set; }
    public string[] RequestedTagIds { get; set; } = [];
    public string TargetMode { get; set; } = "no-observations";
    public int EligibleTagCount { get; set; }
    public int AcceptedEligibleCount => AcceptedReviews;
    public int MissingEligibleCount => MissingReviews;
    public string[] MissingTagIds { get; set; } = [];
    public int UnreviewedOcrCount { get; set; }
    public int BatchSize => LocalProviders.ReviewBatchSize;
    public int TotalBudgetSeconds => 600;
    public int BatchBudgetSeconds => 120;
    public List<ReviewInput> Inputs { get; set; } = [];
    public List<ReviewBatch> Batches { get; set; } = [];
    internal byte[]? OverviewPng { get; set; }
}
internal sealed record ReviewInput(string Kind, string SourceImageSha256, string CanonicalPngSha256,
    int SourceWidth, int SourceHeight, int Width, int Height, string Algorithm, string PngSha256, string ArtifactName);
internal sealed class ReviewBatch
{
    public int Index { get; set; }
    public string SourceImageSha256 { get; set; } = "";
    public string InputPngSha256 { get; set; } = "";
    public string[] RequestedTagIds { get; set; } = [];
    public string[] MissingTagIds { get; set; } = [];
    public int AcceptedReviews { get; set; }
    public string Status { get; set; } = "not-run";
    public long DurationMs { get; set; }
    public long? ModelTotalDurationNs { get; set; }
    public int? PromptTokens { get; set; }
    public int? OutputTokens { get; set; }
    public string? DoneReason { get; set; }
    public string Description { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<string> ValidationIssues { get; set; } = [];
    public List<string> Limitations { get; set; } = [];
}
internal sealed record Artifact(string Kind, string Path, string Sha256);
internal sealed class Analysis
{
    public string Schema => "urn:wingen.image:analysis:v1";
    public string Status { get; set; } = "failed";
    public Source? Source { get; set; }
    public object? Runtime { get; set; }
    public List<Provider> Providers { get; set; } = [];
    public Ocr Ocr { get; set; } = new();
    public Description Description { get; set; } = new();
    public List<Tag> Tags { get; set; } = [];
    public Review Review { get; set; } = new();
    public Atlas? Atlas { get; set; }
    public List<Artifact> Artifacts { get; set; } = [];
    public List<string> Limitations { get; set; } = [];
    public object? Reflection { get; set; }
    public object? Error { get; set; }
}
