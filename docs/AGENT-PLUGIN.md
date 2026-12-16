---
layout: default
title: Agent Plugin 1.0 and MCP
---

# Agent Plugin 1.0 and MCP

## Native Yumlog desktop plugin

`plugins/yumlog` is the portable Agent Plugins 1.0 package for **Yumlog** in
ChatGPT and Codex. It contains a native workflow skill, listing metadata, the
existing Yumlog Studio icon, and the MIT license. It uses the installed
`Yumlog.Native.exe` directly for capture, recording, OCR, image review, handoffs,
and MDKG runbooks. The workflow source targets native version **0.9.6**; inspect
the installed version and help before using its commands. The latest release
must not be assumed to contain every command from current source.

This is a **Windows desktop-only, skills-only** plugin. It requires a local
executor and a separately installed Yumlog runtime. The ZIP does not contain
native binaries, FFmpeg, OCR models, or optional review models. Setup checks
existing readiness; it does not capture a display, provision a model, change
certificate trust, or install a service. Capturing or recording uses the scope
the user requested. Unlike Yumshot, native capture does not insert a separate
Yumshot approval dialog. Sharing any resulting media remains a distinct action.

### Build the submission ZIP

Run the existing packaging entry point from the repository root with
PowerShell 7.2 or newer:

```powershell
pwsh -File .\toolbox.ps1 -Step Plugin
# Equivalent owning launcher; optional -OutputRoot selects an artifact directory.
pwsh -File .\launchers\Build-YumlogProduction.ps1 -AgentPluginOnly
```

The source-only packaging step also runs on PowerShell for Linux/macOS. It
validates listing limits, local-execution metadata, included skills and icon
references, and the archive allowlist. It emits `dist/plugins/yumlog-0.1.1.zip`
and a SHA-256 file, with `plugin.json` at the ZIP root and stable entry timestamps.
Entries use ordinal path order across locales. Only Install, Launch and All
require a nonblank `YUMLOG_INSTALL_ROOT` or `LOCALAPPDATA`.
It is an explicit toolbox step and is not added to `-Step All`. Packaging is
not a Windows runtime or end-to-end ChatGPT acceptance test.

For repository marketplace development, the existing catalog now lists both
`yumlog` and `yumshot`:

```sh
codex plugin marketplace add .
codex plugin add yumlog@yumlog
```

This repository installation is separate from publication in the public directory.

### Submit and publish

Use the current [OpenAI plugin submission portal](https://platform.openai.com/plugins)
with the owning organization, project, and verified developer identity. Upload
the generated ZIP, resolve the portal's metadata and skill findings, and submit
the selected version for review. Publish only after it is approved. The publisher
must have organization-owner or Apps Management Write access. Do not describe a
built archive, marketplace entry, uploaded draft, or pending review as published.

OpenAI's [desktop-only guide](https://developers.openai.com/plugins/deploy/desktop-only)
documents skills that invoke local programs using
`extensions.com.openai.requires_local_executor: true`. This package uses that
documented CLI route. It does not declare a local MCP server or relay an MCP
connection through a skill. The existing native HTTP/SSE/MCP hosts remain
available through their existing interfaces. Their loopback URLs and their
v1 OpenAPI discovery manifests are not public directory endpoints.

Before final submission, exercise the package in a clean local Windows chat
with the installed 0.9.6 runtime: discovery/readiness, an explicitly requested
real capture, a bounded recording, existing-image OCR, configured image review,
and a runbook from actual MDKG output. Verify the generated files and provider
receipts. Record missing-runtime/provider behavior as observed; do not fabricate
captures, model results, approvals, or a publication receipt. A Linux package
build cannot establish these Windows results.

See the [package format](https://developers.openai.com/plugins/build/plugins) and
[submission requirements](https://developers.openai.com/plugins/deploy/submission)
for the current portal requirements. Publisher identity and attestations are
completed in the portal, not invented in the ZIP.

## Existing native protocol interfaces

The [Copilot CLI plugin](https://github.com/DarbotLM/yumlog/blob/main/plugins/copilot-cli-yumlog/README.md) uses the local
MCP endpoint. Use `GET /protocols` to discover the enabled interfaces.

`POST /activity` accepts a message with the operation name in
`channelData.operation` and its JSON arguments in `channelData.arguments`.
The response carries the operation result in `channelData.result` and echoes
the message ID as `replyToId`. The same local access rules apply to the
activity and direct operation endpoints.

The optional `/foundry_local`, `/ollama` and `/omniparser` routes use the
loopback origins configured in `Backends`. Append `/_yumlog/health` to check
each service. Credentials supplied to Yumlog stay with the host. These routes
do not change the WinLM and OCR defaults in Studio.

For cross-platform window attachments, see the [Yumshot installation and usage guide](https://github.com/DarbotLM/yumlog/blob/main/plugins/yumshot/README.md).
Paperboy's extension catalog advertises its launch command as `yumlog.yumshot.mcp`.

One Windows executable, `Paperboy.Mcp`, exposes several interfaces. Use
stdio for a trusted local subprocess, stateless Streamable HTTP for a new
HTTP client, and legacy SSE only for a client that needs it. The public
GitHub Pages URL is **not** a host for any of these interfaces.

The .NET Windows **Yumlog APIM Service** additionally hosts `yumlog_apim`,
`yumlog_acp` and `yumlog_plugin` on `http://127.0.0.1:5118`. It exposes
`POST /mcp` for stateless JSON/SSE, `/sse` for connection-routed SSE, and the
same v1-compatible plugin/OpenAPI discovery paths. Its operation registry and
authentication are independent of Paperboy's port 5117 host. `GET /mcp` returns
405 because the service does not maintain an MCP notification session.
Use `/protocols` and the [runtime guide](NATIVE-RUNTIME.md)
for the ACP stdio bridge, runtime allowlists, API key and Windows installation.
The following Paperboy examples and capabilities remain unchanged.

| Interface | Discovery / endpoint | Lifetime |
|---|---|---|
| Agent Plugin 1.0 | `GET /.well-known/ai-plugin.json` or `GET /agent-plugin/v1`, then follow `api.url` to `/openapi.json` | Local v1 manifest and OpenAPI 3.1; not a remote plugin marketplace |
| Streamable HTTP | `POST /mcp`, `Content-Type: application/json` | Independent requests; no session creation, cookies, or `Mcp-Session-Id` required |
| SSE over Streamable HTTP | `POST /mcp` accepting `text/event-stream`; optional `GET /mcp` for a keepalive stream | POST responses belong to the POST; the separate GET is not a mailbox or resumable event log |
| Legacy HTTP + SSE | `GET /sse`, then POST JSON-RPC to the URL in its `endpoint` event | A temporary channel per connection; responses arrive as `message` events on that connection |
| stdio | Launch `Yumlog.Native.exe paperboy-mcp --ndjson` | One JSON-RPC object per UTF-8 line; no HTTP listener |

Plugin version `1.0`, OpenAPI version `3.1.0`, and MCP protocol dates are
different version numbers. This host negotiates `2025-06-18`, `2025-03-26`,
or `2024-11-05`; inspect `initialize.result.protocolVersion` and decline
an unsupported fallback before calling a tool.
Send the negotiated value in `MCP-Protocol-Version` on subsequent `/mcp`
requests. This host accepts a missing header for compatibility; an unsupported
value is HTTP `400`.

## Start with stdio

The following discovery-only example runs from the repository root. It does
not bind a port, call Foundry, or read a recording:

```powershell
.\toolbox.ps1 -Step Gate -SkipCargo
$bin = .\launchers\Get-YumlogBuildOutput.ps1 -Project Yumlog.Native
$mcp = Join-Path $bin 'Yumlog.Native.exe'
@(
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"docs-client","version":"1.0"}}}'
    '{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}'
    '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}'
) | & $mcp paperboy-mcp --ndjson
```

Expect responses with IDs `1` and `2`, not a response to the notification.
In an interactive client, wait for initialization before sending the
notification. Route logs to stderr, not into the JSON-RPC input. The host
also has `--content-length` compatibility for clients using the older
framing convention.

## HTTP client sequence

An operator who chooses HTTP starts the same executable with `--http`. Its
default base is `http://127.0.0.1:5117`. It must remain local; no API key
is advertised by the plugin manifest. Do not expose it through a reverse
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
[HTTP implementation](https://github.com/DarbotLM/yumlog/blob/main/apps/Yumlog.Native/Paperboy/PaperboyMcpHttpHost.fs) ·
[Shared dispatcher and tool schemas](https://github.com/DarbotLM/yumlog/blob/main/apps/Yumlog.Native/Paperboy/Mcp/PaperboyMcpServer.fs)
