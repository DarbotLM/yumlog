namespace Wingen.Image.Cli

open System
open System.Collections.Generic
open System.Drawing
open System.Drawing.Imaging
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Wingen.Image

module internal WingenImageSelfTest =
    let RunAsync(token: CancellationToken) : Task<string> =
        task {
            let directory =
                Path.Combine(
                    Environment.CurrentDirectory,
                    ".wingen-image-selftest-" + Guid.NewGuid().ToString("N"))
            let checks = ResizeArray<obj | null>()
            let mutable failures = 0
            let check name (test: unit -> unit) =
                try
                    test ()
                    checks.Add(box {| name = name; passed = true; message = "" |})
                with error ->
                    failures <- failures + 1
                    checks.Add(box {| name = name; passed = false; message = error.Message |})

            let assertThat condition message =
                if not condition then
                    raise (InvalidOperationException(message))

            let refuses (operation: unit -> unit) =
                try
                    operation ()
                    raise (Exception("Unsafe/invalid input was accepted."))
                with error ->
                    match error with
                    | :? ArgumentException
                    | :? IOException
                    | :? InvalidDataException
                    | :? InvalidOperationException
                    | :? JsonException -> ()
                    | _ -> reraise()

            Directory.CreateDirectory(directory) |> ignore
            try
                let path = Path.Combine(directory, "source.png")
                use sourceBitmap = new Bitmap(9, 9, PixelFormat.Format32bppArgb)
                for y in 0 .. 8 do
                    for x in 0 .. 8 do
                        sourceBitmap.SetPixel(x, y, if x < 8 then Color.Red else Color.Blue)
                sourceBitmap.Save(path, ImageFormat.Png)
                sourceBitmap.Dispose()
                let! image = SourceImage.LoadAsync(path, token)
                use image = image
                let original = File.ReadAllBytes(path)
                let tag = Tag("known", "Visible", "text", Bounds(1.0, 1.0, 8.0, 8.0))
                tag.Observations.Add(
                    Observation(
                        "known:observation",
                        "windows-media-ocr",
                        "Visible",
                        "text",
                        tag.Bounds,
                        Nullable<float>(),
                        "unmeasured"))
                let atlas = BitdotAtlas.Build(image, 8, [| tag |], token)

                check "source-hash" (fun () ->
                    assertThat (image.Source.Sha256 = Safety.Hash(original)) "Assertion failed.")
                check "native-dimensions" (fun () ->
                    assertThat
                        (image.Source.Width = 9 && image.Source.Height = 9)
                        "Assertion failed.")
                check "all-grid-cells" (fun () ->
                    assertThat
                        (atlas.Columns = 2 && atlas.Rows = 2 && atlas.Cells.Count = 4)
                        "Assertion failed.")
                check "edge-cell-area-and-total-coverage" (fun () ->
                    assertThat
                        (atlas.CoveredPixels = 81L
                         && atlas.Coverage = 1.0
                         && atlas.Cells[3].Bounds = Bounds(8.0, 8.0, 1.0, 1.0))
                        "Assertion failed.")
                check "quantized-red-and-blue" (fun () ->
                    assertThat
                        (atlas.Cells[0].Rgba = [| 255; 0; 0; 255 |]
                         && atlas.Cells[1].Rgba = [| 0; 0; 255; 255 |])
                        "Assertion failed.")
                check "measured-luminance" (fun () ->
                    assertThat
                        (Math.Abs(atlas.Cells[0].Luminance - 0.2126) < 0.000001
                         && Math.Abs(atlas.Cells[1].Luminance - 0.0722) < 0.000001)
                        "Assertion failed.")
                check "measured-edge-and-flat-contrast" (fun () ->
                    assertThat (atlas.Cells[0].Edge > 0.0 && atlas.Cells[0].LocalContrast = 0.0) "Assertion failed.")
                check "dynamic-range-mapping" (fun () ->
                    let luminance =
                        (Math.Pow(10.0, atlas.Cells[0].CompressedLuminance) - 1.0) / 9.0
                    assertThat
                        (Math.Abs(luminance - 0.2126) < 0.000001)
                        "Assertion failed.")
                check "all-overlapping-tags" (fun () ->
                    assertThat
                        (atlas.Cells
                         |> Seq.forall (fun cell -> cell.TagIds.ToArray() = [| "known" |]))
                        "Assertion failed.")
                check "transparent-overlay" (fun () ->
                    use buffer = new MemoryStream(BitdotAtlas.Overlay(atlas, image.Source, Array.empty))
                    use overlay = new Bitmap(buffer)
                    assertThat
                        (overlay.GetPixel(2, 2).A = 0uy
                         && overlay.GetPixel(0, 0).A > 0uy
                         && overlay.GetPixel(0, 0).A < 255uy)
                        "Assertion failed.")
                check "source-not-mutated" (fun () ->
                    assertThat (File.ReadAllBytes(path) = original) "Assertion failed.")
                check "evaluation-normalizes-pixels-not-physical-dpi" (fun () ->
                    let highDpiPath = Path.Combine(directory, "high-dpi.png")
                    use highDpi = new Bitmap(path)
                    highDpi.SetResolution(144.0f, 144.0f)
                    highDpi.Save(highDpiPath, ImageFormat.Png)
                    highDpi.Dispose()
                    use normalized = ImageEvaluation.Load(highDpiPath)
                    assertThat
                        (normalized.Width = 9
                         && normalized.Height = 9
                         && normalized.GetPixel(0, 0).ToArgb() = Color.Red.ToArgb()
                         && normalized.GetPixel(8, 8).ToArgb() = Color.Blue.ToArgb())
                        "Assertion failed.")
                check "valid-loopback" (fun () ->
                    assertThat
                        (Safety.Endpoint("http://127.0.0.1:9157").IsLoopback
                         && Safety.Endpoint("http://[::1]:11434").IsLoopback)
                        "Assertion failed.")
                for endpoint in
                    [| "https://example.com"
                       "http://example.com"
                       "http://localhost:9157"
                       "http://127.0.0.1:9157/parse"
                       "http://user:pass@127.0.0.1"
                       "http://127.0.0.1?x=1"
                       "http://192.168.1.1" |] do
                    check ("refuse-endpoint-" + endpoint) (fun () ->
                        refuses (fun () -> Safety.Endpoint(endpoint) |> ignore))
                check "refuse-cloud-model" (fun () ->
                    refuses (fun () ->
                        Safety.ValidateRequest(ImageRequest(LocalModel = "some-model:cloud"))))
                check "refuse-cell-size-zero" (fun () ->
                    refuses (fun () -> Safety.ValidateRequest(ImageRequest(GridCellSize = 0))))
                check "refuse-oversize-image" (fun () ->
                    refuses (fun () -> Safety.Dimensions(100001, 1000)))
                check "cell-bound-calculation" (fun () ->
                    assertThat (Safety.CellCount(1000, 1000, 1) > int64 Safety.MaxCells) "Assertion failed.")
                check "refuse-reversed-bounds" (fun () ->
                    use data = JsonDocument.Parse("[0.8,0.1,0.2,0.9]")
                    refuses (fun () ->
                        Safety.NormalizedBounds(data.RootElement, 9, 9, ResizeArray()) |> ignore))
                check "clipped-bounds-diagnostic" (fun () ->
                    use data = JsonDocument.Parse("[-0.1,0,0.5,1.1]")
                    let diagnostics = ResizeArray<string>()
                    let actual =
                        Safety.NormalizedBounds(data.RootElement, 10, 10, diagnostics)
                    assertThat
                        (actual = Bounds(0.0, 0.0, 5.0, 10.0) && diagnostics.Count = 1)
                        "Assertion failed.")
                check "valid-png-decode" (fun () ->
                    assertThat
                        (Safety.ValidatePng(Convert.ToBase64String(original), 9, 9) = original)
                        "Assertion failed.")
                check "refuse-annotated-size-mismatch" (fun () ->
                    refuses (fun () ->
                        Safety.ValidatePng(Convert.ToBase64String(original), 10, 9) |> ignore))
                check "refuse-fake-png" (fun () ->
                    refuses (fun () ->
                        Safety.ValidatePng(Convert.ToBase64String(Array.zeroCreate<byte> 24), 9, 9)
                        |> ignore))
                check "null-confidence-not-zero" (fun () ->
                    use json =
                        JsonDocument.Parse(
                            Json.Write(
                                box (
                                    Word(
                                        "text",
                                        Bounds(0.0, 0.0, 1.0, 1.0),
                                        Nullable<float>(),
                                        "unmeasured"))))
                    assertThat
                        (json.RootElement.GetProperty("confidence").ValueKind = JsonValueKind.Null
                         && json.RootElement.GetProperty("sourceKind").GetString() = "unmeasured")
                        "Assertion failed.")
                check "stable-tag-ids" (fun () ->
                    let left = Safety.TagId("ocr", image.Source.Sha256, "text", tag.Bounds)
                    let right = Safety.TagId("ocr", image.Source.Sha256, "text", tag.Bounds)
                    assertThat
                        (left = right)
                        "Assertion failed.")
                check "artifact-create-new-and-hash" (fun () ->
                    let writer = ArtifactWriter(Path.Combine(directory, "out"), path)
                    let artifact =
                        writer.Json(
                            "ocr",
                            "ocr.json",
                            box {| text = "one\ntwo"; score = Nullable<float>() |})
                    assertThat
                        (artifact.Sha256 = Safety.Hash(File.ReadAllBytes(artifact.Path)))
                        "Assertion failed."
                    refuses (fun () ->
                        writer.Json("ocr", "ocr.json", box {| text = "overwrite" |}) |> ignore)
                    refuses (fun () -> ArtifactWriter(Path.Combine(directory, "out"), path) |> ignore))
                check "refuse-overwriting-source" (fun () ->
                    let collision = Path.Combine(directory, "image-analysis.json")
                    File.WriteAllBytes(collision, original)
                    refuses (fun () -> ArtifactWriter(directory, collision) |> ignore)
                    assertThat (File.ReadAllBytes(collision) = original) "Assertion failed.")
                check "review-score-is-separate" (fun () ->
                    let review =
                        Review(SourceImageSha256 = image.Source.Sha256, Model = "test-local")
                    use data =
                        JsonDocument.Parse(
                            Json.Write(
                                box
                                    {| sourceImageSha256 = image.Source.Sha256
                                       description = "Visible text."
                                       reviewSummary = "One visible label."
                                       limitations = Array.empty<string>
                                       tags =
                                           [| {| id = "known"
                                                 label = "Visible label"
                                                 role = "text"
                                                 score = 0.75
                                                 evidenceIds = [| "known:observation" |]
                                                 reason = "The supplied rectangle contains visible text." |} |] |}))
                    LocalProviders.ValidateReview(
                        data.RootElement,
                        review,
                        ResizeArray([| tag |]),
                        HashSet([| "known" |], StringComparer.Ordinal))
                    assertThat
                        (review.AcceptedReviews = 1
                         && tag.Confidence.Score = Nullable<float>(0.75)
                         && tag.Confidence.Source = "local-model-review"
                         && not tag.Confidence.Calibrated
                         && not tag.Observations[0].Score.HasValue
                         && tag.Label = "Visible label"
                         && tag.Observations[0].Label = "Visible")
                        "Assertion failed.")
                check "reject-review-unknown-id-and-invalid-score" (fun () ->
                    let review =
                        Review(SourceImageSha256 = image.Source.Sha256)
                    let fresh = Tag("known", "Visible", "text", tag.Bounds)
                    fresh.Observations.Add(tag.Observations[0])
                    use data =
                        JsonDocument.Parse(
                            Json.Write(
                                box
                                    {| sourceImageSha256 = image.Source.Sha256
                                       description = ""
                                       reviewSummary = ""
                                       limitations = Array.empty<string>
                                       tags =
                                           [| {| id = "invented"
                                                 label = "fake"
                                                 role = "button"
                                                 score = 0.7
                                                 evidenceIds = [| "known:observation" |]
                                                 reason = "Visible shape." |}
                                              {| id = "known"
                                                 label = "Visible"
                                                 role = "text"
                                                 score = 2.0
                                                 evidenceIds = [| "known:observation" |]
                                                 reason = "Visible text." |} |] |}))
                    LocalProviders.ValidateReview(
                        data.RootElement,
                        review,
                        ResizeArray([| fresh |]),
                        HashSet([| "known" |], StringComparer.Ordinal))
                    assertThat
                        (review.AcceptedReviews = 0
                         && review.ValidationIssues.Count = 2
                         && review.Status = "partial")
                        "Assertion failed.")
                check "reject-review-source-mismatch" (fun () ->
                    use data = JsonDocument.Parse("""{"sourceImageSha256":"different"}""")
                    refuses (fun () ->
                        LocalProviders.ValidateReview(
                            data.RootElement,
                            Review(SourceImageSha256 = image.Source.Sha256),
                            ResizeArray([| tag |]),
                            HashSet([| "known" |], StringComparer.Ordinal))))
                check "winlm-model-default" (fun () ->
                    let request = ImageRequest()
                    assertThat
                        (request.LocalModel = "winlm-local"
                         && request.LocalModelEndpoint = "http://127.0.0.1:8004")
                        "Assertion failed.")
                check "review-all-parser-regions-not-first-24" (fun () ->
                    let regions =
                        ResizeArray(
                            [| for index in 0 .. 67 ->
                                   let region =
                                       Tag("omni-" + string index, "region", "icon", tag.Bounds)
                                   region.Observations.Add(
                                       Observation(
                                           region.Id + ":observation",
                                           "omniparser",
                                           region.Label,
                                           region.Role,
                                           region.Bounds,
                                           Nullable<float>(),
                                           "not-exposed"))
                                   region |])
                    regions.Insert(0, tag)
                    let candidates = LocalProviders.ReviewCandidates(regions)
                    assertThat
                        (candidates.Length = 68
                         && candidates |> Array.forall (fun value -> value.Id <> "known")
                         && candidates
                            |> Array.chunkBySize LocalProviders.ReviewBatchSize
                            |> Array.sumBy Array.length = 68)
                        "Assertion failed."
                    assertThat
                        (Array.length (LocalProviders.ReviewCandidates(ResizeArray([| tag |]))) = 1)
                        "Assertion failed.")
                check "overview-identity-receipt-and-no-mutation" (fun () ->
                    let canonical = image.CanonicalPng()
                    let preview, receipt = LocalProviders.ReviewOverview(image, canonical)
                    assertThat
                        (preview = canonical
                         && receipt.PngSha256 = Safety.Hash(preview)
                         && receipt.SourceImageSha256 = image.Source.Sha256
                         && receipt.Width = 9
                         && receipt.Height = 9
                         && receipt.CanonicalPngSha256 = Safety.Hash(canonical)
                         && File.ReadAllBytes(path) = original)
                        "Assertion failed.")
                check "overview-downscale-is-explicit-and-bounded" (fun () ->
                    let largePath = Path.Combine(directory, "large.png")
                    use large = new Bitmap(3361, 1318)
                    large.Save(largePath, ImageFormat.Png)
                    large.Dispose()
                    use largeSource =
                        SourceImage.LoadAsync(largePath, token).GetAwaiter().GetResult()
                    let preview, receipt =
                        LocalProviders.ReviewOverview(largeSource, largeSource.CanonicalPng())
                    assertThat
                        (receipt.Width = 1536
                         && receipt.Height = 602
                         && receipt.SourceWidth = 3361
                         && receipt.SourceHeight = 1318
                         && receipt.Algorithm.Contains("HighQualityBicubic")
                         && Safety.ValidatePng(Convert.ToBase64String(preview), 1536, 602) = preview)
                        "Assertion failed.")
                check "review-schema-binds-source-id-and-evidence" (fun () ->
                    use schema =
                        JsonDocument.Parse(
                            Json.Write(LocalProviders.ReviewSchema(image.Source.Sha256, [| tag |])))
                    let properties = schema.RootElement.GetProperty("properties")
                    let variants =
                        properties
                            .GetProperty("tags")
                            .GetProperty("items")
                            .GetProperty("anyOf")
                    let entry = variants[0].GetProperty("properties")
                    assertThat
                        (properties
                            .GetProperty("sourceImageSha256")
                            .GetProperty("const")
                            .GetString() = image.Source.Sha256
                         && entry.GetProperty("id").GetProperty("const").GetString() = "known"
                         && entry
                             .GetProperty("evidenceIds")
                             .GetProperty("items")
                             .GetProperty("enum")
                             .GetArrayLength() = 1)
                        "Assertion failed.")
                for failure in
                    [| "duplicate"
                       "foreign-evidence"
                       "hidden-action"
                       "hidden-state"
                       "user-intent" |] do
                    check ("reject-review-" + failure) (fun () ->
                        let target = Tag("fresh", "Visible", "text", tag.Bounds)
                        target.Observations.Add(
                            Observation(
                                "fresh:observation",
                                "omniparser",
                                "Visible",
                                "text",
                                target.Bounds,
                                Nullable<float>(),
                                "not-exposed"))
                        let entry =
                            {| id = "fresh"
                               label = "Visible"
                               role = "text"
                               score = 0.7
                               evidenceIds =
                                   [| if failure = "foreign-evidence" then
                                          "known:observation"
                                      else
                                          "fresh:observation" |]
                               reason =
                                   (match failure with
                                    | "hidden-action" -> "This button opens a hidden account."
                                    | "hidden-state" -> "A hidden menu exists."
                                    | "user-intent" -> "The user intends to send data."
                                    | _ -> "Visible text in the region.") |}
                        use data =
                            JsonDocument.Parse(
                                Json.Write(
                                    box
                                        {| sourceImageSha256 = image.Source.Sha256
                                           description = "Visible text."
                                           reviewSummary = "Region review."
                                           limitations = Array.empty<string>
                                           tags = if failure = "duplicate" then [| entry; entry |] else [| entry |] |}))
                        let review =
                            Review(SourceImageSha256 = image.Source.Sha256)
                        LocalProviders.ValidateReview(
                            data.RootElement,
                            review,
                            ResizeArray([| target; tag |]),
                            HashSet([| "fresh" |], StringComparer.Ordinal))
                        assertThat
                            (review.AcceptedReviews = 0
                             && review.MissingReviews = 1
                             && review.MissingTagIds = [| "fresh" |]
                             && review.ValidationIssues.Count > 0
                             && not target.Confidence.Score.HasValue
                             && target.Observations.Count = 1)
                            "Assertion failed.")
                check "review-eligible-coverage-excludes-ocr-and-visible-action-word-is-not-an-action-claim" (fun () ->
                    let target = Tag("fresh", "Send", "text", tag.Bounds)
                    target.Observations.Add(
                        Observation(
                            "fresh:observation",
                            "omniparser",
                            "Send",
                            "text",
                            target.Bounds,
                            Nullable<float>(),
                            "not-exposed"))
                    use data =
                        JsonDocument.Parse(
                            Json.Write(
                                box
                                    {| sourceImageSha256 = image.Source.Sha256
                                       description = "Visible text."
                                       reviewSummary = "Region review."
                                       limitations = Array.empty<string>
                                       tags =
                                           [| {| id = "fresh"
                                                 label = "Send"
                                                 role = "text"
                                                 score = 0.8
                                                 evidenceIds = [| "fresh:observation" |]
                                                 reason = "The visible label reads Send." |} |] |}))
                    let review =
                        Review(SourceImageSha256 = image.Source.Sha256)
                    LocalProviders.ValidateReview(
                        data.RootElement,
                        review,
                        ResizeArray([| target; tag |]),
                        HashSet([| "fresh" |], StringComparer.Ordinal))
                    assertThat
                        (review.AcceptedReviews = 1
                         && review.MissingReviews = 0
                         && review.EligibleTagCount = 1
                         && review.Status = "completed")
                        "Assertion failed.")
                try
                    use cancelled = new CancellationTokenSource()
                    cancelled.Cancel()
                    let! _ =
                        LocalProviders.ReviewAsync(
                            image,
                            original,
                            ImageRequest(),
                            Provider("local-model-review", "unmeasured"),
                            ResizeArray([| tag |]),
                            cancelled.Token)
                    check "review-cancellation-propagates" (fun () -> assertThat false "Assertion failed.")
                with :? OperationCanceledException ->
                    check "review-cancellation-propagates" (fun () -> assertThat true "Assertion failed.")
                check "refuse-unknown-cli-arg" (fun () ->
                    refuses (fun () ->
                        WingenImageCommandLine.Parse(
                            [| "analyze"; "--input"; path; "--out"; directory; "--unknown" |])
                        |> ignore))
                check "refuse-duplicate-cli-arg" (fun () ->
                    refuses (fun () ->
                        WingenImageCommandLine.Parse(
                            [| "status"; "--no-omni"; "--no-omni" |])
                        |> ignore))
                check "refuse-missing-cli-value" (fun () ->
                    refuses (fun () ->
                        WingenImageCommandLine.Parse(
                            [| "analyze"; "--input"; "--out"; directory |])
                        |> ignore))
                check "refuse-provision-from-status" (fun () ->
                    refuses (fun () ->
                        WingenImageCommandLine.Parse(
                            [| "status"; "--provision-windows-models" |])
                        |> ignore))
                let! invalid =
                    WingenImageRuntime.AnalyzeJsonAsync(
                        ImageRequest(
                            InputPath = Path.Combine(directory, "missing.png"),
                            EnableOmniParser = false,
                            EnableLocalReview = false),
                        token)
                check "failed-sdk-contract-is-json" (fun () ->
                    use data = JsonDocument.Parse(invalid)
                    let schema = data.RootElement.GetProperty("schema").GetString()
                    let status = data.RootElement.GetProperty("status").GetString()
                    assertThat
                        (schema = "urn:wingen.image:analysis:v1"
                         && status = "failed"
                         && data.RootElement.GetProperty("artifacts").GetArrayLength() = 0)
                        "Assertion failed.")
            finally
                Directory.Delete(directory, true)

            return
                Json.Write(
                    box
                        {| schema = "urn:wingen.image:selftest:v1"
                           status = if failures = 0 then "completed" else "failed"
                           failures = failures
                           checks = checks
                           inferenceAttempted = false |})
        }
