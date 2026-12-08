namespace Yumlog.Native

open System
open System.Drawing
open System.Globalization
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading.Tasks
open System.Windows.Forms
open Microsoft.Web.WebView2.Core
open Microsoft.Web.WebView2.WinForms

module NativeUi =
    let private studioHost = "yumlog-studio.local"
    let private studioPage = $"https://{studioHost}/index.html"
    let private mediaHost = "https://yumlog-media.local/"

    let internal windowsTaskTarget taskId =
        match taskId with
        | "remoteDesktop" ->
            "ms-settings:remotedesktop",
            "Opened Remote Desktop settings. Review Windows edition, network access and allowed users before enabling it; Yumlog has not changed remote access."
        | "windowsUpdate" ->
            "ms-settings:windowsupdate-action",
            "Opened Windows Update to check for updates. Windows manages the scan and your configured update policy; Yumlog does not approve installation or restart."
        | "copilotStudio" ->
            "https://copilotstudio.microsoft.com/",
            "Opened Copilot Studio in your default browser. Choose your account and environment there; no sign-in or tenant changes were performed by Yumlog."
        | _ -> invalidArg "taskId" "Unknown Windows task."

    let private contentType path =
        match DesktopMedia.extension path with
        | ".mp4" | ".m4v" -> "video/mp4"
        | ".mov" -> "video/quicktime"
        | ".webm" -> "video/webm"
        | ".mkv" -> "video/x-matroska"
        | ".wav" -> "audio/wav"
        | ".jpg" | ".jpeg" -> "image/jpeg"
        | ".png" -> "image/png"
        | ".webp" -> "image/webp"
        | ".gif" -> "image/gif"
        | ".bmp" -> "image/bmp"
        | _ -> "application/octet-stream"

    // WebView2 can seek within a stream. For a partial response, expose only the
    // requested byte window and translate seeks relative to that window.
    type private ByteWindow(file: FileStream, first: int64, length: int64) =
        inherit Stream()
        do file.Position <- first
        override _.CanRead = true
        override _.CanSeek = true
        override _.CanWrite = false
        override _.Length = length
        override this.Position
            with get () = file.Position - first
            and set value = this.Seek(value, SeekOrigin.Begin) |> ignore
        override this.Read(buffer, offset, count) =
            file.Read(buffer, offset, int (min (int64 count) (max 0L (length - this.Position))))
        override this.Seek(offset, origin) =
            let target =
                match origin with
                | SeekOrigin.Begin -> offset
                | SeekOrigin.Current -> this.Position + offset
                | SeekOrigin.End -> length + offset
                | _ -> invalidArg "origin" "Unknown seek origin."
            if target < 0L || target > length then raise (IOException("Seek is outside the response."))
            file.Seek(first + target, SeekOrigin.Begin) - first
        override _.Flush() = ()
        override _.SetLength(_) = raise (NotSupportedException())
        override _.Write(_, _, _) = raise (NotSupportedException())
        override _.Dispose(disposing) =
            if disposing then file.Dispose()
            base.Dispose(disposing)

    let private byteRange length (header: string) =
        let range = Regex.Match(header, @"^bytes=(\d*)-(\d*)$")
        let parse (value: string) =
            match Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, number -> Some number
            | _ -> None
        if not range.Success || length = 0L then None
        else
            let left, right = range.Groups[1].Value, range.Groups[2].Value
            match parse left, parse right with
            | Some first, Some last when first < length && last >= first -> Some(first, min last (length - 1L))
            | Some first, None when first < length && right = "" -> Some(first, length - 1L)
            | None, Some suffix when left = "" && suffix > 0L -> Some(max 0L (length - suffix), length - 1L)
            | _ -> None

    let private serveMedia (workspace: DesktopLibrary.Workspace) (core: CoreWebView2) (event: CoreWebView2WebResourceRequestedEventArgs) =
        let request = event.Request
        let respond stream status reason headers =
            event.Response <- core.Environment.CreateWebResourceResponse(stream, status, reason, headers)
        let baseHeaders =
            $"Access-Control-Allow-Origin: https://{studioHost}\r\nAccept-Ranges: bytes\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff"
        let id = Uri(request.Uri).AbsolutePath.TrimStart('/')
        let send path =
            let file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
            let size = file.Length
            let mime = $"Content-Type: {contentType path}"
            let partial = request.Headers.Contains("Range")
            let range = if partial then byteRange size (request.Headers.GetHeader("Range")) else Some(0L, size - 1L)
            match range with
            | None ->
                file.Dispose()
                respond Stream.Null 416 "Range Not Satisfiable" $"{baseHeaders}\r\nContent-Range: bytes */{size}"
            | Some(first, last) ->
                let length = last - first + 1L
                let headers = $"{baseHeaders}\r\n{mime}\r\nContent-Length: {length}"
                let stream =
                    if request.Method = "HEAD" then
                        file.Dispose()
                        Stream.Null
                    else new ByteWindow(file, first, length) :> Stream
                try
                    if partial then
                        respond stream 206 "Partial Content" $"{headers}\r\nContent-Range: bytes {first}-{last}/{size}"
                    else respond stream 200 "OK" headers
                with _ ->
                    stream.Dispose()
                    reraise ()
        if request.Method <> "GET" && request.Method <> "HEAD" then
            respond Stream.Null 405 "Method Not Allowed" baseHeaders
        else
            match workspace.TryGetMedia(id) with
            | Some path ->
                try send path
                with
                | :? IOException
                | :? UnauthorizedAccessException -> respond Stream.Null 404 "Not Found" baseHeaders
            | None -> respond Stream.Null 404 "Not Found" baseHeaders

    /// Release pages the Studio banner may open (the update check's own link only).
    let private isReleaseLink (url: string) (settings: UpdateCheck.UpdateSettings) =
        Uri.IsWellFormedUriString(url, UriKind.Absolute)
        && url.StartsWith(settings.WebBase.TrimEnd('/') + "/" + settings.Repo + "/releases", StringComparison.OrdinalIgnoreCase)

    let private runWorkspaceCore (appRoot: string) (startupActions: string list) (stoppingToken: System.Threading.CancellationToken) =
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2) |> ignore
        Application.EnableVisualStyles()
        Application.SetCompatibleTextRenderingDefault(false)
        let workspace = DesktopLibrary.Workspace(appRoot)
        use studioIcon = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Yumlog.ico"))
        use form = new Form(Text = "Yumlog Studio", Icon = studioIcon, StartPosition = FormStartPosition.CenterScreen,
                            MinimumSize = Size(460, 600), Size = Size(1350, 900), BackColor = Color.FromArgb(17, 20, 25))
        use browser = new WebView2(Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(17, 20, 25))
        form.Controls.Add(browser)
        use shutdown = stoppingToken.Register(fun () ->
            if form.IsHandleCreated && not form.IsDisposed then
                try form.BeginInvoke(Action(fun () -> form.Close())) |> ignore
                with :? ObjectDisposedException | :? InvalidOperationException -> ())
        let mutable busy = false
        let updateSettings = UpdateCheck.load ()
        let mutable updateResult: UpdateCheck.UpdateResult option = None
        let mutable pageReady = false
        let mutable noticePosted = false

        let chooseFiles multi filter =
            use dialog = new OpenFileDialog(Multiselect = multi, Filter = filter, CheckFileExists = true)
            if dialog.ShowDialog(form) = DialogResult.OK then Some dialog.FileNames else None

        let chooseOutput name filter =
            use dialog = new SaveFileDialog(FileName = name, Filter = filter, OverwritePrompt = true, AddExtension = true)
            if dialog.ShowDialog(form) = DialogResult.OK then Some [| dialog.FileName |] else None

        let choose command payload =
            let artifactId = DesktopLibrary.field "artifactId" payload
            match command with
            | "chooseScreenshotsDirectory" ->
                use dialog = new FolderBrowserDialog(Description = "Choose a screenshot photo folder", UseDescriptionForTitle = true,
                                                     ShowNewFolderButton = false)
                if dialog.ShowDialog(form) = DialogResult.OK then Some [| dialog.SelectedPath |] else None
            | "import" ->
                let extensions = DesktopMedia.videoExtensions |> Seq.map (fun item -> "*" + item) |> String.concat ";"
                chooseFiles true $"Video recordings|{extensions}"
            | "attachDocument" -> chooseFiles false "Schema documents (*.txt;*.md;*.json;*.csv)|*.txt;*.md;*.json;*.csv"
            | "importAnalysis" -> chooseFiles false "Source verification manifest (source-sha256.json)|source-sha256.json"
            | "attachTranscript" -> chooseFiles false "Transcript files (*.srt;*.vtt;*.txt)|*.srt;*.vtt;*.txt"
            | "exportCard" -> chooseOutput (workspace.SuggestedName(command, artifactId)) "Paperboy card (*.json)|*.json"
            | "bundle" -> chooseOutput (workspace.SuggestedName(command, artifactId)) "Paperboy bundle (*.zip)|*.zip"
            | "exportArtifact" ->
                let name = workspace.SuggestedName(command, artifactId)
                let extension = DesktopMedia.extension name
                chooseOutput name $"Output file (*{extension})|*{extension}"
            | _ -> Some [||]

        let onMessage (core: CoreWebView2) (args: CoreWebView2WebMessageReceivedEventArgs) =
            if String.Equals(args.Source, studioPage, StringComparison.Ordinal) then
                task {
                    use document = JsonDocument.Parse(args.WebMessageAsJson)
                    let payload = document.RootElement
                    let command = DesktopLibrary.field "command" payload
                    let requestId = DesktopLibrary.field "requestId" payload
                    let post response = core.PostWebMessageAsJson(NativeJson.serialize response)
                    if command = "openRelease" then
                        match updateResult with
                        | Some value when isReleaseLink value.Url updateSettings ->
                            Diagnostics.Process.Start(Diagnostics.ProcessStartInfo(value.Url, UseShellExecute = true)) |> ignore
                            post {| requestId = requestId; message = "Opened the release page." |}
                        | _ -> post {| requestId = requestId; error = "No release page to open." |}
                    elif busy then
                        post {| requestId = requestId; error = "Another tool is running." |}
                    else
                        busy <- true
                        let previous = form.WindowState
                        let capture = command = "capture" || command = "record" || command = "systemSpecs"
                        try
                            try
                                if command = "windowsTask" then
                                    let target, message = windowsTaskTarget (DesktopLibrary.field "taskId" payload)
                                    Diagnostics.Process.Start(Diagnostics.ProcessStartInfo(target, UseShellExecute = true)) |> ignore
                                    post {| requestId = requestId; message = message; state = workspace.Snapshot() |}
                                elif command = "copyCard" || command = "copySchema" then
                                    let text =
                                        if command = "copyCard" then
                                            workspace.Snapshot().paperboy
                                            |> Option.map NativeJson.serialize
                                            |> Option.defaultWith (fun () -> invalidOp "Open a recording first.")
                                        else
                                            let source = workspace.Snapshot().selectedSource
                                            let schema =
                                                match source with
                                                | Some value when value.kind <> "video" -> "paperboy-source-card.schema.json"
                                                | _ -> "paperboy-video-card.schema.json"
                                            NativeAssets.readText schema
                                    Clipboard.SetText(text)
                                    post {| requestId = requestId; message = "Copied to clipboard." |}
                                else
                                    match choose command payload with
                                    | None -> post {| requestId = requestId; cancelled = true |}
                                    | Some paths ->
                                        if capture then
                                            form.WindowState <- FormWindowState.Minimized
                                            do! Task.Delay(500)
                                        let! result, state =
                                            Task.Run(fun () ->
                                                let result = workspace.Run(command, payload, paths)
                                                result, workspace.Snapshot())
                                        post {| requestId = requestId; message = result.message; data = result.data; state = state |}
                            with error ->
                                // Connection probes cache their failure state as well as returning an error.
                                // Include it so the profile does not continue to display an earlier success.
                                post {| requestId = requestId; error = error.Message; state = workspace.Snapshot() |}
                        finally
                            if capture then form.WindowState <- previous
                            busy <- false
                } |> ignore

        // Update notice: posted once, after both the page and the check are ready (either may finish first).
        let postNotice (core: CoreWebView2) =
            match updateResult with
            | Some value when pageReady && not noticePosted ->
                noticePosted <- true
                core.PostWebMessageAsJson(NativeJson.serialize {| updateNotice = value |})
            | _ -> ()

        let runStartupActions (core: CoreWebView2) =
            for action in startupActions do
                // Same path as the Studio button; results go to the Studio log for unattended runs.
                task {
                    let logs = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(appRoot.TrimEnd('\\', '/')) |> nonNull, "logs")).FullName
                    let line (text: string) =
                        try File.AppendAllText(Path.Combine(logs, "studio-actions.log"), $"{DateTimeOffset.Now:O} {text}{Environment.NewLine}") with _ -> ()
                    while busy do
                        do! Task.Delay(250)
                    busy <- true
                    let previous = form.WindowState
                    form.WindowState <- FormWindowState.Minimized
                    try
                        try
                            do! Task.Delay(500)
                            let! outcome, state =
                                Task.Run(fun () ->
                                    let outcome = workspace.Run(action, JsonDocument.Parse("{}").RootElement, [||])
                                    outcome, workspace.Snapshot())
                            let detail = (NativeJson.serialize outcome.data).Replace(Environment.NewLine, " ")
                            line $"{action} ok: {outcome.message} {detail}"
                            core.PostWebMessageAsJson(NativeJson.serialize {| requestId = "startup-" + action; message = outcome.message; data = outcome.data; state = state |})
                        with error -> line $"{action} failed: {error.GetType().Name}: {error.Message}"
                    finally
                        form.WindowState <- previous
                        busy <- false
                } |> ignore

        form.FormClosed.Add(fun _ -> ChildProcesses.killAll())

        form.FormClosing.Add(fun event ->
            if busy && event.CloseReason = CloseReason.UserClosing && not stoppingToken.IsCancellationRequested then
                event.Cancel <- true
                MessageBox.Show(form, "Wait for the current tool to finish before closing Yumlog.", "Yumlog Studio", MessageBoxButtons.OK, MessageBoxIcon.Information) |> ignore)

        form.Shown.Add(fun _ ->
            if stoppingToken.IsCancellationRequested then form.Close()
            else (task {
                try
                    let! environment = CoreWebView2Environment.CreateAsync(null, Path.Combine(appRoot, "WebView2"))
                    do! browser.EnsureCoreWebView2Async(environment)
                    let core = browser.CoreWebView2 |> nonNull
                    core.Settings.AreDevToolsEnabled <- false
                    core.Settings.AreDefaultContextMenusEnabled <- false
                    core.Settings.IsStatusBarEnabled <- false
                    core.Settings.AreHostObjectsAllowed <- false
                    core.NavigationStarting.Add(fun event -> event.Cancel <- not (String.Equals(event.Uri, studioPage, StringComparison.Ordinal)))
                    core.NewWindowRequested.Add(fun event -> event.Handled <- true)
                    core.PermissionRequested.Add(fun event -> event.State <- CoreWebView2PermissionState.Deny)
                    core.AddWebResourceRequestedFilter($"https://{studioHost}/*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.Document)
                    core.AddWebResourceRequestedFilter(mediaHost + "*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.Document)
                    core.WebResourceRequested.Add(fun event ->
                        let uri = Uri(event.Request.Uri)
                        if uri.Host = studioHost then
                            let respond stream status reason headers =
                                event.Response <- core.Environment.CreateWebResourceResponse(stream, status, reason, headers)
                            if event.Request.Method <> "GET" && event.Request.Method <> "HEAD" then
                                respond Stream.Null 405 "Method Not Allowed" "Allow: GET, HEAD"
                            else
                                match NativeAssets.studioContentType uri.AbsolutePath with
                                | None -> respond Stream.Null 404 "Not Found" "X-Content-Type-Options: nosniff"
                                | Some contentType ->
                                    let stream = NativeAssets.openStream (uri.AbsolutePath.TrimStart('/'))
                                    let headers = $"Content-Type: {contentType}\r\nContent-Length: {stream.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff"
                                    if event.Request.Method = "HEAD" then
                                        stream.Dispose()
                                        respond Stream.Null 200 "OK" headers
                                    else respond stream 200 "OK" headers
                        else serveMedia workspace core event)
                    core.WebMessageReceived.Add(onMessage core)
                    core.NavigationCompleted.Add(fun _ ->
                        if not pageReady then
                            pageReady <- true
                            postNotice core
                            runStartupActions core)
                    core.Navigate(studioPage)
                    // Launch-time update check: background, short timeout, silent when offline or disabled.
                    task {
                        let! value = UpdateCheck.check updateSettings (UpdateCheck.currentVersion ())
                        UpdateCheck.record value
                        if not form.IsDisposed then
                            try
                                form.BeginInvoke(Action(fun () ->
                                    updateResult <- Some value
                                    postNotice core)) |> ignore
                            with :? ObjectDisposedException | :? InvalidOperationException -> ()
                    } |> ignore
                with
                | :? ObjectDisposedException when form.IsDisposed -> ()
                | :? InvalidOperationException when form.IsDisposed -> ()
                | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
                | error ->
                    MessageBox.Show(form, $"Could not open Yumlog Studio. Check that Microsoft Edge WebView2 Runtime is installed.\n\n{error.Message}",
                                    "Yumlog Studio", MessageBoxButtons.OK, MessageBoxIcon.Error) |> ignore
                    form.Close()
            } |> ignore))

        Application.Run(form)

    let internal runWorkspaceWith (appRoot: string) (startupActions: string list) =
        runWorkspaceCore appRoot startupActions System.Threading.CancellationToken.None

    /// Studio with no queued actions (the smoke host calls this by reflection).
    let internal runWorkspace (appRoot: string) = runWorkspaceWith appRoot []

    /// Command-line switches that queue Studio actions after the page loads (for unattended capture):
    ///   --capture-specs   run "Capture system specs" (Settings > System > About plus spec tags)
    let startupActions (argv: string array) =
        argv
        |> Array.choose (fun arg ->
            match arg.Trim().ToLowerInvariant() with
            | "--capture-specs" | "/capture-specs" -> Some "systemSpecs"
            | _ -> None)
        |> Array.distinct
        |> Array.toList

    let run (argv: string array) =
        runWorkspaceWith (Path.Combine(UpdateCheck.dataRoot (), "Studio")) (startupActions argv)

    let runWithLifetime (argv: string array) stoppingToken =
        runWorkspaceCore (Path.Combine(UpdateCheck.dataRoot (), "Studio")) (startupActions argv) stoppingToken
