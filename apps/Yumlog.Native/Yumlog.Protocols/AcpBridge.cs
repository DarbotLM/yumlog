using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Yumlog.Protocols;

public sealed class AcpBridge : BackgroundService
{
    private readonly IConfiguration configuration;
    private readonly ILogger<AcpBridge> logger;
    private readonly ConcurrentDictionary<string, AcpConnection> connections = new(StringComparer.Ordinal);
    public AcpBridge(IConfiguration configuration, ILogger<AcpBridge> logger)
    {
        this.configuration = configuration;
        this.logger = logger;
    }

    internal AcpConnection Create(string runtime, Func<JsonObject, Task> update)
    {
        lock (connections)
        {
            if (connections.Count >= 16) throw new ProtocolException(-32000, "ACP connection limit reached.", 429);
            var section = configuration.GetSection("Acp:Runtimes").GetChildren()
                .SingleOrDefault(s => s.Key.Equals(runtime, StringComparison.Ordinal))
                ?? throw new ProtocolException(-32004, $"ACP runtime '{runtime}' is not configured. Configure Acp:Runtimes with an absolute executable and fixed arguments.", 503);
            var connection = new AcpConnection(section, configuration, update, logger);
            connections[connection.Id] = connection;
            return connection;
        }
    }
    internal AcpConnection Get(string id) =>
        connections.TryGetValue(id, out var connection) ? connection : throw new ProtocolException(-32002, "Unknown ACP connection. Initialize a new connection.", 404);
    internal async Task RemoveAsync(string id)
    {
        if (connections.TryRemove(id, out var connection)) await connection.DisposeAsync();
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                foreach (var connection in connections.Values)
                    if (connection.Faulted || (!connection.HasPending && DateTimeOffset.UtcNow - connection.LastUsed > TimeSpan.FromMinutes(10)))
                        await RemoveAsync(connection.Id);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await Task.WhenAll(connections.Keys.Select(RemoveAsync));
        await base.StopAsync(cancellationToken);
    }

    public static async Task<int> RunStdioAsync(IConfiguration configuration, string runtime, CancellationToken token)
    {
        using var factory = LoggerFactory.Create(b => b.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace));
        using var bridge = new AcpBridge(configuration, factory.CreateLogger<AcpBridge>());
        using var writerGate = new SemaphoreSlim(1);
        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
        await using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        async Task Write(JsonObject message)
        {
            await writerGate.WaitAsync(token);
            try { await writer.WriteLineAsync(message.ToJsonString().AsMemory(), token); }
            finally { writerGate.Release(); }
        }
        AcpConnection? connection = null;
        var tasks = new List<Task>();
        try
        {
            while (await AcpConnection.ReadLineAsync(reader, token) is { } line)
            {
                JsonObject? request = null;
                try { request = ProtocolJson.Parse(line); ProtocolJson.ValidateRequest(request); }
                catch (Exception ex) when (ex is JsonException or ProtocolException)
                {
                    await Write(ProtocolJson.Error(request?["id"], ex is ProtocolException p ? p.Code : -32700, ex.Message));
                    continue;
                }
                if (ProtocolJson.Text(request, "method") == "initialize")
                {
                    try { connection ??= bridge.Create(runtime, Write); }
                    catch (ProtocolException ex) { await Write(ProtocolJson.Error(request["id"], ex.Code, ex.Message)); continue; }
                }
                var target = connection;
                async Task Dispatch()
                {
                    try
                    {
                        if (target is null) throw new ProtocolException(-32002, "initialize must complete before session requests.");
                        var result = await target.HandleAsync(request, token);
                        if (request.ContainsKey("id")) await Write(ProtocolJson.Result(request["id"], result));
                    }
                    catch (Exception ex) when (ex is ProtocolException or IOException or OperationCanceledException)
                    {
                        if (request.ContainsKey("id")) await Write(ProtocolJson.Error(request["id"], ex is ProtocolException p ? p.Code : -32000, ex.Message));
                    }
                }
                // Initialization must finish before reading pipelined session calls; prompts remain
                // concurrent so a subsequent session/cancel notification can interrupt them.
                if (ProtocolJson.Text(request, "method") == "session/prompt") tasks.Add(Dispatch());
                else await Dispatch();
                tasks.RemoveAll(t => t.IsCompletedSuccessfully);
                if (tasks.Count > 64) throw new ProtocolException(-32000, "Too many pending ACP requests.");
            }
            if (connection is not null) await bridge.RemoveAsync(connection.Id);
            await Task.WhenAll(tasks);
            return 0;
        }
        catch (Exception ex) when (ex is ProtocolException or DecoderFallbackException)
        {
            if (connection is not null) await bridge.RemoveAsync(connection.Id);
            await Task.WhenAll(tasks);
            await Write(ProtocolJson.Error(null, ex is ProtocolException p ? p.Code : -32700, "Invalid or oversized ACP input frame."));
            return 1;
        }
        finally
        {
            if (connection is not null) await bridge.RemoveAsync(connection.Id);
        }
    }
}

internal sealed class AcpConnection : IAsyncDisposable
{
    private readonly IConfigurationSection runtime;
    private readonly IConfiguration configuration;
    private readonly Func<JsonObject, Task> update;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> pending = new();
    private readonly ConcurrentDictionary<long, string> pendingSessions = new();
    private readonly ConcurrentDictionary<string, string> sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> prompts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim writeGate = new(1);
    private readonly SemaphoreSlim lifecycleGate = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object processGate = new();
    private RuntimeJob? job;
    private Process? process;
    private Task? outputTask;
    private Task? errorTask;
    private long nextId;
    private int disposed;
    private bool initialized;
    private bool supportsLoad;
    private ProtocolException? failure;
    public string Id { get; } = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    public DateTimeOffset LastUsed { get; private set; } = DateTimeOffset.UtcNow;
    public bool HasPending => !pending.IsEmpty;
    public bool Faulted { get; private set; }
    public event Action? Closed;

    public AcpConnection(IConfigurationSection runtime, IConfiguration configuration, Func<JsonObject, Task> update, ILogger logger)
    {
        this.runtime = runtime;
        this.configuration = configuration;
        this.update = update;
        this.logger = logger;
    }
    public async Task<JsonNode> HandleAsync(JsonObject request, CancellationToken token)
    {
        using var deadline = Deadline(token);
        try { return await HandleRequestAsync(request, deadline.Token); }
        catch (OperationCanceledException)
        {
            var error = Fail("ACP request cancelled or timed out; initialize a new connection.", 504);
            Kill();
            throw error;
        }
    }

    private CancellationTokenSource Deadline(CancellationToken token)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Acp:RequestTimeoutSeconds", 120), 1, 1800)));
        return deadline;
    }

    private async Task<JsonNode> HandleRequestAsync(JsonObject request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ProtocolJson.ValidateRequest(request);
        LastUsed = DateTimeOffset.UtcNow;
        var method = ProtocolJson.Text(request, "method");
        var args = ProtocolJson.Object(request, "params");
        if (method != "session/cancel" && !request.ContainsKey("id")) return new JsonObject();
        if (method == "session/cancel" && request.ContainsKey("id")) throw new ProtocolException(-32600, "session/cancel must be a notification.");
        if (method == "initialize")
        {
            await lifecycleGate.WaitAsync(token);
            try
            {
                if (initialized || process is not null) throw new ProtocolException(-32600, "ACP connection has already been initialized.");
                if (args["protocolVersion"] is not JsonValue v || !v.TryGetValue<int>(out _)) throw new ProtocolException(-32602, "protocolVersion must be an integer.");
                Start();
                var result = await RpcAsync("initialize", new JsonObject
                {
                    ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "yumlog_acp", ["version"] = ProtocolJson.Version }
                }, token);
                if (result["protocolVersion"] is not JsonValue version || !version.TryGetValue<int>(out var negotiated) || negotiated != 1)
                    throw new ProtocolException(-32000, "Configured runtime does not support ACP version 1.");
                var capabilities = ProtocolJson.Object(result, "agentCapabilities");
                if (capabilities["loadSession"] is JsonValue load && load.TryGetValue<bool>(out var supported)) supportsLoad = supported;
                else if (capabilities["loadSession"] is not null) throw new ProtocolException(-32000, "Invalid runtime loadSession capability.");
                if (result["authMethods"] is not null and not JsonArray) throw new ProtocolException(-32000, "Invalid runtime authMethods.");
                initialized = true;
                // Do not advertise terminal/fs, arbitrary MCP, or unimplemented proxy methods.
                return new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["agentInfo"] = new JsonObject { ["name"] = "yumlog_acp", ["version"] = ProtocolJson.Version },
                    ["agentCapabilities"] = new JsonObject { ["loadSession"] = supportsLoad },
                    ["authMethods"] = result["authMethods"]?.DeepClone() ?? new JsonArray(),
                    ["_meta"] = new JsonObject { ["yumlog.runtime"] = runtime.Key, ["yumlog.loadScope"] = "connection-owned-sessions" }
                };
            }
            catch
            {
                if (!initialized && process is not null) { Fail("ACP initialization failed."); Kill(); }
                throw;
            }
            finally { lifecycleGate.Release(); }
        }
        if (!initialized || Faulted) throw new ProtocolException(-32002, "ACP connection is not initialized or its runtime exited.");
        if (method is "session/new" or "session/load")
        {
            await lifecycleGate.WaitAsync(token);
            try
            {
                if (sessions.Count >= 32 && method == "session/new") throw new ProtocolException(-32000, "ACP session limit reached.", 429);
                var cwd = OperationRegistry.AllowedPath(ProtocolJson.Text(args, "cwd"),
                    configuration.GetSection("Acp:AllowedWorkingDirectories").Get<string[]>() ?? [], true);
                if (args["mcpServers"] is not JsonArray servers || servers.Count != 0)
                    throw new ProtocolException(-32602, "mcpServers must be an empty array; client-directed processes and outbound servers are disabled.");
                var forwarded = new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() };
                if (method == "session/load")
                {
                    if (!supportsLoad) throw new ProtocolException(-32601, "Runtime does not support session/load.");
                    var sessionId = OwnedSession(args);
                    if (!string.Equals(sessions[sessionId], cwd, StringComparison.OrdinalIgnoreCase)) throw new ProtocolException(-32602, "A session cannot change working directory.");
                    if (!prompts.TryAdd(sessionId, 0)) throw new ProtocolException(-32600, "Cannot load a session while another turn or load is active.");
                    forwarded["sessionId"] = sessionId;
                    try { return await RpcAsync(method, forwarded, token); }
                    finally { prompts.TryRemove(sessionId, out _); }
                }
                return await RpcAsync(method, forwarded, token);
            }
            finally { lifecycleGate.Release(); }
        }
        if (method == "authenticate")
        {
            return await RpcAsync(method, new JsonObject { ["methodId"] = ProtocolJson.Text(args, "methodId") }, token);
        }
        if (method is "session/prompt" or "session/cancel")
        {
            var sessionId = OwnedSession(args);
            if (method == "session/cancel")
            {
                await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = new JsonObject { ["sessionId"] = sessionId } }, token);
                return new JsonObject();
            }
            if (args["prompt"] is not JsonArray blocks || blocks.Count == 0 || blocks.Any(b =>
                b is not JsonObject block || ProtocolJson.Text(block, "type") is not ("text" or "resource_link")))
                throw new ProtocolException(-32602, "prompt must contain text or resource_link content blocks.");
            foreach (var block in blocks)
            {
                if (block!["type"]!.GetValue<string>() == "text") ProtocolJson.Text(block.AsObject(), "text");
                else { ProtocolJson.Text(block.AsObject(), "uri"); ProtocolJson.Text(block.AsObject(), "name"); }
            }
            if (!prompts.TryAdd(sessionId, 0)) throw new ProtocolException(-32600, "A prompt is already active for this session.");
            try { return await RpcAsync(method, new JsonObject { ["sessionId"] = sessionId, ["prompt"] = blocks.DeepClone() }, token); }
            finally { prompts.TryRemove(sessionId, out _); }
        }
        throw new ProtocolException(-32601, $"Unsupported ACP method: {method}");
    }

    private string OwnedSession(JsonObject args)
    {
        var sessionId = ProtocolJson.Text(args, "sessionId");
        if (!sessions.ContainsKey(sessionId)) throw new ProtocolException(-32002, "Session does not belong to this ACP connection.", 404);
        return sessionId;
    }
    private void Start()
    {
        var executable = runtime["Executable"];
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ProtocolException(-32004, $"ACP runtime '{runtime.Key}' requires an existing absolute .exe path; no PATH lookup or shell shims are allowed.", 503);
        var cwd = runtime["WorkingDirectory"];
        if (string.IsNullOrWhiteSpace(cwd)) cwd = Path.GetDirectoryName(executable)!;
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        foreach (var argument in runtime.GetSection("Arguments").Get<string[]>() ?? []) start.ArgumentList.Add(argument);
        // The API credential authenticates callers to this service, not the child runtime.
        start.Environment.Remove("YUMLOG_APIM_API_KEY");
        start.Environment.Remove("Auth__ApiKey");
        foreach (var item in runtime.GetSection("Environment").GetChildren()) start.Environment[item.Key] = item.Value;
        try
        {
            lock (processGate)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                job = new RuntimeJob();
                process = Process.Start(start) ?? throw new InvalidOperationException("Process.Start returned null.");
                // No initialization is sent until the runtime belongs to our kill-on-close job.
                job.Assign(process);
                process.Exited += (_, _) => CloseJob();
                process.EnableRaisingEvents = true;
                outputTask = ReadOutputAsync();
                errorTask = DrainErrorsAsync();
                logger.LogInformation("Started allowlisted ACP runtime {Runtime}, PID {Pid}.", runtime.Key, process.Id);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Kill();
            throw new ProtocolException(-32004, $"Could not start or contain ACP runtime '{runtime.Key}': {ex.Message}", 503);
        }
    }
    private async Task<JsonObject> RpcAsync(string method, JsonObject parameters, CancellationToken token)
    {
        var id = Interlocked.Increment(ref nextId);
        var source = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = source;
        if (method == "session/new") pendingSessions[id] = ProtocolJson.Text(parameters, "cwd");
        try
        {
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, token);
            var response = await source.Task.WaitAsync(token);
            if (response["error"] is JsonObject error)
                throw new ProtocolException(error["code"]?.GetValue<int>() ?? -32000, error["message"]?.GetValue<string>() ?? "ACP runtime error.", 502);
            return response["result"] as JsonObject ?? throw new ProtocolException(-32000, "ACP runtime returned a non-object result.", 502);
        }
        catch (OperationCanceledException)
        {
            var error = Fail("ACP request cancelled or timed out; initialize a new connection.", 504);
            Kill();
            throw error;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            var error = Fail("ACP runtime pipe closed; initialize a new connection.");
            Kill();
            throw error;
        }
        finally { pending.TryRemove(id, out _); pendingSessions.TryRemove(id, out _); LastUsed = DateTimeOffset.UtcNow; }
    }
    private async Task SendAsync(JsonObject message, CancellationToken token)
    {
        using var deadline = Deadline(token);
        var entered = false;
        try
        {
            await writeGate.WaitAsync(deadline.Token);
            entered = true;
            // Redirected process pipes may use synchronous OS handles. Bound our wait even
            // when the underlying write cannot observe cancellation until its peer dies.
            await process!.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), deadline.Token).WaitAsync(deadline.Token);
            await process.StandardInput.FlushAsync(deadline.Token).WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            var error = Fail("ACP write cancelled or timed out; initialize a new connection.", 504);
            Kill();
            throw error;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            var error = Fail("ACP runtime pipe closed; initialize a new connection.");
            Kill();
            throw error;
        }
        finally { if (entered) writeGate.Release(); }
    }
    private async Task ReadOutputAsync()
    {
        try
        {
            while (await ReadLineAsync(process!.StandardOutput, lifetime.Token) is { } line)
            {
                var message = ProtocolJson.Parse(line);
                if (message["jsonrpc"]?.GetValue<string>() != "2.0") throw new ProtocolException(-32000, "Runtime emitted invalid JSON-RPC.");
                if (message["method"] is null && message["id"] is JsonValue value && value.TryGetValue<long>(out var id))
                {
                    if (message.ContainsKey("result") == message.ContainsKey("error"))
                        throw new ProtocolException(-32000, "Runtime response must contain exactly one result or error.");
                    if (pending.TryGetValue(id, out var source))
                    {
                        // Register ownership before reading the next line: an agent may emit
                        // session/update immediately after its session/new response.
                        if (message["result"] is JsonObject result && pendingSessions.TryRemove(id, out var cwd))
                        {
                            var sessionId = ProtocolJson.Text(result, "sessionId");
                            if (!sessions.TryAdd(sessionId, cwd)) throw new ProtocolException(-32000, "Runtime reused a session ID.");
                        }
                        source.TrySetResult(message);
                    }
                    continue;
                }
                ProtocolJson.ValidateRequest(message);
                var method = ProtocolJson.Text(message, "method");
                var args = ProtocolJson.Object(message, "params");
                if (method == "session/request_permission")
                {
                    if (!message.ContainsKey("id")) throw new ProtocolException(-32000, "Permission request is missing its ID.");
                    var validSession = args["sessionId"] is JsonValue sid && sid.TryGetValue<string>(out var sessionId) && sessions.ContainsKey(sessionId);
                    var kind = (args["toolCall"] as JsonObject)?["kind"]?.GetValue<string>() ?? "";
                    var allowed = validSession && (runtime.GetSection("AllowedPermissionKinds").Get<string[]>() ?? []).Contains(kind, StringComparer.Ordinal);
                    var options = args["options"] as JsonArray ?? new JsonArray();
                    var chosen = options.OfType<JsonObject>().FirstOrDefault(o => o["kind"]?.GetValue<string>() == (allowed ? "allow_once" : "reject_once"));
                    var outcome = chosen is null ? new JsonObject { ["outcome"] = "cancelled" }
                        : new JsonObject { ["outcome"] = "selected", ["optionId"] = ProtocolJson.Text(chosen, "optionId") };
                    await SendAsync(ProtocolJson.Result(message["id"], new JsonObject { ["outcome"] = outcome }), lifetime.Token);
                }
                else if (method == "session/update")
                {
                    if (message.ContainsKey("id")) throw new ProtocolException(-32000, "session/update must be a notification.");
                    OwnedSession(args);
                    ProtocolJson.Text(ProtocolJson.Object(args, "update"), "sessionUpdate");
                    await update(message).WaitAsync(lifetime.Token);
                }
                else if (message.ContainsKey("id"))
                {
                    await SendAsync(ProtocolJson.Error(message["id"], -32601, $"Client capability is disabled: {method}"), lifetime.Token);
                }
            }
            Fail("ACP runtime exited before responding.");
            Kill();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is JsonException or ProtocolException or IOException or InvalidOperationException or DecoderFallbackException)
        {
            logger.LogWarning("ACP runtime {Runtime} protocol failure ({ErrorType}).", runtime.Key, ex.GetType().Name);
            Fail("ACP runtime emitted invalid protocol data or disconnected.");
            Kill();
        }
    }
    private async Task DrainErrorsAsync()
    {
        try
        {
            var buffer = new char[2048];
            // Drain without logging prompts, credentials, or arbitrary runtime stderr.
            while (await process!.StandardError.ReadAsync(buffer.AsMemory(), lifetime.Token) != 0) { }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (IOException ex) { logger.LogDebug(ex, "ACP stderr stream closed."); }
    }
    private ProtocolException Fail(string reason, int status = 502)
    {
        var error = new ProtocolException(-32000, reason, status);
        error = Interlocked.CompareExchange(ref failure, error, null) ?? error;
        Faulted = true;
        foreach (var source in pending.Values) source.TrySetException(error);
        return error;
    }
    private void Kill()
    {
        lifetime.Cancel();
        lock (processGate)
        {
            CloseJob();
            // Also covers assignment failure: the just-started process may not be in the job.
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            { logger.LogDebug(ex, "ACP process termination raced with exit."); }
        }
    }
    private void CloseJob()
    {
        lock (processGate)
        {
            job?.Dispose();
            job = null;
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Fail("ACP connection closed.");
        Closed?.Invoke();
        // Terminate independently of writeGate: a non-reading runtime can fill its stdin.
        Kill();
        if (process is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await Task.WhenAll(process.WaitForExitAsync(timeout.Token),
                    outputTask ?? Task.CompletedTask, errorTask ?? Task.CompletedTask).WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) { logger.LogWarning("ACP runtime cleanup exceeded two seconds."); }
            finally { lock (processGate) process.Dispose(); }
        }
        // Keep the cancelled source valid for in-flight HTTP handlers winding down.
    }
    internal static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken token)
    {
        var builder = new StringBuilder();
        var character = new char[1];
        while (await reader.ReadAsync(character.AsMemory(), token) != 0)
        {
            if (character[0] == '\n')
            {
                var line = builder.ToString().TrimEnd('\r');
                if (Encoding.UTF8.GetByteCount(line) > ProtocolJson.MaxBytes) throw new ProtocolException(-32600, "ACP line exceeds 1 MiB.");
                return line;
            }
            builder.Append(character[0]);
            if (builder.Length > ProtocolJson.MaxBytes) throw new ProtocolException(-32600, "ACP line exceeds 1 MiB.");
        }
        if (builder.Length != 0) throw new ProtocolException(-32700, "Truncated ACP frame (newline required).");
        return null;
    }
}
