namespace Yumlog.Native

open System
open System.Diagnostics
open System.IO
open System.Net.Http
open System.Threading
open System.Windows.Forms

module Program =
    let private runNpuEmulator () =
        let endpoint = "http://127.0.0.1:5118/npu-emulator"
        try
            use client = new HttpClient(Timeout = TimeSpan.FromSeconds(3.0))
            client.GetAsync("http://127.0.0.1:5118/health").GetAwaiter().GetResult().EnsureSuccessStatusCode()
            |> ignore
            Process.Start(ProcessStartInfo(FileName = endpoint, UseShellExecute = true)) |> ignore
            0
        with error ->
            Console.Error.WriteLine($"Yumlog APIM must be running on 5118 before opening the NPU Emulator: {error.Message}")
            1

    [<STAThread; EntryPoint>]
    let main argv =
        try
            if argv |> Array.contains "--apim" || argv |> Array.contains "--acp" then
                ApimHost.run argv
            elif argv |> Array.contains "--npu-emulator" then
                runNpuEmulator ()
            else
                let mutable createdNew = false
                use instanceMutex = new Mutex(true, @"Local\DarbotLabs.Yumlog.Native", &createdNew)
                if not createdNew then
                    MessageBox.Show("Yumlog Native is already running.", "Yumlog Native", MessageBoxButtons.OK, MessageBoxIcon.Information)
                    |> ignore
                    0
                else
                    AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> ChildProcesses.killAll())
                    try
                        WinAppRuntime.tryInitialize() |> ignore
                        NativeUi.run argv
                        ChildProcesses.killAll()
                        WinAppRuntime.shutdown()
                        0
                    with ex ->
                        ChildProcesses.killAll()
                        WinAppRuntime.shutdown()
                        MessageBox.Show(ex.Message, "Yumlog Native could not start", MessageBoxButtons.OK, MessageBoxIcon.Error)
                        |> ignore
                        1
        with ex ->
            Console.Error.WriteLine(ex.Message)
            1
