namespace Yumlog.Native

open System
open System.Collections.Generic
open System.Drawing
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Paperboy.Desktop.Services
open Wingen.Image

/// Bounded, evidence-backed workspace harvesting. Similarity and grading are
/// deterministic engineering signals, not calibrated semantic identity.
module StudioHarvest =
    let private maxSimilarityNeighbors = 12
    let private maxSimilarityCandidates = 20000

    type Options =
        { Input: string
          OutDir: string
          Ffmpeg: string
          MaxFiles: int
          VisionRequest: ImageRequest option }

    type Grade =
        { Letter: string
          Score: float
          Meaning: string
          Missing: string array
          Refinements: string array }

    type Result =
        { Schema: string
          Workspace: string
          OutputDirectory: string
          ManifestPath: string
          SemanticModelPath: string
          UiGridPath: string
          SimilarityPath: string
          PatternsPath: string
          BundlePath: string
          BundleSha256: string
          Files: int
          Completed: int
          Partial: int
          Failed: int
          SimilarityGroups: int
          AverageGrade: float
          Grade: string
          Observations: string array
          Refinements: string array }

    type ArtifactPath =
        { Kind: string
          Path: string }

    type private FileAnalysis =
        { Asset: StudioLibraries.Asset
          RelativePath: string
          Category: string
          SourceSha256: string
          Status: string
          Message: string
          Text: string
          Tags: string array
          Features: StudioLibraries.ImageFeatures option
          Signature: bool array
          VisionSummary: JsonElement option
          Artifacts: ArtifactPath array
          ObjectDirectory: string
          InitialGrade: Grade }

    type SimilarityEdge =
        { Index: int
          OtherIndex: int
          LeftId: string
          RightId: string
          Score: float
          Exact: bool
          Visual: float
          Features: float
          Lexical: float
          Temporal: float
          Clustered: bool
          Patterns: string array
          Explanation: string }

    type Group =
        { Id: string
          Members: int array
          Patterns: string array
          AverageSimilarity: float }

    let private json value =
        JsonSerializer.SerializeToElement(value, NativeJson.options)

    let private stableId prefix (value: string) =
        prefix + "-" + (Encoding.UTF8.GetBytes(value) |> SHA256.HashData |> Convert.ToHexStringLower)

    let private sha path =
        FileHash.sha256 path |> fun value -> value.ToLowerInvariant()

    let private gradeLetter score =
        if score >= 90. then "A"
        elif score >= 75. then "B"
        elif score >= 60. then "C"
        else "D"

    let private grade (status: string) (kind: string) (artifacts: ArtifactPath array) (textCharacters: int) =
        let has value = artifacts |> Array.exists (fun item -> item.Kind = value && File.Exists(item.Path))
        let missing = ResizeArray<string>()
        let mutable score = 20.
        if has "atomicLibrary" then score <- score + 20. else missing.Add("atomic-library")
        if has "semanticReport" then score <- score + 15. else missing.Add("semantic-report")
        if has "bitdot" then score <- score + 15. else missing.Add("layer-index")
        match kind with
        | "image" ->
            if has "ocr" then score <- score + 10. else missing.Add("ocr-evidence")
            if textCharacters > 0 then score <- score + 5. else missing.Add("recognized-text")
            if has "bitcube" && artifacts |> Array.exists (fun item -> item.Kind = "schema") then score <- score + 10.
            else missing.Add("visual-layer-grid")
        | "video" ->
            if has "timedMetadata" || has "runbook" then score <- score + 15. else missing.Add("timed-metadata")
            if has "transcript" then score <- score + 5. else missing.Add("transcript")
        | "document" ->
            if has "document" then score <- score + 15. else missing.Add("document-preview")
            if has "schema" then score <- score + 5. else missing.Add("document-schema")
        | _ -> missing.Add("unsupported-analysis")
        if status = "completed" then score <- score + 5.
        elif status = "partial" then missing.Add("complete-provider-coverage")
        else score <- score - 20.; missing.Add("successful-analysis")
        let final = max 0. (min 100. score)
        let refinements =
            [| if missing.Contains("recognized-text") then "Review OCR visually; empty text can be legitimate for non-text images."
               if missing.Contains("complete-provider-coverage") then "Re-run with an explicitly available provider and preserve both the old and new receipts."
               if missing.Contains("transcript") then "Attach a source-verified SRT/VTT or configure local Whisper to add timed speech evidence."
               if missing.Contains("timed-metadata") then "Run full media decimation after the recording metadata is available."
               if status = "failed" then "Inspect the per-file error receipt before retrying; the source was not silently accepted." |]
        { Letter = gradeLetter final
          Score = final
          Meaning = "Evidence completeness for reproducible local analysis; not calibrated semantic accuracy."
          Missing = missing |> Seq.distinct |> Seq.toArray
          Refinements = refinements }

    let private category (root: string) relative =
        let value = (root + " " + relative).ToLowerInvariant()
        if Regex.IsMatch(value, @"\b(screenshot|screen[\s_-]*shot|screen[\s_-]*capture|snip|capture)\b") then "screenshot"
        else "picture"

    let private lexicalTokens (item: FileAnalysis) =
        let stem = Path.GetFileNameWithoutExtension(item.Asset.Path) |> orEmptyIfNull
        Regex.Matches((stem + " " + item.Text + " " + String.concat " " item.Tags).ToLowerInvariant(), @"[\p{L}\p{N}]{2,}")
        |> Seq.map _.Value
        |> Seq.filter (fun token -> not (token |> Seq.forall Char.IsDigit))
        |> Seq.toArray
        |> Set.ofArray

    let private jaccard (left: Set<string>) (right: Set<string>) =
        if left.IsEmpty && right.IsEmpty then 1.
        else
            let union = Set.union left right |> Set.count
            if union = 0 then 0. else float (Set.intersect left right |> Set.count) / float union

    let private signature path =
        use input = File.OpenRead(path)
        use image = new Bitmap(input)
        let columns, rows = min 16 image.Width, min 16 image.Height
        let sample x y =
            let px = min (image.Width - 1) (x * image.Width / columns)
            let py = min (image.Height - 1) (y * image.Height / rows)
            let c = image.GetPixel(px, py)
            (0.2126 * float c.R + 0.7152 * float c.G + 0.0722 * float c.B) / 255.
        let values = Array2D.init rows columns (fun y x -> sample x y)
        [| for y in 0 .. rows - 1 do
               for x in 0 .. columns - 2 do yield values[y, x] > values[y, x + 1] |]

    let private signatureSimilarity (left: bool array) (right: bool array) =
        if left.Length = 0 || left.Length <> right.Length then 0.
        else
            let equal = Seq.map2 (=) left right |> Seq.filter (fun equal -> equal) |> Seq.length
            float equal / float left.Length

    let private featureSimilarity (left: FileAnalysis) (right: FileAnalysis) =
        match left.Features, right.Features with
        | Some a, Some b ->
            let ratio x y = 1. - min 1. (abs (x - y) / max 0.0001 (max (abs x) (abs y)))
            let leftAspect = float a.Width / float (max 1 a.Height)
            let rightAspect = float b.Width / float (max 1 b.Height)
            Array.average [| ratio leftAspect rightAspect; ratio a.MeanLuminance b.MeanLuminance
                             ratio a.MeanSaturation b.MeanSaturation; ratio a.MeanEdge b.MeanEdge
                             ratio a.EdgeDensity b.EdgeDensity |]
        | _ -> 0.

    let private paletteSimilarity (left: FileAnalysis) (right: FileAnalysis) =
        match left.Features, right.Features with
        | Some a, Some b ->
            let palette (features: StudioLibraries.ImageFeatures) =
                features.Palette |> Array.map (fun value -> value.hex) |> Set.ofArray
            jaccard (palette a) (palette b)
        | _ -> 0.

    let private temporalSimilarity (left: FileAnalysis) (right: FileAnalysis) =
        let seconds = abs ((left.Asset.ModifiedAt - right.Asset.ModifiedAt).TotalSeconds)
        if seconds > 1800. then 0.
        else max 0. (1. - seconds / 1800.)

    let private compare (left: FileAnalysis) (leftTokens: Set<string>) right (rightTokens: Set<string>) =
        let exact = left.SourceSha256 <> "" && left.SourceSha256 = right.SourceSha256
        let visual = signatureSimilarity left.Signature right.Signature
        let measured = featureSimilarity left right
        let palette = paletteSimilarity left right
        let lexical = jaccard leftTokens rightTokens
        let temporal = temporalSimilarity left right
        let score =
            if exact then 1.
            elif left.Asset.Kind = "image" && right.Asset.Kind = "image" then
                0.62 * visual + 0.18 * measured + 0.10 * palette + 0.10 * lexical
            else lexical * 0.8 + temporal * 0.2
        let patterns = ResizeArray<string>()
        if exact then patterns.Add("exact-duplicate")
        if not exact && visual >= 0.96 && measured >= 0.85 then patterns.Add("near-duplicate")
        if visual >= 0.88 then patterns.Add("same-visual-layout")
        if palette >= 0.55 && measured >= 0.70 then patterns.Add("shared-color-profile")
        if lexical >= 0.45 then patterns.Add("shared-lexical-evidence")
        if left.Category = "screenshot" && right.Category = "screenshot" && temporal >= 0.50 && (visual >= 0.70 || lexical >= 0.20) then
            patterns.Add("screenshot-sequence")
        if visual >= 0.70 && visual < 0.88 then patterns.Add("similar-visual-content")
        score, exact, visual, measured, lexical, temporal, patterns |> Seq.distinct |> Seq.toArray

    let private similarityRank (edge: SimilarityEdge) =
        edge.Score, edge.Visual, edge.Features, edge.Lexical, edge.Temporal, -edge.Index, -edge.OtherIndex

    let private buildSimilarityEdges (items: FileAnalysis array) =
        let tokens = items |> Array.map lexicalTokens
        let createEdge leftIndex rightIndex =
            let left = items[leftIndex]
            let right = items[rightIndex]
            let score, exact, visual, measured, lexical, temporal, patterns =
                compare left tokens[leftIndex] right tokens[rightIndex]
            { Index = leftIndex
              OtherIndex = rightIndex
              LeftId = stableId "file" (left.Asset.Path + "|" + left.SourceSha256)
              RightId = stableId "file" (right.Asset.Path + "|" + right.SourceSha256)
              Score = score
              Exact = exact
              Visual = visual
              Features = measured
              Lexical = lexical
              Temporal = temporal
              Clustered = exact || score >= 0.75
              Patterns = patterns
              Explanation =
                  if exact then "Source bytes have the same SHA-256."
                  elif patterns |> Array.contains "same-visual-layout" then "Bounded visual-grid and measured pixel features indicate a similar layout."
                  elif lexical >= 0.45 then "Filename/OCR tags share a meaningful lexical vocabulary."
                  else "Measured visual, color, temporal and lexical evidence cross the similarity threshold." }
        let exactGroups =
            items
            |> Array.mapi (fun index item -> item.SourceSha256, index)
            |> Array.filter (fst >> String.IsNullOrWhiteSpace >> not)
            |> Array.groupBy fst
            |> Array.map (fun (_, members) -> members |> Array.map snd |> Array.sort)
            |> Array.filter (fun members -> members.Length > 1)
            |> Array.sortBy (fun members -> members[0])
        let exactEdges = ResizeArray<SimilarityEdge>()
        for members in exactGroups do
            let representative = members[0]
            for duplicate in members[1..] do exactEdges.Add(createEdge representative duplicate)

        let neighbors = Array.init items.Length (fun _ -> ResizeArray<SimilarityEdge>())
        let addNeighbor (list: ResizeArray<SimilarityEdge>) edge =
            if list.Count < maxSimilarityNeighbors then list.Add(edge)
            else
                let mutable worst = 0
                for index in 1 .. list.Count - 1 do
                    if similarityRank list[index] < similarityRank list[worst] then worst <- index
                if similarityRank edge > similarityRank list[worst] then list[worst] <- edge
        let mutable candidatePairs = 0
        for left in 0 .. items.Length - 1 do
            for right in left + 1 .. items.Length - 1 do
                let sameSource =
                    not (String.IsNullOrWhiteSpace(items[left].SourceSha256))
                    && items[left].SourceSha256 = items[right].SourceSha256
                if not sameSource then
                    let edge = createEdge left right
                    if edge.Score >= 0.62 then
                        candidatePairs <- candidatePairs + 1
                        addNeighbor neighbors[left] edge
                        addNeighbor neighbors[right] edge
        let candidatePool =
            neighbors
            |> Seq.collect id
            |> Seq.distinctBy (fun edge -> min edge.Index edge.OtherIndex, max edge.Index edge.OtherIndex)
            |> Seq.sortByDescending similarityRank
        let retained = ResizeArray<SimilarityEdge>()
        let degrees = Array.zeroCreate<int> items.Length
        for edge in candidatePool do
            if retained.Count < maxSimilarityCandidates
               && degrees[edge.Index] < maxSimilarityNeighbors
               && degrees[edge.OtherIndex] < maxSimilarityNeighbors then
                retained.Add(edge)
                degrees[edge.Index] <- degrees[edge.Index] + 1
                degrees[edge.OtherIndex] <- degrees[edge.OtherIndex] + 1
        let candidates = retained.ToArray()
        let edges =
            Seq.append exactEdges candidates
            |> Seq.distinctBy (fun edge -> min edge.Index edge.OtherIndex, max edge.Index edge.OtherIndex)
            |> Seq.sortBy (fun edge -> min edge.Index edge.OtherIndex, max edge.Index edge.OtherIndex)
            |> Seq.toArray
        edges, candidatePairs, candidates.Length

    let private groups (items: FileAnalysis array) (edges: SimilarityEdge array) =
        let parent = Array.init items.Length (fun index -> index)
        let rec find index =
            if parent[index] = index then index
            else
                parent[index] <- find parent[index]
                parent[index]
        let union left right =
            let a, b = find left, find right
            if a <> b then parent[b] <- a
        for edge in edges |> Array.filter _.Clustered do union edge.Index edge.OtherIndex
        parent
        |> Array.mapi (fun index _ -> find index, index)
        |> Array.groupBy fst
        |> Array.map (fun (_, members) ->
            let indexes = members |> Array.map snd |> Array.sort
            let related =
                edges |> Array.filter (fun edge -> edge.Clustered && Array.contains edge.Index indexes && Array.contains edge.OtherIndex indexes)
            let patterns =
                related |> Array.collect _.Patterns |> Array.distinct |> Array.sort
            let membersKey = indexes |> Array.map (fun index -> items[index].SourceSha256) |> String.concat "|"
            { Id = stableId "group" membersKey
              Members = indexes
              Patterns = patterns
              AverageSimilarity = if related.Length = 0 then 1. else related |> Array.averageBy _.Score })
        |> Array.sortBy (fun group -> group.Members[0])

    let private writeGrid (item: FileAnalysis) =
        match item.Features with
        | None -> None
        | Some features ->
            let path = Path.Combine(item.ObjectDirectory, "inverse-hdr-grid.json")
            let cells =
                features.Pixels |> Array.map (fun pixel ->
                    {| x = pixel.X; y = pixel.Y; rgb = {| r = pixel.R; g = pixel.G; b = pixel.B |}
                       signal = {| luminance = pixel.Luminance; saturation = pixel.Saturation; edge = pixel.Edge |}
                       inverseHdr = {| status = "derived"; value = max 0. (min 1. (1. - pixel.Luminance))
                                       meaning = "Inverse normalized encoded luminance for UI exposure layering; not HDR reconstruction." |}
                       confidence = Nullable<float>()
                       quality = Nullable<float>() |})
            NativeJson.write path
                {| schema = "urn:yumlog:inverse-hdr-grid:v1"; source = {| path = item.Asset.Path; sha256 = item.SourceSha256 |}
                   width = features.Width; height = features.Height; columns = features.SampleColumns; rows = features.SampleRows
                   axes = {| x = "source pixels"; y = "source pixels"; z = "layer value" |}
                   layers = [| "signal"; "tonality"; "confidence"; "quality" |]
                   status = "measured-and-derived"; cells = cells
                   limitations = [| "inverseHdr is inverse encoded-luminance, not recovered scene HDR."
                                    "Confidence and quality remain null because sparse pixel evidence is not calibrated semantic confidence."
                                    "The bounded grid can miss sub-sample details." |] |}
            Some path

    let private analyzeFile options ffmpeg (runDirectory: string) root index (asset: StudioLibraries.Asset) =
        let relative = Path.GetRelativePath(root, asset.Path)
        let objectDirectory = Directory.CreateDirectory(Path.Combine(runDirectory, "objects", asset.Id)).FullName
        let sourceHash =
            StudioLibraries.ensureLocal asset.Path
            sha asset.Path
        let origin =
            json {| schema = "urn:yumlog:harvest-origin:v1"; workspace = root; relativePath = relative
                    category = category root relative; sourceSha256 = sourceHash
                    observation = "Explicit local workspace harvest; no desktop capture was performed." |}
        let vision =
            match asset.Kind, options.VisionRequest with
            | "image", Some request ->
                Some(StudioVision.analyze request asset.Path sourceHash objectDirectory)
            | _ -> None
        let run =
            match asset.Kind with
            | "image" -> StudioSemantic.runImageWithVision asset.Path sourceHash objectDirectory origin vision
            | "video" -> StudioSemantic.run ffmpeg "" "" asset.Path "" objectDirectory
            | "document" -> StudioSemantic.runDocument asset.Path sourceHash objectDirectory
            | _ -> invalidOp $"Unsupported harvest asset kind: {asset.Kind}"
        let artifacts =
            run.Artifacts
            |> Array.map (fun (kind, path, _, _) -> { Kind = kind; Path = path })
        let features =
            if asset.Kind = "image" then Some(StudioLibraries.measureImage asset.Path) else None
        let visual =
            if asset.Kind = "image" then
                let cube, schema =
                    StudioBitCube.buildVisualWithVision
                        asset.Path sourceHash objectDirectory (vision |> Option.map _.Summary)
                Some(cube, schema)
            else None
        let artifacts =
            match visual with
            | Some(cube, schemaPath) -> Array.append artifacts [| { Kind = "bitcube"; Path = cube }; { Kind = "schema"; Path = schemaPath } |]
            | None -> artifacts
        let signature =
            if asset.Kind = "image" then signature asset.Path else [||]
        let item =
            { Asset = asset; RelativePath = relative; Category = category root relative; SourceSha256 = sourceHash
              Status = run.Status; Message = run.Message; Text = run.Text; Tags = run.Tags; Features = features
              Signature = signature; VisionSummary = vision |> Option.map _.Summary
              Artifacts = artifacts; ObjectDirectory = objectDirectory
              InitialGrade = grade run.Status asset.Kind artifacts run.OcrCharacters }
        item

    let private buildSemanticModel workspace (items: FileAnalysis array) (groups: Group array) (edges: SimilarityEdge array) =
        let nodes = ResizeArray<JsonElement>()
        let modelEdges = ResizeArray<JsonElement>()
        let groupByFile = Dictionary<string, Group>(StringComparer.Ordinal)
        for group in groups do for index in group.Members do groupByFile[items[index].Asset.Id] <- group
        for group in groups do
            nodes.Add(json
                {| id = group.Id; kind = "similarity-group"; label = "Group " + group.Id[6..13]
                   properties = {| averageSimilarity = group.AverageSimilarity; patterns = group.Patterns
                                   memberIds = group.Members |> Array.map (fun index -> stableId "file" (items[index].Asset.Path + "|" + items[index].SourceSha256)) |} |})
        let categoryNodes =
            [ "screenshot"; "picture" ]
            |> List.map (fun name -> name, stableId "category" name)
        for _, nodeId in categoryNodes do
            nodes.Add(json {| id = nodeId; kind = "source-category"; label = (categoryNodes |> List.find (fun (_, key) -> key = nodeId) |> fst) |})
        for index in 0 .. items.Length - 1 do
            let item = items[index]
            let fileId = stableId "file" (item.Asset.Path + "|" + item.SourceSha256)
            let group = groupByFile[item.Asset.Id]
            nodes.Add(json
                {| id = fileId; kind = "workspace-file"; label = item.Asset.Name
                   properties = {| relativePath = item.RelativePath; sourcePath = item.Asset.Path; sourceSha256 = item.SourceSha256
                                   assetKind = item.Asset.Kind; category = item.Category; bytes = item.Asset.Bytes
                                   modifiedAt = item.Asset.ModifiedAt; status = item.Status; tags = item.Tags
                                   vision = item.VisionSummary
                                   grade = item.InitialGrade; objectDirectory = item.ObjectDirectory |} |})
            let categoryId = categoryNodes |> List.find (fun (name, _) -> name = item.Category) |> snd
            modelEdges.Add(json {| id = stableId "edge" (fileId + "|category|" + categoryId); kind = "classified-as"; source = fileId; target = categoryId |})
            modelEdges.Add(json {| id = stableId "edge" (fileId + "|group|" + group.Id); kind = "belongs-to"; source = fileId; target = group.Id |})
            for tag in item.Tags do
                let tagId = stableId "tag" tag
                nodes.Add(json {| id = tagId; kind = "lexical-tag"; label = tag; properties = {| method = "filename/OCR/provider lexical evidence" |} |})
                modelEdges.Add(json {| id = stableId "edge" (fileId + "|tag|" + tag); kind = "has-tag"; source = fileId; target = tagId |})
            for artifact in item.Artifacts do
                let artifactId = stableId "artifact" artifact.Path
                nodes.Add(json
                    {| id = artifactId; kind = "derived-artifact"; label = Path.GetFileName(artifact.Path)
                       properties = {| artifactKind = artifact.Kind; path = artifact.Path
                                       sha256 = if File.Exists artifact.Path then sha artifact.Path else "" |} |})
                modelEdges.Add(json {| id = stableId "edge" (fileId + "|artifact|" + artifact.Path); kind = "derived-to"; source = fileId; target = artifactId |})
        for edge in edges do
            let left = items[edge.Index]
            let right = items[edge.OtherIndex]
            modelEdges.Add(json
                {| id = stableId "similarity" (edge.LeftId + "|" + edge.RightId + "|" + edge.Score.ToString("R", Globalization.CultureInfo.InvariantCulture))
                   kind = "similar-to"; source = edge.LeftId; target = edge.RightId
                   properties = {| score = edge.Score; exact = edge.Exact; visual = edge.Visual; features = edge.Features
                                   lexical = edge.Lexical; temporal = edge.Temporal; patterns = edge.Patterns; explanation = edge.Explanation;
                                   clustered = edge.Clustered;
                                   left = left.RelativePath; right = right.RelativePath |} |})
        let uniqueNodes = nodes |> Seq.distinctBy (fun node -> node.GetProperty("id").GetString()) |> Seq.toArray
        {| schema = "urn:yumlog:workspace-semantic-model:v1"; version = "1.0"; workspace = workspace
           generatedUtc = DateTimeOffset.UtcNow; semanticIdentity = "deterministic local evidence; no claim of model-calibrated identity"
           nodes = uniqueNodes; edges = modelEdges.ToArray(); groups = groups
           limitations = [| "Similarity is visual/lexical evidence matching, not identity recognition."
                            "Tags are inferred from filename and OCR/provider evidence."
                            "Objects missing provider evidence remain explicit gaps rather than zero-confidence facts." |] |}

    let run options =
        let input = Path.GetFullPath(options.Input)
        if not (Directory.Exists(input)) then invalidArg "input" $"Harvest workspace does not exist: {input}"
        if options.MaxFiles < 1 || options.MaxFiles > 2000 then invalidArg "maxFiles" "max-files must be between 1 and 2000."
        let outputRoot =
            if String.IsNullOrWhiteSpace(options.OutDir) then Path.GetFullPath(input + ".yumlog-harvest")
            else Path.GetFullPath(options.OutDir)
        if StudioProfile.samePath input outputRoot then invalidArg "outDir" "Harvest output must be outside the workspace."
        let inputPrefix = input.TrimEnd('\\', '/') + string Path.DirectorySeparatorChar
        if outputRoot.StartsWith(inputPrefix, StringComparison.OrdinalIgnoreCase) then
            invalidArg "outDir" "Harvest output cannot be nested under the input workspace."
        let runId = "harvest-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..7]
        let runDirectory = Directory.CreateDirectory(Path.Combine(outputRoot, runId)).FullName
        let connection, assets = StudioLibraries.discover [| outputRoot |] ("workspace", "Workspace", input)
        if connection.Truncated then invalidOp (connection.Message + " Reduce the folder scope before harvesting.")
        if assets.Length > options.MaxFiles then invalidOp $"Harvest found {assets.Length} supported files; pass --max-files up to 2000 or use a smaller folder."
        if assets.Length = 0 then invalidOp "No supported images, videos, or local text documents were found."
        let ffmpeg =
            lazy
                (if String.IsNullOrWhiteSpace(options.Ffmpeg) then
                    NativeRecording.resolveFfmpeg (NativeConfig.load NativeConfig.defaultConfigPath).Record
                 else Path.GetFullPath(options.Ffmpeg))
        let analyzed = ResizeArray<FileAnalysis>()
        let failures = ResizeArray<string>()
        for index in 0 .. assets.Length - 1 do
            let asset = assets[index]
            try
                let resolved = if asset.Kind = "video" then ffmpeg.Value else ""
                analyzed.Add(analyzeFile options resolved runDirectory input index asset)
            with error ->
                Diagnostics.Trace.TraceError($"Harvest failed for {asset.Path}: {error}")
                let objectDirectory = Directory.CreateDirectory(Path.Combine(runDirectory, "objects", asset.Id)).FullName
                let detail: FileAnalysis =
                    { Asset = asset; RelativePath = Path.GetRelativePath(input, asset.Path); Category = category input (Path.GetRelativePath(input, asset.Path))
                      SourceSha256 = (if File.Exists asset.Path then sha asset.Path else ""); Status = "failed"; Message = error.Message
                      Text = ""; Tags = [||]; Features = None; Signature = [||]; VisionSummary = None
                      Artifacts = [||]; ObjectDirectory = objectDirectory
                      InitialGrade = { Letter = "D"; Score = 0.; Meaning = "Analysis failed; evidence is incomplete."
                                       Missing = [| "successful-analysis" |]; Refinements = [| "Inspect the error and correct the source/provider before retrying." |] } }
                NativeJson.write (Path.Combine(objectDirectory, "file-error.json"))
                    {| schema = "urn:yumlog:harvest-file-error:v1"; source = asset.Path; status = "failed"
                       error = error.GetType().Name; message = error.Message |}
                failures.Add(asset.Path + ": " + error.Message)
                analyzed.Add(detail)
        let items = analyzed.ToArray()
        let edges, candidatePairs, retainedCandidates = buildSimilarityEdges items
        let grouped = groups items edges
        let groupByIndex = Dictionary<int, Group>()
        for group in grouped do for index in group.Members do groupByIndex[index] <- group
        let tagOut = Path.Combine(runDirectory, "file-tags")
        let annotationOut = Path.Combine(runDirectory, "annotations")
        Directory.CreateDirectory(tagOut) |> ignore
        Directory.CreateDirectory(annotationOut) |> ignore
        let refinedGrades = ResizeArray<Grade>()
        let uiRows = ResizeArray<JsonElement>()
        for index in 0 .. items.Length - 1 do
            let item = items[index]
            let group = groupByIndex[index]
            let groupEdges =
                edges |> Seq.filter (fun edge -> edge.Index = index || edge.OtherIndex = index) |> Seq.toArray
            let refinedTags =
                if group.Members.Length > 1 then
                    group.Members
                    |> Array.collect (fun memberIndex -> items[memberIndex].Tags)
                    |> Array.countBy (fun tag -> tag)
                    |> Array.choose (fun (tag, count) -> if count >= 2 then Some tag else None)
                    |> Array.append item.Tags
                    |> Array.distinct
                else item.Tags
            let strongest = if groupEdges.Length = 0 then 0. else groupEdges |> Array.maxBy _.Score |> fun edge -> edge.Score
            let refinedScore = item.InitialGrade.Score
            let refinedGrade =
                { item.InitialGrade with Letter = gradeLetter refinedScore; Score = refinedScore
                                         Refinements =
                                             if group.Members.Length > 1 && strongest >= 0.80 then
                                                 Array.append item.InitialGrade.Refinements
                                                     [| "Same-workspace similarity refined tags and patterns; grade remains unchanged because grouping is not a calibrated accuracy measurement." |]
                                             else item.InitialGrade.Refinements }
            refinedGrades.Add(refinedGrade)
            let gridPath = writeGrid item
            let tagsPath = Path.Combine(tagOut, item.Asset.Id + ".tags.json")
            let annotationPath = Path.Combine(annotationOut, item.Asset.Id + ".annotation.json")
            let receiptPath = Path.Combine(item.ObjectDirectory, "file-receipt.json")
            let relatedPatterns =
                groupEdges |> Array.collect _.Patterns |> Array.distinct |> Array.sort
            NativeJson.write tagsPath
                {| schema = "urn:yumlog:harvest-file-tags:v1"; source = item.Asset.Path; sourceSha256 = item.SourceSha256
                   directTags = item.Tags; refinedTags = refinedTags; refinementMethod = "High-similarity group tags recurring in at least two members; direct source tags are preserved."
                   category = item.Category |}
            NativeJson.write annotationPath
                {| schema = "urn:yumlog:harvest-annotation:v1"; source = item.Asset.Path; sourceSha256 = item.SourceSha256
                   observation = item.Message; directTags = item.Tags; refinedTags = refinedTags; patterns = relatedPatterns
                   vision = item.VisionSummary
                   similarityGroup = group.Id; grading = {| initial = item.InitialGrade; refined = refinedGrade |}
                   evidence = item.Artifacts
                   limitations = [| "No semantic identity is assigned from pixels alone."; "Refined tags are evidence grouping suggestions, not ground truth." |] |}
            NativeJson.write receiptPath
                {| schema = "urn:yumlog:harvest-file-receipt:v1"; source = {| id = item.Asset.Id; path = item.Asset.Path;
                   relativePath = item.RelativePath; category = item.Category; kind = item.Asset.Kind; bytes = item.Asset.Bytes;
                   modifiedAt = item.Asset.ModifiedAt; sha256 = item.SourceSha256 |}
                   analysis = {| status = item.Status; message = item.Message; directTags = item.Tags; refinedTags = refinedTags
                                 ocrCharacters = item.Text.Length; textPreview = item.Text.Substring(0, min 600 item.Text.Length)
                                 artifacts = item.Artifacts; vision = item.VisionSummary; inverseHdrGrid = gridPath |}
                   similarity = {| group = group.Id; patterns = relatedPatterns; strongest = strongest |}
                   grading = {| initial = item.InitialGrade; refined = refinedGrade |} |}
            uiRows.Add(json
                {| id = item.Asset.Id; title = item.Asset.Name; relativePath = item.RelativePath; source = item.Asset.Path
                   category = item.Category; kind = item.Asset.Kind; status = item.Status
                   tags = refinedTags; grade = refinedGrade; group = group.Id
                   vision = item.VisionSummary
                   inverseHdrGrid = gridPath; receipt = receiptPath
                   width = item.Features |> Option.map _.Width |> Option.defaultValue 0
                   height = item.Features |> Option.map _.Height |> Option.defaultValue 0 |})
        let uiGridPath = Path.Combine(runDirectory, "ui-inverse-hdr-grid.json")
        NativeJson.write uiGridPath
            {| schema = "urn:yumlog:harvest-ui-grid:v1"; columns = 4; itemCount = items.Length; items = uiRows.ToArray()
               layers = [| "source-class"; "tags"; "inverse-luminance"; "similarity-group"; "grade"; "refinement" |]
               limitations = [| "The UI grid references local originals and generated receipts."; "Inverse-luminance is a rendering layer, not recovered HDR." |] |}
        let similarityPath = Path.Combine(runDirectory, "similarity.json")
        NativeJson.write similarityPath
            {| schema = "urn:yumlog:workspace-similarity:v1"; candidateThreshold = 0.62; clusterThreshold = 0.75
               edges = edges; groups = grouped
               candidatePairs = candidatePairs; retainedCandidates = retainedCandidates
               limits = {| neighborsPerFile = maxSimilarityNeighbors
                           maxNonExactCandidates = maxSimilarityCandidates
                           exactDuplicateRepresentation = "one star link per additional matching source SHA-256" |}
               method = "Exact hash plus bounded dHash-like pixel-grid, measured image features, palette overlap, lexical Jaccard and temporal proximity." |}
        let patternsPath = Path.Combine(runDirectory, "similarity-patterns.json")
        let patternRows =
            edges
            |> Seq.collect _.Patterns
            |> Seq.countBy (fun pattern -> pattern)
            |> Seq.sortBy (fun (pattern, count) -> -count, pattern)
            |> Seq.map (fun (pattern, count) ->
                {| pattern = pattern; count = count
                   recognition =
                       match pattern with
                       | "exact-duplicate" -> "Same 64-character source SHA-256."
                       | "near-duplicate" -> "Visual signature >= 0.96 and measured feature similarity >= 0.85."
                       | "same-visual-layout" -> "Bounded spatial luminance signature >= 0.88."
                       | "shared-color-profile" -> "Palette Jaccard >= 0.55 and measured feature similarity >= 0.70."
                       | "shared-lexical-evidence" -> "Filename/OCR/provider tag Jaccard >= 0.45."
                       | "screenshot-sequence" -> "Screenshot class, within 30 minutes, and similar visual or lexical evidence."
                       | "similar-visual-content" -> "Visual signature between 0.70 and 0.88."
                       | _ -> "Deterministic local evidence pattern." |})
            |> Seq.toArray
        NativeJson.write patternsPath
            {| schema = "urn:yumlog:similarity-patterns:v1"; patterns = patternRows
               caution = "These patterns prioritize repeatable recognition for review; none establishes semantic identity." |}
        let modelPath = Path.Combine(runDirectory, "workspace.semantic-model.json")
        NativeJson.write modelPath (buildSemanticModel input items grouped edges)
        let completed = items |> Array.filter (fun item -> item.Status = "completed") |> Array.length
        let partial = items |> Array.filter (fun item -> item.Status = "partial") |> Array.length
        let failed = items |> Array.filter (fun item -> item.Status = "failed") |> Array.length
        let grades = refinedGrades.ToArray()
        let average = if grades.Length = 0 then 0. else grades |> Array.averageBy _.Score
        let screenshotCount = items |> Array.filter (fun item -> item.Category = "screenshot") |> Array.length
        let pictureCount = items |> Array.filter (fun item -> item.Category = "picture") |> Array.length
        let observations =
            [| $"Observed {items.Length} local files: {screenshotCount} screenshots and {pictureCount} pictures."
               $"Completed {completed}, partial {partial}, failed {failed} file analyses."
               $"Retained {edges.Length} bounded similarity edges from {candidatePairs} non-exact candidates across {grouped.Length} groups."
               $"The corpus average evidence-completeness grade is {gradeLetter average} ({average:F1}/100)." |]
        let refinements =
            grades
            |> Array.collect _.Refinements
            |> Array.distinct
            |> Array.truncate 12
        let manifestPath = Path.Combine(runDirectory, "harvest-manifest.json")
        NativeJson.write manifestPath
            {| schema = "urn:yumlog:harvest-manifest:v1"; version = "1.0"; workspace = input; runId = runId
               generatedUtc = DateTimeOffset.UtcNow; discovery = connection
               files = items.Length; completed = completed; partial = partial; failed = failed
               semanticModel = modelPath; uiGrid = uiGridPath; similarity = similarityPath; patterns = patternsPath
               grading = {| method = "A 90-100, B 75-89.9, C 60-74.9, D below 60"; average = average; grade = gradeLetter average |}
               observations = observations; refinements = refinements; failures = failures.ToArray()
               limitations = [| "Native OCR and deterministic visual/lexical evidence only; no calibrated VLM identity claim."
                                $"The non-exact similarity graph retains at most {maxSimilarityNeighbors} strongest neighbors per file and {maxSimilarityCandidates} candidates overall."
                                "Source content remains local; the bundle is written to the configured local output root."
                                "Video analysis can be partial when no source-verified transcript is available." |] |}
        let bundlePath = Path.Combine(runDirectory, "workspace-harvest.paperboy.zip")
        let bundler = PaperboyBundleService()
        let inputs = [| input; runDirectory |]
        let created =
            bundler.CreateBundleAsync(inputs, bundlePath, CompressionLevel.Fastest, true, true, null).GetAwaiter().GetResult()
        let verification = bundler.VerifyBundleAsync(bundlePath).GetAwaiter().GetResult()
        if not verification.Verified then invalidOp ("Harvest bundle verification failed: " + String.Join("; ", verification.Errors))
        let bundleHash = sha bundlePath
        let result =
            { Schema = "urn:yumlog:harvest-result:v1"; Workspace = input; OutputDirectory = runDirectory
              ManifestPath = manifestPath; SemanticModelPath = modelPath; UiGridPath = uiGridPath
              SimilarityPath = similarityPath; PatternsPath = patternsPath
              BundlePath = created.BundlePath; BundleSha256 = bundleHash
              Files = items.Length; Completed = completed; Partial = partial; Failed = failed
              SimilarityGroups = grouped.Length; AverageGrade = average; Grade = gradeLetter average
              Observations = observations; Refinements = refinements }
        NativeJson.write (Path.Combine(runDirectory, "harvest-result.json")) result
        result
