namespace Wingen.Image.Cli

open System
open System.Reflection
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Wingen.Image

[<AbstractClass; Sealed>]
type internal Program private () =
    static member Parse(args: string array) =
        WingenImageCommandLine.Parse(args)

[<AbstractClass; Sealed>]
type WingenImageCli private () =
    static member RunAsync(args: string array, token: CancellationToken) : Task<int> =
        task {
            Console.OutputEncoding <- UTF8Encoding(false)
            try
                let command, options = WingenImageCommandLine.Parse(args)
                let! output =
                    task {
                        match command with
                        | "version" ->
                            return
                                Json.Write(
                                    box
                                        {| name = "wingen.image"
                                           version =
                                               Assembly
                                                   .GetExecutingAssembly()
                                                   .GetName()
                                                   .Version
                                               |> Option.ofObj
                                               |> Option.map (fun version -> version.ToString(3))
                                               |> Option.toObj
                                           schema = "urn:wingen.image:version:v1" |})
                        | "selftest" -> return! WingenImageSelfTest.RunAsync(token)
                        | "eval" -> return ImageEvaluation.Run(options)
                        | "provision" ->
                            return! WingenImageRuntime.ProvisionJsonAsync(options["--feature"], token)
                        | _ ->
                            let request =
                                ImageRequest(
                                    InputPath =
                                        (if options.ContainsKey("--input") then
                                             options["--input"]
                                         else
                                             ""),
                                    OmniParserEndpoint =
                                        (if options.ContainsKey("--omniparser") then
                                             options["--omniparser"]
                                         else
                                             "http://127.0.0.1:9157"),
                                    LocalModelEndpoint =
                                        (if options.ContainsKey("--local-endpoint") then
                                             options["--local-endpoint"]
                                         else
                                             "http://127.0.0.1:8004"),
                                    LocalModel =
                                        (if options.ContainsKey("--local-model") then
                                             options["--local-model"]
                                         else
                                             "winlm-local"),
                                    EnableOmniParser = not (options.ContainsKey("--no-omni")),
                                    EnableLocalReview = not (options.ContainsKey("--no-review")),
                                    ProvisionWindowsModels =
                                        options.ContainsKey("--provision-windows-models"))
                            if options.ContainsKey("--out") then
                                request.OutputDirectory <- options["--out"]
                            if options.ContainsKey("--grid-cell-size") then
                                request.GridCellSize <-
                                    WingenImageCommandLine.GridCellSize(options["--grid-cell-size"])
                            return!
                                if command = "status" then
                                    WingenImageRuntime.StatusJsonAsync(request, token)
                                else
                                    WingenImageRuntime.AnalyzeJsonAsync(request, token)
                    }
                Console.Out.WriteLine(output)
                use document = JsonDocument.Parse(output)
                let mutable status = Unchecked.defaultof<JsonElement>
                if document.RootElement.TryGetProperty("status", &status) then
                    match status.GetString() with
                    | "failed" -> return 1
                    | "partial" -> return 2
                    | _ -> return 0
                else
                    return 0
            with error ->
                Console.Error.WriteLine(error.Message)
                Console.Out.WriteLine(
                    Json.Write(
                        box
                            {| schema = "urn:wingen.image:error:v1"
                               status = "failed"
                               error =
                                   {| ``type`` = error.GetType().Name
                                      message = error.Message |} |}))
                return if error :? ArgumentException then 64 else 1
        }

    static member RunAsync(args: string array) =
        WingenImageCli.RunAsync(args, CancellationToken.None)
