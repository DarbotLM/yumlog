namespace Yumlog.Native

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading.Tasks
open Microsoft.Win32
open Microsoft.Win32.SafeHandles

module StudioProfile =
    type Folder =
        { Key: string
          Label: string
          Path: string }

    type Folders =
        { Documents: string
          Pictures: string
          Videos: string
          Screenshots: string
          OneDriveRoot: string
          Mode: string }

    type Connection =
        { Id: string
          Name: string
          Status: string
          Detail: string
          Executable: string
          Enabled: bool }

    type Profile =
        { UserName: string
          DisplayName: string
          UserProfile: string
          OneDriveRoot: string
          FolderMode: string
          Folders: Folder array
          Connections: Connection array
          WslDistributions: string array
          SelectedWslDistribution: string }

    type Preferences =
        { EnabledConnections: string array
          SelectedWslDistribution: string }

    [<DllImport("shell32.dll", CharSet = CharSet.Unicode)>]
    extern int private SHGetKnownFolderPath(Guid& folderId, uint32 flags, nativeint token, nativeint& path)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern nativeint private CreateJobObjectW(nativeint attributes, nativeint name)
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private SetInformationJobObject(SafeFileHandle job, uint32 informationClass, nativeint information, uint32 length)
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private AssignProcessToJobObject(SafeFileHandle job, nativeint child)
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private TerminateJobObject(SafeFileHandle job, uint32 exitCode)
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private QueryInformationJobObject(SafeFileHandle job, uint32 informationClass, nativeint information, uint32 length, nativeint returnLength)

    let private probeJob () =
        let job = new SafeFileHandle(CreateJobObjectW(nativeint 0, nativeint 0), true)
        if job.IsInvalid then
            let error = ComponentModel.Win32Exception(Marshal.GetLastWin32Error())
            job.Dispose()
            raise error
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION: LimitFlags is at offset 16 on both Windows ABIs.
        let size = if IntPtr.Size = 8 then 144 else 112
        let information = Marshal.AllocHGlobal(size)
        try
            Marshal.Copy(Array.zeroCreate<byte> size, 0, information, size)
            Marshal.WriteInt32(information, 16, 0x2000) // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if not (SetInformationJobObject(job, 9u, information, uint32 size)) then
                let error = ComponentModel.Win32Exception(Marshal.GetLastWin32Error())
                job.Dispose()
                raise error
            job
        finally
            Marshal.FreeHGlobal(information)

    let private stopProbeJob (job: SafeFileHandle) =
        if not (TerminateJobObject(job, 1u)) then raise (ComponentModel.Win32Exception(Marshal.GetLastWin32Error()))
        let accounting = Marshal.AllocHGlobal(48)
        try
            let watch = Stopwatch.StartNew()
            let mutable active = true
            while active && watch.ElapsedMilliseconds < 3000L do
                if not (QueryInformationJobObject(job, 1u, accounting, 48u, nativeint 0)) then
                    raise (ComponentModel.Win32Exception(Marshal.GetLastWin32Error()))
                active <- Marshal.ReadInt32(accounting, 40) <> 0
                if active then Threading.Thread.Sleep(20)
            if active then raise (TimeoutException("Connection probe descendants did not terminate within 3 seconds."))
        finally
            Marshal.FreeHGlobal(accounting)

    let private environment name = Environment.GetEnvironmentVariable(name) |> orEmptyIfNull
    let userProfile () = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)

    let samePath (left: string) (right: string) =
        not (String.IsNullOrWhiteSpace left || String.IsNullOrWhiteSpace right)
        && String.Equals(Path.GetFullPath(left).TrimEnd('\\', '/'), Path.GetFullPath(right).TrimEnd('\\', '/'),
                         StringComparison.OrdinalIgnoreCase)

    let private under (root: string) (path: string) =
        samePath root path
        || (not (String.IsNullOrWhiteSpace root || String.IsNullOrWhiteSpace path)
            && Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase))

    let private known folder fallback =
        match Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify) with
        | "" -> Path.Combine(userProfile (), fallback)
        | value -> value

    let private screenshotKnownFolder () =
        let mutable id = Guid("B7BEDE81-DF94-4682-A7D8-57A52620B86F")
        let mutable pointer = nativeint 0
        try
            let hr = SHGetKnownFolderPath(&id, 0x4000u, nativeint 0, &pointer)
            if hr = 0 then Marshal.PtrToStringUni(pointer) |> orEmptyIfNull
            else
                Trace.TraceWarning($"Screenshots KnownFolder lookup failed (0x{hr:X8}); using current user's Pictures.")
                ""
        finally
            if pointer <> nativeint 0 then Marshal.FreeCoTaskMem(pointer)

    let private oneDriveRoots () =
        let registered =
            try
                use accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts")
                match accounts with
                | null -> [||]
                | accounts ->
                    accounts.GetSubKeyNames()
                    |> Array.sort
                    |> Array.choose (fun name ->
                        use account = accounts.OpenSubKey(name)
                        match account with
                        | null -> None
                        | account ->
                            match account.GetValue("UserFolder") with
                            | :? string as value -> Some value
                            | _ -> None)
            with
            | :? UnauthorizedAccessException as error -> Trace.TraceWarning(error.Message); [||]
            | :? Security.SecurityException as error -> Trace.TraceWarning(error.Message); [||]
            | :? IOException as error -> Trace.TraceWarning(error.Message); [||]
        Array.append [| environment "OneDriveCommercial"; environment "OneDrive"; environment "OneDriveConsumer" |] registered
        |> Array.filter (fun path -> not (String.IsNullOrWhiteSpace path) && Path.IsPathFullyQualified path)
        |> Array.map Path.GetFullPath
        |> Array.distinctBy (fun path -> path.ToUpperInvariant().TrimEnd('\\'))

    // Kept pure so redirected folders and multiple OneDrive accounts can be tested without touching them.
    let resolveFolders (roots: string array) documents pictures videos screenshots =
        let primary =
            roots |> Array.tryFind (fun root -> under root documents)
            |> Option.orElseWith (fun () -> roots |> Array.tryHead)
            |> Option.defaultValue ""
        let choose name path =
            let redirected = roots |> Array.exists (fun root -> under root path)
            let parent = if redirected || primary = "" then path else Path.Combine(primary, name)
            Path.Combine(parent, "Yumlog")
        { Documents = choose "Documents" documents
          Pictures = choose "Pictures" pictures
          Videos = choose "Videos" videos
          Screenshots = screenshots
          OneDriveRoot = primary
          Mode = if primary = "" then "windows" else "onedrive" }

    let currentFolders () =
        let pictures = known Environment.SpecialFolder.MyPictures "Pictures"
        let localScreenshots = Path.Combine(userProfile (), "Pictures", "Screenshots")
        let knownScreenshots = screenshotKnownFolder ()
        let screenshots =
            // Screen capture tools may still write locally even when Documents is redirected.
            if Directory.Exists(localScreenshots) then localScreenshots
            elif knownScreenshots <> "" then knownScreenshots
            else Path.Combine(pictures, "Screenshots")
        resolveFolders (oneDriveRoots ()) (known Environment.SpecialFolder.MyDocuments "Documents") pictures
            (known Environment.SpecialFolder.MyVideos "Videos") screenshots

    let workspaceFolders root =
        let actual = currentFolders ()
        if samePath root (Path.Combine(UpdateCheck.dataRoot (), "Studio")) then actual
        else
            // Alternate workspace hosts (including smoke tests) must never write to personal/cloud folders.
            let isolated = Path.Combine(Path.GetFullPath(root), "UserFolders")
            { actual with
                Documents = Path.Combine(isolated, "Documents", "Yumlog")
                Pictures = Path.Combine(isolated, "Pictures", "Yumlog")
                Videos = Path.Combine(isolated, "Videos", "Yumlog")
                OneDriveRoot = ""; Mode = "isolated" }

    let migrateFfmpegPath (stored: string) =
        let bundled = Path.Combine(AppContext.BaseDirectory, ".tools", "ffmpeg", "bin", "ffmpeg.exe")
        if not (File.Exists bundled) then stored
        elif String.IsNullOrWhiteSpace stored then stored
        elif not (Path.IsPathFullyQualified stored) then stored
        else
            let installRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DarbotLabs", "Yumlog")
            let relative = Path.GetRelativePath(installRoot, stored).Replace('\\', '/')
            if System.Text.RegularExpressions.Regex.IsMatch(relative, @"^\d+\.\d+\.\d+/Yumlog\.Native(?:\.Cli)?/\.tools/ffmpeg/bin/ffmpeg\.exe$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) then bundled
            else stored

    let migrateScreenshotDirectory current stored =
        if String.IsNullOrWhiteSpace stored || samePath stored @"C:\Users\darbot\Pictures\Screenshots" then current
        else stored

    let migrateOutputDirectory root current stored =
        if String.IsNullOrWhiteSpace stored || samePath stored (Path.Combine(root, "Exports")) then current
        else stored

    let private connections = [| "wsl", "WSL"; "workiq", "WorkIQ"; "copilot", "GitHub Copilot CLI" |]
    let private validateId id =
        if not (connections |> Array.exists (fun (key, _) -> key = id)) then
            invalidArg "connectionId" "Unknown profile connection."

    let private systemExecutable name = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), name)

    let private discover id =
        validateId id
        if id = "wsl" then
            let path = systemExecutable "wsl.exe"
            if File.Exists path then path else ""
        else
            let folders =
                Array.concat [|
                    [| Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm")
                       Path.Combine(userProfile (), ".local", "bin")
                       Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links")
                       Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "GitHub Copilot CLI")
                       Path.Combine(userProfile (), ".dotnet", "tools") |]
                    (environment "PATH").Split(Path.PathSeparator)
                    if id = "workiq" then
                        [| Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs",
                                        "Microsoft Scout", "resources", "app.asar.unpacked", "node_modules", "@microsoft", "workiq", "bin", "win-x64")
                           Path.Combine(userProfile (), ".scout", "bin") |]
                    else [||]
                |]
            folders
            |> Array.map (fun path -> path.Trim().Trim('"'))
            |> Array.filter (fun path ->
                Path.IsPathFullyQualified path
                // This alias can be the unrelated Microsoft Copilot desktop app, not the GitHub CLI.
                && not (samePath path (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps"))))
            |> Array.collect (fun folder -> [| Path.Combine(folder, id + ".exe"); Path.Combine(folder, id + ".cmd"); Path.Combine(folder, id + ".bat") |])
            |> Array.tryFind File.Exists
            |> Option.defaultValue ""

    let private isShim (executable: string) =
        let extension = Path.GetExtension(executable)
        String.Equals(extension, ".cmd", StringComparison.OrdinalIgnoreCase)
        || String.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase)

    let probeStartInfo executable (arguments: string array) =
        let info = ProcessStartInfo(UseShellExecute = false, CreateNoWindow = true,
                                    RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true)
        if isShim executable then
            if arguments <> [| "--version" |] then invalidArg "arguments" "Only a version probe is allowed for CLI shims."
            info.FileName <- systemExecutable "cmd.exe"
            // The path is data in an environment variable, expanded once inside quotes, never shell source.
            info.Environment["YUMLOG_PROFILE_EXEC"] <- executable
            info.Arguments <- "/d /s /v:off /c \"\"%YUMLOG_PROFILE_EXEC%\" --version\""
        else
            info.FileName <- executable
            for argument in arguments do info.ArgumentList.Add(argument)
        info

    let runProbe timeoutMs (info: ProcessStartInfo) =
        use job = probeJob ()
        use child = new Process(StartInfo = info)
        if not (child.Start()) then invalidOp "The connection probe could not start."
        use tracked = ChildProcesses.track child
        let readBounded (reader: StreamReader) =
            task {
                let result = StringBuilder()
                let buffer = Array.zeroCreate<char> 1024
                let mutable reading = true
                while reading do
                    let! count = reader.ReadAsync(buffer, 0, buffer.Length)
                    if count = 0 then reading <- false
                    elif result.Length < 8192 then result.Append(buffer, 0, min count (8192 - result.Length)) |> ignore
                return result.ToString()
            }
        try
            if not (AssignProcessToJobObject(job, child.Handle)) then
                let error = ComponentModel.Win32Exception(Marshal.GetLastWin32Error())
                if not child.HasExited then child.Kill(true)
                raise error
            child.StandardInput.Close()
            let output = readBounded child.StandardOutput
            let errors = readBounded child.StandardError
            let reads = Task.WhenAll([| output; errors |])
            let watch = Stopwatch.StartNew()
            let remaining () = max 0 (timeoutMs - int watch.ElapsedMilliseconds)
            if not (child.WaitForExit(remaining ())) || not (reads.Wait(remaining ())) then
                raise (TimeoutException($"Connection probe timed out after {timeoutMs / 1000} seconds."))
            let stdout, stderr = output.Result.Trim(), errors.Result.Trim()
            if child.ExitCode <> 0 then
                let detail = if stderr <> "" then stderr else stdout
                invalidOp $"Connection probe exited with code {child.ExitCode}: {detail}"
            stdout
        finally
            // Also terminates descendants if a shim exits first but leaves inherited pipes/processes behind.
            stopProbeJob job
            if not child.HasExited then
                if not (child.WaitForExit(3000)) then Trace.TraceError("Connection probe process did not exit after termination.")

    let parseDistributions (text: string) =
        text.Replace("\u0000", "").TrimStart('\uFEFF').Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.map _.Trim()
        |> Array.filter (fun name -> name <> "" && name.Length <= 256 && not (name |> Seq.exists Char.IsControl))
        |> Array.distinct

    let selectDistribution (installed: string array) requested previous =
        let chosen = if String.IsNullOrWhiteSpace requested then previous else requested
        if chosen = "" then invalidArg "wslDistribution" "Refresh the profile and select an installed WSL distribution."
        if not (Array.contains chosen installed) then invalidArg "wslDistribution" "The selected WSL distribution is not installed. Refresh the profile."
        chosen

    type Manager(root: string, folders: Folders) =
        let path = Path.Combine(root, "profile.json")
        let defaults = { EnabledConnections = [||]; SelectedWslDistribution = "" }
        let mutable preferences = if File.Exists path then NativeJson.readOver defaults path else defaults
        let mutable distributions: string array = [||]
        let initial id name =
            let executable = discover id
            { Id = id; Name = name; Status = if executable = "" then "unavailable" else "not-checked"
              Detail = if executable = "" then "CLI executable not found. Install it separately, then refresh."
                       else "Executable found; not probed in this session. Authentication is managed by the CLI."
              Executable = executable; Enabled = Array.contains id preferences.EnabledConnections }
        let mutable cached = connections |> Array.map (fun (id, name) -> initial id name)
        let save updated =
            let staging = path + "." + Guid.NewGuid().ToString("N") + ".new"
            try
                NativeJson.write staging updated
                File.Move(staging, path, true)
                preferences <- updated
            finally
                File.Delete staging
        let update (item: Connection) = cached <- cached |> Array.map (fun current -> if current.Id = item.Id then item else current)
        let get id = validateId id; cached |> Array.find (fun item -> item.Id = id)
        let log id status =
            try
                Directory.CreateDirectory(root) |> ignore
                // No probe output or credentials are written to the log.
                File.AppendAllText(Path.Combine(root, "profile.log"), $"{DateTimeOffset.UtcNow:O} {id} {status}{Environment.NewLine}")
            with
            | :? IOException as error -> Trace.TraceError($"Profile log: {error.Message}")
            | :? UnauthorizedAccessException as error -> Trace.TraceError($"Profile log: {error.Message}")
        let attempt id action =
            validateId id
            try action ()
            with error ->
                let item = get id
                update { item with Status = (if item.Status = "unavailable" then "unavailable" else "error"); Detail = error.Message }
                log id $"error ({error.GetType().Name})"
                reraise ()
        let probe id =
            let old = get id
            let executable = discover id
            let item = { old with Executable = executable; Status = "not-checked" }
            update item
            if executable = "" then
                if id = "wsl" then distributions <- [||]
                update { item with Status = "unavailable"; Detail = "CLI executable not found. Nothing was installed or started." }
                false
            else
                let info = probeStartInfo executable (if id = "wsl" then [| "--list"; "--quiet" |] else [| "--version" |])
                if id = "wsl" then info.StandardOutputEncoding <- Encoding.Unicode; info.StandardErrorEncoding <- Encoding.Unicode
                let output = runProbe 10000 info
                if id = "wsl" then
                    distributions <- parseDistributions output
                    update { item with Status = if distributions.Length = 0 then "unavailable" else "available"
                                       Detail = $"{distributions.Length} installed WSL distributions. No distribution was started." }
                    distributions.Length > 0
                else
                    if String.IsNullOrWhiteSpace output then invalidOp "The CLI version probe returned no version."
                    let firstLine = (output.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)[0]).TrimEnd('.')
                    let boundary =
                        if id = "workiq" then "Authentication and EULA consent are managed by WorkIQ; neither was checked or accepted."
                        else "Authentication is managed by the CLI; sign-in was not checked."
                    update { item with Status = "available"; Detail = $"Version: {firstLine}. {boundary}" }
                    true

        member _.Snapshot(screenshots: string) =
            { UserName = Environment.UserName; DisplayName = Environment.UserName; UserProfile = userProfile ()
              OneDriveRoot = folders.OneDriveRoot; FolderMode = folders.Mode
              Folders = [| { Key = "documents"; Label = "Documents / projects"; Path = folders.Documents }
                           { Key = "pictures"; Label = "Screenshots / captures"; Path = folders.Pictures }
                           { Key = "videos"; Label = "Recordings"; Path = folders.Videos }
                           { Key = "screenshots"; Label = "Screenshot gallery"; Path = screenshots } |]
              Connections = cached; WslDistributions = distributions
              SelectedWslDistribution = preferences.SelectedWslDistribution }

        member _.Refresh() =
            let failures = ResizeArray<string>()
            for id, _ in connections do
                try attempt id (fun () -> probe id |> ignore)
                with error -> failures.Add($"{id}: {error.Message}")
            if failures.Count > 0 then invalidOp (String.Join(Environment.NewLine, failures))
            "Profile refreshed. Availability is local only; CLI authentication was not checked."

        member _.Connect(id, requestedDistribution) =
            attempt id (fun () ->
                if not (probe id) then invalidOp (get id).Detail
                let chosen =
                    if id = "wsl" then
                        let chosen = selectDistribution distributions requestedDistribution preferences.SelectedWslDistribution
                        let info = probeStartInfo (get id).Executable [| "--distribution"; chosen; "--exec"; "/bin/true" |]
                        info.StandardOutputEncoding <- Encoding.Unicode
                        info.StandardErrorEncoding <- Encoding.Unicode
                        runProbe 15000 info |> ignore
                        chosen
                    else preferences.SelectedWslDistribution
                save { EnabledConnections = Array.append preferences.EnabledConnections [| id |] |> Array.distinct
                       SelectedWslDistribution = chosen }
                let item = get id
                let detail =
                    if id = "wsl" then $"Local WSL adapter enabled; /bin/true succeeded in '{chosen}'."
                    else $"Local adapter enabled. {item.Detail} No cloud request was made."
                update { item with Status = "connected"; Enabled = true; Detail = detail }
                log id "connected-local-adapter"
                detail)

        member _.Disconnect(id) =
            let item = get id
            save { preferences with EnabledConnections = preferences.EnabledConnections |> Array.filter ((<>) id) }
            let detail = "Yumlog integration disabled. CLI sign-ins, WSL distributions and global services were left unchanged."
            update { item with Enabled = false; Status = (if item.Executable = "" then "unavailable" else "not-checked"); Detail = detail }
            log id "disconnected-local-adapter"
            detail

        member _.Open(id, requestedDistribution) =
            attempt id (fun () ->
                let executable = discover id
                if executable = "" then invalidOp "CLI executable not found. Install it separately, then refresh."
                let chosen =
                    if id = "wsl" then
                        if not (probe id) then invalidOp (get id).Detail
                        selectDistribution distributions requestedDistribution preferences.SelectedWslDistribution
                    else ""
                // Fixed terminal script only. The executable and validated distro are passed as data, not shell text.
                let command =
                    if id = "wsl" then "& $env:YUMLOG_PROFILE_EXEC --distribution $env:YUMLOG_PROFILE_DISTRO"
                    elif isShim executable then
                        if id = "workiq" then "& $env:ComSpec /d /s /v:off /c '\"\"%YUMLOG_PROFILE_EXEC%\" --help\"'"
                        else "& $env:ComSpec /d /s /v:off /c '\"\"%YUMLOG_PROFILE_EXEC%\"\"'"
                    elif id = "workiq" then "& $env:YUMLOG_PROFILE_EXEC --help"
                    else "& $env:YUMLOG_PROFILE_EXEC"
                let info = ProcessStartInfo(systemExecutable @"WindowsPowerShell\v1.0\powershell.exe",
                                            UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = userProfile ())
                for argument in [| "-NoLogo"; "-NoProfile"; "-NoExit"; "-EncodedCommand"; Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) |] do
                    info.ArgumentList.Add argument
                info.Environment["YUMLOG_PROFILE_EXEC"] <- executable
                info.Environment["YUMLOG_PROFILE_DISTRO"] <- chosen
                info.Environment["PATH"] <- (Path.GetDirectoryName executable |> nonNull) + string Path.PathSeparator + environment "PATH"
                use terminal = Process.Start(info) |> nonNull
                if id = "wsl" then save { preferences with SelectedWslDistribution = chosen }
                log id "interactive-terminal-opened"
                "Opened a visible terminal. You control authentication and any CLI consent; refresh afterward.")

        member _.Folder(key, screenshots) =
            match key with
            | "documents" -> folders.Documents
            | "pictures" -> folders.Pictures
            | "videos" -> folders.Videos
            | "screenshots" -> screenshots
            | _ -> invalidArg "folderKey" "Unknown profile folder."
