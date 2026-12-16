namespace Wingen.Image

open System
open System.Collections.Generic
open System.Drawing
open System.Drawing.Imaging
open System.IO
open System.Threading
open Microsoft.FSharp.NativeInterop

#nowarn "9" // Bitmap LockBits access is intentionally implemented with native pointers.

[<Sealed>]
type internal AtlasCell
    (
        column: int,
        row: int,
        bounds: Bounds,
        rgba: int array,
        luminance: float,
        contrast: float,
        edge: float,
        compressedLuminance: float
    ) =
    member val Column = column with get, set
    member val Row = row with get, set
    member val Bounds = bounds with get, set
    member val Rgba = rgba with get, set
    member val Luminance = luminance with get, set
    member val LocalContrast = contrast with get, set
    member val Edge = edge with get, set
    member val CompressedLuminance = compressedLuminance with get, set
    member val TagIds = ResizeArray<string>() with get, set

[<Sealed>]
type internal Atlas() =
    member _.Schema = "urn:wingen.image:bitdot-atlas:v1"
    member val SourceImageSha256 = "" with get, set
    member val CellSize = 0 with get, set
    member val Columns = 0 with get, set
    member val Rows = 0 with get, set
    member val CoveredPixels = 0L with get, set
    member val Coverage = 0.0 with get, set
    member _.CoverageKind = "geometric-source-pixel-coverage-not-semantic-accuracy"
    member _.Axes =
        box
            {| x = "source pixels, left to right"
               y = "source pixels, top to bottom"
               origin = "top-left"
               orientation = "first decoded frame, EXIF orientation not applied" |}
    member _.Encoding =
        box
            {| method = "native-pixel-grid-average-v1"
               rgba = "RGBA channel means quantized to nearest multiple of 8, clamped to 0..255; alpha is measured separately"
               luminance = "mean (0.2126*R+0.7152*G+0.0722*B)/255 on encoded sRGB bytes; not physical HDR luminance"
               localContrast = "cell maximum minus minimum encoded-byte luminance"
               edge = "mean absolute luminance difference to right/down source neighbors (including cell boundaries)"
               dynamicRangeCompression = "log(1+9*luminance)/log(10); inverse=(10^value-1)/9"
               terminology = "An inverse-HDR semantic-image view means this explicitly reversible display-luminance mapping plus evidence layers, not recovered HDR or a time-frequency transform."
               reconstruction = "Approximate cell palette reconstruction; not pixel-perfect and not a codec-quality claim." |}
    member _.MetadataLayers =
        [| "pixelMeasurements"
           "providerObservations"
           "localModelReview"
           "evidenceFlipcards" |]
    member val Cells = ResizeArray<AtlasCell>() with get, set
    member val Regions = Array.empty<obj | null> with get, set
    member val Palette = Array.empty<obj | null> with get, set

module internal BitdotAtlas =
    let private luma (blue: byte) (green: byte) (red: byte) =
        (0.2126 * float red + 0.7152 * float green + 0.0722 * float blue) / 255.0

    let private quantize channel =
        Math.Clamp(int (Math.Round(channel / 8.0, MidpointRounding.AwayFromZero)) * 8, 0, 255)

    let Build
        (
            image: SourceImage,
            cellSize: int,
            tags: IReadOnlyList<Tag>,
            token: CancellationToken
        ) =
        let width = image.Source.Width
        let height = image.Source.Height
        if cellSize < 1
           || cellSize > 1024
           || Safety.CellCount(width, height, cellSize) > int64 Safety.MaxCells then
            raise (
                InvalidDataException(
                    "Atlas exceeds 262144 cells. Specify a larger GridCellSize (1..1024); cells are never silently dropped."))
        let atlas =
            Atlas(
                SourceImageSha256 = image.Source.Sha256,
                CellSize = cellSize,
                Columns = (width + cellSize - 1) / cellSize,
                Rows = (height + cellSize - 1) / cellSize)
        let pixels =
            image.Bitmap.LockBits(
                Rectangle(0, 0, width, height),
                ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb)
        let palette = Dictionary<string, int array * int64>(StringComparer.Ordinal)
        try
            let pointer = NativePtr.ofNativeInt<byte> pixels.Scan0
            for gridY in 0 .. atlas.Rows - 1 do
                token.ThrowIfCancellationRequested()
                for gridX in 0 .. atlas.Columns - 1 do
                    let x = gridX * cellSize
                    let y = gridY * cellSize
                    let w = Math.Min(cellSize, width - x)
                    let h = Math.Min(cellSize, height - y)
                    let count = int64 w * int64 h
                    let mutable sumR = 0.0
                    let mutable sumG = 0.0
                    let mutable sumB = 0.0
                    let mutable sumA = 0.0
                    let mutable sumLuminance = 0.0
                    let mutable low = 1.0
                    let mutable high = 0.0
                    let mutable sumEdges = 0.0
                    let mutable edges = 0L
                    for yy in y .. y + h - 1 do
                        let line = NativePtr.add pointer (yy * pixels.Stride)
                        for xx in x .. x + w - 1 do
                            let pixel = NativePtr.add line (xx * 4)
                            let blue = NativePtr.get pixel 0
                            let green = NativePtr.get pixel 1
                            let red = NativePtr.get pixel 2
                            let alpha = NativePtr.get pixel 3
                            sumB <- sumB + float blue
                            sumG <- sumG + float green
                            sumR <- sumR + float red
                            sumA <- sumA + float alpha
                            let luminance = luma blue green red
                            sumLuminance <- sumLuminance + luminance
                            low <- Math.Min(low, luminance)
                            high <- Math.Max(high, luminance)
                            if xx + 1 < width then
                                sumEdges <-
                                    sumEdges
                                    + Math.Abs(
                                        luminance
                                        - luma
                                              (NativePtr.get pixel 4)
                                              (NativePtr.get pixel 5)
                                              (NativePtr.get pixel 6))
                                edges <- edges + 1L
                            if yy + 1 < height then
                                let down = NativePtr.add pixel pixels.Stride
                                sumEdges <-
                                    sumEdges
                                    + Math.Abs(
                                        luminance
                                        - luma
                                              (NativePtr.get down 0)
                                              (NativePtr.get down 1)
                                              (NativePtr.get down 2))
                                edges <- edges + 1L
                    let rgba =
                        [| quantize (sumR / float count)
                           quantize (sumG / float count)
                           quantize (sumB / float count)
                           quantize (sumA / float count) |]
                    let mean = sumLuminance / float count
                    atlas.Cells.Add(
                        AtlasCell(
                            gridX,
                            gridY,
                            Bounds(float x, float y, float w, float h),
                            rgba,
                            Math.Round(mean, 6),
                            Math.Round(high - low, 6),
                            Math.Round((if edges > 0L then sumEdges / float edges else 0.0), 6),
                            Math.Round(Math.Log(1.0 + 9.0 * mean) / Math.Log(10.0), 6)))
                    atlas.CoveredPixels <- atlas.CoveredPixels + count
                    let key = String.Join(",", rgba)
                    let mutable previous = Unchecked.defaultof<int array * int64>
                    if palette.TryGetValue(key, &previous) then
                        palette[key] <- rgba, snd previous + count
                    else
                        palette.Add(key, (rgba, count))
        finally
            image.Bitmap.UnlockBits(pixels)

        let mutable overlapCount = 0L
        for tag in tags do
            token.ThrowIfCancellationRequested()
            if tag.Bounds.IsValid(width, height) then
                let firstX = int tag.Bounds.X / cellSize
                let firstY = int tag.Bounds.Y / cellSize
                let lastX =
                    Math.Min(
                        atlas.Columns - 1,
                        int (Math.Ceiling((tag.Bounds.X + tag.Bounds.Width) / float cellSize)) - 1)
                let lastY =
                    Math.Min(
                        atlas.Rows - 1,
                        int (Math.Ceiling((tag.Bounds.Y + tag.Bounds.Height) / float cellSize)) - 1)
                overlapCount <- overlapCount + int64 (lastX - firstX + 1) * int64 (lastY - firstY + 1)
                if overlapCount > 2_000_000L then
                    raise (
                        InvalidDataException(
                            "Atlas tag-cell overlaps exceed the two-million-reference safety limit."))
                for y in firstY .. lastY do
                    for x in firstX .. lastX do
                        atlas.Cells[y * atlas.Columns + x].TagIds.Add(tag.Id)
        atlas.Coverage <- float atlas.CoveredPixels / float (int64 width * int64 height)
        atlas.Palette <-
            palette
            |> Seq.sortWith (fun left right ->
                let byPixels = compare (snd right.Value) (snd left.Value)
                if byPixels = 0 then StringComparer.Ordinal.Compare(left.Key, right.Key) else byPixels)
            |> Seq.truncate 32
            |> Seq.map (fun pair ->
                box
                    {| rgba = fst pair.Value
                       pixels = snd pair.Value
                       fraction = float (snd pair.Value) / float atlas.CoveredPixels |})
            |> Seq.toArray
        atlas.Regions <-
            tags
            |> Seq.map (fun tag ->
                box
                    {| id = tag.Id
                       label = tag.Label
                       role = tag.Role
                       bounds = tag.Bounds
                       confidence = tag.Confidence
                       observationIds = tag.Observations |> Seq.map (fun observation -> observation.Id) |> Seq.toArray |})
            |> Seq.toArray
        atlas

    let Overlay(atlas: Atlas, source: Source, tags: IReadOnlyList<Tag>) =
        use bitmap =
            new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb)
        use graphics = Graphics.FromImage(bitmap)
        graphics.Clear(Color.Transparent)
        use grid = new Pen(Color.FromArgb(48, 80, 190, 255), 1.0f)
        use region = new Pen(Color.FromArgb(180, 255, 170, 35), 1.0f)
        for x in 0 .. atlas.CellSize .. source.Width - 1 do
            graphics.DrawLine(grid, x, 0, x, source.Height - 1)
        for y in 0 .. atlas.CellSize .. source.Height - 1 do
            graphics.DrawLine(grid, 0, y, source.Width - 1, y)
        graphics.DrawRectangle(grid, 0, 0, source.Width - 1, source.Height - 1)
        for tag in tags do
            let bounds = tag.Bounds
            graphics.DrawRectangle(
                region,
                float32 bounds.X,
                float32 bounds.Y,
                float32 (Math.Max(0.0, bounds.Width - 1.0)),
                float32 (Math.Max(0.0, bounds.Height - 1.0)))
        use stream = new MemoryStream()
        bitmap.Save(stream, ImageFormat.Png)
        stream.ToArray()

    let Context(atlas: Atlas, source: Source, tags: IReadOnlyList<Tag>) : obj | null =
        box
            {| schema = "urn:wingen.image:ui-reconstruction-context:v1"
               source = source
               atlasSchema = atlas.Schema
               atlasArtifact = "bitdotatlas.json"
               axes = atlas.Axes
               encoding = atlas.Encoding
               canvas =
                   {| width = source.Width
                      height = source.Height
                      background = "transparent" |}
               rendering =
                   "Fill each source-pixel bounds rectangle with its RGBA cell mean. Regions and flipcards are evidence annotations, not fabricated UI controls or actions."
               cellTupleFields = [| "x"; "y"; "width"; "height"; "r"; "g"; "b"; "a" |]
               grid =
                   atlas.Cells
                   |> Seq.map (fun cell ->
                       [| int cell.Bounds.X
                          int cell.Bounds.Y
                          int cell.Bounds.Width
                          int cell.Bounds.Height
                          cell.Rgba[0]
                          cell.Rgba[1]
                          cell.Rgba[2]
                          cell.Rgba[3] |])
                   |> Seq.toArray
               palette = atlas.Palette
               regions = atlas.Regions
               flipcards = tags |> Seq.map (fun tag -> tag.Flipcard) |> Seq.toArray
               limitations =
                   [| "Approximate quantized spatial reconstruction; not pixel-perfect."
                      "Inferred roles, text and descriptions do not establish hidden UI state, intent or executable actions." |] |}
