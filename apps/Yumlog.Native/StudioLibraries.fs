namespace Yumlog.Native

open System
open System.IO
open System.Drawing
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open System.Collections.Generic
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles

/// Explicit, bounded local discovery. Snapshot consumers only read the cached records.
module StudioLibraries =
    let pipelineVersion = "native-library-1"
    // At most 1 MiB of UTF-16 text per persisted source, independent of JSON escaping.
    let maxCachedTextCharacters = 524288
    let boundedText (text: string) =
        let text = orEmptyIfNull text
        let length = min maxCachedTextCharacters text.Length
        let length = if length < text.Length && length > 0 && Char.IsHighSurrogate(text[length - 1]) then length - 1 else length
        text.Substring(0, length)

    type SearchDocument =
        { Id: string; ModifiedAt: DateTimeOffset; Length: int; Terms: Dictionary<string, int> }

    let private tokens (text: string) =
        Regex.Matches((orEmptyIfNull text).ToLowerInvariant(), @"[\p{L}\p{N}]+")
        |> Seq.map _.Value

    let indexDocument id modifiedAt name (tags: string array) text =
        let terms = Dictionary<string, int>(StringComparer.Ordinal)
        let mutable length = 0
        for field in [| name; String.concat " " tags; text |] do
            for term in tokens field do
                terms[term] <- (match terms.TryGetValue term with true, n -> n + 1 | _ -> 1)
                length <- length + 1
        { Id = id; ModifiedAt = modifiedAt; Length = length; Terms = terms }

    /// Standard BM25, k1=1.2/b=0.75; filename, tags and OCR are concatenated without boosts.
    let search (query: string) (documents: SearchDocument array) =
        if String.IsNullOrWhiteSpace query || query.Length > 256 then
            invalidArg "query" "Enter a search query between 1 and 256 characters."
        let terms = tokens query |> Seq.distinct |> Seq.toArray
        if terms.Length = 0 then invalidArg "query" "Search requires at least one letter or number."
        let average = if documents.Length = 0 then 1. else max 1. (documents |> Array.averageBy (fun d -> float d.Length))
        let weights =
            terms |> Array.map (fun term ->
                let count = documents |> Array.sumBy (fun d -> if d.Terms.ContainsKey term then 1 else 0)
                term, log (1. + (float (documents.Length - count) + 0.5) / (float count + 0.5)))
        documents
        |> Array.choose (fun document ->
            let matched = weights |> Array.filter (fun (term, _) -> document.Terms.ContainsKey term)
            if matched.Length = 0 then None
            else
                let score = matched |> Array.sumBy (fun (term, weight) ->
                    let frequency = float document.Terms[term]
                    weight * frequency * 2.2 / (frequency + 1.2 * (0.25 + 0.75 * float document.Length / average)))
                Some (document.ModifiedAt, {| id = document.Id; score = score; method = "BM25 lexical relevance"; matchedTerms = matched |> Array.map fst |}))
        |> Array.sortBy (fun (modified, result) -> -result.score, -modified.UtcTicks, result.id)
        |> Array.map snd
    let imageExtensions = set [ ".png"; ".jpg"; ".jpeg"; ".bmp"; ".gif"; ".webp"; ".tif"; ".tiff" ]
    let textExtensions = set [ ".txt"; ".md"; ".json"; ".csv"; ".srt"; ".vtt"; ".log" ]
    let documentExtensions = Set.union textExtensions (set [ ".pdf"; ".doc"; ".docx"; ".ppt"; ".pptx"; ".xls"; ".xlsx"; ".odt" ])
    let key (path: string) = Path.GetFullPath(path).ToUpperInvariant() |> Encoding.UTF8.GetBytes |> SHA256.HashData |> Convert.ToHexStringLower

    type Asset =
        { Id: string; LibraryId: string; Kind: string; Name: string; Path: string
          Exists: bool; Bytes: int64; ModifiedAt: DateTimeOffset; Analyzed: bool
          Status: string; Message: string }

    type Connection =
        { Id: string; Name: string; Path: string; Status: string; Message: string
          Total: int; Truncated: bool }

    type Pixel =
        { X: int; Y: int; R: int; G: int; B: int; Luminance: float; Saturation: float; Edge: float }

    type ImageFeatures =
        { Width: int; Height: int; SampleColumns: int; SampleRows: int
          MeanLuminance: float; MeanSaturation: float; MeanEdge: float; EdgeDensity: float
          Palette: {| hex: string; fraction: float |} array; Pixels: Pixel array }

    let kind path =
        let ext = DesktopMedia.extension path
        if imageExtensions.Contains ext then "image"
        elif DesktopMedia.videoExtensions.Contains ext then "video"
        elif documentExtensions.Contains ext then "document"
        else ""

    let private unavailableAttributes (attributes: FileAttributes) =
        // RecallOnOpen / RecallOnDataAccess are not present in every .NET enum.
        (int attributes &&& (int FileAttributes.Offline ||| 0x40000 ||| 0x400000)) <> 0

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private AttributeTagInfo =
        val mutable Attributes: uint32
        val mutable ReparseTag: uint32

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)>]
    extern SafeFileHandle private CreateFileW(string path, uint32 access, uint32 share, nativeint security,
                                              uint32 disposition, uint32 flags, nativeint template)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, AttributeTagInfo& info, uint32 size)

    let private residentCloudFile path attributes =
        if unavailableAttributes attributes then false
        else
            // Read only the reparse-point metadata, never its target or file contents.
            // Hydrated OneDrive files have CLOUD/CLOUD_n tags too; rejecting every reparse
            // point would make already-local profile libraries unusable.
            use handle = CreateFileW(path, 0x80u, 7u, nativeint 0, 3u, 0x02200000u, nativeint 0)
            if handle.IsInvalid then raise (ComponentModel.Win32Exception(Marshal.GetLastWin32Error()))
            let mutable info = Unchecked.defaultof<AttributeTagInfo>
            if not (GetFileInformationByHandleEx(handle, 9, &info, 8u)) then
                raise (ComponentModel.Win32Exception(Marshal.GetLastWin32Error()))
            (info.ReparseTag &&& 0xFFFF0FFFu) = 0x9000001Au

    let private unsafeReparse path (attributes: FileAttributes) =
        attributes.HasFlag(FileAttributes.ReparsePoint) && not (residentCloudFile path attributes)

    let ensurePath (path: string) =
        let full = Path.GetFullPath(path)
        let mutable current = full
        while not (String.IsNullOrEmpty current) do
            let attributes = File.GetAttributes(current)
            if unsafeReparse current attributes then
                invalidOp $"Linked or unavailable cloud paths are not read automatically: {current}"
            if unavailableAttributes attributes then
                invalidOp $"File is unavailable locally; hydrate it manually before analysis: {current}"
            current <- Path.GetDirectoryName(current) |> orEmptyIfNull

    let ensureLocal path =
        ensurePath path
        if not (File.Exists path) then invalidOp "The source file is missing."

    let describe libraryId path =
        let file = FileInfo(Path.GetFullPath path)
        let supported = kind path
        let mutable status, message = "ready", ""
        try ensureLocal file.FullName
        with
        | :? IOException as error -> status <- "unavailable"; message <- error.Message
        | :? UnauthorizedAccessException as error -> status <- "unavailable"; message <- error.Message
        | :? InvalidOperationException as error -> status <- "unavailable"; message <- error.Message
        | :? ComponentModel.Win32Exception as error -> status <- "unavailable"; message <- error.Message
        if status = "ready" && supported = "document" && not (textExtensions.Contains(DesktopMedia.extension path)) then
            status <- "not-supported"
            message <- "Only local text, Markdown, JSON, CSV, SRT, VTT and log documents are supported. Office/PDF files are not parsed."
        { Id = "asset-" + key file.FullName; LibraryId = libraryId; Kind = supported; Name = file.Name; Path = file.FullName
          Exists = file.Exists; Bytes = if file.Exists then file.Length else 0L
          ModifiedAt = if file.Exists then DateTimeOffset(file.LastWriteTimeUtc) else DateTimeOffset.MinValue
          Analyzed = false; Status = status; Message = message }

    let discover (excludedRoots: string array) (id: string, name: string, root: string) =
        let assets = ResizeArray<Asset>()
        let errors = ResizeArray<string>()
        let mutable inspected, truncated = 0, false
        let rec scan (folder: string) depth =
            try
                let attributes = File.GetAttributes(folder)
                if unsafeReparse folder attributes || unavailableAttributes attributes then
                    errors.Add($"Skipped linked or unavailable folder: {folder}")
                elif depth > 6 then truncated <- true
                else
                    let options = EnumerationOptions(RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = enum<FileAttributes> 0)
                    use entries = Directory.EnumerateFileSystemEntries(folder, "*", options).GetEnumerator()
                    while inspected < 10000 && entries.MoveNext() do
                        inspected <- inspected + 1
                        let path = entries.Current
                        let attributes = File.GetAttributes(path)
                        if attributes.HasFlag(FileAttributes.Directory) then
                            // Generated semantic results must not recursively become new library inputs.
                            if not (String.Equals(Path.GetFileName(path), "semantic-libraries", StringComparison.OrdinalIgnoreCase))
                               && not (excludedRoots |> Array.exists (fun other -> StudioProfile.samePath other path)) then scan path (depth + 1)
                        elif kind path <> "" then assets.Add(describe id path)
                    if inspected >= 10000 then truncated <- true
            with
            | :? IOException as error -> errors.Add(error.Message)
            | :? UnauthorizedAccessException as error -> errors.Add(error.Message)
            | :? ComponentModel.Win32Exception as error -> errors.Add(error.Message)
        try
            ensurePath root
            scan root 0
        with
        | :? IOException as error -> errors.Add(error.Message)
        | :? UnauthorizedAccessException as error -> errors.Add(error.Message)
        | :? InvalidOperationException as error -> errors.Add(error.Message)
        | :? ComponentModel.Win32Exception as error -> errors.Add(error.Message)
        let rows = assets |> Seq.sortBy _.Path |> Seq.toArray
        let status = if errors.Count > 0 then "unavailable-or-partial" elif truncated then "partial" elif rows.Length = 0 then "empty" else "ready"
        let message =
            $"{rows.Length} discovered assets."
            + (if truncated then " Discovery limited to 10,000 entries / six directory levels; this is NOT the whole library. Choose a smaller root." else "")
            + (if errors.Count > 0 then " " + String.Join(" | ", errors |> Seq.truncate 10) else "")
        { Id = id; Name = name; Path = root; Status = status; Message = message; Total = rows.Length; Truncated = truncated || errors.Count > 0 }, rows

    let measureImage path =
        ensureLocal path
        use input = File.OpenRead(path)
        use image = new Bitmap(input)
        if int64 image.Width * int64 image.Height > 100_000_000L then invalidOp "Image exceeds the 100-megapixel analysis limit."
        let columns, rows = min 64 image.Width, min 64 image.Height
        let luminance (c: Color) = (0.2126 * float c.R + 0.7152 * float c.G + 0.0722 * float c.B) / 255.
        let pixels =
            [| for gy in 0 .. rows - 1 do
                   for gx in 0 .. columns - 1 do
                       let x, y = gx * image.Width / columns, gy * image.Height / rows
                       let c = image.GetPixel(x, y)
                       let lum = luminance c
                       let edge = (abs (lum - luminance (image.GetPixel(min (image.Width - 1) (x + 1), y)))
                                   + abs (lum - luminance (image.GetPixel(x, min (image.Height - 1) (y + 1))))) / 2.
                       let hi, lo = max c.R (max c.G c.B) |> float, min c.R (min c.G c.B) |> float
                       yield { X = x; Y = y; R = int c.R; G = int c.G; B = int c.B
                               Luminance = lum; Saturation = (if hi = 0. then 0. else (hi - lo) / hi); Edge = edge } |]
        let palette =
            pixels |> Array.countBy (fun p -> p.R / 32, p.G / 32, p.B / 32)
            |> Array.sortBy (fun (rgb, count) -> -count, rgb) |> Array.truncate 8
            |> Array.map (fun ((r,g,b), count) -> {| hex = sprintf "#%02X%02X%02X" (r*32+16) (g*32+16) (b*32+16); fraction = float count / float pixels.Length |})
        { Width = image.Width; Height = image.Height; SampleColumns = columns; SampleRows = rows
          MeanLuminance = pixels |> Array.averageBy _.Luminance; MeanSaturation = pixels |> Array.averageBy _.Saturation
          MeanEdge = pixels |> Array.averageBy _.Edge; EdgeDensity = float (pixels |> Array.filter (fun p -> p.Edge > 0.1) |> Array.length) / float pixels.Length
          Palette = palette; Pixels = pixels }
