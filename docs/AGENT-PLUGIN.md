---
layout: default
title: Agent Plugin 1.0 and MCP
---

# Agent Plugin 1.0 and MCP

For cross-platform window attachments, see the [Yumshot installation and usage guide](https://github.com/DarbotLM/yumlog/blob/main/plugins/yumshot/README.md).
Paperboy's extension catalog advertises its launch command as `yumlog.yumshot.mcp`.

`Yumlog.Native.exe` is the recommended agent transport host. New integrations
use stateless Streamable HTTP on port 5118, with SSE negotiation for streaming
and Activity messages for agent-to-agent delivery. `Paperboy.Mcp` stdio remains
compatibility-only for older local subprocess clients. The public GitHub Pages
URL is **not** a host for any of these interfaces.

The .NET Windows **Yumlog APIM Service** additionally hosts `yumlog_apim`,
`yumlog_acp` and `yumlog_plugin` on `http://127.0.0.1:5118`. It exposes
`POST /mcp` for stateless JSON/SSE, `/sse` for connection-routed SSE, and the
same v1-compatible plugin/OpenAPI discovery paths. Its operation registry and
authentication are owned by Yumlog Native on port 5118. `GET /mcp` returns
405 because the service does not maintain an MCP notification session.
Use `/protocols` and the [service guide](../apps/Yumlog.Native/APIM.md)
for the ACP stdio bridge, runtime allowlists, API key and Windows installation.
The following Paperboy examples and capabilities remain unchanged.

| Interface | Discovery / endpoint | Lifetime |
|---|---|---|
| Agent Plugin 1.0 | `GET /.well-known/ai-plugin.json` or `GET /agent-plugin/v1`, then follow `api.url` to `/openapi.json` | Local v1 manifest and OpenAPI 3.1; not a remote plugin marketplace |
| Streamable HTTP | `POST /mcp`, `Content-Type: application/json` | Independent requests; no session creation, cookies, or `Mcp-Session-Id` required |
| SSE over Streamable HTTP | `POST /mcp` accepting `text/event-stream` | POST responses stream as SSE events and require no session creation |
| Legacy HTTP + SSE | `GET /sse`, then POST JSON-RPC to the URL in its `endpoint` event | A temporary channel per connection; responses arrive as `message` events on that connection |
| Activity protocol | `POST /activity` with `channelData.operation` and `channelData.arguments` | One Activity message in, one message Activity reply out |
| stdio | Launch `Paperboy.Mcp.exe --ndjson` | One JSON-RPC object per UTF-8 line; no HTTP listener |

Plugin version `1.0`, OpenAPI version `3.1.0`, and MCP protocol dates are
different version numbers. This host negotiates `2025-06-18`, `2025-03-26`,
or `2024-11-05`; inspect `initialize.result.protocolVersion` and decline
an unsupported fallback before calling a tool.
Send the negotiated value in `MCP-Protocol-Version` on subsequent `/mcp`
requests. This host accepts a missing header for compatibility; an unsupported
value is HTTP `400`.

## Compatibility: stdio

The following discovery-only example runs from the repository root. It does
not bind a port, call Foundry, or read a recording:

```powershell
dotnet build .\apps\Paperboy.Mcp\Paperboy.Mcp.csproj -c Release
$bin = .\launchers\Get-YumlogBuildOutput.ps1 -Project Paperboy.Mcp
$mcp = Join-Path $bin 'Paperboy.Mcp.exe'
@(
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"docs-client","version":"1.0"}}}'
    '{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}'
    '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}'
) | & $mcp --ndjson
```

Expect responses with IDs `1` and `2`, not a response to the notification.
In an interactive client, wait for initialization before sending the
notification. Route logs to stderr, not into the JSON-RPC input. The host
also has `--content-length` compatibility for clients using the older
framing convention.

## HTTP client sequence

Start the unified host with `Yumlog.Native.exe --apim`, or install the Yumlog
APIM Windows Service. Its default base is `http://127.0.0.1:5118`. It must
remain local; bearer-key authentication is advertised by the plugin manifest.
Do not expose it through a reverse
proxy or point a cloud plugin installer at it. A client without a browser
`Origin` is accepted; if a browser supplies one, it must match the request
origin. Foreign origins are rejected with `403`.

1. Fetch the plugin manifest and follow its OpenAPI URL, or connect directly
   to `/mcp`. `GET /health` describes the host, not model readiness.
2. POST the `initialize` message above to `/mcp`. A Streamable HTTP client
   should accept both `application/json` and `text/event-stream` and parse
   the returned `Content-Type`. For a JSON-only integration, explicitly
   request `application/json`.
3. POST `notifications/initialized` without an `id`; expect HTTP `202` and
   no body. Use distinct IDs for later requests and match replies by ID.
4. Discover the HTTP tool names with `tools/list`. `resources/list` and
   `prompts/list` provide the names/URIs available from this build.
   For example:

   ```json
   {"jsonrpc":"2.0","id":3,"method":"resources/read","params":{"uri":"paperboy://cards/schema"}}
   ```

5. To exercise SSE rather than JSON, POST a `ping` request with `Accept:
   text/event-stream`. An event has `event: message` and one or more `data:`
   lines followed by a blank line. Join its data lines with a newline,
   then decode the JSON-RPC object. Ignore `:` comments. Do not try to
   parse the entire response as one JSON document.

For legacy SSE, keep the original `GET /sse` open, resolve the announced
relative `/message?sessionId=...` against the **same origin**, and POST
requests there. HTTP `202` acknowledges the POST; read the reply from
the original stream. Reconnect and use the newly announced endpoint after
disconnect. Do not send the legacy session ID to stateless `/mcp`.

## Tools, tagging and error handling

HTTP supports bundle inspection, Foundry model cards and analysis, Agent Card
listing and schemas, and capability/extension discovery. It does **not**
offer bundle pack/unpack, model installation/load, or extension invocation.
Use `tools/list` rather than assuming the broader stdio catalog applies.

`POST /api/tag` is the plugin convenience operation for
`paperboy.foundryLocal.analyze`. Pass `sourcePaths` and `model`; the response
is a JSON-RPC tool result, not a raw tag array. The HTTP form has no
`outputDirectory` and does not write sidecars. `endpoint`, if supplied,
must be a loopback HTTP Foundry endpoint. The default roots are `Yumlog
Native` and `Yumlog Projects` under Documents and `DarbotLabs\Yumlog\Studio`
under LocalAppData. `YUMLOG_AGENT_ALLOWED_ROOTS` adds semicolon-separated
operator-approved paths. Grant only directories/files appropriate for the
calling agent, not a drive root. Media is never posted to the Pages site.

Check three layers independently: HTTP status and media type, JSON-RPC
`error`, then `result.isError` and the returned content/receipts. `202` for
a notification is not a tool result. Read `result.content` for tagging
details and hashes; do not report success from HTTP `200` alone. Clients
must handle rejected paths, unavailable Foundry models, unsupported methods,
and interrupted streams without retrying a different transport's mutations.
For `/mcp`, malformed JSON is `400`, an unacceptable response type is `406`,
and a non-JSON request content type is `415`. An overloaded legacy `/message`
queue can return `503` after 15 seconds; some earlier replies in a batch may
already have been queued. Do not replay the entire batch blindly.

[SDK and framework guide](SDK-FRAMEWORK.md) ·
[Unified APIM implementation](apps/Yumlog.Native/Protocols/ProtocolHost.cs) ·
[Shared dispatcher and tool schemas](https://github.com/DarbotLM/yumlog/blob/main/apps/Paperboy.Desktop/Mcp/PaperboyMcpServer.cs)
