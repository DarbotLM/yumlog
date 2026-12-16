namespace Paperboy.Desktop

open System
open System.Collections.ObjectModel
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Linq
open System.Management
open System.Net.Http
open System.Net.Http.Json
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Windows
open System.Windows.Controls
open Microsoft.Win32
open Paperboy.Desktop.Capabilities
open Paperboy.Desktop.Cards
open Paperboy.Desktop.Services

module ProtocolJson = Yumlog.Native.ProtocolJson

[<CLIMutable>]
type SourceItem =
    { Path: string
      Display: string }

[<Sealed>]
type MainWindow private (window: Window, shell: IPaperboyShell) =
    let bundleService = PaperboyBundleService()
    let cardCatalog = AgentCardCatalog.Default
    let foundryPipeline = FoundryLocalPipelineService()
    let modelManager = PaperboyModelManagerService()
    let capabilityRegistry = PaperboyCapabilityRegistry.Shared
    let sources = ObservableCollection<SourceItem>()
    let mutable lastFoundrySidecarPath: string option = None
    let mutable agentTransportProcess: Process option = None

    let apimHealthClient =
        let client = new HttpClient()
        client.Timeout <- TimeSpan.FromSeconds(3.0)
        client

    let apimJsonOptions = JsonSerializerOptions(WriteIndented = true)

    let apimRoutes =
        [|
            "GET /health"
            "GET /readiness"
            "GET /version"
            "GET /capabilities"
            "GET /acp/resources"
            "GET /acp/tools"
            "POST /acp/resources/read"
            "POST /acp/tools/call"
            "POST /acp/prompts/get"
            "GET /apim/routes"
            "POST /apim/routes/invoke"
        |]

    let acpResources =
        [|
            "paperboy://cards"
            "paperboy://cards/schema"
            "paperboy://apim/routes"
            "paperboy://validation/status"
        |]

    let listBox name = PaperboyXaml.find<ListBox> window name
    let textBox name = PaperboyXaml.find<TextBox> window name
    let comboBox name = PaperboyXaml.find<ComboBox> window name
    let checkBox name = PaperboyXaml.find<CheckBox> window name
    let textBlock name = PaperboyXaml.find<TextBlock> window name
    let grid name = PaperboyXaml.find<Grid> window name
    let border name = PaperboyXaml.find<Border> window name
    let sourceList = listBox "SourceList"
    let outputPathText = textBox "OutputPathText"
    let tossPathText = textBox "TossPathText"
    let compressionCombo = comboBox "CompressionCombo"
    let includeHiddenCheck = checkBox "IncludeHiddenCheck"
    let overwriteCheck = checkBox "OverwriteCheck"
    let filesStatText = textBlock "FilesStatText"
    let bundleSizeStatText = textBlock "BundleSizeStatText"
    let foundryEndpointText = textBox "FoundryEndpointText"
    let foundryModelText = textBox "FoundryModelText"
    let foundryIncludeImagesCheck = checkBox "FoundryIncludeImagesCheck"
    let foundrySampleVideoCheck = checkBox "FoundrySampleVideoCheck"
    let foundryStatText = textBlock "FoundryStatText"
    let logText = textBox "LogText"
    let extensionsStatusText = textBlock "ExtensionsStatusText"
    let workspaceLayer = grid "WorkspaceLayer"
    let foundryModelsLayer = border "FoundryModelsLayer"
    let apimLayer = border "ApimLayer"
    let pmmCliPathText = textBox "PmmCliPathText"
    let pmmDeviceCombo = comboBox "PmmDeviceCombo"
    let pmmCacheStatText = textBlock "PmmCacheStatText"
    let apimLocalEndpointText = textBox "ApimLocalEndpointText"
    let apimFoundryEndpointText = textBox "ApimFoundryEndpointText"
    let apimOcrBridgeText = textBox "ApimOcrBridgeText"
    let apimMcpBridgeStatusText = textBlock "ApimMcpBridgeStatusText"
    let apimFoundryHealthText = textBlock "ApimFoundryHealthText"
    let apimOcrReadinessText = textBlock "ApimOcrReadinessText"
    let apimServiceStatusText = textBlock "ApimServiceStatusText"
    let apimRouteStatusText = textBlock "ApimRouteStatusText"
    let apimAcpResourceStatusText = textBlock "ApimAcpResourceStatusText"
    let apimValidationSummaryText = textBlock "ApimValidationSummaryText"
    let apimProjectNameText = textBox "ApimProjectNameText"
    let apimProjectStatusText = textBlock "ApimProjectStatusText"
    let agentProtocolEndpointText = textBox "AgentProtocolEndpointText"
    let agentProtocolStatusText = textBlock "AgentProtocolStatusText"
    let payloadSummaryText = textBlock "PayloadSummaryText"
    let statusText = textBlock "StatusText"

    let appendLog (message: string) =
        let timestamp = DateTime.Now.ToString("HH:mm:ss")
        logText.AppendText($"[{timestamp}] {message}{Environment.NewLine}")
        logText.ScrollToEnd()

    let setStatus (message: string) (isError: bool) =
        statusText.Text <- message
        let brush = if isError then "PaperboyWarning" else "PaperboyInk"
        statusText.SetResourceReference(TextBlock.ForegroundProperty, brush)

    let formatBytes (bytes: int64) =
        let units = [| "B"; "KB"; "MB"; "GB"; "TB" |]
        let mutable size = float bytes
        let mutable unit = 0

        while size >= 1024.0 && unit < units.Length - 1 do
            size <- size / 1024.0
            unit <- unit + 1

        let formatted = size.ToString("0.##", Globalization.CultureInfo.InvariantCulture)
        $"{formatted} {units[unit]}"

    let updatePayloadSummary () =
        payloadSummaryText.Text <-
            if sources.Count = 0 then
                "No payload selected"
            else
                $"{sources.Count:N0} source root(s) selected"

    let addSources (paths: seq<string>) =
        let existing =
            sources
            |> Seq.map (fun source -> source.Path)
            |> fun values -> Collections.Generic.HashSet<string>(values, StringComparer.OrdinalIgnoreCase)

        for path in paths do
            if File.Exists(path) || Directory.Exists(path) then
                let fullPath = Path.GetFullPath(path)

                if existing.Add(fullPath) then
                    let kind = if Directory.Exists(fullPath) then "folder" else "file"

                    sources.Add(
                        { Path = fullPath
                          Display = $"{Path.GetFileName(fullPath)}  ·  {kind}  ·  {fullPath}" }
                    )

        updatePayloadSummary ()

    let getCompressionLevel () =
        match PaperboyXaml.tryGetSelectedText compressionCombo with
        | Some "Fastest" -> CompressionLevel.Fastest
        | Some "NoCompression" -> CompressionLevel.NoCompression
        | Some "SmallestSize" -> CompressionLevel.SmallestSize
        | _ -> CompressionLevel.Optimal

    let getMetadataOutputDirectory () =
        let output = outputPathText.Text.Trim()
        let fallback =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Paperboy",
                "metadata"
            )

        if not (String.IsNullOrWhiteSpace(output)) then
            Path.GetDirectoryName(output)
            |> Option.ofObj
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.defaultValue fallback
        else
            fallback

    let configureModelManager () =
        let cliPath = pmmCliPathText.Text.Trim()
        modelManager.CliPath <- if String.IsNullOrWhiteSpace(cliPath) then "foundry" else cliPath

        modelManager.Device <-
            PaperboyXaml.tryGetSelectedText pmmDeviceCombo
            |> Option.defaultValue "Auto"

    let appendFoundryResult (result: FoundryCliResult) =
        if not (String.IsNullOrWhiteSpace(result.Output)) then
            appendLog (result.Output.Trim())

        if not (String.IsNullOrWhiteSpace(result.Error)) then
            appendLog (result.Error.Trim())

        appendLog $"Foundry CLI exit code: {result.ExitCode}"

    let stopAgentTransportProcess () =
        match agentTransportProcess with
        | None -> ()
        | Some child ->
            try
                try
                    if not child.HasExited then
                        child.Kill(entireProcessTree = true)
                        child.WaitForExit(5000) |> ignore
                with :? InvalidOperationException ->
                    ()
            finally
                child.Dispose()
                agentTransportProcess <- None

    let refreshMcpBridgeStatus () =
        let nativeExe = Path.Combine(AppContext.BaseDirectory, "Yumlog.Native.exe")

        let status =
            if File.Exists(nativeExe) then
                $"Unified MCP bridge available via {nativeExe} paperboy-mcp."
            else
                "Unified MCP bridge will run from Yumlog.Native.exe paperboy-mcp."

        apimMcpBridgeStatusText.Text <- status
        status

    let refreshOcrReadiness () =
        let command = apimOcrBridgeText.Text.Trim()

        match MainWindow.ResolveExecutablePath(command) with
        | Some resolved ->
            apimOcrReadinessText.Text <- $"Yumlog.Native OCR bridge command resolved: {resolved}"
            "bridge-resolved"
        | None ->
            let nativeProject = MainWindow.ResolveYumlogNativeProjectPath()

            if File.Exists(nativeProject) then
                apimOcrReadinessText.Text <-
                    $"Yumlog.Native project found at {nativeProject}. Build or publish it to enable OCR readiness probes."

                "project-found/build-needed"
            else
                apimOcrReadinessText.Text <-
                    "Yumlog.Native OCR bridge not found. Configure a built Yumlog.Native.exe command."

                "bridge-missing"

    let refreshApimSurfaceStatus () =
        apimRouteStatusText.Text <- $"{apimRoutes.Length} APIM route contract(s) ready for gateway mapping."
        apimAcpResourceStatusText.Text <- $"{acpResources.Length} ACP/MCP resource URI(s) declared."
        refreshMcpBridgeStatus () |> ignore
        refreshOcrReadiness () |> ignore

    let refreshExtensionStatus rescan =
        try
            let index = if rescan then capabilityRegistry.Refresh() else capabilityRegistry.Index

            let externalCapabilities =
                index.Capabilities
                |> Seq.filter (fun capability ->
                    not (
                        String.Equals(
                            capability.Transport,
                            PaperboyCapabilityTransports.BuiltIn,
                            StringComparison.OrdinalIgnoreCase
                        )
                    ))
                |> Seq.length

            let invocation =
                if index.Policy.AllowExternalInvocation then
                    "external invoke on"
                else
                    "app-trusted invoke only"

            extensionsStatusText.Text <-
                if index.Extensions.Length = 0 then
                    $"No extension packages found in {index.Roots.Length} root(s). {invocation}."
                else
                    $"{index.Extensions.Length:N0} package(s), {externalCapabilities:N0} capability(ies), {index.Diagnostics.Length:N0} diagnostic(s). {invocation}."

            Some index
        with ex ->
            extensionsStatusText.Text <- $"Extension discovery failed: {ex.Message}"
            appendLog $"ERROR: {ex}"
            None

    let probeApimEndpoint () =
        async {
            match MainWindow.TryCreateAbsoluteUri(apimLocalEndpointText.Text.Trim()) with
            | None ->
                apimServiceStatusText.Text <- "Invalid local APIM endpoint URI."
                return "invalid-uri"
            | Some endpoint ->
                let statusUri: Uri = MainWindow.AppendEndpointSegment(endpoint, "health")

                try
                    let request: Threading.Tasks.Task<HttpResponseMessage> =
                        apimHealthClient.GetAsync(statusUri)

                    let! responseValue = request |> Async.AwaitTask
                    use response = responseValue

                    let status =
                        if response.IsSuccessStatusCode then
                            $"online at {statusUri} (HTTP {int response.StatusCode})"
                        else
                            $"listener returned HTTP {int response.StatusCode} at {statusUri}"

                    apimServiceStatusText.Text <- status
                    return status
                with
                | :? HttpRequestException
                | :? Threading.Tasks.TaskCanceledException
                | :? InvalidOperationException ->
                    apimServiceStatusText.Text <-
                        $"No local APIM listener at {statusUri}. Surface contract is ready for host wiring."

                    return "offline/design-only"
        }

    let probeFoundryHealth () =
        async {
            let endpointText = apimFoundryEndpointText.Text.Trim()

            match MainWindow.TryCreateAbsoluteUri(endpointText) with
            | None ->
                apimFoundryHealthText.Text <- "Invalid Foundry Local endpoint URI."
                return "invalid-uri"
            | Some endpoint ->
                foundryEndpointText.Text <- endpointText
                let modelsUri: Uri = MainWindow.BuildFoundryModelsUri(endpoint)

                try
                    let request: Threading.Tasks.Task<HttpResponseMessage> =
                        apimHealthClient.GetAsync(modelsUri)

                    let! responseValue = request |> Async.AwaitTask
                    use response = responseValue

                    let status =
                        if response.IsSuccessStatusCode then
                            $"healthy at {modelsUri} (HTTP {int response.StatusCode})"
                        else
                            $"HTTP {int response.StatusCode} from {modelsUri}"

                    apimFoundryHealthText.Text <- status
                    return status
                with
                | :? HttpRequestException
                | :? Threading.Tasks.TaskCanceledException
                | :? InvalidOperationException ->
                    let status = $"offline or unreachable at {modelsUri}"
                    apimFoundryHealthText.Text <- status
                    return status
        }

    let probeOcrReadiness () =
        let probeExecutable (resolved: string) =
            async {
                let startInfo =
                    ProcessStartInfo(
                        FileName = resolved,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    )

                startInfo.ArgumentList.Add("readiness")
                startInfo.ArgumentList.Add("--ocr")
                startInfo.ArgumentList.Add("auto")

                use child =
                    match Process.Start(startInfo) with
                    | null -> raise (InvalidOperationException($"Failed to start {resolved}."))
                    | value -> value

                let outputTask = child.StandardOutput.ReadToEndAsync()
                let errorTask = child.StandardError.ReadToEndAsync()
                do! child.WaitForExitAsync() |> Async.AwaitTask
                let! output = outputTask |> Async.AwaitTask
                let! error = errorTask |> Async.AwaitTask

                let status =
                    if child.ExitCode = 0 then
                        output.Trim()
                    else
                        $"OCR readiness failed ({child.ExitCode}): {error.Trim()}"

                apimOcrReadinessText.Text <- status
                return status
            }

        async {
            let command = apimOcrBridgeText.Text.Trim()

            match MainWindow.ResolveExecutablePath(command) with
            | Some resolved ->
                return! probeExecutable resolved
            | None ->
                let missing = refreshOcrReadiness ()

                if missing <> "bridge-resolved" then
                    return missing
                else
                    match MainWindow.ResolveExecutablePath(command) with
                    | Some resolved -> return! probeExecutable resolved
                    | None -> return "bridge-missing"
        }

    let pickBundlePath () =
        async {
            let existing = outputPathText.Text.Trim()

            if not (String.IsNullOrWhiteSpace(existing)) && File.Exists(existing) then
                return Some existing
            else
                let dialog =
                    OpenFileDialog(
                        Title = "Choose Paperboy bundle",
                        Filter =
                            "Paperboy bundle (*.paperboy.zip)|*.paperboy.zip|ZIP archive (*.zip)|*.zip|All files (*.*)|*.*",
                        CheckFileExists = true
                    )

                if dialog.ShowDialog(window) = Nullable true then
                    outputPathText.Text <- dialog.FileName
                    return Some dialog.FileName
                else
                    return None
        }

    let runPmmAction status action =
        async {
            try
                setStatus status false
                appendLog status
                do! action ()
                setStatus "PMM action completed." false
            with ex ->
                setStatus ex.Message true
                appendLog $"ERROR: {ex}"
        }

    let refreshCacheAfterPmmAction () =
        async {
            let! cache = modelManager.CacheListAsync() |> Async.AwaitTask

            let cachedCount =
                cardCatalog.FoundryModelCards
                |> Seq.filter (fun card ->
                    modelManager.IsCached(cache.Output, card.Alias)
                    || modelManager.IsCached(cache.Output, card.ModelId))
                |> Seq.length

            pmmCacheStatText.Text <-
                $"{cachedCount}/{cardCatalog.FoundryModelCards.Count} Paperboy models cached."
        }

    let runApimServiceScript action scriptName =
        async {
            try
                let installedService = MainWindow.ResolveSiblingPath([| "Yumlog.Native"; "Yumlog.Native.exe" |])

                let processCommandLine processId =
                    try
                        use searcher =
                            new ManagementObjectSearcher(
                                $"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {processId}"
                            )

                        use results = searcher.Get()
                        results.Cast<ManagementBaseObject>()
                        |> Seq.tryHead
                        |> Option.bind (fun item ->
                            item["CommandLine"]
                            |> Option.ofObj
                            |> Option.map string)
                    with _ ->
                        None

                if File.Exists(installedService) then
                    if action = "Stop" then
                        let mutable stopped = 0

                        for candidate in Process.GetProcessesByName("Yumlog.Native") do
                            try
                                try
                                    let candidatePath =
                                        candidate.MainModule
                                        |> Option.ofObj
                                        |> Option.map (fun moduleInfo -> moduleInfo.FileName)

                                    if
                                        candidatePath
                                        |> Option.exists (fun path ->
                                            String.Equals(path, installedService, StringComparison.OrdinalIgnoreCase))
                                        && processCommandLine candidate.Id
                                           |> Option.exists (fun commandLine ->
                                                commandLine.Contains(
                                                    "--service",
                                                    StringComparison.OrdinalIgnoreCase
                                                ))
                                    then
                                        candidate.Kill(entireProcessTree = true)
                                        candidate.WaitForExit(5000) |> ignore
                                        stopped <- stopped + 1
                                with
                                | :? InvalidOperationException as ex ->
                                    appendLog $"Could not inspect APIM process {candidate.Id}: {ex.Message}"
                                | :? Win32Exception as ex ->
                                    appendLog $"Could not inspect APIM process {candidate.Id}: {ex.Message}"
                            finally
                                candidate.Dispose()

                        let stoppedStatus =
                            if stopped = 0 then
                                "No installed Yumlog APIM service process was running."
                            else
                                $"Stopped {stopped} Yumlog APIM service process(es)."

                        apimServiceStatusText.Text <- stoppedStatus
                        setStatus stoppedStatus false
                        return ()
                    else
                        let service =
                            match
                                Process.Start(
                                    ProcessStartInfo(
                                        FileName = installedService,
                                        Arguments = "--service",
                                        UseShellExecute = true,
                                        WorkingDirectory =
                                            (Path.GetDirectoryName(installedService)
                                             |> Option.ofObj
                                             |> Option.defaultValue AppContext.BaseDirectory)
                                    )
                                )
                            with
                            | null -> raise (InvalidOperationException("Failed to start installed Yumlog APIM service."))
                            | value -> value

                        do! Threading.Tasks.Task.Delay(1500) |> Async.AwaitTask

                        if service.HasExited then
                            raise (
                                InvalidOperationException(
                                    $"Installed APIM service exited with code {service.ExitCode}."
                                )
                            )

                        service.Dispose()
                        let! _ = probeApimEndpoint ()
                        setStatus "Installed Yumlog APIM service is running." false
                        appendLog $"Installed APIM service started at {installedService}."
                        return ()

                let scriptPath = MainWindow.ResolveLauncherPath(scriptName)

                if not (File.Exists(scriptPath)) then
                    raise (FileNotFoundException($"APIM service launcher not found: {scriptName}", scriptPath))

                let presentTense =
                    if action.Equals("Stop", StringComparison.OrdinalIgnoreCase) then
                        "Stopping"
                    else
                        $"{action}ing"

                setStatus $"{presentTense} Yumlog APIM service..." false
                appendLog $"APIM service {action.ToLowerInvariant()} requested via {scriptPath}"

                use child =
                    match
                        Process.Start(
                            ProcessStartInfo(
                                FileName = "powershell.exe",
                                Arguments =
                                    "-NoProfile -ExecutionPolicy Bypass -File "
                                    + MainWindow.Quote(scriptPath),
                                UseShellExecute = false,
                                RedirectStandardOutput = true,
                                RedirectStandardError = true,
                                CreateNoWindow = true
                            )
                        )
                    with
                    | null -> raise (InvalidOperationException("Failed to start PowerShell launcher."))
                    | value -> value

                let outputTask = child.StandardOutput.ReadToEndAsync()
                let errorTask = child.StandardError.ReadToEndAsync()
                do! child.WaitForExitAsync() |> Async.AwaitTask
                let! output = outputTask |> Async.AwaitTask
                let! error = errorTask |> Async.AwaitTask

                if not (String.IsNullOrWhiteSpace(output)) then
                    appendLog (output.Trim())

                if not (String.IsNullOrWhiteSpace(error)) then
                    appendLog (error.Trim())

                let summary =
                    if child.ExitCode = 0 then
                        $"APIM service {action.ToLowerInvariant()} completed."
                    else
                        $"APIM service {action.ToLowerInvariant()} failed with exit code {child.ExitCode}."

                apimServiceStatusText.Text <- summary
                setStatus summary (child.ExitCode <> 0)
            with ex ->
                apimServiceStatusText.Text <- ex.Message
                setStatus ex.Message true
                appendLog $"ERROR: {ex}"
        }

    let runWidgetStudio arguments =
        async {
            let nativeExe = Path.Combine(AppContext.BaseDirectory, "Yumlog.Native.exe")
            let startInfo =
                ProcessStartInfo(
                    FileName = nativeExe,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                )

            startInfo.ArgumentList.Add("widget")

            for argument in arguments do
                startInfo.ArgumentList.Add(argument)

            use child =
                match Process.Start(startInfo) with
                | null -> raise (InvalidOperationException("Failed to start Widget Studio."))
                | value -> value

            let outputTask = child.StandardOutput.ReadToEndAsync()
            let errorTask = child.StandardError.ReadToEndAsync()
            do! child.WaitForExitAsync() |> Async.AwaitTask
            let! output = outputTask |> Async.AwaitTask
            let! error = errorTask |> Async.AwaitTask

            if not (String.IsNullOrWhiteSpace(output)) then
                appendLog (output.Trim())

            if child.ExitCode <> 0 then
                raise (InvalidOperationException($"Yumlog widget command exited {child.ExitCode}: {error.Trim()}"))
        }

    let showWorkspace () =
        workspaceLayer.Visibility <- Visibility.Visible
        foundryModelsLayer.Visibility <- Visibility.Collapsed
        apimLayer.Visibility <- Visibility.Collapsed
        setStatus "Workspace layer active." false

    let showFoundryModels () =
        workspaceLayer.Visibility <- Visibility.Collapsed
        foundryModelsLayer.Visibility <- Visibility.Visible
        apimLayer.Visibility <- Visibility.Collapsed
        setStatus "Foundry Local model-card delivery layer active." false

    let showApimSurface () =
        workspaceLayer.Visibility <- Visibility.Collapsed
        foundryModelsLayer.Visibility <- Visibility.Collapsed
        apimLayer.Visibility <- Visibility.Visible
        refreshApimSurfaceStatus ()
        setStatus "Paperboy APIM surface active." false

    let addFiles () =
        let dialog =
            OpenFileDialog(
                Title = "Add files to Paperboy bundle",
                Multiselect = true,
                CheckFileExists = true
            )

        if dialog.ShowDialog(window) = Nullable true then
            addSources dialog.FileNames

    let addFolder () =
        let dialog = OpenFolderDialog(Title = "Add folder to Paperboy bundle", Multiselect = false)

        if dialog.ShowDialog(window) = Nullable true then
            addSources [| dialog.FolderName |]

    let removeSelected () =
        sourceList.SelectedItems
        |> Seq.cast<SourceItem>
        |> Seq.toArray
        |> Array.iter (fun item -> sources.Remove(item) |> ignore)

        updatePayloadSummary ()

    let clearSources () =
        sources.Clear()
        updatePayloadSummary ()

    let browseOutput () =
        let defaultName = DateTime.Now.ToString("yyyyMMdd-HHmmss")

        let dialog =
            SaveFileDialog(
                Title = "Save Paperboy bundle",
                Filter =
                    "Paperboy bundle (*.paperboy.zip)|*.paperboy.zip|ZIP archive (*.zip)|*.zip|All files (*.*)|*.*",
                FileName = $"paperboy-{defaultName}.paperboy.zip",
                OverwritePrompt = true
            )

        if dialog.ShowDialog(window) = Nullable true then
            outputPathText.Text <- dialog.FileName

    let browseToss () =
        let dialog = OpenFolderDialog(Title = "Choose toss destination")

        if dialog.ShowDialog(window) = Nullable true then
            tossPathText.Text <- dialog.FolderName

    let packBundle () =
        async {
            if sources.Count = 0 then
                setStatus "Add at least one file or folder before packing." true
                return ()

            let mutable output = outputPathText.Text.Trim()

            if String.IsNullOrWhiteSpace(output) then
                let defaultName = DateTime.Now.ToString("yyyyMMdd-HHmmss")

                output <-
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                        $"paperboy-{defaultName}.paperboy.zip"
                    )

                outputPathText.Text <- output

            try
                setStatus "Packing bundle..." false
                appendLog $"Packing {sources.Count} source root(s) to {output}"

                let progress =
                    Progress<BundleProgress>(fun item ->
                        setStatus $"Packing {item.CurrentFile} ({item.CompletedFiles}/{item.TotalFiles})" false)

                let! result =
                    bundleService.CreateBundleAsync(
                        sources |> Seq.map (fun source -> source.Path),
                        output,
                        getCompressionLevel (),
                        includeHiddenCheck.IsChecked = Nullable true,
                        overwriteCheck.IsChecked = Nullable true,
                        tossPathText.Text.Trim(),
                        progress
                    )
                    |> Async.AwaitTask

                filesStatText.Text <- $"{result.TotalFiles:N0}"
                bundleSizeStatText.Text <- formatBytes result.BundleBytes
                setStatus $"Packed {result.TotalFiles:N0} file(s) into {formatBytes result.BundleBytes}." false
                appendLog $"Created: {result.BundlePath}"

                appendLog
                    $"Source bytes: {formatBytes result.SourceBytes}; bundle bytes: {formatBytes result.BundleBytes}; ratio: {result.CompressionRatio:P1}"

                if not (String.IsNullOrWhiteSpace(result.TossedTo)) then
                    appendLog $"Tossed to: {result.TossedTo}"
            with ex ->
                setStatus ex.Message true
                appendLog $"ERROR: {ex}"
        }

    let inspectBundle () =
        async {
            match! pickBundlePath () with
            | None -> return ()
            | Some bundlePath ->
                try
                    let! manifest = bundleService.ReadManifestAsync(bundlePath) |> Async.AwaitTask
                    filesStatText.Text <- $"{manifest.TotalFiles:N0}"
                    bundleSizeStatText.Text <- formatBytes (FileInfo(bundlePath).Length)

                    setStatus
                        $"Bundle contains {manifest.TotalFiles:N0} file(s), {formatBytes manifest.TotalBytes} before compression."
                        false

                    appendLog $"Manifest: {manifest.Id}"

                    let entries =
                        match manifest.Entries with
                        | null -> ResizeArray<PaperboyManifestEntry>()
                        | value -> value

                    for entry in entries |> Seq.truncate 12 do
                        appendLog $" - {entry.BundlePath} ({formatBytes entry.Length})"

                    if entries.Count > 12 then
                        appendLog $" - ... {entries.Count - 12:N0} more"
                with ex ->
                    setStatus ex.Message true
                    appendLog $"ERROR: {ex}"
        }

    let unpackBundle () =
        async {
            match! pickBundlePath () with
            | None -> return ()
            | Some bundlePath ->
                let dialog = OpenFolderDialog(Title = "Choose unpack destination")

                if dialog.ShowDialog(window) <> Nullable true then
                    return ()

                try
                    let! result =
                        bundleService.ExtractBundleAsync(
                            bundlePath,
                            dialog.FolderName,
                            overwriteCheck.IsChecked = Nullable true
                        )
                        |> Async.AwaitTask

                    setStatus $"Unpacked {result.TotalFiles:N0} file(s) to {result.Destination}." false
                    appendLog $"Unpacked: {bundlePath}"
                    appendLog $"Destination: {result.Destination}"
                with ex ->
                    setStatus ex.Message true
                    appendLog $"ERROR: {ex}"
        }

    let tossBundle () =
        async {
            match! pickBundlePath () with
            | None -> return ()
            | Some bundlePath ->
                let mutable destination = tossPathText.Text.Trim()

                if String.IsNullOrWhiteSpace(destination) then
                    let dialog = OpenFolderDialog(Title = "Choose toss destination")

                    if dialog.ShowDialog(window) <> Nullable true then
                        return ()

                    destination <- dialog.FolderName
                    tossPathText.Text <- destination

                try
                    let! tossedTo =
                        bundleService.TossBundleAsync(
                            bundlePath,
                            destination,
                            overwriteCheck.IsChecked = Nullable true
                        )
                        |> Async.AwaitTask

                    setStatus $"Tossed bundle to {tossedTo}." false
                    appendLog $"Tossed: {bundlePath} -> {tossedTo}"
                with ex ->
                    setStatus ex.Message true
                    appendLog $"ERROR: {ex}"
        }

    let analyzeFoundry () =
        async {
            if sources.Count = 0 then
                setStatus "Add at least one file or folder before running Foundry Local analysis." true
                return ()

            match MainWindow.TryCreateAbsoluteUri(foundryEndpointText.Text.Trim()) with
            | None ->
                setStatus "Foundry Local endpoint must be an absolute URI." true
                return ()
            | Some endpoint ->
                let model = foundryModelText.Text.Trim()

                if String.IsNullOrWhiteSpace(model) then
                    setStatus "Foundry Local model alias/id is required." true
                    return ()

                try
                    setStatus "Running offline Foundry Local metadata pipeline..." false
                    appendLog $"Foundry Local endpoint: {endpoint}"
                    appendLog $"Foundry Local model: {model}"

                    let options =
                        PaperboyXaml.createFoundryOptions
                            endpoint
                            model
                            (foundryIncludeImagesCheck.IsChecked = Nullable true)
                            (foundrySampleVideoCheck.IsChecked = Nullable true)
                            2_000_000

                    let progress = Progress<string>(fun message -> setStatus message false)

                    let! result =
                        foundryPipeline.AnalyzeAsync(
                            sources |> Seq.map (fun source -> source.Path),
                            options,
                            progress
                        )
                        |> Async.AwaitTask

                    let outputRoot = getMetadataOutputDirectory ()
                    let! sidecar = foundryPipeline.WriteSidecarAsync(result, outputRoot) |> Async.AwaitTask
                    lastFoundrySidecarPath <- Some sidecar

                    let tagCount =
                        result.Files
                        |> Seq.collect (fun file -> file.Tags)
                        |> Seq.distinctBy (fun tag -> tag.ToUpperInvariant())
                        |> Seq.length

                    foundryStatText.Text <- $"{result.Files.Count:N0} file(s), {tagCount:N0} unique tag(s)"
                    setStatus $"Foundry Local tagged {result.Files.Count:N0} file(s). Sidecar saved." false
                    appendLog $"Foundry metadata sidecar: {sidecar}"

                    for file in result.Files |> Seq.truncate 8 do
                        let tags = String.Join(", ", file.Tags |> Seq.truncate 6)

                        appendLog
                            $" - {Path.GetFileName(file.Path)} :: {tags} :: {file.Summary}"

                    if
                        not (
                            sources
                            |> Seq.exists (fun source ->
                                String.Equals(source.Path, sidecar, StringComparison.OrdinalIgnoreCase))
                        )
                    then
                        addSources [| sidecar |]
                with ex ->
                    setStatus ex.Message true
                    appendLog $"ERROR: {ex}"
        }

    let copyText value status =
        Clipboard.SetText(value)
        setStatus status false
        appendLog status

    let openExtensionsFolder () =
        try
            let userRoot =
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Paperboy", "extensions")

            Directory.CreateDirectory(userRoot) |> ignore
            Process.Start(ProcessStartInfo(FileName = userRoot, UseShellExecute = true)) |> ignore
            setStatus $"Opened extension drop folder {userRoot}." false
            appendLog $"Extension drop folder: {userRoot}"

            appendLog
                $"Drop *.extension.json manifests here, then set {PaperboyCapabilityEnvironment.AllowInvokeVariable}=1 to allow invoking them."
        with ex ->
            setStatus ex.Message true
            appendLog $"ERROR: {ex}"

    let exportCards () =
        let dialog =
            SaveFileDialog(
                Title = "Export Paperboy agent card catalog",
                Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
                FileName = "paperboy.cards.json",
                OverwritePrompt = true
            )

        if dialog.ShowDialog(window) = Nullable true then
            File.WriteAllText(dialog.FileName, cardCatalog.ToJson())
            setStatus $"Exported card catalog to {dialog.FileName}." false
            appendLog $"Exported cards: {dialog.FileName}"

    let exportModelCards () =
        let dialog =
            SaveFileDialog(
                Title = "Export Foundry Local model cards",
                Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
                FileName = "foundry-local-model-cards.json",
                OverwritePrompt = true
            )

        if dialog.ShowDialog(window) = Nullable true then
            File.WriteAllText(dialog.FileName, cardCatalog.FoundryModelCardsJson())
            setStatus $"Exported model cards to {dialog.FileName}." false
            appendLog $"Exported model cards: {dialog.FileName}"

    let bundleModelCards () =
        async {
            try
                let outputRoot = getMetadataOutputDirectory ()
                Directory.CreateDirectory(outputRoot) |> ignore
                let modelCardsPath = Path.Combine(outputRoot, "foundry-local-model-cards.json")
                do! File.WriteAllTextAsync(modelCardsPath, cardCatalog.FoundryModelCardsJson()) |> Async.AwaitTask

                let bundlePath =
                    let timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss")

                    Path.Combine(
                        outputRoot,
                        $"foundry-local-model-cards-{timestamp}.paperboy.zip"
                    )

                let! result =
                    bundleService.CreateBundleAsync(
                        [| modelCardsPath |],
                        bundlePath,
                        CompressionLevel.Optimal,
                        false,
                        true,
                        tossPathText.Text.Trim()
                    )
                    |> Async.AwaitTask

                addSources [| bundlePath |]
                setStatus $"Bundled Foundry Local model cards into {Path.GetFileName(bundlePath)}." false
                appendLog $"Model-card bundle: {result.BundlePath}"
            with ex ->
                setStatus ex.Message true
                appendLog $"ERROR: {ex}"
        }

    let downloadAllModels () =
        runPmmAction "Downloading all Paperboy model cards..." (fun () ->
            async {
                configureModelManager ()

                for card in cardCatalog.FoundryModelCards do
                    appendLog $"PMM download: {card.Alias}"
                    setStatus $"Downloading {card.Alias}..." false
                    let! result = modelManager.DownloadModelAsync(card.Alias) |> Async.AwaitTask
                    appendFoundryResult result

                    if result.ExitCode <> 0 then
                        raise (InvalidOperationException($"Download failed for {card.Alias}."))

                do! refreshCacheAfterPmmAction ()
            })

    let downloadModel (sender: obj) =
        let model = PaperboyXaml.requireTag sender

        runPmmAction $"Downloading {model}..." (fun () ->
            async {
                configureModelManager ()
                let! result = modelManager.DownloadModelAsync(model) |> Async.AwaitTask
                appendFoundryResult result

                if result.ExitCode <> 0 then
                    raise (InvalidOperationException($"Download failed for {model}."))

                do! refreshCacheAfterPmmAction ()
            })

    let loadModel (sender: obj) =
        let model = PaperboyXaml.requireTag sender

        runPmmAction $"Loading {model} into Foundry Local service..." (fun () ->
            async {
                configureModelManager ()
                let! result = modelManager.LoadModelAsync(model) |> Async.AwaitTask
                appendFoundryResult result

                if result.ExitCode <> 0 then
                    raise (InvalidOperationException($"Load failed for {model}."))

                foundryModelText.Text <- model
            })

    let infoModel (sender: obj) =
        let model = PaperboyXaml.requireTag sender

        runPmmAction $"Reading model info for {model}..." (fun () ->
            async {
                configureModelManager ()
                let! result = modelManager.ModelInfoAsync(model) |> Async.AwaitTask
                appendFoundryResult result

                if result.ExitCode <> 0 then
                    raise (InvalidOperationException($"Model info failed for {model}."))
            })

    let runModelSmoke (sender: obj) =
        let model = PaperboyXaml.requireTag sender

        runPmmAction $"Running smoke prompt on {model}..." (fun () ->
            async {
                configureModelManager ()

                let! result =
                    modelManager.RunPromptAsync(model, "In one short sentence, describe Paperboy model delivery.")
                    |> Async.AwaitTask

                appendFoundryResult result

                if result.ExitCode <> 0 then
                    raise (InvalidOperationException($"Smoke prompt failed for {model}."))

                foundryModelText.Text <- model
            })

    let useModelForFoundry (sender: obj) =
        let model = PaperboyXaml.requireTag sender
        foundryModelText.Text <- model
        workspaceLayer.Visibility <- Visibility.Visible
        foundryModelsLayer.Visibility <- Visibility.Collapsed
        setStatus $"{model} selected for Foundry Local metadata pipeline." false
        appendLog $"Selected Foundry Local model: {model}"

    let showMcpCommand () =
        let appDir = AppContext.BaseDirectory
        let command =
            MainWindow.Quote(Path.Combine(appDir, "Yumlog.Native.exe")) + " paperboy-mcp"

        Clipboard.SetText(command)
        setStatus "Copied the unified Yumlog.Native MCP launch command to clipboard." false
        appendLog $"Unified MCP command: {command}"

        appendLog
            "Tools: paperboy.bundle.*, paperboy.foundryLocal.*, paperboy.pmm.*, paperboy.cards.*, paperboy.capabilities.*, paperboy.extensions.*"

    let validateApimSurface () =
        async {
            try
                setStatus "Validating Paperboy APIM surface..." false
                appendLog "APIM validation started."
                let! endpointStatus = probeApimEndpoint ()
                let! foundryStatus = probeFoundryHealth ()
                let ocrStatus = refreshOcrReadiness ()
                let bridgeStatus = refreshMcpBridgeStatus ()

                apimValidationSummaryText.Text <-
                    $"Routes: {apimRoutes.Length}; ACP resources: {acpResources.Length}; APIM endpoint: {endpointStatus}; MCP: {bridgeStatus}; Foundry: {foundryStatus}; OCR: {ocrStatus}"

                setStatus "APIM surface validation completed." false
                appendLog $"APIM validation summary: {apimValidationSummaryText.Text}"
            with ex ->
                setStatus ex.Message true
                appendLog $"ERROR: {ex}"
        }

    let startAgentTransports () =
        async {
            try
                match agentTransportProcess with
                | Some child when not child.HasExited ->
                    agentProtocolStatusText.Text <- "Agent transports are already running."
                    return ()
                | _ -> ()

                let mcpExe = Path.Combine(AppContext.BaseDirectory, "Yumlog.Native.exe")

                let endpoint = agentProtocolEndpointText.Text.Trim()

                let startInfo =
                    ProcessStartInfo(
                        FileName = mcpExe,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory =
                            (Path.GetDirectoryName(mcpExe)
                             |> Option.ofObj
                             |> Option.defaultValue AppContext.BaseDirectory)
                    )

                startInfo.ArgumentList.Add("paperboy-mcp")
                startInfo.ArgumentList.Add("--http")
                startInfo.ArgumentList.Add("--url")
                startInfo.ArgumentList.Add(endpoint)

                let allowedRoots =
                    sources
                    |> Seq.choose (fun source ->
                        if Directory.Exists(source.Path) then
                            Some source.Path
                        else
                            Path.GetDirectoryName(source.Path) |> Option.ofObj)
                    |> Seq.map (fun path -> Path.GetFullPath(path))
                    |> Seq.distinctBy (fun path -> path.ToUpperInvariant())
                    |> Seq.toArray

                startInfo.Environment["YUMLOG_AGENT_ALLOWED_ROOTS"] <- String.Join(";", allowedRoots)

                let child =
                    match Process.Start(startInfo) with
                    | null -> raise (InvalidOperationException("Failed to start Paperboy agent transports."))
                    | value -> value

                agentTransportProcess <- Some child
                let mutable ready = false

                for attempt = 0 to 19 do
                    if not ready then
                        do! Threading.Tasks.Task.Delay(250) |> Async.AwaitTask

                        if child.HasExited then
                            raise (
                                InvalidOperationException(
                                    $"Agent transport host exited with code {child.ExitCode}."
                                )
                            )

                        try
                            use! response =
                                apimHealthClient.GetAsync($"{endpoint.TrimEnd('/')}/health")
                                |> Async.AwaitTask

                            if response.IsSuccessStatusCode then
                                agentProtocolStatusText.Text <-
                                    $"Yumlog.Native paperboy-mcp healthy at {endpoint}: streamable HTTP, SSE, stateless MCP, and Agent Plugin 1.0."

                                setStatus "Agent client transports are ready." false
                                appendLog agentProtocolStatusText.Text
                                ready <- true
                        with :? HttpRequestException ->
                            ()

                if not ready then
                    raise (TimeoutException($"Agent transport health did not become ready at {endpoint}."))
            with ex ->
                agentProtocolStatusText.Text <- ex.Message
                setStatus ex.Message true
                appendLog $"ERROR: {ex}"
        }

    let copyAgentPluginUrl () =
        let url = $"{agentProtocolEndpointText.Text.TrimEnd('/')}/.well-known/ai-plugin.json"
        Clipboard.SetText(url)
        agentProtocolStatusText.Text <- $"Copied Agent Plugin 1.0 URL: {url}"
        setStatus "Copied Agent Plugin URL." false
        appendLog url

    let readTagReceipt (body: string) =
        let reply = ProtocolJson.Parse body
        if ProtocolJson.TryValue<string> reply["jsonrpc"] <> Some "2.0" then
            invalidOp "Agent tagging returned an invalid JSON-RPC response."
        if reply.ContainsKey("error") then
            let message = ProtocolJson.Text(ProtocolJson.Object(reply, "error"), "message")
            invalidOp $"Agent tagging failed: {message}"
        match ProtocolJson.TryValue<string> reply["id"], ProtocolJson.TryValue<int64> reply["id"] with
        | Some _, _ | _, Some _ -> ()
        | _ -> invalidOp "Agent tagging returned no valid JSON-RPC response ID."

        let result = ProtocolJson.Object(reply, "result")
        let first =
            match result["content"] with
            | :? JsonArray as parts when parts.Count > 0 -> parts[0]
            | _ -> null
        let text =
            match first with
            | :? JsonObject as part when ProtocolJson.TryValue<string> part["type"] = Some "text" ->
                ProtocolJson.Text(part, "text")
            | _ -> invalidOp "Agent tagging returned no text tool result."
        if result.ContainsKey("isError") then
            match ProtocolJson.TryValue<bool> result["isError"] with
            | Some true -> invalidOp $"Agent tagging failed: {text}"
            | Some false -> ()
            | None -> invalidOp "Agent tagging returned an invalid isError flag."

        let analysis = ProtocolJson.Object(ProtocolJson.Parse text, "result")
        match analysis.Deserialize<FoundryPipelineResult>(ProtocolJson.Options) with
        | NonNull receipt
            when receipt.CreatedAtUtc <> DateTimeOffset.MinValue
                 && not (isNull (box receipt.Endpoint))
                 && receipt.Endpoint.IsAbsoluteUri
                 && not (String.IsNullOrWhiteSpace receipt.Model)
                 && not (isNull (box receipt.Files))
                 && (receipt.Files
                     |> Seq.forall (fun file ->
                         not (isNull (box file)) && not (String.IsNullOrWhiteSpace file.Path))) ->
            receipt, text
        | _ -> invalidOp "Agent tagging returned an invalid analysis receipt."

    let tagSelectedPayload () =
        async {
            try
                if sources.Count = 0 then
                    raise (
                        InvalidOperationException(
                            "Add files or folders to the payload before invoking agent tagging."
                        )
                    )

                let payload =
                    {| sourcePaths = sources |> Seq.map (fun source -> source.Path) |> Seq.toArray
                       model = foundryModelText.Text.Trim()
                       endpoint = foundryEndpointText.Text.Trim()
                       includeImageContent = foundryIncludeImagesCheck.IsChecked = Nullable true
                       sampleVideoFrames = foundrySampleVideoCheck.IsChecked = Nullable true
                       maxImageBytes = 2_000_000 |}

                let url = $"{agentProtocolEndpointText.Text.TrimEnd('/')}/api/tag"
                use content = JsonContent.Create(payload)
                use! response = apimHealthClient.PostAsync(url, content) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask

                if response.StatusCode <> System.Net.HttpStatusCode.OK then
                    invalidOp $"Agent tagging failed with HTTP {int response.StatusCode}: {body}"
                match response.Content.Headers.ContentType with
                | null -> invalidOp "Agent tagging returned no content type."
                | media when not (String.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) ->
                    invalidOp $"Agent tagging returned {media.MediaType}, not application/json."
                | _ -> ()

                let receipt, detail = readTagReceipt body
                let summary = $"Agent tagging returned {receipt.Files.Count} file(s) for model {receipt.Model}."
                agentProtocolStatusText.Text <- summary
                appendLog $"Agent tagging result: {detail}"
                setStatus summary false
            with ex ->
                agentProtocolStatusText.Text <- ex.Message
                setStatus ex.Message true
                appendLog $"ERROR: {ex}"
        }

    let openWidgetStudio () =
        try
            let nativeExe = Path.Combine(AppContext.BaseDirectory, "Yumlog.Native.exe")
            let startInfo =
                ProcessStartInfo(
                    FileName = nativeExe,
                    UseShellExecute = true,
                    WorkingDirectory = AppContext.BaseDirectory
                )

            startInfo.ArgumentList.Add("widget")
            Process.Start(startInfo) |> ignore
            setStatus "Opened Widget Studio through Yumlog.Native." false
            appendLog $"Widget Studio command launched: {nativeExe} widget"
        with ex ->
            setStatus ex.Message true
            appendLog $"ERROR: {ex}"

    let checkNodes (root: JsonObject) (widgetKey: string) =
        match root[widgetKey] with
        | null -> raise (InvalidDataException($"Widget Studio template is missing {widgetKey} metadata."))
        | node -> node.AsObject()

    let jsonArray (owner: JsonObject) (propertyName: string) =
        match owner[propertyName] with
        | null -> JsonArray()
        | node -> node.AsArray()

    let jsonObject (owner: JsonObject) (propertyName: string) =
        match owner[propertyName] with
        | null -> JsonObject()
        | node -> node.AsObject()

    let generateWidgetProject () =
        async {
            try
                let name = apimProjectNameText.Text.Trim()

                if String.IsNullOrWhiteSpace(name) then
                    raise (InvalidOperationException("Enter a project name."))

                let projectRoot = MainWindow.GetProjectOutputDirectory(name)
                Directory.CreateDirectory(projectRoot) |> ignore
                let slug = MainWindow.ToProjectSlug(name)
                let manifestPath = Path.Combine(projectRoot, $"{slug}.widget.json")
                let previewPath = Path.Combine(projectRoot, "preview", "index.html")
                let packagePath = Path.Combine(projectRoot, $"{slug}.widget.zip")

                let templatePath =
                    MainWindow.ResolveSiblingPath([| "Samples"; "paperboy-capability-mesh.widget.json" |])

                if not (File.Exists(templatePath)) then
                    raise (FileNotFoundException("Widget Studio project template was not found.", templatePath))

                let! templateText = File.ReadAllTextAsync(templatePath) |> Async.AwaitTask

                let root =
                    match JsonNode.Parse(templateText) with
                    | null -> raise (InvalidDataException("Widget Studio template was empty."))
                    | node -> node.AsObject()

                let widget = checkNodes root "widget"
                let package = checkNodes root "package"
                let version = Yumlog.Native.UpdateCheck.currentVersion ()
                root["projectId"] <- JsonValue.Create($"yumlog.a2swe.{slug}")
                root["name"] <- JsonValue.Create(name)
                root["version"] <- JsonValue.Create(version)
                root["owner"] <- JsonValue.Create("a2swe")
                widget["id"] <- JsonValue.Create($"a2swe.{slug}")
                widget["displayName"] <- JsonValue.Create($"{name} A2SWE Project")

                widget["description"] <-
                    JsonValue.Create(
                        $"Production-ready A2SWE project generated for {name} with APIM, ACP, OCR, capability, self-reflection, and continuous-agent contracts."
                    )

                let tags = jsonArray widget "tags"

                tags.Add(JsonValue.Create("microsoft-ignite"))
                tags.Add(JsonValue.Create("a2swe"))
                tags.Add(JsonValue.Create("production"))
                widget["tags"] <- (tags :> JsonNode)
                package["packageId"] <- JsonValue.Create($"{slug}.widget")

                let notes = jsonArray root "handoffNotes"

                notes.Add(JsonValue.Create($"Generated by Paperboy v{version} for {name}."))

                notes.Add(
                    JsonValue.Create(
                        "A2SWE quality gates require schema validation, preview review, package inspection, and self-reflection before promotion."
                    )
                )

                root["handoffNotes"] <- (notes :> JsonNode)

                let extensions = jsonObject root "extensions"

                let extension = JsonObject()
                extension["project"] <- JsonValue.Create(name)
                extension["reviewMode"] <- JsonValue.Create("introspective")
                let qualityGates = JsonArray()

                for gate in [ "schema"; "preview"; "package"; "security"; "capabilities" ] do
                    qualityGates.Add(JsonValue.Create(gate))

                extension["qualityGates"] <- qualityGates
                extension["promotion"] <- JsonValue.Create("requires-human-approval")
                extensions["x-darbot.a2swe"] <- extension
                root["extensions"] <- (extensions :> JsonNode)

                do!
                    File.WriteAllTextAsync(
                        manifestPath,
                        root.ToJsonString(JsonSerializerOptions(WriteIndented = true))
                    )
                    |> Async.AwaitTask

                apimProjectStatusText.Text <- $"Generating {name}..."
                setStatus $"Generating Widget Studio project: {name}" false
                appendLog $"Widget project manifest: {manifestPath}"

                do! runWidgetStudio [| "validate"; manifestPath; "--json" |]
                do! runWidgetStudio [| "preview"; manifestPath; previewPath |]
                do! runWidgetStudio [| "package"; manifestPath; packagePath |]

                addSources [| projectRoot |]
                outputPathText.Text <- Path.Combine(projectRoot, $"{slug}.paperboy.zip")

                apimProjectStatusText.Text <-
                    $"Ready: {manifestPath}{Environment.NewLine}Package: {packagePath}"

                setStatus $"{name} project generated, validated, previewed, and packaged." false
                appendLog $"Widget project complete: {projectRoot}"
                Process.Start(ProcessStartInfo(FileName = previewPath, UseShellExecute = true)) |> ignore
            with ex ->
                apimProjectStatusText.Text <- ex.Message
                setStatus ex.Message true
                appendLog $"ERROR: {ex}"
        }

    let copyApimManifest () =
        let manifest =
            {| id = "paperboy.apim"
               localEndpoint = apimLocalEndpointText.Text.Trim()
               routes = apimRoutes
               acpResources = acpResources
               mcpBridge = apimMcpBridgeStatusText.Text
               foundryLocal =
                   {| endpoint = apimFoundryEndpointText.Text.Trim()
                      health = apimFoundryHealthText.Text |}
               ocr =
                   {| command = apimOcrBridgeText.Text.Trim()
                      readiness = apimOcrReadinessText.Text |}
               validation = apimValidationSummaryText.Text |}

        Clipboard.SetText(JsonSerializer.Serialize(manifest, apimJsonOptions))
        setStatus "Copied Paperboy APIM route manifest to clipboard." false
        appendLog "APIM route manifest copied to clipboard."

    let refreshPmmCache () =
        runPmmAction "Refreshing Foundry Local cache state..." (fun () ->
            async {
                configureModelManager ()
                let! location = modelManager.CacheLocationAsync() |> Async.AwaitTask
                let! cache = modelManager.CacheListAsync() |> Async.AwaitTask
                let cacheLocation = modelManager.ParseCacheLocation(location.Output)

                let cachedCount =
                    cardCatalog.FoundryModelCards
                    |> Seq.filter (fun card ->
                        modelManager.IsCached(cache.Output, card.Alias)
                        || modelManager.IsCached(cache.Output, card.ModelId))
                    |> Seq.length

                pmmCacheStatText.Text <-
                    $"{cachedCount}/{cardCatalog.FoundryModelCards.Count} Paperboy models cached. {cacheLocation}"

                appendLog "PMM cache list:"
                appendLog (cache.Output.Trim())
            })

    let checkFoundryHealth () =
        async {
            let! status = probeFoundryHealth ()
            setStatus $"Foundry Local health check: {status}" false
            appendLog $"Foundry Local health check: {status}"
        }

    let checkOcrReadiness () =
        async {
            let! status = probeOcrReadiness ()
            setStatus $"OCR readiness check: {status}" false
            appendLog $"OCR readiness check: {status}"
        }

    let onClick name action = PaperboyXaml.onClick window name (fun _ args -> action args)
    let onAsyncClick name action = onClick name (fun _ -> PaperboyXaml.start (action ()))

    new(shell: IPaperboyShell) =
        MainWindow(PaperboyXaml.loadWindow "MainWindow.xaml", shell)

    member _.Window = window
    member _.Sources = sources

    member _.AddSources(paths: seq<string>) =
        addSources paths

    member this.Initialize() =
        window.DataContext <- this
        updatePayloadSummary ()
        refreshApimSurfaceStatus ()
        refreshExtensionStatus false |> ignore
        window.Closed.Add(fun _ -> stopAgentTransportProcess ())

        window.DragOver.Add(fun args ->
            args.Effects <-
                if args.Data.GetDataPresent(DataFormats.FileDrop) then
                    DragDropEffects.Copy
                else
                    DragDropEffects.None

            args.Handled <- true)

        window.Drop.Add(fun args ->
            match args.Data.GetData(DataFormats.FileDrop) with
            | :? (string array) as paths -> addSources paths
            | _ -> ())

        onClick "ShowWorkspace" (fun _ -> showWorkspace ())
        onClick "ShowFoundryModels" (fun _ -> showFoundryModels ())
        onClick "ShowApimSurface" (fun _ -> showApimSurface ())
        onClick "FooterWorkspace" (fun _ -> showWorkspace ())
        onClick "FooterFoundryModels" (fun _ -> showFoundryModels ())
        onClick "FooterApimSurface" (fun _ -> showApimSurface ())
        onClick "AddFiles" (fun _ -> addFiles ())
        onClick "AddFolder" (fun _ -> addFolder ())
        onClick "AddYumshot" (fun _ -> shell.AddYumshotToBundle())
        onClick "RemoveSelected" (fun _ -> removeSelected ())
        onClick "ClearSources" (fun _ -> clearSources ())
        onClick "BrowseOutput" (fun _ -> browseOutput ())
        onClick "BrowseToss" (fun _ -> browseToss ())
        onAsyncClick "PackBundle" (fun () -> packBundle ())
        onAsyncClick "InspectBundle" (fun () -> inspectBundle ())
        onAsyncClick "UnpackBundle" (fun () -> unpackBundle ())
        onAsyncClick "TossBundle" (fun () -> tossBundle ())
        onAsyncClick "AnalyzeFoundry" (fun () -> analyzeFoundry ())
        onClick "CopyCardSchema" (fun _ -> copyText cardCatalog.SchemaJson "Copied Paperboy agent-card schema to clipboard.")
        onClick "RefreshExtensions" (fun _ ->
            match refreshExtensionStatus true with
            | None -> ()
            | Some index ->
                setStatus $"Discovered {index.Extensions.Length:N0} Paperboy extension package(s)." false
                let roots = String.Join("; ", index.Roots)
                appendLog $"Extension roots: {roots}"

                for extension in index.Extensions do
                    appendLog
                        $" - {extension.Id} v{extension.Version} ({extension.Kind}, trust={extension.Trust}) :: {extension.CapabilityIds.Length} capability(ies) :: {extension.ManifestPath}"

                for diagnostic in index.Diagnostics do
                    appendLog $" ! {diagnostic.Severity}: {diagnostic.Message} [{diagnostic.Path}]"

                appendLog index.Policy.Notes)

        onClick "CopyCapabilityIndex" (fun _ ->
            try
                copyText (capabilityRegistry.IndexJson()) "Copied Paperboy capability index to clipboard."
            with ex ->
                setStatus ex.Message true
                appendLog $"ERROR: {ex}")

        onClick "OpenExtensionsFolder" (fun _ -> openExtensionsFolder ())
        onClick "ExportCards" (fun _ -> exportCards ())
        onClick "ExportModelCards" (fun _ -> exportModelCards ())
        onAsyncClick "BundleModelCards" (fun () -> bundleModelCards ())
        onAsyncClick "RefreshPmmCache" (fun () -> refreshPmmCache ())
        onAsyncClick "DownloadAllModels" (fun () -> downloadAllModels ())

        for name in
            [ "DownloadModelQwen25_05b"
              "DownloadModelQwen35_08b"
              "DownloadModelPhi35Mini"
              "DownloadModelWhisperTiny"
              "DownloadModelQwen3_06b" ] do
            onClick name (fun args -> PaperboyXaml.start (downloadModel args.Source))

        for name in
            [ "LoadModelQwen25_05b"
              "LoadModelQwen35_08b"
              "LoadModelPhi35Mini"
              "LoadModelWhisperTiny"
              "LoadModelQwen3_06b" ] do
            onClick name (fun args -> PaperboyXaml.start (loadModel args.Source))

        for name in
            [ "InfoModelQwen25_05b"
              "InfoModelQwen35_08b"
              "InfoModelPhi35Mini"
              "InfoModelWhisperTiny"
              "InfoModelQwen3_06b" ] do
            onClick name (fun args -> PaperboyXaml.start (infoModel args.Source))

        onClick "RunModelSmokeQwen25_05b" (fun args ->
            PaperboyXaml.start (runModelSmoke args.Source))

        for name in
            [ "UseModelForFoundryQwen35_08b"
              "UseModelForFoundryPhi35Mini"
              "UseModelForFoundryWhisperTiny"
              "UseModelForFoundryQwen3_06b" ] do
            onClick name (fun args -> useModelForFoundry args.Source)

        onClick "ShowMcpCommand" (fun _ -> showMcpCommand ())
        onAsyncClick "ValidateApimSurface" (fun () -> validateApimSurface ())

        onAsyncClick "CheckApimEndpoint" (fun () ->
            async {
                let! status = probeApimEndpoint ()
                setStatus $"APIM endpoint check: {status}" false
                appendLog $"APIM endpoint check: {status}"
            })

        onAsyncClick "StartApimService" (fun () ->
            runApimServiceScript "Start" "Start-YumlogAPIMService.ps1")

        onAsyncClick "StartAgentTransports" (fun () -> startAgentTransports ())
        onClick "StopAgentTransports" (fun _ ->
            match agentTransportProcess with
            | Some child when not child.HasExited ->
                stopAgentTransportProcess ()
                agentProtocolStatusText.Text <- "Agent transports stopped."
                setStatus agentProtocolStatusText.Text false
            | _ -> agentProtocolStatusText.Text <- "Agent transports are not running.")

        onClick "CopyAgentPluginUrl" (fun _ -> copyAgentPluginUrl ())
        onAsyncClick "TagSelectedPayload" (fun () -> tagSelectedPayload ())
        onAsyncClick "StopApimService" (fun () ->
            runApimServiceScript "Stop" "Stop-YumlogAPIMService.ps1")

        onAsyncClick "RestartApimService" (fun () ->
            async {
                do! runApimServiceScript "Stop" "Stop-YumlogAPIMService.ps1"
                do! runApimServiceScript "Start" "Start-YumlogAPIMService.ps1"
            })

        onClick "OpenWidgetStudio" (fun _ -> openWidgetStudio ())
        onAsyncClick "CheckFoundryHealth" (fun () -> checkFoundryHealth ())
        onAsyncClick "CheckOcrReadiness" (fun () -> checkOcrReadiness ())
        onAsyncClick "GenerateWidgetProject" (fun () -> generateWidgetProject ())
        onClick "CopyApimManifest" (fun _ -> copyApimManifest ())
        this

    static member internal GetProjectOutputDirectory(name: string) =
        let documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)

        let baseDirectory =
            if String.IsNullOrWhiteSpace(documents) then
                Path.Combine(AppContext.BaseDirectory, "Projects")
            else
                Path.Combine(documents, "Yumlog Projects")

        Path.Combine(baseDirectory, MainWindow.ToProjectSlug(name))

    static member internal ToProjectSlug(name: string) =
        let builder = StringBuilder()

        for character in name.Trim() do
            let normalized = if Char.IsLetterOrDigit(character) then Char.ToLowerInvariant(character) else '-'

            if normalized <> '-' || builder.Length = 0 || builder[builder.Length - 1] <> '-' then
                builder.Append(normalized) |> ignore

        let slug = builder.ToString().Trim('-')
        if String.IsNullOrWhiteSpace(slug) then "yumlog-project" else slug

    static member internal AppendEndpointSegment(endpoint: Uri, segment: string) =
        Uri($"{endpoint.ToString().TrimEnd('/')}/{segment.TrimStart('/')}")

    static member internal TryCreateAbsoluteUri(value: string) : Uri option =
        let valid, parsed = Uri.TryCreate(value, UriKind.Absolute)

        if valid then
            match parsed with
            | null -> None
            | uri -> Some uri
        else
            None

    static member internal BuildFoundryModelsUri(endpoint: Uri) =
        let baseText = endpoint.ToString().TrimEnd('/')

        Uri(
            if baseText.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) then
                $"{baseText}/models"
            else
                $"{baseText}/v1/models"
        )

    static member internal ResolveYumlogNativeProjectPath() =
        MainWindow.ResolveSiblingPath([| "Yumlog.Native.fsproj" |])

    static member internal Quote(value: string) =
        "\"" + value.Replace("\"", "\\\"") + "\""

    static member internal ResolveLauncherPath(scriptName: string) =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "launchers", scriptName))

    static member internal ResolveSiblingPath(segments: string array) =
        let roots =
            [|
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."))
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."))
                AppContext.BaseDirectory
            |]

        let found =
            roots
            |> Seq.map (fun root -> Path.GetFullPath(Path.Combine(Array.append [| root |] segments)))
            |> Seq.tryFind (fun candidate -> File.Exists(candidate) || Directory.Exists(candidate))

        found
        |> Option.defaultWith (fun () ->
            Path.GetFullPath(Path.Combine(Array.append [| roots[0] |] segments)))

    static member internal ResolveExecutablePath(command: string) : string option =
        if String.IsNullOrWhiteSpace(command) then
            None
        else
            let expanded = Environment.ExpandEnvironmentVariables(command.Trim('"'))

            if
                Path.IsPathFullyQualified(expanded)
                || expanded.Contains(Path.DirectorySeparatorChar)
                || expanded.Contains(Path.AltDirectorySeparatorChar)
            then
                let fullPath = Path.GetFullPath(expanded)
                if File.Exists(fullPath) then Some fullPath else None
            else
                let names =
                    if Path.HasExtension(expanded) then
                        [| expanded |]
                    else
                        [| expanded; $"{expanded}.exe" |]

                let found =
                    (Environment.GetEnvironmentVariable("PATH")
                     |> Option.ofObj
                     |> Option.defaultValue "")
                        .Split(
                            Path.PathSeparator,
                            StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries
                        )
                    |> Seq.collect (fun directory -> names |> Seq.map (fun name -> Path.Combine(directory, name)))
                    |> Seq.tryFind File.Exists

                match found with
                | Some path -> Some path
                | None ->
                    let installedNative = MainWindow.ResolveSiblingPath([| "Yumlog.Native"; expanded |])

                    if File.Exists(installedNative) then
                        Some installedNative
                    else
                        let installedCli =
                            MainWindow.ResolveSiblingPath([| "Yumlog.Native.Cli"; expanded |])

                        if File.Exists(installedCli) then Some installedCli else None
