namespace Paperboy.Desktop.Capabilities

open System
open System.Diagnostics
open System.IO
open System.Net.Http
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

[<Sealed>]
type PaperboyCapabilityInvoker() =
    static let maxCapturedCharacters = 200000
    static let http = new HttpClient()
    static let bodyOptions = JsonSerializerOptions(WriteIndented = false)
    static let tokenPattern = Regex(@"\{\{\s*(?<name>[A-Za-z0-9_.-]+)\s*\}\}", RegexOptions.CultureInvariant)

    member this.InvokeAsync(entry: PaperboyCapabilityEntry, arguments: JsonObject | null) =
        this.InvokeAsync(entry, arguments, Nullable<int>(), CancellationToken.None)

    member this.InvokeAsync(
        entry: PaperboyCapabilityEntry,
        arguments: JsonObject | null,
        timeoutSecondsOverride: Nullable<int>
    ) =
        this.InvokeAsync(entry, arguments, timeoutSecondsOverride, CancellationToken.None)

    member _.InvokeAsync(
        entry: PaperboyCapabilityEntry,
        arguments: JsonObject | null,
        timeoutSecondsOverride: Nullable<int>,
        cancellationToken: CancellationToken
    ) : Task<PaperboyCapabilityInvocationResult> =
        task {
            if isNull (box entry) then
                raise (ArgumentNullException("entry"))

            let arguments =
                match arguments with
                | null -> JsonObject()
                | value -> value

            let descriptor =
                match entry.Descriptor with
                | null ->
                    raise (
                        InvalidOperationException(
                            $"Capability '{entry.Id}' has no invocable descriptor."
                        )
                    )
                | value -> value

            if not entry.Invocable then
                raise (InvalidOperationException($"Capability '{entry.Id}' is not invocable. {entry.InvocationNote}"))

            let timeoutSeconds =
                if
                    timeoutSecondsOverride.HasValue
                    && timeoutSecondsOverride.Value > 0
                    && timeoutSecondsOverride.Value <= 900
                then
                    timeoutSecondsOverride.Value
                else
                    descriptor.TimeoutSeconds

            use timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            timeout.CancelAfter(TimeSpan.FromSeconds(float timeoutSeconds))

            let stopwatch = Stopwatch.StartNew()

            try
                if String.Equals(descriptor.Transport, PaperboyCapabilityTransports.Http, StringComparison.OrdinalIgnoreCase) then
                    return! PaperboyCapabilityInvoker.InvokeHttpAsync(entry, descriptor, arguments, stopwatch, timeout.Token)
                else
                    return! PaperboyCapabilityInvoker.InvokeProcessAsync(entry, descriptor, arguments, stopwatch, timeout.Token)
            with :? OperationCanceledException when not cancellationToken.IsCancellationRequested ->
                return PaperboyCapabilityInvoker.Failure(entry, descriptor, stopwatch, $"Capability '{entry.Id}' timed out after {timeoutSeconds} second(s).")
        }

    static member private Failure(
        entry: PaperboyCapabilityEntry,
        descriptor: PaperboyCapabilityDescriptor,
        stopwatch: Stopwatch,
        message: string
    ) =
        stopwatch.Stop()

        { CapabilityId = entry.Id
          ExtensionId = entry.ExtensionId
          Transport = descriptor.Transport
          Success = false
          ExitCode = Nullable()
          StatusCode = Nullable()
          Output = ""
          Error = message
          DurationMs = stopwatch.Elapsed.TotalMilliseconds
          Command = descriptor.Command
          Url = descriptor.Url }

    static member private InvokeProcessAsync(
        entry: PaperboyCapabilityEntry,
        descriptor: PaperboyCapabilityDescriptor,
        arguments: JsonObject,
        stopwatch: Stopwatch,
        cancellationToken: CancellationToken
    ) =
        task {
            let command =
                PaperboyCapabilityInvoker.Substitute(
                    descriptor.Command |> Option.ofObj |> Option.defaultValue "",
                    arguments,
                    entry.Id
                )
            let workingDirectory = PaperboyCapabilityInvoker.ResolveWorkingDirectory(entry, descriptor, arguments)

            let startInfo = ProcessStartInfo()
            startInfo.FileName <- command
            startInfo.UseShellExecute <- false
            startInfo.CreateNoWindow <- true
            startInfo.RedirectStandardOutput <- true
            startInfo.RedirectStandardError <- true
            startInfo.StandardOutputEncoding <- Encoding.UTF8
            startInfo.StandardErrorEncoding <- Encoding.UTF8
            startInfo.WorkingDirectory <- workingDirectory

            for argument in descriptor.Args do
                startInfo.ArgumentList.Add(PaperboyCapabilityInvoker.Substitute(argument, arguments, entry.Id))

            match PaperboyCapabilityInvoker.TryStart(startInfo) with
            | None ->
                return PaperboyCapabilityInvoker.Failure(entry, descriptor, stopwatch, $"Capability '{entry.Id}' could not start '{command}'. Ensure the command is installed and on PATH.")
            | Some childProcess ->
                use childProcess = childProcess
                let outputTask = childProcess.StandardOutput.ReadToEndAsync(cancellationToken)
                let errorTask = childProcess.StandardError.ReadToEndAsync(cancellationToken)

                try
                    do! childProcess.WaitForExitAsync(cancellationToken)
                with :? OperationCanceledException as ex ->
                    PaperboyCapabilityInvoker.TryKill(childProcess)
                    raise ex

                let! output = outputTask
                let! error = errorTask
                stopwatch.Stop()

                return
                    { CapabilityId = entry.Id
                      ExtensionId = entry.ExtensionId
                      Transport = descriptor.Transport
                      Success = childProcess.ExitCode = 0
                      ExitCode = Nullable childProcess.ExitCode
                      StatusCode = Nullable()
                      Output = PaperboyCapabilityInvoker.Truncate(output)
                      Error = PaperboyCapabilityInvoker.Truncate(error)
                      DurationMs = stopwatch.Elapsed.TotalMilliseconds
                      Command = command
                      Url = null }
        }

    static member private InvokeHttpAsync(
        entry: PaperboyCapabilityEntry,
        descriptor: PaperboyCapabilityDescriptor,
        arguments: JsonObject,
        stopwatch: Stopwatch,
        cancellationToken: CancellationToken
    ) =
        task {
            let url =
                PaperboyCapabilityInvoker.Substitute(
                    descriptor.Url |> Option.ofObj |> Option.defaultValue "",
                    arguments,
                    entry.Id
                )

            let mutable uri = Unchecked.defaultof<Uri>
            if not (Uri.TryCreate(url, UriKind.Absolute, &uri)) then
                raise (InvalidOperationException($"Capability '{entry.Id}' resolved to an invalid URL '{url}'."))

            let methodName =
                match descriptor.Method with
                | null -> "GET"
                | value when String.IsNullOrWhiteSpace(value) -> "GET"
                | value -> value.Trim().ToUpperInvariant()

            let method = HttpMethod(methodName)
            use request = new HttpRequestMessage(method, uri)

            if not (isNull (box descriptor.Headers)) then
                for header in descriptor.Headers do
                    request.Headers.TryAddWithoutValidation(
                        PaperboyCapabilityInvoker.Substitute(header.Key, arguments, entry.Id),
                        PaperboyCapabilityInvoker.Substitute(header.Value, arguments, entry.Id)
                    )
                    |> ignore

            if method <> HttpMethod.Get && method <> HttpMethod.Head then
                request.Content <- new StringContent(arguments.ToJsonString(bodyOptions), Encoding.UTF8, "application/json")

            try
                use! response = http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                let! body = response.Content.ReadAsStringAsync(cancellationToken)
                stopwatch.Stop()

                return
                    { CapabilityId = entry.Id
                      ExtensionId = entry.ExtensionId
                      Transport = descriptor.Transport
                      Success = response.IsSuccessStatusCode
                      ExitCode = Nullable()
                      StatusCode = Nullable(int response.StatusCode)
                      Output = PaperboyCapabilityInvoker.Truncate(body)
                      Error = if response.IsSuccessStatusCode then "" else $"HTTP {int response.StatusCode} {response.ReasonPhrase}"
                      DurationMs = stopwatch.Elapsed.TotalMilliseconds
                      Command = null
                      Url = uri.ToString() }
            with :? HttpRequestException as ex ->
                return PaperboyCapabilityInvoker.Failure(entry, descriptor, stopwatch, $"Capability '{entry.Id}' could not reach {uri}: {ex.Message}")
        }

    static member private TryStart(startInfo: ProcessStartInfo) : Process option =
        try
            Process.Start(startInfo) |> Option.ofObj
        with
        | :? System.ComponentModel.Win32Exception -> None
        | :? InvalidOperationException -> None
        | :? PlatformNotSupportedException -> None

    static member private ResolveWorkingDirectory(entry: PaperboyCapabilityEntry, descriptor: PaperboyCapabilityDescriptor, arguments: JsonObject) =
        if String.IsNullOrWhiteSpace(descriptor.WorkingDirectory) then
            if String.IsNullOrWhiteSpace(entry.ManifestDirectory) then AppContext.BaseDirectory else entry.ManifestDirectory
        else
            let candidate =
                PaperboyCapabilityInvoker.Substitute(
                    descriptor.WorkingDirectory |> Option.ofObj |> Option.defaultValue "",
                    arguments,
                    entry.Id
                )
            let baseDirectory = if String.IsNullOrWhiteSpace(entry.ManifestDirectory) then AppContext.BaseDirectory else entry.ManifestDirectory
            Path.GetFullPath(if Path.IsPathRooted(candidate) then candidate else Path.Combine(baseDirectory, candidate))

    static member Substitute(template: string, arguments: JsonObject, capabilityId: string) =
        if String.IsNullOrEmpty(template) || not (template.Contains("{{", StringComparison.Ordinal)) then
            template
        else
            tokenPattern.Replace(
                template,
                MatchEvaluator(fun matched ->
                    let name = matched.Groups["name"].Value
                    let mutable node: JsonNode | null = null

                    match arguments.TryGetPropertyValue(name, &node), node with
                    | false, _
                    | true, null ->
                        raise (ArgumentException($"Capability '{capabilityId}' requires argument '{name}'."))
                    | true, nodeValue ->
                        let currentNode: JsonNode =
                            match nodeValue with
                            | null ->
                                raise (ArgumentException($"Capability '{capabilityId}' requires argument '{name}'."))
                            | value -> value

                        match currentNode with
                        | :? JsonValue as value ->
                            let mutable text: string | null = null
                            match value.TryGetValue<string>(&text), text with
                            | true, value ->
                                match value with
                                | null -> currentNode.ToJsonString(bodyOptions)
                                | text -> text
                            | false, _ -> currentNode.ToJsonString(bodyOptions)
                        | _ -> currentNode.ToJsonString(bodyOptions))
            )

    static member private Truncate(value: string) =
        if String.IsNullOrEmpty(value) || value.Length <= maxCapturedCharacters then
            value
        else
            value.Substring(0, maxCapturedCharacters) + "\n… output truncated …"

    static member private TryKill(childProcess: Process) =
        try
            if not childProcess.HasExited then
                childProcess.Kill(true)
        with
        | :? InvalidOperationException -> ()
        | :? NotSupportedException -> ()
        | :? System.ComponentModel.Win32Exception -> ()
