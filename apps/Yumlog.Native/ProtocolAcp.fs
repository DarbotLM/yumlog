namespace Yumlog.Native

open System
open System.Collections.Concurrent
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging

module private AcpFrames =
    let readLine (reader: StreamReader) (token: CancellationToken) = task {
        let builder = StringBuilder()
        let character = Array.zeroCreate<char> 1
        let mutable reading = true
        let mutable line = None
        while reading do
            let! count = reader.ReadAsync(Memory character, token)
            if count = 0 then
                if builder.Length <> 0 then raise (ProtocolException(-32700, "Truncated ACP frame (newline required)."))
                reading <- false
            elif character[0] = '\n' then
                let value = builder.ToString().TrimEnd('\r')
                if Encoding.UTF8.GetByteCount(value) > ProtocolJson.MaxBytes then raise (ProtocolException(-32600, "ACP line exceeds 1 MiB."))
                line <- Some value
                reading <- false
            else
                builder.Append(character[0]) |> ignore
                if builder.Length > ProtocolJson.MaxBytes then raise (ProtocolException(-32600, "ACP line exceeds 1 MiB."))
        return line
    }
    let strings (configuration: IConfiguration) key = configuration.GetSection(key).Get<string array>() |> Option.ofObj |> Option.defaultValue [||]

type internal AcpConnection(runtime: IConfigurationSection, configuration: IConfiguration,
                            update: Func<JsonObject, Task>, logger: ILogger) as this =
    let pending = ConcurrentDictionary<int64, TaskCompletionSource<JsonObject>>()
    let pendingSessions = ConcurrentDictionary<int64, string>()
    let sessions = ConcurrentDictionary<string, string>(StringComparer.Ordinal)
    let prompts = ConcurrentDictionary<string, byte>(StringComparer.Ordinal)
    let writeGate = new SemaphoreSlim(1)
    let lifecycleGate = new SemaphoreSlim(1)
    let lifetime = new CancellationTokenSource()
    let processGate = obj()
    let mutable job: ProtocolRuntimeJob option = None
    let mutable child: Process option = None
    let mutable outputTask: Task = Task.CompletedTask
    let mutable errorTask: Task = Task.CompletedTask
    let mutable nextId = 0L
    let mutable disposed = 0
    let mutable initialized = false
    let mutable supportsLoad = false
    let mutable failure: ProtocolException option = None
    let mutable lastUsed = DateTimeOffset.UtcNow
    let mutable faulted = false
    let closed = Event<unit>()
    let id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))
    member _.Id = id
    member _.LastUsed = lastUsed
    member _.HasPending = not pending.IsEmpty
    member _.Faulted = faulted
    member _.Closed = closed.Publish
    member private _.Process = child |> Option.defaultWith (fun () -> invalidOp "ACP runtime has not started.")
    member private _.Deadline(token: CancellationToken) =
        let deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token)
        deadline.CancelAfter(TimeSpan.FromSeconds(float (Math.Clamp(configuration.GetValue("Acp:RequestTimeoutSeconds", 120), 1, 1800))))
        deadline
    member private _.Fail(reason: string, ?status: int) =
        let error = lock processGate (fun () ->
            match failure with
            | Some error -> error
            | None ->
                let error = ProtocolException(-32000, reason, defaultArg status 502)
                failure <- Some error
                error)
        faulted <- true
        for source in pending.Values do source.TrySetException(error) |> ignore
        error
    member private _.CloseJob() =
        lock processGate (fun () ->
            job |> Option.iter (fun value -> (value :> IDisposable).Dispose())
            job <- None)
    member private _.Kill() =
        lifetime.Cancel()
        lock processGate (fun () ->
            this.CloseJob()
            try child |> Option.iter (fun childProcess -> if not childProcess.HasExited then childProcess.Kill(true))
            with
            | :? InvalidOperationException as ex -> logger.LogDebug(ex, "ACP process termination raced with exit.")
            | :? Win32Exception as ex -> logger.LogDebug(ex, "ACP process termination raced with exit."))
    member private _.OwnedSession(args: JsonObject) =
        let sessionId = ProtocolJson.Text(args, "sessionId")
        if not (sessions.ContainsKey sessionId) then raise (ProtocolException(-32002, "Session does not belong to this ACP connection.", 404))
        sessionId
    member private _.Start() =
        let executable = runtime["Executable"]
        if String.IsNullOrWhiteSpace executable || not (Path.IsPathFullyQualified(nonNull executable))
           || not (File.Exists executable) || not ((nonNull executable).EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) then
            raise (ProtocolException(-32004, $"ACP runtime '{runtime.Key}' requires an existing absolute .exe path; no PATH lookup or shell shims are allowed.", 503))
        let executable = nonNull executable
        let cwd = runtime["WorkingDirectory"]
        let cwd = if String.IsNullOrWhiteSpace cwd then Path.GetDirectoryName executable |> nonNull else nonNull cwd
        let start = ProcessStartInfo(executable, WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
                                     RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                                     StandardInputEncoding = UTF8Encoding(false), StandardOutputEncoding = UTF8Encoding(false, true))
        for argument in AcpFrames.strings runtime "Arguments" do start.ArgumentList.Add(argument)
        start.Environment.Remove("YUMLOG_APIM_API_KEY") |> ignore
        start.Environment.Remove("Auth__ApiKey") |> ignore
        for item in runtime.GetSection("Environment").GetChildren() do start.Environment[item.Key] <- item.Value
        try
            lock processGate (fun () ->
                lifetime.Token.ThrowIfCancellationRequested()
                let ownedJob = new ProtocolRuntimeJob()
                job <- Some ownedJob
                let childProcess = Process.Start(start) |> nonNull
                child <- Some childProcess
                ownedJob.Assign(childProcess)
                childProcess.Exited.Add(fun _ -> this.CloseJob())
                childProcess.EnableRaisingEvents <- true
                outputTask <- this.ReadOutputAsync()
                errorTask <- this.DrainErrorsAsync()
                logger.LogInformation("Started allowlisted ACP runtime {Runtime}, PID {Pid}.", runtime.Key, childProcess.Id))
        with
        | :? Win32Exception as ex ->
            this.Kill()
            raise (ProtocolException(-32004, $"Could not start or contain ACP runtime '{runtime.Key}': {ex.Message}", 503))
        | :? InvalidOperationException as ex ->
            this.Kill()
            raise (ProtocolException(-32004, $"Could not start or contain ACP runtime '{runtime.Key}': {ex.Message}", 503))
    member private _.SendAsync(message: JsonObject, token: CancellationToken) = task {
        use deadline = this.Deadline token
        let mutable entered = false
        try
            try
                do! writeGate.WaitAsync(deadline.Token)
                entered <- true
                do! this.Process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), deadline.Token).WaitAsync(deadline.Token)
                do! this.Process.StandardInput.FlushAsync(deadline.Token).WaitAsync(deadline.Token)
            with
            | :? OperationCanceledException ->
                let error = this.Fail("ACP write cancelled or timed out; initialize a new connection.", 504)
                this.Kill()
                return raise error
            | ex when (ex :? IOException) || (ex :? InvalidOperationException) ->
                let error = this.Fail("ACP runtime pipe closed; initialize a new connection.")
                this.Kill()
                return raise error
        finally if entered then writeGate.Release() |> ignore
    }
    member private _.RpcAsync(method: string, parameters: JsonObject, token: CancellationToken) : Task<JsonNode> = task {
        let id = Interlocked.Increment(&nextId)
        let source = TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously)
        pending[id] <- source
        if method = "session/new" then pendingSessions[id] <- ProtocolJson.Text(parameters, "cwd")
        try
            try
                do! this.SendAsync(ProtocolJson.ObjectOf ["jsonrpc", ProtocolJson.Node "2.0"; "id", ProtocolJson.Node id;
                                                        "method", ProtocolJson.Node method; "params", parameters], token)
                let! response = source.Task.WaitAsync(token)
                match response["error"] with
                | :? JsonObject as error ->
                    raise (ProtocolException(ProtocolJson.TryValue<int> error["code"] |> Option.defaultValue -32000,
                                             ProtocolJson.TryValue<string> error["message"] |> Option.defaultValue "ACP runtime error.", 502))
                | _ -> ()
                match response["result"] with
                | :? JsonObject as result -> return result :> JsonNode
                | _ -> return raise (ProtocolException(-32000, "ACP runtime returned a non-object result.", 502))
            with
            | :? OperationCanceledException ->
                let error = this.Fail("ACP request cancelled or timed out; initialize a new connection.", 504)
                this.Kill()
                return raise error
            | ex when (ex :? IOException) || (ex :? InvalidOperationException) ->
                let error = this.Fail("ACP runtime pipe closed; initialize a new connection.")
                this.Kill()
                return raise error
        finally
            pending.TryRemove id |> ignore
            pendingSessions.TryRemove id |> ignore
            lastUsed <- DateTimeOffset.UtcNow
    }
    member private _.HandleRequestAsync(request: JsonObject, token: CancellationToken) : Task<JsonNode> = task {
        token.ThrowIfCancellationRequested()
        ProtocolJson.ValidateRequest request
        lastUsed <- DateTimeOffset.UtcNow
        let method = ProtocolJson.Text(request, "method")
        let args = ProtocolJson.Object(request, "params")
        if method <> "session/cancel" && not (request.ContainsKey "id") then return JsonObject() :> JsonNode
        else
            if method = "session/cancel" && request.ContainsKey "id" then raise (ProtocolException(-32600, "session/cancel must be a notification."))
            if method = "initialize" then
                do! lifecycleGate.WaitAsync(token)
                try
                    try
                        if initialized || child.IsSome then raise (ProtocolException(-32600, "ACP connection has already been initialized."))
                        if (ProtocolJson.TryValue<int> args["protocolVersion"]).IsNone then raise (ProtocolException(-32602, "protocolVersion must be an integer."))
                        this.Start()
                        let! result = this.RpcAsync("initialize", ProtocolJson.ObjectOf ["protocolVersion", ProtocolJson.Node 1; "clientCapabilities", JsonObject();
                                                                                      "clientInfo", ProtocolJson.Node {| name = "yumlog_acp"; version = ProtocolJson.Version |}], token)
                        if ProtocolJson.TryValue<int> result["protocolVersion"] <> Some 1 then raise (ProtocolException(-32000, "Configured runtime does not support ACP version 1."))
                        let capabilities = ProtocolJson.Object(result.AsObject(), "agentCapabilities")
                        match ProtocolJson.TryValue<bool> capabilities["loadSession"] with
                        | Some value -> supportsLoad <- value
                        | None when not (isNull capabilities["loadSession"]) -> raise (ProtocolException(-32000, "Invalid runtime loadSession capability."))
                        | _ -> ()
                        if not (isNull result["authMethods"]) && not (result["authMethods"] :? JsonArray) then raise (ProtocolException(-32000, "Invalid runtime authMethods."))
                        initialized <- true
                        let authMethods =
                            match result["authMethods"] with null -> JsonArray() :> JsonNode | value -> value.DeepClone()
                        return ProtocolJson.ObjectOf ["protocolVersion", ProtocolJson.Node 1
                                                      "agentInfo", ProtocolJson.Node {| name = "yumlog_acp"; version = ProtocolJson.Version |}
                                                      "agentCapabilities", ProtocolJson.Node {| loadSession = supportsLoad |}; "authMethods", authMethods
                                                      "_meta", ProtocolJson.ObjectOf ["yumlog.runtime", ProtocolJson.Node runtime.Key; "yumlog.loadScope", ProtocolJson.Node "connection-owned-sessions"]] :> JsonNode
                    with ex ->
                        if not initialized && child.IsSome then
                            this.Fail("ACP initialization failed.") |> ignore
                            this.Kill()
                        return raise ex
                finally lifecycleGate.Release() |> ignore
            else
                if not initialized || faulted then raise (ProtocolException(-32002, "ACP connection is not initialized or its runtime exited."))
                match method with
                | "session/new" | "session/load" ->
                    do! lifecycleGate.WaitAsync(token)
                    try
                        if sessions.Count >= 32 && method = "session/new" then raise (ProtocolException(-32000, "ACP session limit reached.", 429))
                        let cwd = ProtocolPaths.AllowedPath(ProtocolJson.Text(args, "cwd"), AcpFrames.strings configuration "Acp:AllowedWorkingDirectories", true)
                        match args["mcpServers"] with
                        | :? JsonArray as servers when servers.Count = 0 -> ()
                        | _ -> raise (ProtocolException(-32602, "mcpServers must be an empty array; client-directed processes and outbound servers are disabled."))
                        let forwarded = ProtocolJson.ObjectOf ["cwd", ProtocolJson.Node cwd; "mcpServers", JsonArray()]
                        if method = "session/load" then
                            if not supportsLoad then raise (ProtocolException(-32601, "Runtime does not support session/load."))
                            let sessionId = this.OwnedSession args
                            if not (String.Equals(sessions[sessionId], cwd, StringComparison.OrdinalIgnoreCase)) then raise (ProtocolException(-32602, "A session cannot change working directory."))
                            if not (prompts.TryAdd(sessionId, 0uy)) then raise (ProtocolException(-32600, "Cannot load a session while another turn or load is active."))
                            forwarded["sessionId"] <- ProtocolJson.Node sessionId
                            try return! this.RpcAsync(method, forwarded, token)
                            finally prompts.TryRemove sessionId |> ignore
                        else return! this.RpcAsync(method, forwarded, token)
                    finally lifecycleGate.Release() |> ignore
                | "authenticate" ->
                    return! this.RpcAsync(method, ProtocolJson.ObjectOf ["methodId", ProtocolJson.Node(ProtocolJson.Text(args, "methodId"))], token)
                | "session/prompt" | "session/cancel" ->
                    let sessionId = this.OwnedSession args
                    if method = "session/cancel" then
                        do! this.SendAsync(ProtocolJson.Node {| jsonrpc = "2.0"; method = method; ``params`` = {| sessionId = sessionId |} |} |> fun n -> n.AsObject(), token)
                        return JsonObject() :> JsonNode
                    else
                        let blocks =
                            match args["prompt"] with
                            | :? JsonArray as blocks when blocks.Count > 0 && (blocks |> Seq.forall (fun block ->
                                match block with
                                | :? JsonObject as value -> let kind = ProtocolJson.Text(value, "type") in kind = "text" || kind = "resource_link"
                                | _ -> false)) -> blocks
                            | _ -> raise (ProtocolException(-32602, "prompt must contain text or resource_link content blocks."))
                        for item in blocks do
                            let block = (nonNull item).AsObject()
                            if ProtocolJson.Text(block, "type") = "text" then ProtocolJson.Text(block, "text") |> ignore
                            else
                                ProtocolJson.Text(block, "uri") |> ignore
                                ProtocolJson.Text(block, "name") |> ignore
                        if not (prompts.TryAdd(sessionId, 0uy)) then raise (ProtocolException(-32600, "A prompt is already active for this session."))
                        try return! this.RpcAsync(method, ProtocolJson.ObjectOf ["sessionId", ProtocolJson.Node sessionId; "prompt", blocks.DeepClone()], token)
                        finally prompts.TryRemove sessionId |> ignore
                | _ -> return raise (ProtocolException(-32601, $"Unsupported ACP method: {method}"))
    }
    member _.HandleAsync(request: JsonObject, token: CancellationToken) : Task<JsonNode> = task {
        use deadline = this.Deadline token
        try return! this.HandleRequestAsync(request, deadline.Token)
        with :? OperationCanceledException ->
            let error = this.Fail("ACP request cancelled or timed out; initialize a new connection.", 504)
            this.Kill()
            return raise error
    }
    member private _.ReadOutputAsync() = task {
        try
            let mutable reading = true
            while reading do
                let! line = AcpFrames.readLine this.Process.StandardOutput lifetime.Token
                match line with
                | None -> reading <- false
                | Some line ->
                    let message = ProtocolJson.Parse line
                    if ProtocolJson.TryValue<string> message["jsonrpc"] <> Some "2.0" then raise (ProtocolException(-32000, "Runtime emitted invalid JSON-RPC."))
                    match ProtocolJson.TryValue<int64> message["id"] with
                    | Some id when isNull message["method"] ->
                        if message.ContainsKey("result") = message.ContainsKey("error") then raise (ProtocolException(-32000, "Runtime response must contain exactly one result or error."))
                        match pending.TryGetValue id with
                        | true, source ->
                            // Register ownership before the agent's next session/update frame arrives.
                            match message["result"] with
                            | :? JsonObject as result ->
                                match pendingSessions.TryRemove id with
                                | true, cwd ->
                                    let sessionId = ProtocolJson.Text(result, "sessionId")
                                    if not (sessions.TryAdd(sessionId, cwd)) then raise (ProtocolException(-32000, "Runtime reused a session ID."))
                                | _ -> ()
                            | _ -> ()
                            source.TrySetResult(message) |> ignore
                        | _ -> ()
                    | _ ->
                        ProtocolJson.ValidateRequest message
                        let method = ProtocolJson.Text(message, "method")
                        let args = ProtocolJson.Object(message, "params")
                        match method with
                        | "session/request_permission" ->
                            if not (message.ContainsKey "id") then raise (ProtocolException(-32000, "Permission request is missing its ID."))
                            let validSession = ProtocolJson.TryValue<string> args["sessionId"] |> Option.exists sessions.ContainsKey
                            let kind =
                                match args["toolCall"] with
                                | :? JsonObject as tool -> ProtocolJson.TryValue<string> tool["kind"] |> Option.defaultValue ""
                                | _ -> ""
                            let allowed = validSession && (AcpFrames.strings runtime "AllowedPermissionKinds" |> Array.contains kind)
                            let options = match args["options"] with :? JsonArray as array -> array | _ -> JsonArray()
                            let chosen = options |> Seq.tryPick (fun value ->
                                match value with
                                | :? JsonObject as item when ProtocolJson.TryValue<string> item["kind"] = Some (if allowed then "allow_once" else "reject_once") -> Some item
                                | _ -> None)
                            let outcome =
                                match chosen with
                                | None -> ProtocolJson.Node {| outcome = "cancelled" |}
                                | Some item -> ProtocolJson.Node {| outcome = "selected"; optionId = ProtocolJson.Text(item, "optionId") |}
                            do! this.SendAsync(ProtocolJson.Result(message["id"], ProtocolJson.ObjectOf ["outcome", outcome]), lifetime.Token)
                        | "session/update" ->
                            if message.ContainsKey "id" then raise (ProtocolException(-32000, "session/update must be a notification."))
                            this.OwnedSession(args) |> ignore
                            ProtocolJson.Text(ProtocolJson.Object(args, "update"), "sessionUpdate") |> ignore
                            do! update.Invoke(message).WaitAsync(lifetime.Token)
                        | _ when message.ContainsKey "id" ->
                            do! this.SendAsync(ProtocolJson.Error(message["id"], -32601, $"Client capability is disabled: {method}"), lifetime.Token)
                        | _ -> ()
            this.Fail("ACP runtime exited before responding.") |> ignore
            this.Kill()
        with
        | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
        | ex when (ex :? JsonException) || (ex :? ProtocolException) || (ex :? IOException) || (ex :? InvalidOperationException) || (ex :? DecoderFallbackException) ->
            logger.LogWarning("ACP runtime {Runtime} protocol failure ({ErrorType}).", runtime.Key, ex.GetType().Name)
            this.Fail("ACP runtime emitted invalid protocol data or disconnected.") |> ignore
            this.Kill()
    }
    member private _.DrainErrorsAsync() = task {
        try
            let buffer = Array.zeroCreate<char> 2048
            let mutable reading = true
            while reading do
                let! count = this.Process.StandardError.ReadAsync(Memory buffer, lifetime.Token)
                reading <- count <> 0
        with
        | :? OperationCanceledException when lifetime.IsCancellationRequested -> ()
        | :? IOException as ex -> logger.LogDebug(ex, "ACP stderr stream closed.")
    }
    member _.DisposeAsync() = ValueTask(task {
        if Interlocked.Exchange(&disposed, 1) = 0 then
            this.Fail("ACP connection closed.") |> ignore
            closed.Trigger()
            this.Kill()
            match child with
            | Some childProcess ->
                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2.0))
                try
                    try do! Task.WhenAll(childProcess.WaitForExitAsync(timeout.Token), outputTask, errorTask).WaitAsync(timeout.Token)
                    with :? OperationCanceledException -> logger.LogWarning("ACP runtime cleanup exceeded two seconds.")
                finally lock processGate childProcess.Dispose
            | None -> ()
    })
    interface IAsyncDisposable with
        member _.DisposeAsync() = this.DisposeAsync()

type internal AcpBridge(configuration: IConfiguration, logger: ILogger<AcpBridge>) as this =
    inherit BackgroundService()
    let connections = ConcurrentDictionary<string, AcpConnection>(StringComparer.Ordinal)
    member _.Create(runtime: string, update: Func<JsonObject, Task>) =
        lock connections (fun () ->
            if connections.Count >= 16 then raise (ProtocolException(-32000, "ACP connection limit reached.", 429))
            let section = configuration.GetSection("Acp:Runtimes").GetChildren() |> Seq.tryFind (fun section -> section.Key.Equals(runtime, StringComparison.Ordinal))
                          |> Option.defaultWith (fun () -> raise (ProtocolException(-32004, $"ACP runtime '{runtime}' is not configured. Configure Acp:Runtimes with an absolute executable and fixed arguments.", 503)))
            let connection = new AcpConnection(section, configuration, update, logger)
            connections[connection.Id] <- connection
            connection)
    member _.Get(id: string) =
        match connections.TryGetValue id with
        | true, connection -> connection
        | _ -> raise (ProtocolException(-32002, "Unknown ACP connection. Initialize a new connection.", 404))
    member _.RemoveAsync(id: string) = task {
        match connections.TryRemove id with
        | true, connection -> do! connection.DisposeAsync()
        | _ -> ()
    }
    override _.ExecuteAsync(stoppingToken: CancellationToken) = task {
        try
            while not stoppingToken.IsCancellationRequested do
                do! Task.Delay(TimeSpan.FromSeconds(30.0), stoppingToken)
                for connection in connections.Values do
                    if connection.Faulted || (not connection.HasPending && DateTimeOffset.UtcNow - connection.LastUsed > TimeSpan.FromMinutes(10.0)) then
                        do! this.RemoveAsync(connection.Id)
        with :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
    }
    member private _.StopBase(token: CancellationToken) = base.StopAsync token
    override _.StopAsync(token: CancellationToken) =
        task {
            do! Task.WhenAll(connections.Keys |> Seq.map (fun id -> this.RemoveAsync(id) :> Task))
            do! this.StopBase(token)
        }
    static member RunStdioAsync(configuration: IConfiguration, runtime: string, token: CancellationToken) = task {
        use factory = LoggerFactory.Create(fun builder -> builder.AddConsole(fun options -> options.LogToStandardErrorThreshold <- LogLevel.Trace) |> ignore)
        use bridge = new AcpBridge(configuration, factory.CreateLogger<AcpBridge>())
        use writerGate = new SemaphoreSlim(1)
        use reader = new StreamReader(Console.OpenStandardInput(), UTF8Encoding(false, true))
        use writer = new StreamWriter(Console.OpenStandardOutput(), UTF8Encoding(false), AutoFlush = true, NewLine = "\n")
        let write (message: JsonObject) = task {
            do! writerGate.WaitAsync(token)
            try do! writer.WriteLineAsync(message.ToJsonString().AsMemory(), token)
            finally writerGate.Release() |> ignore
        }
        let mutable connection: AcpConnection option = None
        let tasks = ResizeArray<Task>()
        let removeConnection () = task {
            match connection with
            | Some value -> do! bridge.RemoveAsync(value.Id)
            | None -> ()
        }
        try
            let! code = task {
                try
                    let mutable reading = true
                    while reading do
                        let! line = AcpFrames.readLine reader token
                        match line with
                        | None -> reading <- false
                        | Some line ->
                            let mutable request: JsonObject option = None
                            let mutable valid = true
                            try
                                request <- Some (ProtocolJson.Parse line)
                                ProtocolJson.ValidateRequest request.Value
                            with
                            | ex when (ex :? JsonException) || (ex :? ProtocolException) ->
                                valid <- false
                                let id = request |> Option.map (fun value -> value["id"]) |> Option.defaultValue null
                                let code = match ex with :? ProtocolException as error -> error.Code | _ -> -32700
                                do! write (ProtocolJson.Error(id, code, ex.Message))
                            if valid then
                                let request = request.Value
                                let method = ProtocolJson.Text(request, "method")
                                if method = "initialize" && connection.IsNone then
                                    try connection <- Some (bridge.Create(runtime, Func<JsonObject, Task>(fun message -> write message)))
                                    with :? ProtocolException as ex ->
                                        valid <- false
                                        do! write (ProtocolJson.Error(request["id"], ex.Code, ex.Message))
                                if valid then
                                    let target = connection
                                    let dispatch () = task {
                                        try
                                            let target = target |> Option.defaultWith (fun () -> raise (ProtocolException(-32002, "initialize must complete before session requests.")))
                                            let! result = target.HandleAsync(request, token)
                                            if request.ContainsKey "id" then do! write (ProtocolJson.Result(request["id"], result))
                                        with
                                        | ex when (ex :? ProtocolException) || (ex :? IOException) || (ex :? OperationCanceledException) ->
                                            if request.ContainsKey "id" then
                                                let code = match ex with :? ProtocolException as error -> error.Code | _ -> -32000
                                                do! write (ProtocolJson.Error(request["id"], code, ex.Message))
                                    }
                                    if method = "session/prompt" then tasks.Add(dispatch()) else do! dispatch()
                                    tasks.RemoveAll(Predicate<Task>(fun task -> task.IsCompletedSuccessfully)) |> ignore
                                    if tasks.Count > 64 then raise (ProtocolException(-32000, "Too many pending ACP requests."))
                    do! removeConnection()
                    do! Task.WhenAll(tasks)
                    return 0
                with
                | ex when (ex :? ProtocolException) || (ex :? DecoderFallbackException) ->
                    do! removeConnection()
                    do! Task.WhenAll(tasks)
                    let code = match ex with :? ProtocolException as error -> error.Code | _ -> -32700
                    do! write (ProtocolJson.Error(null, code, "Invalid or oversized ACP input frame."))
                    return 1
            }
            do! removeConnection()
            return code
        with ex ->
            do! removeConnection()
            return raise ex
    }
