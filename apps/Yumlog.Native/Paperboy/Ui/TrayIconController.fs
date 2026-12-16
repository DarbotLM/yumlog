namespace Paperboy.Desktop

open System
open System.Diagnostics
open System.IO
open System.Windows

[<Sealed>]
type TrayIconController(shell: IPaperboyShell) =
    let notifyIcon = new System.Windows.Forms.NotifyIcon()
    let mutable disposed = false

    let runOnUiThread (action: unit -> unit) =
        if shell.Dispatcher.CheckAccess() then
            action ()
        else
            shell.Dispatcher.Invoke(Action(action))

    let quote (value: string) =
        "\"" + value.Replace("\"", "\\\"") + "\""

    let command (text: string) (onClick: EventHandler) : System.Windows.Forms.ToolStripMenuItem =
        let item = new System.Windows.Forms.ToolStripMenuItem(text)
        item.Click.AddHandler(onClick)
        item

    let findYumlogRoot () =
        let mutable directory = Some(DirectoryInfo(AppContext.BaseDirectory))
        let mutable found: string option = None

        while directory.IsSome && found.IsNone do
            let current = directory.Value

            if
                Directory.Exists(Path.Combine(current.FullName, "launchers"))
                && Directory.Exists(Path.Combine(current.FullName, "apps"))
            then
                found <- Some current.FullName
            else
                directory <- current.Parent |> Option.ofObj

        found

    let launchPowerShell command (workingDirectory: string option) keepOpen =
        let noExit = if keepOpen then "-NoExit " else ""
        let arguments = noExit + "-NoProfile " + command

        Process.Start(
            ProcessStartInfo(
                FileName = "powershell.exe",
                Arguments = arguments,
                UseShellExecute = true,
                WorkingDirectory =
                    (workingDirectory
                     |> Option.defaultValue AppContext.BaseDirectory)
            )
        )
        |> ignore

    let showBalloon title text =
        notifyIcon.BalloonTipTitle <- title
        notifyIcon.BalloonTipText <- text
        notifyIcon.ShowBalloonTip(2500)

    let queryWindowsServiceStatus serviceName =
        try
            use serviceProcess =
                match
                    Process.Start(
                        ProcessStartInfo(
                            FileName = "sc.exe",
                            Arguments = $"query {serviceName}",
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false
                        )
                    )
                with
                | null -> raise (InvalidOperationException("sc.exe could not start."))
                | value -> value

            let output = serviceProcess.StandardOutput.ReadToEnd()
            serviceProcess.WaitForExit(2000) |> ignore

            output.Split(Environment.NewLine)
            |> Array.tryFind (fun line ->
                line.TrimStart().StartsWith("STATE", StringComparison.OrdinalIgnoreCase))
            |> function
                | Some line -> line.Trim()
                | None -> "not installed or unavailable"
        with ex ->
            $"unavailable ({ex.Message})"

    let openWidgetStudio () =
        let nativeExe = Path.Combine(AppContext.BaseDirectory, "Yumlog.Native.exe")
        let startInfo =
            ProcessStartInfo(
                FileName = nativeExe,
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory
            )

        startInfo.ArgumentList.Add("widget")
        Process.Start(startInfo) |> ignore
        showBalloon "Widget Studio" "Yumlog.Native widget launch requested."

    let launchLauncherScript scriptName successMessage =
        let script =
            findYumlogRoot ()
            |> Option.map (fun root -> Path.Combine(root, "launchers", scriptName), root)

        match script with
        | Some(path, root) when File.Exists(path) ->
            launchPowerShell ("-ExecutionPolicy Bypass -File " + quote path) (Some root) false
            showBalloon "Paperboy tray" successMessage
        | _ ->
            MessageBox.Show(
                $"Launcher script not found: {scriptName}",
                "Paperboy tray",
                MessageBoxButton.OK,
                MessageBoxImage.Warning
            )
            |> ignore

    let showMcpStatus () =
        let nativeExe = Path.Combine(AppContext.BaseDirectory, "Yumlog.Native.exe")

        let lines =
            [|
                if File.Exists(nativeExe) then
                    $"Unified MCP bridge: available via {nativeExe} paperboy-mcp"
                else
                    "Unified MCP bridge: Yumlog.Native.exe was not found in the current output"
                $"Launch command: {quote nativeExe} paperboy-mcp"
                "Tools: bundle, inspect, unpack, toss, Foundry Local, PMM, cards, APIM/ACP contracts"
            |]

        MessageBox.Show(
            String.Join(Environment.NewLine, lines),
            "Paperboy MCP status",
            MessageBoxButton.OK,
            MessageBoxImage.Information
        )
        |> ignore

    let showAcpStatus () =
        let serviceStatus = queryWindowsServiceStatus "Yumlog.APIM.Service"

        let startScript =
            findYumlogRoot ()
            |> Option.map (fun root -> Path.Combine(root, "launchers", "Start-YumlogAPIMService.ps1"))

        let lines =
            [|
                $"APIM service: {serviceStatus}"
                match startScript with
                | Some script when File.Exists(script) -> $"APIM launcher: {script}"
                | _ -> "APIM launcher: not found"
                "ACP resources:"
                "paperboy://cards"
                "paperboy://cards/schema"
                "paperboy://apim/routes"
                "paperboy://validation/status"
            |]

        MessageBox.Show(
            String.Join(Environment.NewLine, lines),
            "Paperboy ACP status",
            MessageBoxButton.OK,
            MessageBoxImage.Information
        )
        |> ignore

    let menu = new System.Windows.Forms.ContextMenuStrip()

    do
        menu.Items.Add(
            command "Open Paperboy" (EventHandler(fun _ _ -> runOnUiThread shell.ShowPaperboyWindow))
        )
        |> ignore

        menu.Items.Add(
            command "Open Widget Studio" (EventHandler(fun _ _ -> openWidgetStudio ()))
        )
        |> ignore

        menu.Items.Add(
            command "Add Yumshot to bundle (3s)" (EventHandler(fun _ _ ->
                runOnUiThread shell.AddYumshotToBundle))
        )
        |> ignore

        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator()) |> ignore

        menu.Items.Add(
            command "Start APIM Service" (EventHandler(fun _ _ ->
                launchLauncherScript
                    "Start-YumlogAPIMService.ps1"
                    "APIM service start requested."))
        )
        |> ignore

        menu.Items.Add(
            command "Stop APIM Service" (EventHandler(fun _ _ ->
                launchLauncherScript
                    "Stop-YumlogAPIMService.ps1"
                    "APIM service stop requested."))
        )
        |> ignore

        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator()) |> ignore
        menu.Items.Add(command "Show MCP status" (EventHandler(fun _ _ -> showMcpStatus ()))) |> ignore
        menu.Items.Add(command "Show ACP status" (EventHandler(fun _ _ -> showAcpStatus ()))) |> ignore
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator()) |> ignore

        menu.Items.Add(
            command "Exit Paperboy" (EventHandler(fun _ _ -> runOnUiThread shell.ShutdownApplication))
        )
        |> ignore

        notifyIcon.Text <- "Paperboy"
        notifyIcon.Icon <- System.Drawing.SystemIcons.Application
        notifyIcon.ContextMenuStrip <- menu
        notifyIcon.Visible <- true
        notifyIcon.DoubleClick.Add(fun _ -> runOnUiThread shell.ShowPaperboyWindow)

    member _.Dispose() =
        if not disposed then
            disposed <- true
            notifyIcon.Visible <- false
            notifyIcon.Dispose()

    member _.ShowBalloon(title: string, text: string) =
        showBalloon title text

    interface IDisposable with
        member this.Dispose() = this.Dispose()
