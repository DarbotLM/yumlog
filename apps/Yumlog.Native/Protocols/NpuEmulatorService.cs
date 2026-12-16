using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;

namespace Yumlog.Protocols;

internal sealed class NpuEmulatorService
{
    private readonly object gate = new();
    private readonly IConfiguration configuration;
    private readonly FeatureState feature = new(
        "TextRecognizer",
        "NotReady",
        "Idle",
        "Emulated NPU worker has not been provisioned.",
        "npu-emulated-cpu",
        "darbotlabs/npu-emulator-worker:cpu-ocr");
    private readonly List<ModelInfo> models;
    private readonly List<TraceRecord> traces = [];

    public NpuEmulatorService(IConfiguration configuration)
    {
        this.configuration = configuration;
        models =
        [
            new(
                "text-recognizer-ocr-v1",
                "ocr",
                "npu-emulated-cpu",
                feature.WorkerImage,
                "Idle")
        ];
    }

    public object Features() => new[] { State() };

    public FeatureState State()
    {
        lock (gate) return feature.Clone();
    }

    public FeatureState EnsureReady()
    {
        var probe = Probe();
        lock (gate)
        {
            if (probe.Available)
            {
                SetStatus(
                    "NotReady",
                    "PullingContainer",
                    $"Container runtime is available. Worker image {feature.WorkerImage} is the next provisioning artifact.");
            }
            else
            {
                SetStatus(
                    "NotSupportedOnCurrentSystem",
                    "Failed",
                    $"Container runtime probe failed: {probe.Detail}");
            }

            RecordTrace("ensure-ready", feature.Detail, null);
            return feature.Clone();
        }
    }

    public ContainerRuntimeProbe Probe()
    {
        try
        {
            var start = new ProcessStartInfo("docker")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("--version");
            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("Docker process could not be started.");
            var standardOutput = process.StandardOutput.ReadToEnd().Trim();
            var standardError = process.StandardError.ReadToEnd().Trim();
            process.WaitForExit(5000);
            return process.HasExited && process.ExitCode == 0
                ? new("docker", true, standardOutput, standardOutput)
                : new("docker", false, null, standardError);
        }
        catch (Exception error)
        {
            return new("docker", false, null, error.Message);
        }
    }

    public ModelInfo[] Models()
    {
        lock (gate) return models.ToArray();
    }

    public TraceRecord[] Traces()
    {
        lock (gate) return traces.ToArray();
    }

    public RecognizeResult Recognize(RecognizeRequest request)
    {
        if (request.Mode != "npu-emulated-cpu")
            throw new ProtocolException(-32602, $"Unsupported emulator mode '{request.Mode}'. Use npu-emulated-cpu.");

        var path = OperationRegistry.AllowedPath(
            request.ImagePath,
            configuration.GetSection("Protocols:AllowedRoots").Get<string[]>() ?? []);
        lock (gate)
        {
            var traceId = request.Trace
                ? RecordTrace("recognize", "Recognition request accepted.", path)
                : null;
            return new(
                "npu-emulator.cpu.ocr",
                false,
                feature.State == "Ready"
                    ? "Worker RPC execution is not wired yet."
                    : $"Emulated NPU worker is not ready. Current state: {feature.State}.",
                "",
                [],
                traceId);
        }
    }

    private void SetStatus(string state, string status, string detail)
    {
        feature.State = state;
        feature.ProvisioningStatus = status;
        feature.Detail = detail;
        for (var index = 0; index < models.Count; index++)
            models[index] = models[index] with { Status = status };
    }

    private string RecordTrace(string kind, string detail, string? imagePath)
    {
        var id = $"trace-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        traces.Add(new(
            id,
            kind,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            feature.State,
            detail,
            imagePath));
        return id;
    }

    internal sealed class FeatureState(
        string name,
        string state,
        string provisioningStatus,
        string detail,
        string target,
        string workerImage)
    {
        public string Name { get; } = name;
        public string State { get; set; } = state;
        [JsonPropertyName("provisioningStatus")]
        public string ProvisioningStatus { get; set; } = provisioningStatus;
        public string Detail { get; set; } = detail;
        public string Target { get; } = target;
        public string WorkerImage { get; } = workerImage;

        public FeatureState Clone() => new(
            Name,
            State,
            ProvisioningStatus,
            Detail,
            Target,
            WorkerImage);
    }

    internal sealed record ModelInfo(
        string Id,
        string Role,
        string Target,
        string WorkerImage,
        string Status);

    internal sealed record ContainerRuntimeProbe(
        string Runtime,
        bool Available,
        string? Version,
        string Detail);

    internal sealed record TraceRecord(
        string Id,
        string Kind,
        [property: JsonPropertyName("timestampUnixMs")] long TimestampUnixMs,
        string State,
        string Detail,
        string? ImagePath);

    internal sealed record RecognizeRequest(
        [property: JsonPropertyName("imagePath")] string ImagePath,
        string Mode,
        bool Trace);

    internal sealed record RecognizeResult(
        string Provider,
        bool IsAvailable,
        string Message,
        string Text,
        object[] Lines,
        string? TraceId);
}
