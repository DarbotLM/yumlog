namespace Wingen.Image.Cli

open System
open System.IO
open System.Reflection
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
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
                let configurationBuilder =
                    ConfigurationBuilder()
                        .SetBasePath(AppContext.BaseDirectory)
                        .AddJsonFile("appsettings.json", optional = true, reloadOnChange = false)
                        .AddEnvironmentVariables()
                let initialConfiguration = configurationBuilder.Build()
                let settings = initialConfiguration["settings"] |> Option.ofObj |> Option.defaultValue ""
                if not (String.IsNullOrWhiteSpace(settings)) then
                    configurationBuilder
                        .AddJsonFile(Path.GetFullPath(settings), optional = false, reloadOnChange = false)
                        .AddEnvironmentVariables()
                    |> ignore
                let configuration = configurationBuilder.Build()
                let provision =
                    configuration.GetValue("WingenImage:EnableProvisioning", false)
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
                            if not provision then
                                raise (
                                    InvalidOperationException(
                                        "Windows model provisioning is disabled by the operator (WingenImage:EnableProvisioning)."))
                            return! WingenImageRuntime.ProvisionJsonAsync(options["--feature"], token)
                        | _ ->
                            let optionOrConfiguration
                                (optionKey: string)
                                (configurationKey: string)
                                (fallback: string)
                                =
                                match options.TryGetValue(optionKey) with
                                | true, value -> value
                                | _ ->
                                    configuration[configurationKey]
                                    |> Option.ofObj
                                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                                    |> Option.defaultValue fallback
                            if options.ContainsKey("--provision-windows-models") && not provision then
                                raise (
                                    InvalidOperationException(
                                        "Automatic Windows model provisioning is disabled by the operator (WingenImage:EnableProvisioning)."))
                            let request = ImageRequest()
                            request.InputPath <-
                                if options.ContainsKey("--input") then options["--input"] else ""
                            request.OmniParserEndpoint <-
                                optionOrConfiguration
                                    "--omniparser"
                                    "WingenImage:OmniParserEndpoint"
                                    "http://127.0.0.1:9157"
                            request.LocalModelEndpoint <-
                                optionOrConfiguration
                                    "--local-endpoint"
                                    "WingenImage:LocalModelEndpoint"
                                    "http://127.0.0.1:8004"
                            request.LocalModel <-
                                optionOrConfiguration
                                    "--local-model"
                                    "WingenImage:LocalModel"
                                    "winlm-local"
                            request.EnableOmniParser <-
                                configuration.GetValue("WingenImage:EnableOmniParser", true)
                                && not (options.ContainsKey("--no-omni"))
                            request.EnableLocalReview <-
                                configuration.GetValue("WingenImage:EnableLocalReview", true)
                                && not (options.ContainsKey("--no-review"))
                            request.ProvisionWindowsModels <-
                                options.ContainsKey("--provision-windows-models")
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
