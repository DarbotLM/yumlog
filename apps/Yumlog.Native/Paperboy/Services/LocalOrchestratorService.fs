namespace Paperboy.Desktop.Services

open System
open System.Collections.Generic
open System.IO

[<CLIMutable>]
type OrchestratorEndpoint =
    { Name: string
      Path: string
      Kind: string }

[<Sealed>]
type LocalOrchestratorService() =
    static member private CandidateRoots() =
        let configured =
            [|
                Environment.GetEnvironmentVariable("DLM_LIB_ROOT")
                Environment.GetEnvironmentVariable("YUMLOG_DLM_LIB")
                @"E:\dlm-lib"
                @"D:\dlm-lib"
                @"G:\dlm-lib"
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DarbotLabs", "Yumlog", "dlm-lib")
                @"E:\dayourbot"
                @"D:\dayourbot"
            |]

        configured
        |> Array.choose (function
            | null -> None
            | value when String.IsNullOrWhiteSpace(value) -> None
            | value -> Some value)
        |> Array.map (fun value ->
            if String.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(value)), "dlm-lib", StringComparison.OrdinalIgnoreCase)
               || value.Contains("dayourbot", StringComparison.OrdinalIgnoreCase) then
                Path.GetFullPath(value)
            else
                Path.GetFullPath(Path.Combine(value, "dlm-lib")))
        |> fun values ->
            let seen = HashSet<string>(StringComparer.OrdinalIgnoreCase)
            values |> Array.filter seen.Add

    member _.Discover() =
        let endpoints = ResizeArray<OrchestratorEndpoint>()

        for root in LocalOrchestratorService.CandidateRoots() do
            if Directory.Exists(root) then
                let mcpServer = Path.Combine(root, "mcp-server.js")
                let stdioBridge = Path.Combine(root, "mcp-stdio-bridge.js")
                let psLauncher = Directory.EnumerateFiles(root, "*.ps1", SearchOption.TopDirectoryOnly) |> Seq.tryHead

                if File.Exists(mcpServer) then
                    endpoints.Add(
                        { Name = Path.GetFileName(root)
                          Path = mcpServer
                          Kind = "mcp-server" }
                    )

                if File.Exists(stdioBridge) then
                    endpoints.Add(
                        { Name = Path.GetFileName(root)
                          Path = stdioBridge
                          Kind = "stdio-bridge" }
                    )

                match psLauncher with
                | Some launcher ->
                    endpoints.Add(
                        { Name = Path.GetFileName(root)
                          Path = launcher
                          Kind = "powershell" }
                    )
                | None -> ()

        endpoints
        |> Seq.groupBy (fun endpoint -> endpoint.Path.ToUpperInvariant())
        |> Seq.map (fun (_, group) -> Seq.head group)
        |> Seq.toArray
