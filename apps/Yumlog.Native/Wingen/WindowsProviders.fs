namespace Wingen.Image

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Runtime.InteropServices.WindowsRuntime
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.Graphics.Imaging
open Microsoft.Windows.AI
open Microsoft.Windows.AI.ContentSafety
open Microsoft.Windows.AI.Imaging
open Windows.Graphics.Imaging
open Windows.Media.Ocr
open Windows.Storage.Streams

[<Sealed>]
type internal Bootstrap
    (
        status: string,
        mode: string,
        packageFullName: string | null,
        identityError: int,
        requestedVersion: string,
        hresult: string | null,
        message: string
    ) =
    member _.Status = status
    member _.Mode = mode
    member _.PackageFullName = packageFullName
    member _.IdentityError = identityError
    member _.RequestedVersion = requestedVersion
    member _.Hresult = hresult
    member _.Message = message

module internal WindowsRuntime =
    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern int private GetCurrentPackageFullName(uint32& length, StringBuilder name)

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern nativeint private GetModuleHandleW(string moduleName)

    [<DllImport("Microsoft.WindowsAppRuntime.Bootstrap.dll", CharSet = CharSet.Unicode, ExactSpelling = true)>]
    extern int private MddBootstrapInitialize2(
        uint32 majorMinor,
        string | null tag,
        uint64 minimumVersion,
        uint32 options)

    let private initialize () =
        let mutable identity: string | null = null
        let mutable length = 0u
        let mutable error =
            GetCurrentPackageFullName(&length, Unchecked.defaultof<StringBuilder>)
        if error = 122 then
            let value = StringBuilder(int length)
            error <- GetCurrentPackageFullName(&length, value)
            if error = 0 then
                identity <- value.ToString()
        try
            if GetModuleHandleW("Microsoft.WindowsAppRuntime.dll") <> IntPtr.Zero then
                Bootstrap(
                    "initialized",
                    "host-owned",
                    identity,
                    error,
                    "2.2",
                    null,
                    "Using the host's already loaded Windows App Runtime; no shutdown is performed by this SDK.")
            else
                let hr = MddBootstrapInitialize2(0x00020002u, null, 0UL, 0x0010u)
                let hresult: string | null =
                    if hr < 0 then sprintf "0x%08X" (uint32 hr) else null
                Bootstrap(
                    (if hr >= 0 then "initialized" else "failed"),
                    (if isNull identity then "unpackaged-bootstrap" else "package-identity-noop"),
                    identity,
                    error,
                    "2.2",
                    hresult,
                    (if hr < 0 then
                         "Windows App Runtime bootstrap failed; native CPU OCR remains independent."
                     else
                         "Bootstrap 2.2, OnPackageIdentity_NOOP; capability and model readiness are reported separately."))
        with ex ->
            Bootstrap(
                "failed",
                "bootstrap-error",
                identity,
                error,
                "2.2",
                sprintf "0x%08X" (uint32 ex.HResult),
                ex.Message)

    let private state = Lazy<Bootstrap>(initialize, LazyThreadSafetyMode.ExecutionAndPublication)

    let Identity() = state.Value

module internal WindowsProviders =
    let Status(description: bool) =
        let provider =
            Provider(
                (if description then "windows-ai-description" else "windows-ai-ocr"),
                (if description then "not-exposed" else "word-match-confidence"),
                null)
        let watch = Stopwatch.StartNew()
        try
            let runtime = WindowsRuntime.Identity()
            if runtime.Status = "failed" then
                provider.Status <- "blocked"
                provider.Message <- runtime.Message
                match runtime.Hresult with
                | null -> ()
                | value -> provider.Hresult <- value
            else
                let state =
                    if description then ImageDescriptionGenerator.GetReadyState() else TextRecognizer.GetReadyState()
                provider.ReadyState <- state.ToString()
                provider.Status <- if state = AIFeatureReadyState.Ready then "ready" else "blocked"
                provider.Message <-
                    $"Windows API GetReadyState={state}. No model provisioning was attempted."
                if state = AIFeatureReadyState.NotReady then
                    provider.Message <-
                        provider.Message + " NotReady is a model-readiness state, not a hardware diagnosis."
                if state = AIFeatureReadyState.CapabilityMissing then
                    provider.Message <-
                        provider.Message
                        + " The process needs the appropriate package identity and systemAIModels capability; no policy bypass is attempted."
        with error ->
            provider.Fail(error)

        provider.DurationMs <- watch.ElapsedMilliseconds
        provider

    let private error (value: exn | null) : ProviderError | null =
        match value with
        | null -> null
        | error ->
            { Message = error.Message
              Hresult = sprintf "0x%08X" (uint32 error.HResult) }

    let ProvisionAsync(description: bool, token: CancellationToken) : Task<Provider> =
        task {
            let provider = Status(description)
            let watch = Stopwatch.StartNew()
            if provider.Status = "ready" || provider.ReadyState <> "NotReady" then
                return provider
            else
                use deadline = CancellationTokenSource.CreateLinkedTokenSource(token)
                deadline.CancelAfter(TimeSpan.FromSeconds(180.0))
                try
                    let! result =
                        if description then
                            ImageDescriptionGenerator.EnsureReadyAsync().AsTask(deadline.Token)
                        else
                            TextRecognizer.EnsureReadyAsync().AsTask(deadline.Token)
                    let current =
                        if description then
                            ImageDescriptionGenerator.GetReadyState()
                        else
                            TextRecognizer.GetReadyState()
                    provider.ReadyState <- current.ToString()
                    provider.Provisioning <-
                        nonNull (box
                            { Status = result.Status.ToString()
                              PackageInstallationFailed = result.PackageInstallationFailed
                              ErrorDisplayText = result.ErrorDisplayText
                              Error = error result.Error
                              ExtendedError = error result.ExtendedError })
                    let hresult: string | null =
                        if not (isNull result.ExtendedError) then
                            sprintf "0x%08X" (uint32 result.ExtendedError.HResult)
                        elif not (isNull result.Error) then
                            sprintf "0x%08X" (uint32 result.Error.HResult)
                        else
                            null
                    match hresult with
                    | null -> ()
                    | value -> provider.Hresult <- value
                    provider.Status <-
                        if result.Status = AIFeatureReadyResultState.Success
                           && current = AIFeatureReadyState.Ready then
                            "ready"
                        else
                            "failed"
                    provider.Message <-
                        $"EnsureReadyAsync Status={result.Status}; PackageInstallationFailed={result.PackageInstallationFailed}; GetReadyState={current}. {result.ErrorDisplayText}"
                with failure ->
                    provider.Fail(failure)

                provider.DurationMs <- watch.ElapsedMilliseconds
                return provider
        }

    let private imageStreamAsync(bytes: byte array, token: CancellationToken) : Task<InMemoryRandomAccessStream> =
        task {
            let stream = new InMemoryRandomAccessStream()
            try
                let! _ = stream.WriteAsync(bytes.AsBuffer()).AsTask(token)
                stream.Seek(0UL) |> ignore
                return stream
            with error ->
                stream.Dispose()
                return! Task.FromException<InMemoryRandomAccessStream>(error)
        }

    let OcrAsync
        (
            source: SourceImage,
            provider: Provider,
            classic: bool,
            limitations: ResizeArray<string>,
            token: CancellationToken
        ) : Task<Ocr> =
        task {
            let output = Ocr(Provider = provider.Id)
            let watch = Stopwatch.StartNew()
            use deadline = CancellationTokenSource.CreateLinkedTokenSource(token)
            deadline.CancelAfter(TimeSpan.FromSeconds(90.0))
            let mutable native: TextRecognizer | null = null
            try
                if not classic && provider.Status <> "ready" then
                    output.Status <- provider.Status
                else
                    let mutable cpu: OcrEngine | null = null
                    if classic then
                        cpu <- OcrEngine.TryCreateFromUserProfileLanguages()
                        if isNull cpu then
                            raise (InvalidOperationException("No installed Windows.Media.Ocr language is available."))
                    else
                        let! created = TextRecognizer.CreateAsync().AsTask(deadline.Token)
                        native <- created
                    use! stream = imageStreamAsync(source.Bytes, deadline.Token)
                    let! decoder = BitmapDecoder.CreateAsync(stream).AsTask(deadline.Token)
                    let width = source.Source.Width
                    let height = source.Source.Height
                    let limit = if classic then int OcrEngine.MaxImageDimension else 2048
                    let columns = (width + limit - 1) / limit
                    let rows = (height + limit - 1) / limit
                    if int64 columns * int64 rows > 64L then
                        raise (
                            InvalidDataException(
                                "Native-resolution OCR requires more than the maximum 64 tiles."))
                    if columns * rows > 1 then
                        limitations.Add(
                            $"{provider.Id}: {columns * rows} native-resolution tiles in row-major order; words crossing tile boundaries may be split. Reading order across columns is not reconstructed.")
                    let mutable characters = 0
                    for row in 0 .. rows - 1 do
                        for column in 0 .. columns - 1 do
                            deadline.Token.ThrowIfCancellationRequested()
                            let x = column * limit
                            let y = row * limit
                            let transform =
                                BitmapTransform(
                                    Bounds =
                                        BitmapBounds(
                                            X = uint32 x,
                                            Y = uint32 y,
                                            Width = uint32 (Math.Min(limit, width - x)),
                                            Height = uint32 (Math.Min(limit, height - y))))
                            use! bitmap =
                                decoder
                                    .GetSoftwareBitmapAsync(
                                        BitmapPixelFormat.Bgra8,
                                        BitmapAlphaMode.Premultiplied,
                                        transform,
                                        ExifOrientationMode.IgnoreExifOrientation,
                                        ColorManagementMode.DoNotColorManage)
                                    .AsTask(deadline.Token)
                            if classic then
                                let! result =
                                    (nonNull cpu).RecognizeAsync(bitmap).AsTask(deadline.Token)
                                if columns * rows = 1
                                   && result.TextAngle.HasValue
                                   && Double.IsFinite(result.TextAngle.Value) then
                                    output.TextAngle <- result.TextAngle
                                for line in result.Lines do
                                    let words = ResizeArray<Word>()
                                    for word in line.Words do
                                        let box = word.BoundingRect
                                        if not (Double.IsFinite(box.X))
                                           || not (Double.IsFinite(box.Y))
                                           || not (Double.IsFinite(box.Width))
                                           || not (Double.IsFinite(box.Height)) then
                                            raise (
                                                InvalidDataException(
                                                    "Windows.Media.Ocr returned nonfinite word geometry."))
                                        words.Add(
                                            Word(
                                                word.Text,
                                                Bounds(
                                                    float x + box.X,
                                                    float y + box.Y,
                                                    box.Width,
                                                    box.Height),
                                                Nullable<float>(),
                                                "unmeasured"))
                                    output.Lines.Add(Wingen.Image.OcrLine(line.Text, words))
                                    characters <- characters + line.Text.Length
                            else
                                use buffer = ImageBuffer.CreateForSoftwareBitmap(bitmap)
                                let! result =
                                    (nonNull native)
                                        .RecognizeTextFromImageAsync(buffer)
                                        .AsTask(deadline.Token)
                                if columns * rows = 1 && Double.IsFinite(float result.TextAngle) then
                                    output.TextAngle <- Nullable<float>(float result.TextAngle)
                                for line in result.Lines do
                                    let words = ResizeArray<Word>()
                                    for word in line.Words do
                                        let bounding = word.BoundingBox
                                        let points =
                                            [| bounding.TopLeft
                                               bounding.TopRight
                                               bounding.BottomRight
                                               bounding.BottomLeft |]
                                        if points
                                           |> Array.exists (fun point ->
                                               not (Double.IsFinite(float point.X))
                                               || not (Double.IsFinite(float point.Y))) then
                                            raise (
                                                InvalidDataException(
                                                    "Windows AI returned nonfinite word geometry."))
                                        let left = points |> Array.map (fun point -> float point.X) |> Array.min
                                        let top = points |> Array.map (fun point -> float point.Y) |> Array.min
                                        let right = points |> Array.map (fun point -> float point.X) |> Array.max
                                        let bottom = points |> Array.map (fun point -> float point.Y) |> Array.max
                                        let bounds =
                                            Bounds(float x + left, float y + top, right - left, bottom - top)
                                        let score =
                                            if Double.IsFinite(float word.MatchConfidence) then
                                                Nullable<float>(float word.MatchConfidence)
                                            else
                                                Nullable<float>()
                                        let quadrilateral =
                                            box (
                                                points
                                                |> Array.map (fun point ->
                                                    {| x = float x + float point.X
                                                       y = float y + float point.Y |}))
                                        words.Add(
                                            Word(
                                                word.Text,
                                                bounds,
                                                score,
                                                "windows-ai-word-match-confidence",
                                                quadrilateral))
                                    output.Lines.Add(Wingen.Image.OcrLine(line.Text, words))
                                    characters <- characters + line.Text.Length
                            output.TileCount <- output.TileCount + 1
                            if characters > 1_048_576 then
                                raise (
                                    InvalidDataException(
                                        "OCR output exceeds the one-million-character limit."))
                    provider.Status <- "completed"
                    output.Status <- "completed"
                    provider.Message <-
                        if classic then
                            "Native Windows.Media.Ocr CPU adapter. Confidence is unmeasured (null); no GPU/NPU emulation claim."
                        else
                            "Windows AI text recognition completed. MatchConfidence is retained only as word-match evidence, not semantic label confidence."
            with error ->
                provider.Fail(error)
                output.Status <- if output.Lines.Count > 0 then "partial" else provider.Status
            if not (isNull native) then
                (nonNull native).Dispose()
            provider.DurationMs <- watch.ElapsedMilliseconds
            output.Text <-
                String.Join(
                    "\n",
                    output.Lines |> Seq.map (fun line -> line.Text))
            return output
        }

    let DescribeAsync(source: SourceImage, provider: Provider, token: CancellationToken) : Task<Description> =
        task {
            let output = Description(Provider = provider.Id, Status = provider.Status)
            if provider.Status <> "ready" then
                return output
            else
                let watch = Stopwatch.StartNew()
                use deadline = CancellationTokenSource.CreateLinkedTokenSource(token)
                deadline.CancelAfter(TimeSpan.FromSeconds(180.0))
                try
                    use! generator =
                        ImageDescriptionGenerator.CreateAsync().AsTask(deadline.Token)
                    use! stream = imageStreamAsync(source.Bytes, deadline.Token)
                    let! decoder = BitmapDecoder.CreateAsync(stream).AsTask(deadline.Token)
                    use! bitmap =
                        decoder
                            .GetSoftwareBitmapAsync(
                                BitmapPixelFormat.Bgra8,
                                BitmapAlphaMode.Premultiplied,
                                BitmapTransform(),
                                ExifOrientationMode.IgnoreExifOrientation,
                                ColorManagementMode.DoNotColorManage)
                            .AsTask(deadline.Token)
                    use buffer = ImageBuffer.CreateForSoftwareBitmap(bitmap)
                    let! result =
                        generator
                            .DescribeAsync(
                                buffer,
                                ImageDescriptionKind.DetailedDescription,
                                ContentFilterOptions())
                            .AsTask(deadline.Token)
                    output.Text <- result.Description |> Option.ofObj |> Option.defaultValue ""
                    provider.ResultStatus <- result.Status.ToString()
                    output.ResultStatus <- provider.ResultStatus
                    provider.Status <-
                        if result.Status = ImageDescriptionResultStatus.Complete then
                            "completed"
                        elif result.Status.ToString().Contains("Blocked", StringComparison.Ordinal) then
                            "blocked"
                        else
                            "failed"
                    output.Status <- provider.Status
                    provider.Message <-
                        $"ImageDescriptionGenerator.DescribeAsync ResultStatus={result.Status}. Content-safety defaults retained."
                with failure ->
                    provider.Fail(failure)
                    output.Status <- provider.Status

                provider.DurationMs <- watch.ElapsedMilliseconds
                return output
        }
