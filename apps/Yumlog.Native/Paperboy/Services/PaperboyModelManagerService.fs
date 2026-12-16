namespace Paperboy.Desktop.Services

open System
open System.Diagnostics
open System.Text
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

[<CLIMutable>]
type FoundryCliResult =
    { ExitCode: int
      Output: string
      Error: string }

[<Sealed>]
type PaperboyModelManagerService() =
    member val CliPath = "foundry" with get, set
    member val Device = "Auto" with get, set

    member this.ModelInfoAsync(model: string, ?cancellationToken: CancellationToken) =
        let cancellationToken = defaultArg cancellationToken CancellationToken.None
        this.RunFoundryAsync([| "model"; "info"; model |], cancellationToken)

    member this.DownloadModelAsync(model: string, ?cancellationToken: CancellationToken) =
        let cancellationToken = defaultArg cancellationToken CancellationToken.None
        this.RunFoundryAsync([| "model"; "download"; model; "--device"; this.Device |], cancellationToken)

    member this.LoadModelAsync(model: string, ?cancellationToken: CancellationToken) =
        let cancellationToken = defaultArg cancellationToken CancellationToken.None
        this.RunFoundryAsync([| "model"; "load"; model; "--device"; this.Device |], cancellationToken)

    member this.RunPromptAsync(model: string, prompt: string, ?cancellationToken: CancellationToken) =
        let cancellationToken = defaultArg cancellationToken CancellationToken.None
        this.RunFoundryAsync([| "model"; "run"; model; "--device"; this.Device; "--retain"; "--prompt"; prompt |], cancellationToken)

    member this.CacheListAsync(?cancellationToken: CancellationToken) =
        let cancellationToken = defaultArg cancellationToken CancellationToken.None
        this.RunFoundryAsync([| "cache"; "list" |], cancellationToken)

    member this.CacheLocationAsync(?cancellationToken: CancellationToken) =
        let cancellationToken = defaultArg cancellationToken CancellationToken.None
        this.RunFoundryAsync([| "cache"; "location" |], cancellationToken)

    member _.IsCached(cacheOutput: string, model: string) =
        cacheOutput.Contains(model, StringComparison.OrdinalIgnoreCase)

    member _.ParseCacheLocation(output: string) =
        let ``match`` = Regex.Match(output, @"Cache directory path:\s*(?<path>.+)$", RegexOptions.Multiline)
        if ``match``.Success then ``match``.Groups["path"].Value.Trim() else ""

    member _.CleanModelResponse(output: string) =
        let lines =
            output.Replace("\r\n", "\n").Split('\n')
            |> Array.map (fun line -> line.Trim())
            |> Array.filter (fun line -> not (String.IsNullOrWhiteSpace(line)))
            |> Array.filter (fun line -> not (Regex.IsMatch(line, @"^\[\d{2}:\d{2}:\d{2}\s+ERR\]\s+Failed to process model #0 on page \d+\.?$")))
            |> Array.filter (fun line -> not (Regex.IsMatch(line, @"^Model .+ was found in the local cache\.$", RegexOptions.IgnoreCase)))
            |> Array.filter (fun line -> not (line.Contains("Thinking", StringComparison.OrdinalIgnoreCase)))
            |> Array.filter (fun line -> not (line.Equals("🤖", StringComparison.OrdinalIgnoreCase)))

        let cleaned = String.Join(Environment.NewLine, lines).Trim()
        if String.IsNullOrWhiteSpace(cleaned) then output.Trim() else cleaned

    member private this.RunFoundryAsync(arguments: string array, cancellationToken: CancellationToken) =
        task {
            let psi = ProcessStartInfo()
            psi.FileName <- this.CliPath
            psi.UseShellExecute <- false
            psi.CreateNoWindow <- true
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.StandardOutputEncoding <- Encoding.UTF8
            psi.StandardErrorEncoding <- Encoding.UTF8

            for argument in arguments do
                psi.ArgumentList.Add(argument)

            use childProcess =
                match Process.Start(psi) with
                | null -> raise (InvalidOperationException($"Failed to start {this.CliPath}."))
                | value -> value

            let outputTask = childProcess.StandardOutput.ReadToEndAsync(cancellationToken)
            let errorTask = childProcess.StandardError.ReadToEndAsync(cancellationToken)

            do! childProcess.WaitForExitAsync(cancellationToken)

            let! output = outputTask
            let! error = errorTask

            return
                { ExitCode = childProcess.ExitCode
                  Output = output
                  Error = error }
        }
