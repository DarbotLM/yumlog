namespace Wingen.Image.Cli

open System
open System.Collections.Generic
open System.Drawing
open System.Drawing.Imaging
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text.Json
open System.Text.RegularExpressions

type internal RectangleD =
    { X: float
      Y: float
      Width: float
      Height: float }

module internal ImageEvaluation =
    let private jsonOptions =
        JsonSerializerOptions(JsonSerializerDefaults.Web, WriteIndented = true)

    let private bounds (element: JsonElement) =
        { X = element.GetProperty("x").GetDouble()
          Y = element.GetProperty("y").GetDouble()
          Width = element.GetProperty("width").GetDouble()
          Height = element.GetProperty("height").GetDouble() }

    let private normalize(value: string) =
        Regex.Replace(value.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim()

    let private editDistance(left: string, right: string) =
        if left.Length > 16384 || right.Length > 16384 then
            raise (InvalidDataException("OCR comparison exceeds the 16,384-character evaluation limit."))
        let mutable previous = [| 0 .. right.Length |]
        let mutable current = Array.zeroCreate<int> (right.Length + 1)
        for i in 1 .. left.Length do
            current[0] <- i
            for j in 1 .. right.Length do
                current[j] <-
                    Math.Min(
                        Math.Min(previous[j] + 1, current[j - 1] + 1),
                        previous[j - 1] + (if left[i - 1] = right[j - 1] then 0 else 1))
            let swap = previous
            previous <- current
            current <- swap
        previous[right.Length]

    let private iou (a: RectangleD) (b: RectangleD) =
        let intersection =
            Math.Max(
                0.0,
                Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X))
            * Math.Max(
                0.0,
                Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y))
        let union = a.Width * a.Height + b.Width * b.Height - intersection
        if union > 0.0 then intersection / union else 0.0

    let Load(path: string) =
        use source = Image.FromFile(path)
        if int64 source.Width * int64 source.Height > 100_000_000L then
            raise (InvalidDataException("Image exceeds evaluation limit."))
        let bitmap =
            new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb)
        use graphics = Graphics.FromImage(bitmap)
        graphics.CompositingMode <- Drawing2D.CompositingMode.SourceCopy
        graphics.DrawImage(
            source,
            Rectangle(0, 0, source.Width, source.Height),
            0.0f,
            0.0f,
            float32 source.Width,
            float32 source.Height,
            GraphicsUnit.Pixel)
        bitmap

    let private bytes(bitmap: Bitmap) =
        let data =
            bitmap.LockBits(
                Rectangle(0, 0, bitmap.Width, bitmap.Height),
                ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb)
        try
            let output =
                Array.zeroCreate<byte> (bitmap.Width * bitmap.Height * 4)
            for y in 0 .. bitmap.Height - 1 do
                Marshal.Copy(
                    data.Scan0 + nativeint (y * data.Stride),
                    output,
                    y * bitmap.Width * 4,
                    bitmap.Width * 4)
            output
        finally
            bitmap.UnlockBits(data)

    let private pixels(left: Bitmap, right: Bitmap) =
        if left.Width <> right.Width || left.Height <> right.Height then
            raise (InvalidDataException("Comparison dimensions differ; implicit resizing is forbidden."))
        let a = bytes left
        let b = bytes right
        let mutable absolute = 0L
        let mutable squared = 0L
        let mutable changed = 0L
        let mutable maximum = 0
        for i in 0 .. 4 .. a.Length - 1 do
            let mutable differs = false
            for channel in 0 .. 2 do
                let delta = Math.Abs(int a[i + channel] - int b[i + channel])
                absolute <- absolute + int64 delta
                squared <- squared + int64 (delta * delta)
                maximum <- Math.Max(maximum, delta)
                differs <- differs || delta <> 0
            if differs then
                changed <- changed + 1L
        let channels = int64 left.Width * int64 left.Height * 3L
        let mse = float squared / float channels
        nonNull (box
            {| rgbMae = float absolute / float channels
               rgbMse = mse
               maxChannelDifference = maximum
               changedPixels = changed
               pixelExact = squared = 0L
               psnrDb =
                   (if mse = 0.0 then
                        Nullable<float>()
                    else
                        Nullable<float>(10.0 * Math.Log10(255.0 * 255.0 / mse)))
               infinitePsnr = mse = 0.0
               alphaCompared = false |})

    let Run(options: IReadOnlyDictionary<string, string>) =
        let input = Path.GetFullPath(options["--input"])
        let output = Path.GetFullPath(options["--out"])
        let referencePath = Path.GetFullPath(options["--reference"])
        let analysisPath = Path.GetFullPath(options["--analysis"])
        use reference = JsonDocument.Parse(File.ReadAllText(referencePath))
        use analysis = JsonDocument.Parse(File.ReadAllText(analysisPath))
        use hashStream = File.OpenRead(input)
        let hash = Convert.ToHexStringLower(SHA256.HashData(hashStream))
        if not (
            hash.Equals(
                reference.RootElement.GetProperty("source").GetProperty("sha256").GetString(),
                StringComparison.OrdinalIgnoreCase)
            && hash.Equals(
                analysis.RootElement.GetProperty("source").GetProperty("sha256").GetString(),
                StringComparison.OrdinalIgnoreCase)) then
            raise (
                InvalidDataException(
                    "Reference, analysis and evaluation input must identify the same source hash."))
        use original = Load(input)
        let source = analysis.RootElement.GetProperty("source")
        if source.GetProperty("width").GetInt32() <> original.Width
           || source.GetProperty("height").GetInt32() <> original.Height then
            raise (InvalidDataException("Analysis dimensions do not match the source."))
        let atlasFile =
            analysis.RootElement
                .GetProperty("artifacts")
                .EnumerateArray()
            |> Seq.find (fun artifact -> artifact.GetProperty("kind").GetString() = "bitdotAtlas")
            |> fun artifact -> artifact.GetProperty("path").GetString() |> Option.ofObj |> Option.defaultValue ""
        let prefix =
            (Path.GetDirectoryName(analysisPath)
             |> Option.ofObj
             |> Option.defaultValue "")
                .TrimEnd('\\')
            + "\\"
        if not (Path.GetFullPath(atlasFile).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) then
            raise (InvalidDataException("Atlas artifact must remain beside the supplied analysis."))
        use atlas = JsonDocument.Parse(File.ReadAllText(atlasFile))
        let cells = atlas.RootElement.GetProperty("cells").EnumerateArray() |> Seq.toArray
        if cells.Length = 0 || cells.Length > 262144 then
            raise (InvalidDataException("Atlas cell count is outside its documented bound."))
        use reconstruction =
            new Bitmap(original.Width, original.Height, PixelFormat.Format32bppArgb)
        let covered = Array.zeroCreate<bool> (original.Width * original.Height)
        let mutable overlap = 0L
        let mutable coveredPixels = 0L
        use graphics = Graphics.FromImage(reconstruction)
        graphics.CompositingMode <- Drawing2D.CompositingMode.SourceCopy
        graphics.Clear(Color.Transparent)
        for cell in cells do
            let rectangle = bounds (cell.GetProperty("bounds"))
            if rectangle.X <> float (int rectangle.X)
               || rectangle.Y <> float (int rectangle.Y)
               || rectangle.Width <> float (int rectangle.Width)
               || rectangle.Height <> float (int rectangle.Height)
               || rectangle.X < 0.0
               || rectangle.Y < 0.0
               || rectangle.Width <= 0.0
               || rectangle.Height <= 0.0
               || rectangle.X + rectangle.Width > float original.Width
               || rectangle.Y + rectangle.Height > float original.Height then
                raise (InvalidDataException("Invalid atlas cell bounds."))
            let color =
                cell.GetProperty("rgba").EnumerateArray()
                |> Seq.map (fun value -> value.GetInt32())
                |> Seq.toArray
            if color.Length <> 4 || color |> Array.exists (fun value -> value < 0 || value > 255) then
                raise (InvalidDataException("Invalid atlas RGBA tuple."))
            use brush = new SolidBrush(Color.FromArgb(color[3], color[0], color[1], color[2]))
            graphics.FillRectangle(
                brush,
                int rectangle.X,
                int rectangle.Y,
                int rectangle.Width,
                int rectangle.Height)
            for y in int rectangle.Y .. int rectangle.Y + int rectangle.Height - 1 do
                for x in int rectangle.X .. int rectangle.X + int rectangle.Width - 1 do
                    let index = y * original.Width + x
                    if covered[index] then
                        overlap <- overlap + 1L
                    else
                        covered[index] <- true
                        coveredPixels <- coveredPixels + 1L
        let ocr =
            normalize (
                analysis.RootElement.GetProperty("ocr").GetProperty("text").GetString()
                |> Option.ofObj
                |> Option.defaultValue "")
        let phrases =
            reference.RootElement.GetProperty("regions").EnumerateArray()
            |> Seq.collect (fun region ->
                region.GetProperty("visibleText").EnumerateArray()
                |> Seq.map (fun text -> text.GetString() |> Option.ofObj |> Option.defaultValue ""))
            |> Seq.filter (fun text -> not (text.Contains('[')))
            |> Seq.map normalize
            |> Seq.filter (fun text -> text.Length > 0)
            |> Seq.distinct
            |> Seq.toArray
        let tags = analysis.RootElement.GetProperty("tags").EnumerateArray() |> Seq.toArray
        let observations =
            tags
            |> Array.collect (fun tag -> tag.GetProperty("observations").EnumerateArray() |> Seq.toArray)
        let ocrProvider =
            analysis.RootElement.GetProperty("ocr").GetProperty("provider").GetString()
            |> Option.ofObj
            |> Option.defaultValue "unknown"
        let evidenceInputs =
            [| {| provider = ocrProvider; text = ocr |}
               {| provider = "omniparser-text-observations"
                  text =
                     observations
                     |> Array.filter (fun observation ->
                         observation.GetProperty("source").GetString() = "omniparser"
                         && observation.GetProperty("role").GetString() = "text")
                     |> Array.map (fun observation ->
                         observation.GetProperty("label").GetString()
                         |> Option.ofObj
                         |> Option.defaultValue "")
                     |> String.concat " "
                     |> normalize |}
               {| provider = "local-model-reviewed-labels"
                  text =
                     observations
                     |> Array.filter (fun observation ->
                         observation.GetProperty("source").GetString() = "local-model-review")
                     |> Array.map (fun observation ->
                         observation.GetProperty("label").GetString()
                         |> Option.ofObj
                         |> Option.defaultValue "")
                     |> String.concat " "
                     |> normalize |} |]
        let textEvidence =
            evidenceInputs
            |> Array.map (fun item ->
                let matched =
                    phrases |> Array.sumBy (fun phrase -> if item.text.Contains(phrase) then 1 else 0)
                {| provider = item.provider
                   matchedPhrases = matched
                   expectedPhrases = phrases.Length
                   phraseRecall =
                       (if phrases.Length = 0 then
                            Nullable<float>()
                        else
                            Nullable<float>(float matched / float phrases.Length))
                   meaning =
                       "Reference phrase presence in this evidence channel; not calibrated confidence, OCR character accuracy or geometric correctness." |})
        let geometry =
            reference.RootElement.GetProperty("regions").EnumerateArray()
            |> Seq.map (fun region ->
                let expected = bounds (region.GetProperty("bounds"))
                let matches =
                    tags
                    |> Array.map (fun tag ->
                        {| id = tag.GetProperty("id").GetString()
                           label = tag.GetProperty("label").GetString()
                           iou = iou expected (bounds (tag.GetProperty("bounds"))) |})
                    |> Array.sortByDescending (fun item -> item.iou)
                let best = matches |> Array.tryHead
                {| id = region.GetProperty("id").GetString()
                   role = region.GetProperty("role").GetString()
                   bestTagId = best |> Option.bind (fun item -> Option.ofObj item.id) |> Option.toObj
                   bestLabel = best |> Option.bind (fun item -> Option.ofObj item.label) |> Option.toObj
                   bestIou = best |> Option.map (fun item -> item.iou) |> Option.defaultValue 0.0 |})
            |> Seq.toArray
        let comparisons = Dictionary<string, obj>()
        comparisons["bitdotReconstruction"] <- pixels(original, reconstruction)
        match options.TryGetValue("--hevc") with
        | true, decodedPathValue ->
            use decoded = Load(decodedPathValue)
            comparisons["nativeHevcDecoded"] <- pixels(original, decoded)
            match options.TryGetValue("--hevc-analysis") with
            | true, decodedAnalysisPath ->
                use decodedAnalysis =
                    JsonDocument.Parse(File.ReadAllText(decodedAnalysisPath))
                use decodedFile = File.OpenRead(decodedPathValue)
                let decodedHash = Convert.ToHexStringLower(SHA256.HashData(decodedFile))
                if not (
                    decodedHash.Equals(
                        decodedAnalysis.RootElement.GetProperty("source").GetProperty("sha256").GetString(),
                        StringComparison.OrdinalIgnoreCase)) then
                    raise (InvalidDataException("Decoded-frame analysis belongs to a different image."))
                let left =
                    analysis.RootElement.GetProperty("ocr").GetProperty("text").GetString()
                    |> Option.ofObj
                    |> Option.defaultValue ""
                let right =
                    decodedAnalysis.RootElement.GetProperty("ocr").GetProperty("text").GetString()
                    |> Option.ofObj
                    |> Option.defaultValue ""
                let distance = editDistance(left, right)
                comparisons["hevcOcr"] <-
                    nonNull (box
                        {| originalProvider =
                               analysis.RootElement.GetProperty("ocr").GetProperty("provider").GetString()
                           decodedProvider =
                               decodedAnalysis.RootElement.GetProperty("ocr").GetProperty("provider").GetString()
                           originalCharacters = left.Length
                           decodedCharacters = right.Length
                           editDistance = distance
                           relativeCharacterDifference =
                               (if left.Length = 0 then
                                    Nullable<float>()
                                else
                                    Nullable<float>(float distance / float left.Length))
                           exactTextEqual = left = right
                           meaning =
                               "Difference relative to the original image's OCR output, not ground-truth recognition accuracy." |})
            | _ -> ()
        | _ -> ()
        Directory.CreateDirectory(output) |> ignore
        let reconstructionPath = Path.Combine(output, "bitdot-reconstruction.png")
        let resultPath = Path.Combine(output, "evaluation.json")
        if File.Exists(reconstructionPath) || File.Exists(resultPath) then
            raise (IOException("Evaluation output exists; choose a fresh directory."))
        reconstruction.Save(reconstructionPath, ImageFormat.Png)
        let matchedPhrases = phrases |> Array.sumBy (fun phrase -> if ocr.Contains(phrase) then 1 else 0)
        let result =
            {| schema = "urn:wingen.image:evaluation:v1"
               status = "completed"
               source =
                   {| path = input
                      sha256 = hash
                      width = original.Width
                      height = original.Height |}
               reference =
                   {| path = referencePath
                      kind =
                          "independent assistant visual annotation; approximate, not certified human ground truth"
                      regions = geometry.Length |}
               atlas =
                   {| cells = cells.Length
                      coveredPixels = coveredPixels
                      coverage = float coveredPixels / float covered.Length
                      overlappingPixels = overlap
                      missingPixels = int64 covered.Length - coveredPixels |}
               ocr =
                   {| provider = analysis.RootElement.GetProperty("ocr").GetProperty("provider").GetString()
                      expectedPhrases = phrases.Length
                      matchedPhrases = matchedPhrases
                      phraseRecall =
                          (if phrases.Length = 0 then
                               Nullable<float>()
                           else
                               Nullable<float>(float matchedPhrases / float phrases.Length))
                      missingPhrases = phrases |> Array.filter (fun phrase -> not (ocr.Contains(phrase)))
                      method =
                          "Normalized substring recall against unbracketed reference phrases; not character accuracy or semantic truth." |}
               geometry =
                   {| meanBestIou =
                          (if geometry.Length = 0 then
                               0.0
                           else
                               geometry |> Array.averageBy (fun row -> row.bestIou))
                      regionsAtIouHalf =
                          geometry |> Array.sumBy (fun row -> if row.bestIou >= 0.5 then 1 else 0)
                      rows = geometry |}
               comparisons = comparisons
               textEvidence = textEvidence
               providerStatus = analysis.RootElement.GetProperty("providers").Clone()
               confidenceReview = analysis.RootElement.GetProperty("review").Clone()
               reconstructionPath = reconstructionPath
               reflection =
                   {| fullPixelCoverage = coveredPixels = int64 covered.Length && overlap = 0L
                      preciseReconstructionProven = false
                      limitations =
                          [| "Grid coverage is not semantic coverage. Reference bounds are approximate and nested regions differ from parser granularity."
                             "A fixed quantized bitdot grid loses sub-cell detail; fonts, actions and hidden UI state are not reconstructed."
                             "HEVC metrics compare decoded RGB channels only, independently from tag/description quality."
                             "Local-model scores are uncalibrated support ratings; this evaluation does not turn them into probabilities." |] |} |}
        File.WriteAllText(resultPath, JsonSerializer.Serialize(result, jsonOptions))
        JsonSerializer.Serialize(
            {| schema = result.schema
               status = "completed"
               evaluationPath = resultPath
               reconstructionPath = reconstructionPath
               atlas = result.atlas
               ocr = result.ocr
               comparisons = result.comparisons |},
            jsonOptions)
