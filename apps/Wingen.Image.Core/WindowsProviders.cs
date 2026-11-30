using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.Graphics.Imaging;
using Microsoft.Windows.AI;
using Microsoft.Windows.AI.ContentSafety;
using Microsoft.Windows.AI.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Wingen.Image;

internal static class WindowsRuntime
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint length, StringBuilder? name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string module);
    [DllImport("Microsoft.WindowsAppRuntime.Bootstrap.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MddBootstrapInitialize2(uint majorMinor, string? tag, ulong minimumVersion, uint options);

    private static readonly Lazy<Bootstrap> State = new(Initialize, LazyThreadSafetyMode.ExecutionAndPublication);
    internal sealed record Bootstrap(string Status, string Mode, string? PackageFullName, int IdentityError,
        string RequestedVersion, string? Hresult, string Message);
    private static Bootstrap Initialize()
    {
        string? identity = null;
        uint length = 0;
        int error = GetCurrentPackageFullName(ref length, null);
        if (error == 122)
        {
            var value = new StringBuilder((int)length);
            error = GetCurrentPackageFullName(ref length, value);
            if (error == 0) identity = value.ToString();
        }
        try
        {
            if (GetModuleHandleW("Microsoft.WindowsAppRuntime.dll") != IntPtr.Zero)
                return new("initialized", "host-owned", identity, error, "2.2", null, "Using the host's already loaded Windows App Runtime; no shutdown is performed by this SDK.");
            int hr = MddBootstrapInitialize2(0x00020002, null, 0, 0x0010);
            return new(hr >= 0 ? "initialized" : "failed", identity is null ? "unpackaged-bootstrap" : "package-identity-noop",
                identity, error, "2.2", hr < 0 ? $"0x{hr:X8}" : null,
                hr < 0 ? "Windows App Runtime bootstrap failed; native CPU OCR remains independent." :
                "Bootstrap 2.2, OnPackageIdentity_NOOP; capability and model readiness are reported separately.");
        }
        catch (Exception ex) { return new("failed", "bootstrap-error", identity, error, "2.2", $"0x{ex.HResult:X8}", ex.Message); }
    }
    internal static Bootstrap Identity => State.Value;
}

internal static class WindowsProviders
{
    internal static Provider Status(bool description)
    {
        var provider = new Provider(description ? "windows-ai-description" : "windows-ai-ocr",
            description ? "not-exposed" : "word-match-confidence");
        var watch = Stopwatch.StartNew();
        try
        {
            var runtime = WindowsRuntime.Identity;
            if (runtime.Status == "failed")
            {
                provider.Status = "blocked";
                provider.Message = runtime.Message;
                provider.Hresult = runtime.Hresult;
                return provider;
            }
            var state = description ? ImageDescriptionGenerator.GetReadyState() : TextRecognizer.GetReadyState();
            provider.ReadyState = state.ToString();
            provider.Status = state == AIFeatureReadyState.Ready ? "ready" : "blocked";
            provider.Message = $"Windows API GetReadyState={state}. No model provisioning was attempted.";
            if (state == AIFeatureReadyState.NotReady)
                provider.Message += " NotReady is a model-readiness state, not a hardware diagnosis.";
            if (state == AIFeatureReadyState.CapabilityMissing)
                provider.Message += " The process needs the appropriate package identity and systemAIModels capability; no policy bypass is attempted.";
        }
        catch (Exception error) { provider.Fail(error); }
        finally { provider.DurationMs = watch.ElapsedMilliseconds; }
        return provider;
    }

    internal static async Task<Provider> ProvisionAsync(bool description, CancellationToken token)
    {
        var provider = Status(description);
        var watch = Stopwatch.StartNew();
        if (provider.Status == "ready" || provider.ReadyState != nameof(AIFeatureReadyState.NotReady)) return provider;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(180));
        try
        {
            var result = description
                ? await ImageDescriptionGenerator.EnsureReadyAsync().AsTask(deadline.Token).ConfigureAwait(false)
                : await TextRecognizer.EnsureReadyAsync().AsTask(deadline.Token).ConfigureAwait(false);
            var current = description ? ImageDescriptionGenerator.GetReadyState() : TextRecognizer.GetReadyState();
            provider.ReadyState = current.ToString();
            provider.Provisioning = new
            {
                status = result.Status.ToString(),
                result.PackageInstallationFailed,
                result.ErrorDisplayText,
                error = Error(result.Error),
                extendedError = Error(result.ExtendedError)
            };
            provider.Hresult = result.ExtendedError is not null ? $"0x{result.ExtendedError.HResult:X8}" :
                result.Error is not null ? $"0x{result.Error.HResult:X8}" : null;
            provider.Status = result.Status == AIFeatureReadyResultState.Success && current == AIFeatureReadyState.Ready ? "ready" : "failed";
            provider.Message = $"EnsureReadyAsync Status={result.Status}; PackageInstallationFailed={result.PackageInstallationFailed}; GetReadyState={current}. {result.ErrorDisplayText}";
        }
        catch (Exception error) { provider.Fail(error); }
        finally { provider.DurationMs = watch.ElapsedMilliseconds; }
        return provider;
    }

    private static object? Error(Exception? error) => error is null ? null : new { message = error.Message, hresult = $"0x{error.HResult:X8}" };

    private static async Task<InMemoryRandomAccessStream> ImageStreamAsync(byte[] bytes, CancellationToken token)
    {
        var stream = new InMemoryRandomAccessStream();
        try
        {
            await stream.WriteAsync(bytes.AsBuffer()).AsTask(token).ConfigureAwait(false);
            stream.Seek(0);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static async Task<Ocr> OcrAsync(SourceImage source, Provider provider, bool classic,
        List<string> limitations, CancellationToken token)
    {
        var output = new Ocr { Provider = provider.Id };
        var watch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            if (!classic && provider.Status != "ready") { output.Status = provider.Status; return output; }
            OcrEngine? cpu = classic ? OcrEngine.TryCreateFromUserProfileLanguages() : null;
            if (classic && cpu is null) throw new InvalidOperationException("No installed Windows.Media.Ocr language is available.");
            using var native = classic ? null : await TextRecognizer.CreateAsync().AsTask(deadline.Token).ConfigureAwait(false);
            using var stream = await ImageStreamAsync(source.Bytes, deadline.Token).ConfigureAwait(false);
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(deadline.Token).ConfigureAwait(false);
            int width = source.Source.Width, height = source.Source.Height;
            int limit = classic ? (int)OcrEngine.MaxImageDimension : 2048;
            int columns = (width + limit - 1) / limit, rows = (height + limit - 1) / limit;
            if ((long)columns * rows > 64) throw new InvalidDataException("Native-resolution OCR requires more than the maximum 64 tiles.");
            if (columns * rows > 1)
                limitations.Add($"{provider.Id}: {columns * rows} native-resolution tiles in row-major order; words crossing tile boundaries may be split. Reading order across columns is not reconstructed.");
            int characters = 0;
            for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                int x = column * limit, y = row * limit;
                var transform = new BitmapTransform
                {
                    Bounds = new BitmapBounds { X = (uint)x, Y = (uint)y, Width = (uint)Math.Min(limit, width - x), Height = (uint)Math.Min(limit, height - y) }
                };
                using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(deadline.Token).ConfigureAwait(false);
                if (classic)
                {
                    var result = await cpu!.RecognizeAsync(bitmap).AsTask(deadline.Token).ConfigureAwait(false);
                    if (columns * rows == 1 && result.TextAngle.HasValue && double.IsFinite(result.TextAngle.Value)) output.TextAngle = result.TextAngle;
                    foreach (var line in result.Lines)
                    {
                        var words = line.Words.Select(word =>
                        {
                            var b = word.BoundingRect;
                            if (!double.IsFinite(b.X) || !double.IsFinite(b.Y) || !double.IsFinite(b.Width) || !double.IsFinite(b.Height))
                                throw new InvalidDataException("Windows.Media.Ocr returned nonfinite word geometry.");
                            return new Word(word.Text, new Bounds(x + b.X, y + b.Y, b.Width, b.Height), null, "unmeasured");
                        }).ToList();
                        output.Lines.Add(new(line.Text, words));
                        characters += line.Text.Length;
                    }
                }
                else
                {
                    using var buffer = ImageBuffer.CreateForSoftwareBitmap(bitmap);
                    // The cancellable variant is the same Windows AI recognizer as RecognizeTextFromImage.
                    var result = await native!.RecognizeTextFromImageAsync(buffer).AsTask(deadline.Token).ConfigureAwait(false);
                    if (columns * rows == 1 && double.IsFinite(result.TextAngle)) output.TextAngle = result.TextAngle;
                    foreach (var line in result.Lines)
                    {
                        var words = line.Words.Select(word =>
                        {
                            var b = word.BoundingBox;
                            var points = new[] { b.TopLeft, b.TopRight, b.BottomRight, b.BottomLeft };
                            if (points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y)))
                                throw new InvalidDataException("Windows AI returned nonfinite word geometry.");
                            double left = points.Min(p => p.X), top = points.Min(p => p.Y);
                            var bounds = new Bounds(x + left, y + top, points.Max(p => p.X) - left, points.Max(p => p.Y) - top);
                            double? score = double.IsFinite(word.MatchConfidence) ? word.MatchConfidence : null;
                            return new Word(word.Text, bounds, score, "windows-ai-word-match-confidence",
                                points.Select(p => new { x = x + p.X, y = y + p.Y }).ToArray());
                        }).ToList();
                        output.Lines.Add(new(line.Text, words));
                        characters += line.Text.Length;
                    }
                }
                output.TileCount++;
                if (characters > 1_048_576) throw new InvalidDataException("OCR output exceeds the one-million-character limit.");
            }
            provider.Status = output.Status = "completed";
            provider.Message = classic
                ? "Native Windows.Media.Ocr CPU adapter. Confidence is unmeasured (null); no GPU/NPU emulation claim."
                : "Windows AI text recognition completed. MatchConfidence is retained only as word-match evidence, not semantic label confidence.";
        }
        catch (Exception error)
        {
            provider.Fail(error);
            output.Status = output.Lines.Count > 0 ? "partial" : provider.Status;
        }
        finally
        {
            provider.DurationMs = watch.ElapsedMilliseconds;
            output.Text = string.Join("\n", output.Lines.Select(line => line.Text));
        }
        return output;
    }

    internal static async Task<Description> DescribeAsync(SourceImage source, Provider provider, CancellationToken token)
    {
        var output = new Description { Provider = provider.Id, Status = provider.Status };
        if (provider.Status != "ready") return output;
        var watch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(180));
        try
        {
            using var generator = await ImageDescriptionGenerator.CreateAsync().AsTask(deadline.Token).ConfigureAwait(false);
            using var stream = await ImageStreamAsync(source.Bytes, deadline.Token).ConfigureAwait(false);
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(deadline.Token).ConfigureAwait(false);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(deadline.Token).ConfigureAwait(false);
            using var buffer = ImageBuffer.CreateForSoftwareBitmap(bitmap);
            var result = await generator.DescribeAsync(buffer, ImageDescriptionKind.DetailedDescription, new ContentFilterOptions())
                .AsTask(deadline.Token).ConfigureAwait(false);
            output.Text = result.Description ?? "";
            provider.ResultStatus = output.ResultStatus = result.Status.ToString();
            provider.Status = output.Status = result.Status == ImageDescriptionResultStatus.Complete ? "completed" :
                result.Status.ToString().Contains("Blocked", StringComparison.Ordinal) ? "blocked" : "failed";
            provider.Message = $"ImageDescriptionGenerator.DescribeAsync ResultStatus={result.Status}. Content-safety defaults retained.";
        }
        catch (Exception error) { provider.Fail(error); output.Status = provider.Status; }
        finally { provider.DurationMs = watch.ElapsedMilliseconds; }
        return output;
    }
}
