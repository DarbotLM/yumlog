namespace Paperboy.Desktop.Services

open System
open System.Collections.Generic
open System.Diagnostics.CodeAnalysis
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text.Json
open System.Threading
open System.Threading.Tasks

[<CLIMutable>]
type BundleProgress =
    { CompletedFiles: int
      TotalFiles: int
      CurrentFile: string }

[<CLIMutable>]
type BundleResult =
    { BundlePath: string
      TotalFiles: int
      SourceBytes: int64
      BundleBytes: int64
      CompressionRatio: float
      TossedTo: string | null }

[<CLIMutable>]
type ExtractResult =
    { Destination: string
      TotalFiles: int }

[<CLIMutable>]
type BundleVerification =
    { Verified: bool
      TotalFiles: int
      VerifiedBytes: int64
      Errors: string array }

[<AllowNullLiteral>]
type PaperboyManifest() =
    member val Schema = "https://darbotlabs.github.io/yumlog/paperboy-bundle/v1" with get, set
    member val Id = "" with get, set
    member val CreatedAtUtc = DateTimeOffset() with get, set
    member val CompressionLevel = "" with get, set
    member val TotalFiles = 0 with get, set
    member val TotalBytes = 0L with get, set
    member val Entries: ResizeArray<PaperboyManifestEntry> | null =
        ResizeArray<PaperboyManifestEntry>() with get, set

and [<AllowNullLiteral>] PaperboyManifestEntry() =
    member val BundlePath = "" with get, set
    member val SourcePath = "" with get, set
    member val Length = 0L with get, set
    member val LastWriteTimeUtc = DateTime() with get, set
    member val Sha256 = "" with get, set
    member val Tags: Dictionary<string, JsonElement> | null = null with get, set

[<Sealed>]
type PaperboyBundleService() =
    static let jsonOptions =
        JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true)

    member this.CreateBundleAsync(
        sourcePaths: seq<string>,
        outputPath: string,
        compressionLevel: CompressionLevel,
        includeHidden: bool,
        overwrite: bool,
        tossDestination: string | null,
        ?progress: IProgress<BundleProgress>,
        ?cancellationToken: CancellationToken
    ) : Task<BundleResult> =
        task {
            if String.IsNullOrWhiteSpace(outputPath) then
                raise (ArgumentException("Value cannot be null or whitespace.", "outputPath"))

            let cancellationToken = defaultArg cancellationToken CancellationToken.None

            let sources =
                sourcePaths
                |> Seq.map Path.GetFullPath
                |> Seq.distinctBy (fun path -> path.ToUpperInvariant())
                |> Seq.toArray

            if sources.Length = 0 then
                raise (InvalidOperationException("No source paths were provided."))

            let outputFullPath = Path.GetFullPath(outputPath)

            if File.Exists(outputFullPath) && not overwrite then
                raise (IOException($"Output already exists: {outputFullPath}"))

            match Path.GetDirectoryName(outputFullPath) with
            | null -> raise (IOException($"Output path has no directory: {outputFullPath}"))
            | directory -> Directory.CreateDirectory(directory) |> ignore

            let files: FileInfo array =
                PaperboyBundleService.EnumerateFiles(sources, includeHidden)
                |> Seq.filter (fun file -> not (String.Equals(file.FullName, outputFullPath, StringComparison.OrdinalIgnoreCase)))
                |> Seq.toArray

            if files.Length = 0 then
                raise (InvalidOperationException("No files were found to bundle."))

            let entries = ResizeArray<PaperboyManifestEntry>(files.Length)
            let usedNames = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            let mutable sourceBytes = 0L

            if File.Exists(outputFullPath) then
                File.Delete(outputFullPath)

            use outputStream =
                new FileStream(outputFullPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 128, true)

            use archive = new ZipArchive(outputStream, ZipArchiveMode.Create, false)

            for i = 0 to files.Length - 1 do
                cancellationToken.ThrowIfCancellationRequested()

                let file = files[i]
                let entryName = PaperboyBundleService.MakeEntryName(file, sources, usedNames)

                match progress with
                | Some reporter ->
                    reporter.Report(
                        { CompletedFiles = i + 1
                          TotalFiles = files.Length
                          CurrentFile = file.Name }
                    )
                | _ -> ()

                let entry = archive.CreateEntry(entryName, compressionLevel)
                entry.LastWriteTime <- DateTimeOffset(file.LastWriteTimeUtc)

                let! hash = PaperboyBundleService.CopyWithHashAsync(file.FullName, entry, cancellationToken)
                sourceBytes <- sourceBytes + file.Length

                let manifestEntry = PaperboyManifestEntry()
                manifestEntry.BundlePath <- entryName
                manifestEntry.SourcePath <- file.FullName
                manifestEntry.Length <- file.Length
                manifestEntry.LastWriteTimeUtc <- file.LastWriteTimeUtc
                manifestEntry.Sha256 <- hash
                entries.Add(manifestEntry)

            let manifest = PaperboyManifest()
            manifest.Id <- "pb-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")
            manifest.CreatedAtUtc <- DateTimeOffset.UtcNow
            manifest.CompressionLevel <- compressionLevel.ToString()
            manifest.TotalFiles <- entries.Count
            manifest.TotalBytes <- sourceBytes
            manifest.Entries <- entries

            let manifestZipEntry = archive.CreateEntry("paperboy-manifest.json", CompressionLevel.Optimal)
            use manifestStream = manifestZipEntry.Open()
            do! JsonSerializer.SerializeAsync(manifestStream, manifest, jsonOptions, cancellationToken)

            manifestStream.Dispose()
            archive.Dispose()
            outputStream.Dispose()

            let bundleBytes = FileInfo(outputFullPath).Length
            let mutable tossedTo: string | null = null

            match tossDestination with
            | null -> ()
            | destination when String.IsNullOrWhiteSpace(destination) -> ()
            | destination ->
                let! tossed = this.TossBundleAsync(outputFullPath, destination, overwrite, cancellationToken)
                tossedTo <- tossed

            return
                { BundlePath = outputFullPath
                  TotalFiles = entries.Count
                  SourceBytes = sourceBytes
                  BundleBytes = bundleBytes
                  CompressionRatio = if sourceBytes = 0L then 0.0 else float bundleBytes / float sourceBytes
                  TossedTo = tossedTo }
        }

    member _.ReadManifestAsync(bundlePath: string, ?cancellationToken: CancellationToken) =
        task {
            let cancellationToken = defaultArg cancellationToken CancellationToken.None
            use stream = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, true)
            use archive = new ZipArchive(stream, ZipArchiveMode.Read)
            match archive.GetEntry("paperboy-manifest.json") with
            | null ->
                return raise (InvalidDataException("Bundle does not contain paperboy-manifest.json."))
            | entry ->
                use manifestStream = entry.Open()
                let! manifest =
                    JsonSerializer.DeserializeAsync<PaperboyManifest>(manifestStream, jsonOptions, cancellationToken)
                        .AsTask()

                match manifest with
                | null ->
                    return raise (InvalidDataException("Bundle manifest could not be parsed."))
                | value -> return value
        }

    member this.ExtractBundleAsync(bundlePath: string, destination: string, overwrite: bool, ?cancellationToken: CancellationToken) =
        task {
            if String.IsNullOrWhiteSpace(destination) then
                raise (ArgumentException("Value cannot be null or whitespace.", "destination"))

            let cancellationToken = defaultArg cancellationToken CancellationToken.None
            let! verification = this.VerifyBundleAsync(bundlePath, cancellationToken)

            if not verification.Verified then
                raise (InvalidDataException("Bundle integrity verification failed: " + String.Join("; ", verification.Errors)))

            Directory.CreateDirectory(destination) |> ignore

            if not overwrite && (Directory.EnumerateFileSystemEntries(destination) |> Seq.isEmpty |> not) then
                raise (IOException($"Destination is not empty: {destination}"))

            ZipFile.ExtractToDirectory(bundlePath, destination, overwrite)

            return
                { Destination = Path.GetFullPath(destination)
                  TotalFiles = verification.TotalFiles }
        }

    member _.VerifyBundleAsync(
        bundlePath: string,
        ?cancellationToken: CancellationToken
    ) : Task<BundleVerification> =
        task {
            let cancellationToken = defaultArg cancellationToken CancellationToken.None
            use stream = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true)
            use archive = new ZipArchive(stream, ZipArchiveMode.Read)

            let errors = ResizeArray<string>()
            let entries = Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase)

            for entry in archive.Entries do
                if not (entries.TryAdd(entry.FullName, entry)) then
                    errors.Add("Duplicate archive entry: " + entry.FullName)

                if entry.FullName.Contains('\\')
                   || entry.FullName.StartsWith("/", StringComparison.Ordinal)
                   || entry.FullName.Contains(':')
                   || (entry.FullName.Split('/')
                       |> Array.exists (fun segment -> segment = "." || segment = "..")) then
                    errors.Add("Invalid archive entry path: " + entry.FullName)

            let manifestEntry =
                match entries.TryGetValue("paperboy-manifest.json") with
                | false, _ ->
                    raise (InvalidDataException("Bundle does not contain paperboy-manifest.json."))
                | true, value -> value

            if manifestEntry.Length > 16L * 1024L * 1024L then
                raise (InvalidDataException("Bundle manifest exceeds the 16 MiB limit."))

            use manifestStream = manifestEntry.Open()
            let! deserialized =
                JsonSerializer.DeserializeAsync<PaperboyManifest>(manifestStream, jsonOptions, cancellationToken)
                    .AsTask()

            let manifest =
                match deserialized with
                | null -> raise (InvalidDataException("Bundle manifest could not be parsed."))
                | value -> value

            let manifestEntries =
                match manifest.Entries with
                | null ->
                    raise (InvalidDataException("Bundle manifest must contain at most 100,000 entries."))
                | value when value.Count > 100000 ->
                    raise (InvalidDataException("Bundle manifest must contain at most 100,000 entries."))
                | value -> value

            let expected = HashSet<string>(StringComparer.OrdinalIgnoreCase)
            let mutable verifiedBytes = 0L
            let mutable verifiedFiles = 0

            for item in manifestEntries do
                cancellationToken.ThrowIfCancellationRequested()

                if isNull item || String.IsNullOrWhiteSpace(item.BundlePath) then
                    errors.Add("Manifest contains an unnamed entry.")
                else
                    if not (expected.Add(item.BundlePath)) then
                        errors.Add("Duplicate manifest entry: " + item.BundlePath)

                    if not (item.BundlePath.StartsWith("payload/", StringComparison.Ordinal)) then
                        errors.Add("Missing or invalid payload entry: " + item.BundlePath)
                    else
                        match entries.TryGetValue(item.BundlePath) with
                        | false, _ ->
                            errors.Add("Missing or invalid payload entry: " + item.BundlePath)
                        | true, entry ->
                            use input = entry.Open()
                            let! actualBytes = SHA256.HashDataAsync(input, cancellationToken)
                            let actual = Convert.ToHexString(actualBytes)

                            if not (actual.Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                               || entry.Length <> item.Length then
                                errors.Add("SHA-256 or length mismatch: " + item.BundlePath)
                            else
                                verifiedFiles <- verifiedFiles + 1
                                verifiedBytes <- Checked.(+) verifiedBytes entry.Length

            for entry in archive.Entries do
                if entry.FullName <> "paperboy-manifest.json"
                   && not (expected.Contains(entry.FullName)) then
                    errors.Add("Unlisted archive entry: " + entry.FullName)

            if manifest.TotalFiles <> manifestEntries.Count
               || manifest.TotalBytes <> verifiedBytes then
                errors.Add("Manifest totals do not match verified payloads.")

            return
                { Verified = errors.Count = 0
                  TotalFiles = verifiedFiles
                  VerifiedBytes = verifiedBytes
                  Errors = errors.ToArray() }
        }

    member _.TossBundleAsync(bundlePath: string, destination: string, overwrite: bool, ?cancellationToken: CancellationToken) =
        task {
            if String.IsNullOrWhiteSpace(destination) then
                raise (ArgumentException("Value cannot be null or whitespace.", "destination"))

            let cancellationToken = defaultArg cancellationToken CancellationToken.None
            let source = FileInfo(bundlePath)

            if not source.Exists then
                raise (FileNotFoundException("Bundle not found.", bundlePath))

            let destinationPath = PaperboyBundleService.ResolveTossDestination(source, destination)

            if File.Exists(destinationPath) && not overwrite then
                raise (IOException($"Destination already exists: {destinationPath}"))

            match Path.GetDirectoryName(destinationPath) with
            | null -> raise (IOException($"Destination path has no directory: {destinationPath}"))
            | directory -> Directory.CreateDirectory(directory) |> ignore

            use sourceStream = new FileStream(source.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, true)
            use destinationStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, true)
            do! sourceStream.CopyToAsync(destinationStream, cancellationToken)

            return destinationPath
        }

    static member private EnumerateFiles(
        sourcePaths: seq<string>,
        includeHidden: bool
    ) : seq<FileInfo> =
        seq {
            let options = EnumerationOptions()
            options.RecurseSubdirectories <- true
            options.IgnoreInaccessible <- true
            options.AttributesToSkip <- if includeHidden then enum<FileAttributes> 0 else FileAttributes.Hidden ||| FileAttributes.System

            for sourcePath in sourcePaths do
                if File.Exists(sourcePath) then
                    let file = FileInfo(sourcePath)

                    if includeHidden
                       || (not (file.Attributes.HasFlag(FileAttributes.Hidden))
                           && not (file.Attributes.HasFlag(FileAttributes.System))) then
                        yield file
                elif Directory.Exists(sourcePath) then
                    for file in Directory.EnumerateFiles(sourcePath, "*", options) do
                        yield FileInfo(file)
                else
                    raise (FileNotFoundException("Source path not found.", sourcePath))
        }

    static member private MakeEntryName(file: FileInfo, roots: IReadOnlyCollection<string>, usedNames: Dictionary<string, int>) =
        let root =
            roots
            |> Seq.filter (fun candidate ->
                Directory.Exists(candidate)
                && file.FullName.StartsWith(Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar) + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            |> Seq.sortByDescending (fun candidate -> candidate.Length)
            |> Seq.tryHead

        let mutable entryName = ""

        match root with
        | Some rootValue ->
            let rootInfo = DirectoryInfo(rootValue)
            let relative = Path.GetRelativePath(rootInfo.FullName, file.FullName)
            entryName <- Path.Combine(rootInfo.Name, relative)
        | None ->
            entryName <- file.Name

        entryName <- "payload/" + entryName.Replace(Path.DirectorySeparatorChar, '/')

        let mutable count = 0

        if not (usedNames.TryGetValue(entryName, &count)) then
            usedNames[entryName] <- 1
            entryName
        else
            usedNames[entryName] <- count + 1
            let directory =
                match Path.GetDirectoryName(entryName) with
                | null -> ""
                | value -> value.Replace(Path.DirectorySeparatorChar, '/')

            let name = Path.GetFileNameWithoutExtension(entryName)
            let extension = Path.GetExtension(entryName)

            if String.IsNullOrWhiteSpace(directory) then
                $"{name}-{count + 1}{extension}"
            else
                $"{directory}/{name}-{count + 1}{extension}"

    static member private CopyWithHashAsync(filePath: string, entry: ZipArchiveEntry, cancellationToken: CancellationToken) =
        task {
            use sha256 = SHA256.Create()
            use sourceStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, true)
            use entryStream = entry.Open()
            let buffer = Array.zeroCreate<byte> (1024 * 128)
            let mutable read = 0

            let mutable keepReading = true

            while keepReading do
                let! count = sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                read <- count

                if read > 0 then
                    do! entryStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    sha256.TransformBlock(buffer, 0, read, null, 0) |> ignore
                else
                    keepReading <- false

            sha256.TransformFinalBlock(Array.empty<byte>, 0, 0) |> ignore

            match sha256.Hash with
            | null -> return invalidOp "SHA-256 hash was not produced."
            | hash -> return Convert.ToHexString(hash).ToLowerInvariant()
        }

    static member private ResolveTossDestination(source: FileInfo, destination: string) =
        if Directory.Exists(destination) then
            Path.Combine(Path.GetFullPath(destination), source.Name)
        elif destination.EndsWith(string Path.DirectorySeparatorChar, StringComparison.Ordinal)
             || destination.EndsWith(string Path.AltDirectorySeparatorChar, StringComparison.Ordinal) then
            Directory.CreateDirectory(destination) |> ignore
            Path.Combine(Path.GetFullPath(destination), source.Name)
        elif PaperboyBundleService.TryLooksLikeDirectory(destination) then
            Directory.CreateDirectory(destination) |> ignore
            Path.Combine(Path.GetFullPath(destination), source.Name)
        else
            Path.GetFullPath(destination)

    static member private TryLooksLikeDirectory([<NotNullWhen(true)>] path: string) =
        if String.IsNullOrWhiteSpace(path) then
            false
        else
            let extension = Path.GetExtension(path)
            String.IsNullOrWhiteSpace(extension)
