namespace Paperboy.Desktop

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Text
open System.Windows

[<Sealed>]
type PaperboyApplication() =
    inherit Application()

    let mutable mainWindow: MainWindow option = None
    let mutable widgetWindow: WidgetWindow option = None
    let mutable trayIcon: TrayIconController option = None
    let mutable reviewingYumshot = false

    let activate (window: Window) =
        if window.WindowState = WindowState.Minimized then
            window.WindowState <- WindowState.Normal

        window.Show()
        window.Activate() |> ignore

    let addYumshotToBundle () =
        Async.StartImmediate(
            async {
                if reviewingYumshot then
                    return ()

                reviewingYumshot <- true

                try
                    try
                        let startInfo =
                            ProcessStartInfo(
                                FileName = "yumshot.exe",
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                RedirectStandardOutput = true,
                                RedirectStandardError = true,
                                StandardOutputEncoding = Encoding.UTF8,
                                StandardErrorEncoding = Encoding.UTF8
                            )

                        startInfo.ArgumentList.Add("review")
                        startInfo.ArgumentList.Add("--paperboy")
                        startInfo.ArgumentList.Add("--delay")
                        startInfo.ArgumentList.Add("3")
                        startInfo.Environment["PYTHONIOENCODING"] <- "utf-8"

                        use child =
                            match Process.Start(startInfo) with
                            | null -> raise (IOException("Yumshot could not start."))
                            | value -> value

                        let outputTask = child.StandardOutput.ReadToEndAsync()
                        let errorTask = child.StandardError.ReadToEndAsync()
                        do! child.WaitForExitAsync() |> Async.AwaitTask
                        let! output = outputTask |> Async.AwaitTask
                        let! error = errorTask |> Async.AwaitTask
                        let directory = output.Trim()
                        let message = error.Trim()

                        if child.ExitCode <> 2 then
                            if child.ExitCode <> 0 || not (File.Exists(Path.Combine(directory, "yumshot.json"))) then
                                raise (
                                    IOException(
                                        if message.Length > 0 then
                                            message
                                        else
                                            "Yumshot did not return a capture."
                                    )
                                )

                            PaperboyApplication.ShowMainWindowStatic()

                            match mainWindow with
                            | Some instance -> instance.AddSources([| directory |])
                            | None -> ()
                    with
                    | :? Win32Exception as ex when ex.NativeErrorCode = 2 ->
                        MessageBox.Show(
                            "Install the Yumshot plugin CLI and put yumshot.exe on PATH, then restart Paperboy.",
                            "Add Yumshot"
                        )
                        |> ignore
                    | ex ->
                        MessageBox.Show(ex.Message, "Add Yumshot") |> ignore
                finally
                    reviewingYumshot <- false
            }
        )

    member _.MainWindow = mainWindow
    member _.WidgetWindow = widgetWindow

    member this.ShowPaperboyWindow() =
        let instance =
            match mainWindow with
            | Some value -> value
            | None ->
                let value = (new MainWindow(this)).Initialize()
                value.Window.Closed.Add(fun _ -> mainWindow <- None)
                mainWindow <- Some value
                value

        activate instance.Window

    member this.ShowWidgetWindow() =
        let instance =
            match widgetWindow with
            | Some value -> value
            | None ->
                let value = (new WidgetWindow(addYumshotToBundle)).Initialize()
                value.Window.Closed.Add(fun _ -> widgetWindow <- None)
                widgetWindow <- Some value
                value

        activate instance.Window

    member _.AddYumshotToBundle() = addYumshotToBundle ()

    member _.ShutdownApplication() =
        base.Shutdown()

    override this.OnStartup(args: StartupEventArgs) =
        this.ShutdownMode <- ShutdownMode.OnExplicitShutdown
        this.Resources <- PaperboyXaml.loadResources "App.xaml"
        base.OnStartup(args)
        trayIcon <- Some(new TrayIconController(this))
        this.ShowPaperboyWindow()
        this.ShowWidgetWindow()

    override _.OnExit(args: ExitEventArgs) =
        trayIcon |> Option.iter (fun controller -> controller.Dispose())
        base.OnExit(args)

    interface IPaperboyShell with
        member this.Dispatcher = this.Dispatcher
        member this.ShowPaperboyWindow() = this.ShowPaperboyWindow()
        member this.ShowWidgetWindow() = this.ShowWidgetWindow()
        member this.AddYumshotToBundle() = this.AddYumshotToBundle()
        member this.ShutdownApplication() = this.ShutdownApplication()

    static member private ShowMainWindowStatic() =
        match Application.Current with
        | :? PaperboyApplication as app -> app.ShowPaperboyWindow()
        | _ -> ()

module PaperboyUi =
    let launch (argv: string array) =
        let app = PaperboyApplication()
        app.Run()

    let run argv = launch argv
