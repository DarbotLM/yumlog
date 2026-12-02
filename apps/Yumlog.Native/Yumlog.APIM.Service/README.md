# Yumlog.APIM.Service

Windows .NET service hosting `yumlog_apim` local operation dispatch,
`yumlog_acp` Agent Client Protocol bridging, `yumlog_plugin` OpenAPI operations,
and MCP HTTP transports. The F# host retains its heartbeat, probes, catalogs,
and legacy envelope routes; protocol implementations live in the C#
`apps\Yumlog.Native\Yumlog.Protocols` library. This is **not** an Azure API Management deployment.

## Build and run

Windows 11 build 26100 or newer and .NET 11 SDK are recommended. The shared `Yumlog.Dotnet.props` selects
the installed framework. Framework-dependent deployment requires matching .NET
and ASP.NET Core runtimes. The service references `Wingen.Image.Core` (Windows
26100 SDK target) for image operations and reuses the Paperboy bundle service and
Agent Card catalog. No desktop app or extension runner is launched. The image
SDK uses Windows imaging APIs and Windows App Runtime; its optional OmniParser
and the DarbotLM/winlm OpenAI-compatible runtime must be separately installed and running on this host.
No Node, Python, NativeAOT, or external ACP runtime is required for the host itself.

```powershell
dotnet build .\apps\Yumlog.Native\Yumlog.APIM.Service\Yumlog.APIM.Service.fsproj -c Release
dotnet run --project .\apps\Yumlog.Native\Yumlog.APIM.Service\Yumlog.APIM.Service.fsproj -c Release
```

Default origin: `http://127.0.0.1:5118`. Only HTTP loopback bindings are accepted.
`--urls` overrides the listener; `Kestrel:Endpoints` overrides are rejected.
`--settings C:\path\service.json` loads persistent operator configuration after
the bundled settings. Environment variables and command-line options take
precedence. Use `Yumlog__Root` / `Yumlog:Root` to override root discovery and
`DLM_LIB_ROOT` for the distributed model/service library. A parent workspace
value is normalized to `<parent>\dlm-lib`; it is never treated as the library
root itself.

Console shutdown uses Ctrl+C. `--Service:StopOnStdinClose true` additionally
enables orderly shutdown on redirected stdin EOF for supervised console hosts
and tests; it is forbidden when running under Windows Service Control Manager.
Shutdown closes SSE streams and terminates owned ACP runtime process trees.
Console logs are structured JSON; SCM mode also logs through the Windows
Application event log source `Yumlog.APIM.Service`, registered by the installer.

## Security and authentication

Every request is checked for a loopback remote address and a literal loopback
Host. An Origin, if present, must equal the request origin, including its port.
Forwarded headers are not trusted. Request bodies and ACP lines are limited to
1 MiB. SSE queues are bounded; there are at most 64 legacy streams, 16 ACP
connections, and 32 sessions per ACP connection. Idle ACP connections expire
after ten minutes.

`YUMLOG_APIM_API_KEY` overrides `Auth:ApiKey` / `Auth__ApiKey`. Configure a key
outside source control. The installer generates one for a new installation.
When configured, use either:

* `Authorization: Bearer <key>`
* `X-Yumlog-APIM-Key: <key>`

The four legacy POST envelope routes also retain `auth.token` compatibility.
Public endpoints are `/`, `/health`, `/readiness`, `/ready`, `/version`, plugin
manifests, OpenAPI, and plugin logo/legal information. `/version` reveals local
process/path metadata. `/capabilities` and `/protocols` are key-protected.
Without a key, trusted loopback clients can call the APIs; this is development
mode, not multi-user authorization.

Local file operations require `Protocols:AllowedRoots`. UNC paths, alternate
data streams, and reparse points are rejected. Only explicitly named registry
operations are callable: no client-supplied executable, shell, extension, URL
proxy, model identifier, or cloud inference operation. Image inference uses only
operator-configured loopback IP origins and Windows APIs. File ACLs must prevent untrusted users
from replacing allowed files/directories concurrently; this is not an OS sandbox.
Writes default to disabled. To enable them, configure
`Protocols:EnableWrites=true` and an existing `Protocols:DataDirectory` writable
by the service account. Generated filenames never overwrite existing files.

## Protocol endpoints

| Endpoint | Contract |
|---|---|
| `GET /health`, `/ready`, `/readiness`, `/version` | Process/worker probes, not backend authentication or availability |
| `GET /bitnet` | Loopback readiness for BitNet beneath the configured `dlm-lib` model/service root |
| `GET /wingen` | Real Wingen provider readiness from the native image runtime |
| `GET /capabilities`, `/protocols` | Legacy and new protocol discovery |
| `POST /mcp` | Stateless MCP Streamable HTTP; JSON or SSE response |
| `GET /sse`, `POST /message?sessionId=...` | Legacy MCP connection-routed SSE |
| `POST /acp`, `GET /acp/events`, `DELETE /acp` | HTTP bridge to an allowlisted ACP stdio agent |
| `GET /acp/resources`, `/acp/tools`, `/acp/prompts` | Retained legacy Adaptive Context catalogs |
| `POST /acp/resources/read`, `/acp/tools/call`, `/acp/prompts/get` | Retained legacy envelopes; now validate and execute local operations |
| `GET /apim/routes`, `POST /apim/routes/invoke` | Registered local route catalog/dispatch |
| `POST /api/operations/{name}` | Direct plugin operation, with schema-validated arguments |
| `GET /.well-known/ai-plugin.json`, `/agent-plugin/v1`, `/openapi.json` | Plugin discovery |

`GET /bitnet` and `GET /wingen` are public loopback readiness aliases only. The
`/bitnet` contract reports the resolved `DlmLib:Root`, `services\bitnet`, and
`models\bitnet` without claiming an executable/model is available. `/wingen`
returns the existing provider receipt; it never provisions a model.

The historical `/acp/resources`, `/acp/tools`, and `/acp/prompts` APIs implement
**legacy Adaptive Context envelopes, not Agent Client Protocol**. They remain
available without falsely advertising them as Agent Client Protocol methods.

### MCP

Supported protocol versions: `2025-06-18` and `2025-03-26`. Initialize negotiates
a supported version. Optional `MCP-Protocol-Version` headers are validated.
`initialize`, `ping`, tools/list/call, resources/list/read, and prompts/list/get
are implemented. Notifications return empty HTTP 202. Send one JSON-RPC object;
batches and duplicate JSON properties are rejected.

`POST /mcp` negotiates `application/json` or `text/event-stream` via Accept.
It is **stateless**: no `Mcp-Session-Id` is generated or required, and calls do
not require stored initialization state. GET/DELETE `/mcp` return 405 because
there is no independent notification stream/session to retrieve or delete.
Legacy `/sse` emits an `endpoint` event containing its private POST URL, followed
by `message` events only for that connection. Both legacy requests and streams
require the API key when enabled.

### APIM operations

`/acp/tools` and `/openapi.json` publish concrete JSON input schemas. Missing,
extra, or incorrectly typed arguments fail before dispatch.

| Operation | Actual behavior |
|---|---|
| `yumlog.service.status` | Live service/PID/time data |
| `yumlog.file.hash` | SHA-256 of an allowlisted file |
| `yumlog.art.frame.read` | Read an allowlisted JSON frame checkpoint, at most 1 MiB; not live capture |
| `yumlog.mdkg.write` | Persist a layer 1–10 JSON sample under the data directory; opt-in writes |
| `paperboy.bundle.pack` | Reuse the real Paperboy packer on allowlisted files; opt-in writes |
| `paperboy.cards.list`, `paperboy.cards.schema` | Reuse the installed Paperboy Agent Card catalog/schema |
| `livetile.widget.render` | Render an Adaptive Card from `title` and `text`; no model invocation |
| `widgetstudio.project.validate` | Validate `project.name` and `project.bindings[].tool` against the local registry; not the complete Widget Studio document schema |
| `apim.route.invoke` | Dispatch a registered operation/resource/prompt route; recursive routes and outbound URLs rejected |
| `wingen.image.status` | Read actual Windows/provider readiness; no downloads, provisioning, or inference |
| `wingen.image.provision` | Explicit SDK Windows OCR/description provisioning, gated by operator policy; preserves actual readiness and errors |
| `wingen.image.analyze`, `wingen.image.describe` | Same real SDK analysis/description contract, with allowlisted file or bounded base64 upload, persisted artifacts and provider diagnostics |
| `yumlog.ocr.analyze` | Explicit 503: Windows AI OCR backend is not bound here |
| `paperboy.foundry.analyze` | Explicit 503: inference is not enabled here; use the separately configured Paperboy host |

The original eight tool descriptors remain in `legacyDescriptors`. Unbound
backends never return “accepted” as if execution succeeded. HTTP operation
success contains `executed:true` and a real `result`. For image operations,
`executed` means the SDK was invoked, **not** that all providers completed.
Always inspect `result.status`, `providers[]`, native diagnostics, and limitations;
the legacy envelope's `payload.status:"completed"` also describes dispatch only.
SDK partial, failed, blocked, and unavailable states are preserved without
promoting CPU fallback into Windows AI readiness. MCP execution errors use
`result.isError:true`; callers must check it as well as JSON-RPC errors.

Example route invocation:

```json
{
  "route": "/api/operations/livetile.widget.render",
  "method": "POST",
  "arguments": { "title": "Yumlog", "text": "Local operation" }
}
```

The seven `acp://` resources and five prompt templates remain available through
legacy routes and MCP. Prompts perform validated text substitution only; they
never contact a model.

### Local image operations

The four `wingen.image.*` operations share their concrete schemas across MCP
tools, APIM route dispatch, direct `/api/operations/{name}` calls, and plugin
OpenAPI. `/protocols` includes image discovery and byte limits.

`status` takes `{}`. `provision` requires
`{"feature":"ocr"}` (`description` and `all` are also accepted). Provisioning
requires **both** `WingenImage:EnableProvisioning=true` and
`Protocols:EnableWrites=true` with a configured, existing `Protocols:DataDirectory`.
It calls the SDK's real Windows readiness/provisioning APIs and does not
override package capability, OS policy, hardware support, or applicability.
Failures such as `0x80073D3B` are diagnostics, not readiness. Status and analysis
never automatically provision Windows models or pull WinLM models.

`analyze` and `describe` accept exactly one of `path` or `imageBase64`:

```json
{
  "imageBase64": "<canonical base64 image bytes, not a data URI>",
  "fileName": "screenshot.png",
  "gridCellSize": 8,
  "review": true,
  "omniParser": true
}
```

Both require enabled/configured writes. A `path` must be within
`Protocols:AllowedRoots`, satisfy the existing reparse/UNC/ADS guards, and be
readable by the service account; its file limit is 32 MiB. Uploads are limited
to **512 KiB decoded**, retaining the existing 1 MiB JSON/ACP request limit.
Whitespace, malformed/noncanonical base64, extra arguments, incorrectly typed
booleans, and grid sizes outside 1..1024 are rejected, not truncated.
The SDK validates the actual PNG/JPEG/BMP/GIF/TIFF content. `fileName` is an
optional upload-only display basename, never a storage path.

Uploads retain their original bytes under
`<DataDirectory>\WingenImage\<GUID>\source\input.png` (the fixed filename does
not convert the format). SDK artifacts go in that job's `result` directory.
The response retains the complete SDK result, including provider states,
coverage/atlas metadata and artifact paths, plus a `job` object identifying
the source and output directory. Detailed atlas responses can be large; prefer
the persisted artifacts for full-grid downstream processing. Nothing is silently
truncated. Retain the source with the result for source-coordinate reconstruction.
Artifact retention/cleanup is an operator responsibility.

Configure these values in an operator settings file or environment variables,
not per-call arguments:

| Key | Default |
|---|---|
| `DlmLib:Root` | derived from `DLM_LIB_ROOT`, normalized to a `dlm-lib` folder, then local Yumlog data |
| `WingenImage:EnableProvisioning` | `false` |
| `WingenImage:OmniParserEndpoint` | `http://127.0.0.1:9157` |
| `WingenImage:LocalModelEndpoint` | `http://127.0.0.1:8004` |
| `WingenImage:LocalModel` | `winlm-local` (stable DarbotLM/winlm local routing alias) |
| `WingenImage:EnableOmniParser` | `true` |
| `WingenImage:EnableLocalReview` | `true` |

Endpoints must be plain HTTP loopback **IP** origins, without credentials,
paths, queries, or fragments; the SDK refuses redirects/proxies. Clients may
disable a provider with `false` but cannot enable an operator-disabled provider;
an explicit attempt returns 503. Cloud model identifiers are rejected. Never
configure a local provider that forwards images to a remote/cloud backend.
No request API credential is passed into SDK configuration or persisted artifacts.

Do **not** grant LocalService access to an interactive user's profile just to
read an image. Explicit base64 upload processes only the bytes the user supplied
and needs access only to the operator-managed data directory. No ACL or Windows
policy changes are made by these operations.

### yumlog_acp

ACP v1 uses newline-delimited JSON-RPC on stdin/stdout:

```powershell
.\Yumlog.APIM.Service.exe --acp --runtime copilot --settings C:\path\service.json
```

Configuration example (paths are examples, not runtime auto-detection):

```json
{
  "Acp": {
    "DefaultRuntime": "copilot",
    "AllowedWorkingDirectories": ["E:\\Yumlog"],
    "RequestTimeoutSeconds": 120,
    "Runtimes": {
      "copilot": {
        "Executable": "C:\\Tools\\Copilot\\copilot.exe",
        "Arguments": ["--acp"],
        "WorkingDirectory": "E:\\Yumlog",
        "AllowedPermissionKinds": []
      }
    }
  }
}
```

Only existing absolute `.exe` paths and operator-fixed arguments can launch.
No PATH lookup, `.cmd` shim, package download, or automatic login is performed.
An installed Claude ACP adapter can be configured through its explicitly
installed executable/host and fixed entrypoint arguments; it is not installed
by Yumlog. The service API credential is removed from the child environment.
`Environment` can explicitly configure per-runtime environment variables.

The HTTP bridge accepts the same ACP request objects at `/acp`. `initialize`
chooses `Acp:DefaultRuntime`, optionally overridden by
`params._meta["yumlog.runtime"]` naming another configured entry. Its response
includes `X-Yumlog-ACP-Connection`. Supply that header on subsequent POSTs,
the `/acp/events` stream, and DELETE. This is a **Yumlog HTTP extension**, not
a standardized ACP HTTP transport or an MCP session header.

Initialization must complete before session/new/load/prompt/cancel.
`session/new` requires an allowlisted absolute `cwd` and `mcpServers:[]`.
Client-directed MCP subprocesses and outbound server registrations are disabled.
Text/resource-link prompt blocks are supported. Sessions belong to one
connection/runtime; concurrent prompts for the same session are rejected.
`session/load` is exposed only if the runtime advertises it, and can reload only
a session already owned by that live connection, in its original directory.
Cross-restart durable restoration is not implemented. Cancellation is a
notification and does not block behind a prompt. Timeouts/EOF/protocol faults
fail pending calls and close the runtime; they do not produce success-shaped
fallbacks. A request timeout closes the entire affected connection.

Runtime `session/update` notifications flow to stdout or `/acp/events`.
`session/request_permission` is denied by default, choosing `reject_once` or
`cancelled`. An operator can explicitly allow specified ACP tool kinds using
`AllowedPermissionKinds`; only `allow_once` is selected, never persistent grants.
Filesystem/terminal client capabilities remain disabled. Runtime-native
auto-approval can bypass permission requests: do **not** configure
`--allow-all-tools`, auto-approve, or equivalent flags expecting this bridge to
sandbox them. Run trusted runtimes under a least-privilege Windows account.

`authenticate` forwards an explicit runtime auth method request; no success or
authenticated state is inferred from configuration or initialize. Authentication
uses the service account's environment/profile, not the interactive user's.
No external model prompt or real runtime authentication was exercised by tests.

### yumlog_plugin manifest semantics

The “1.0” surface here is **OpenAI plugin manifest `schema_version:"v1"`
compatibility**, grounded in the upstream
[plugin manifest example](https://github.com/openai/plugins-quickstart/blob/main/.well-known/ai-plugin.json),
not an invented generic plugin type or a claim of certification by every agent.
The manifest includes human/model names and descriptions, auth, an OpenAPI URL,
logo, contact, and legal URLs. Auth is `none` in keyless development mode and
`user_http`/`bearer` when a key is configured; OpenAPI advertises matching security.
`Plugin:ContactEmail` defaults to the explicit local placeholder
`operator@localhost`; configure a real operator address before distributing it.
Every OpenAPI operationId resolves to an executable route (or an explicit
unavailable-backend error). Local APIs are not reachable from cloud-hosted
plugin consumers.

## Validation

```powershell
dotnet build .\apps\Yumlog.Native\Yumlog.APIM.Service\Yumlog.APIM.Service.fsproj -c Release
.\launchers\Test-YumlogAPIMRoundTrip.ps1
.\launchers\Test-YumlogAgentProtocol.ps1
```

The expanded APIM script runs real loopback service requests, file hashing,
ART reads, MDKG writes, Paperboy packing, prompt/resource reads, plugin invocation,
JSON/SSE MCP negotiation, stateless requests, legacy SSE isolation, invalid
Host/Origin/auth/JSON/schema cases, and clean shutdown with live streams.
Image assertions cover discovery/shared schemas, read-only SDK status, disabled
provisioning/writes, missing data configuration, strict booleans/base64/size limits,
and file-root/reparse guards. They disable optional local inference providers
and never provision models or submit an image for LLM inference.
An explicitly named **local protocol fixture** in the existing agent protocol
script verifies ACP stdio/HTTP initialize/session/load/prompt/cancel, session
ownership, permission deny/grant, missing runtimes, crashes, malformed output,
and timeouts. Fixture output is test data, never production model output.
The scripts do not install a service or send prompts to external model runtimes.
Reports go under `Scratchpad\apim-roundtrip`; temporary fixture files are removed.

## Windows Service installation

Run only when ready to change the machine, in elevated PowerShell 7:

```powershell
.\launchers\Install-YumlogAPIMService.ps1 -NoStart
.\launchers\Start-YumlogAPIMService.ps1
.\launchers\Stop-YumlogAPIMService.ps1
.\launchers\Uninstall-YumlogAPIMService.ps1
```

The installer publishes self-contained .NET 11 `win-x64` binaries to a fresh
`%ProgramFiles%\Yumlog\APIM\releases\<timestamp-id>` directory before stopping any
existing service. New services use `NT AUTHORITY\LocalService`; upgrades preserve
the existing identity. Configuration/API key and generated data live separately:

* `%ProgramData%\Yumlog\APIM\config\service.json`
* `%ProgramData%\Yumlog\APIM\data`

Existing configuration is retained; first upgrades migrate the previous
appsettings file when discoverable. Configuration/data ACLs restrict access to
administrators, SYSTEM, and the service account. For a custom identity or publish
location, ensure that identity can traverse/read the binary directories.
Failed existing-service upgrades restore the former binary path and running
state. Previous releases are retained for manual rollback. Uninstall removes
registration only, never configuration/data/releases. `-PublishDir`, `-StateDir`,
`-ServiceName`, and `-Urls` override defaults. `-PackagePath` installs the
hash-verified service component of an existing production release instead of
rebuilding it. `-ClientSid` explicitly grants one Windows/Entra user read access
to protected client configuration and generated data without granting write access.
Startup verifies the healthy
responding PID against SCM, not merely an open port.

The development verification does **not** install/start a production service,
validate privileged SCM upgrades/rollback or real runtime authentication, sign
binaries, bind OCR/Foundry backends, or certify OS-level sandboxing.

## Reference contracts

Implementation was checked against ACP v1
[initialization](https://agentclientprotocol.com/protocol/v1/initialization.md)
and [session setup](https://agentclientprotocol.com/protocol/v1/session-setup.md),
and the local `clippy-acp` slot/runtime and `clippy-om` registry implementations.
Unlike the reference Copilot launcher, this service does not automatically add
an allow-all-tools flag.
