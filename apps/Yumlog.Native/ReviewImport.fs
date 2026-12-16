namespace Yumlog.Native

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Linq
open System.Text.RegularExpressions
open System.Text.Json.Serialization
open Yumlog.Native.Mdkg

[<CLIMutable>]
type ReviewCaption =
    { [<JsonPropertyName("sha256")>] CaptionSha256: string
      [<JsonPropertyName("path")>] CaptionPath: string }

[<CLIMutable>]
type ReviewFilm =
    { [<JsonPropertyName("id")>] FilmId: string
      [<JsonPropertyName("sha256")>] FilmSha256: string
      [<JsonPropertyName("captions")>] FilmCaptions: ReviewCaption | null }

[<CLIMutable>]
type ReviewResults =
    { [<JsonPropertyName("films")>] ReviewFilms: ReviewFilm array }

[<CLIMutable>]
type ReviewBounds =
    { [<JsonPropertyName("x")>] ReviewX: float
      [<JsonPropertyName("y")>] ReviewY: float
      [<JsonPropertyName("width")>] ReviewWidth: float
      [<JsonPropertyName("height")>] ReviewHeight: float }

[<CLIMutable>]
type ReviewWord =
    { [<JsonPropertyName("text")>] ReviewText: string
      [<JsonPropertyName("bounds")>] WordBounds: ReviewBounds }

[<CLIMutable>]
type ReviewLine =
    { [<JsonPropertyName("text")>] LineText: string
      [<JsonPropertyName("words")>] LineWords: ReviewWord array }

[<CLIMutable>]
type ReviewFrame =
    { [<JsonPropertyName("film")>] FrameFilm: string
      [<JsonPropertyName("frame")>] FramePath: string
      [<JsonPropertyName("sha256")>] FrameSha256: string
      [<JsonPropertyName("timestampSeconds")>] TimestampSeconds: float
      [<JsonPropertyName("sourceFrameIndex")>] SourceFrameIndex: int
      [<JsonPropertyName("isAvailable")>] FrameIsAvailable: bool
      [<JsonPropertyName("text")>] FrameText: string
      [<JsonPropertyName("lines")>] FrameLines: ReviewLine array }

[<CLIMutable>]
type ReviewObservations =
    { [<JsonPropertyName("frames")>] ObservationFrames: ReviewFrame array }

[<CLIMutable>]
type ReviewVerification =
    { [<JsonPropertyName("film")>] VerificationFilm: string
      [<JsonPropertyName("verified")>] VerificationPassed: bool
      [<JsonPropertyName("totalProofs")>] VerificationTotalProofs: int
      [<JsonPropertyName("resolvedProofs")>] VerificationResolvedProofs: int
      [<JsonPropertyName("mismatchedProofs")>] VerificationMismatchedProofs: int }

module ReviewImport =
    let private movieTicks (seconds: float) =
        seconds * float MovieTimescale |> Math.Round |> int64

    let private textBounds (value: ReviewBounds) =
        { TopLeft = { X = value.ReviewX; Y = value.ReviewY }
          TopRight = { X = value.ReviewX + value.ReviewWidth; Y = value.ReviewY }
          BottomRight = { X = value.ReviewX + value.ReviewWidth; Y = value.ReviewY + value.ReviewHeight }
          BottomLeft = { X = value.ReviewX; Y = value.ReviewY + value.ReviewHeight } }

    let private clock (value: string) =
        TimeSpan
            .Parse(value.Replace(',', '.'), CultureInfo.InvariantCulture)
            .TotalSeconds
        |> movieTicks

    let private attribute key value = { Key = key; Value = value }

    let private emptyDelta =
        { AddNodes = Array.empty
          UpdateNodes = Array.empty
          RemoveNodeIds = Array.empty
          AddEdges = Array.empty
          UpdateEdges = Array.empty
          RemoveEdgeIds = Array.empty }

    let private captionCues root film =
        match film.FilmCaptions with
        | null -> Array.empty, ""
        | captions ->
            let captionPath = Path.Combine(root, captions.CaptionPath)
            let captionText = File.ReadAllText(captionPath)
            let matches =
                Regex.Matches(
                    captionText,
                    @"(?m)(\d{2}:\d{2}:\d{2}[.,]\d{3}) --> (\d{2}:\d{2}:\d{2}[.,]\d{3})[^\r\n]*\r?\n([\s\S]*?)(?=\r?\n\r?\n|\z)")

            let cues =
                matches.Cast<Match>()
                |> Seq.mapi (fun index item ->
                    (clock item.Groups[1].Value,
                     clock item.Groups[2].Value,
                     item.Groups[3].Value.Trim(),
                     index))
                |> Seq.toArray

            cues, captions.CaptionSha256

    let private ocrSample (frame: ReviewFrame) =
        let words (line: ReviewLine) =
            line.LineWords
            |> Array.filter (fun word -> not (String.IsNullOrWhiteSpace(word.ReviewText)))
            |> Array.map (fun word ->
                { Text = word.ReviewText
                  Confidence = 0.0
                  BoundingBox = textBounds word.WordBounds })

        let lines =
            frame.FrameLines
            |> Array.filter (fun line -> not (String.IsNullOrWhiteSpace(line.LineText)))
            |> Array.map (fun line -> { Text = line.LineText; Words = words line })

        { Qpc = 0L
          FrameIndex = frame.SourceFrameIndex
          PtsTicks = movieTicks frame.TimestampSeconds
          DurationTicks = 0L
          Ocr =
            { Provider = "Windows.Media.Ocr/classic-external"
              IsAvailable = frame.FrameIsAvailable
              Message =
                  "External OS OCR downstream of Yumlog image receipts. Word confidence unavailable; zero is a schema placeholder. Media PTS, not a capture clock; no ASR or reviewer judgment."
              Text = frame.FrameText
              Lines = lines } }

    let private importFilm root (film: ReviewFilm) (observations: ReviewFrame array) =
        let frames =
            observations
            |> Array.filter (fun frame -> String.Equals(frame.FrameFilm, film.FilmId, StringComparison.Ordinal))
            |> Array.sortBy _.TimestampSeconds

        let byTime =
            frames
            |> Seq.map (fun frame -> movieTicks frame.TimestampSeconds, frame)
            |> readOnlyDict

        let cues, captionSha256 = captionCues root film
        let times =
            frames
            |> Seq.map (fun frame -> movieTicks frame.TimestampSeconds)
            |> Seq.append (cues |> Seq.collect (fun (startTime, endTime, _, _) -> [ startTime; endTime ]))
            |> Seq.distinct
            |> Seq.sort
            |> Seq.toArray

        let output = Path.Combine(root, film.FilmId + "-evidence.mdkg")
        use writer = Mdkg.``open`` output
        Mdkg.addDefaultLayers writer

        frames |> Array.iter (ocrSample >> Mdkg.writeOcrText writer)

        times
        |> Array.iteri (fun index time ->
            let duration =
                if index + 1 < times.Length then times[index + 1] - time else 0L

            let captionNodes =
                cues
                |> Array.choose (fun (startTime, endTime, text, cueIndex) ->
                    if startTime <= time && time < endTime then
                        Some
                            { Id = $"{film.FilmId}:caption:{cueIndex}"
                              Kind = "source.authored-vtt-cue"
                              Label = text
                              Confidence = 1.0
                              HasBounds = false
                              Bounds =
                                { TopLeft = { X = 0.0; Y = 0.0 }
                                  TopRight = { X = 0.0; Y = 0.0 }
                                  BottomRight = { X = 0.0; Y = 0.0 }
                                  BottomLeft = { X = 0.0; Y = 0.0 } }
                              FirstPtsTicks = startTime
                              LastPtsTicks = endTime
                              Attributes =
                                [| attribute "origin" "Existing authored VTT; not ASR, observed OCR or reviewer judgment"
                                   attribute "vttSha256" captionSha256
                                   attribute "videoSha256" film.FilmSha256
                                   attribute "confidenceMeaning" "Exact source-text linkage only; not factual correctness" |] }
                    else
                        None)

            let frameNodes =
                match byTime.TryGetValue(time) with
                | false, _ -> Array.empty
                | true, frame ->
                    [| { Id = $"{film.FilmId}:frame:{frame.SourceFrameIndex}"
                         Kind = "source.yumlog-image-receipt"
                         Label = $"Sampled rendered frame: {frame.FramePath}"
                         Confidence = 1.0
                         HasBounds = false
                         Bounds =
                            { TopLeft = { X = 0.0; Y = 0.0 }
                              TopRight = { X = 0.0; Y = 0.0 }
                              BottomRight = { X = 0.0; Y = 0.0 }
                              BottomLeft = { X = 0.0; Y = 0.0 } }
                         FirstPtsTicks = time
                         LastPtsTicks = time
                         Attributes =
                            [| attribute "frameSha256" frame.FrameSha256
                               attribute "videoSha256" film.FilmSha256
                               attribute "origin" "FFmpeg media PTS; native Yumlog hash/dimensions; external classic Windows OCR" |] } |]

            Mdkg.writeSemanticGraph
                writer
                { Qpc = 0L
                  FrameIndex = index
                  PtsTicks = time
                  DurationTicks = duration
                  GraphId = "external-video:" + film.FilmId
                  IsKeyFrame = true
                  KeyFrameNodes = Array.append captionNodes frameNodes
                  KeyFrameEdges = Array.empty
                  Delta = emptyDelta })

        writer.Close()
        printfn
            "%s: native MDKG writer imported %d OCR frames, %d authored caption cues, %d graph anchors"
            film.FilmId
            frames.Length
            cues.Length
            times.Length

    let private verify root =
        let results =
            Directory.GetFiles(root, "*-evidence.mdkg")
            |> Array.map (fun path ->
                let id = Path.GetFileNameWithoutExtension(path).Replace("-evidence", "")
                use reader = Mdkg.openReader path
                let runbook =
                    NativeJson.read<MdkgIntel.Runbook>(Path.Combine(root, id + "-yumlog-runbook.json"))

                let verification = MdkgIntel.verifyRunbook reader runbook
                if not verification.Verified then
                    failwith $"Native proof verification failed: {id}"

                { VerificationFilm = id
                  VerificationPassed = true
                  VerificationTotalProofs = verification.TotalProofs
                  VerificationResolvedProofs = verification.ResolvedProofs
                  VerificationMismatchedProofs = verification.MismatchedProofs })

        let output = Path.Combine(root, "yumlog-native-proof-verification.json")
        NativeJson.write output results
        printfn "%s" (NativeJson.serialize results)

    let run root verifyOnly =
        if String.IsNullOrWhiteSpace(root) || not (Directory.Exists(root)) then
            invalidArg "root" $"Review folder does not exist: {root}"

        if verifyOnly then
            verify root
        else
            let results = NativeJson.read<ReviewResults>(Path.Combine(root, "yumlog-native-results.json"))
            let observations =
                NativeJson.read<ReviewObservations>(Path.Combine(root, "winrt-ocr-results.json"))

            results.ReviewFilms
            |> Array.iter (fun film -> importFilm root film observations.ObservationFrames)
