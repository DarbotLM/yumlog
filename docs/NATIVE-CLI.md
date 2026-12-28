# Yumlog Native CLI Reference

`Yumlog.Native` is the unified no-PowerShell entry point for Studio, CLI capture, recording,
metadata, and on-device reasoning.

> **Entry point.** The single shipping executable is built from
> `apps\Yumlog.Native\Yumlog.Native.fsproj`. Launch with no arguments to open
> Studio, pass `--service` / `--acp` for headless hosting, or pass any CLI command
> directly.

```powershell
.\toolbox.ps1 -Step Gate -SkipCargo
$exe = Join-Path (& .\launchers\Get-YumlogBuildOutput.ps1 -Project Yumlog.Native -Configuration Release) 'Yumlog.Native.exe'
& $exe --help
```

## Commands

| Command | Purpose |
|---|---|
| `capture` | Fast screenshot sequence to a directory |
| `record` | Desktop video via WGC plus a hardware or software HEVC encoder |
| `analyze` | Image metadata, hashes, dimensions, OCR |
| `harvest` | Analyze a workspace folder and emit semantic, similarity, UI-layer, and bundled evidence |
| `follow` | Change-gated frame sequence plus a follow manifest |
| `orchestrate` | Run a multi-step plan file |
| `config show` / `config init` | Inspect or scaffold `config\yumlog.native.json` |
| `widget` | Validate, preview, index, package, or self-test widget projects |
| `selftest` | Current built-in correctness suite |
| `runbook` | Turn an `.mdkg` sidecar into a cited, replayable runbook |
| `reason` | Answer a question about a recording using an on-device LLM |
| `watch` | Live screen observation with periodic narration |
| `models` | List installed on-device models |
| `speak` | Render narration through gen-audio (`render_speech`) and verify its receipt |
| `transcribe` | Transcribe a WAV with gen-audio VibeVoice ASR into a receipt and optional SRT |
| `version` / `--version` | Print `Yumlog <version> (<version>+<commit>)` (0.9.6 prints `Yumlog 0.9.6 (0.9.6+<commit>)`) |
| `readiness` | Report whether the selected OCR mode is ready (`--ocr` accepts `none`, `auto`, `windows-ai`, `raw-com` or `npu-emulated`) |
| `handoff` | Analyze existing images and emit a portable, hash-verified handoff (`--input`, `--out-dir`, optional `--resume`) |
| `extensions list` / `extensions mcp` / `extensions validate` | Inspect and validate the extension catalog (`list`, `mcp`, `validate`) |
| `update-check` | Compare the running version with the latest GitHub release (details below) |
| `specs` | Capture a settings page (default `ms-settings:about`) and write a system-specs JSON (details below) |

### harvest

Use `--image-analysis vision` to include image analysis from the local OmniParser and WinLM services. Studio and Harvest reuse the same image receipt for region IDs and bounds. The CLI defaults to `ocr` and skips these optional services.

```powershell
Yumlog.Native harvest --input C:\workspace\pictures `
  [--out-dir C:\workspace\pictures.yumlog-harvest] [--ffmpeg C:\tools\ffmpeg.exe]
  [--max-files 500]
```

Harvest reads existing local images, videos, and supported text documents. It does
not capture the desktop or provision a model. Each file receives OCR/structure
evidence, an atomic library, bitdot layers, measured visual layers when applicable,
tags, an inverse-luminance UI grid, an evidence-completeness grade, and a
source-verified receipt. The workspace output adds a node/edge semantic model,
similarity candidates and groups, reusable recognition patterns, and a verified
Paperboy ZIP containing the originals plus derived files.

Grades measure evidence completeness, not calibrated semantic accuracy. `0.62`
is the candidate-similarity threshold; grouping requires `0.75` (or an exact
SHA-256 match), so weak repeated patterns remain reviewable without silently
merging unrelated files. Exact duplicates use a star edge per additional matching
file; non-exact graphs retain at most 12 strongest neighbors per file and 20,000
candidates overall, keeping the documented 2,000-file maximum bounded in memory.
Inverse-HDR output means an inverse encoded-luminance UI layer; it does not
reconstruct scene HDR.

### speak and transcribe (gen-audio)

```
speak (--text text | --text-file path) --out-file path.wav [--engine kokoro_onnx] [--voice id]
      [--language en-us] [--python path] [--gen-audio-root path] [--json-out path]
transcribe --input path.wav [--model dir] [--device cpu|cuda] [--srt-out path]
           [--json-out path] [--python path] [--gen-audio-root path]
```

Yumlog calls [DarbotLM/gen-audio](https://github.com/DarbotLM/gen-audio) only through its two
CLI entry points, `python -m gen_audio.cli.render_speech` and `python -m gen_audio.cli.transcribe_vibevoice`.
The script goes to gen-audio on stdin as UTF-8. Yumlog accepts a WAV only when its SHA-256, sample
rate, and duration match the JSON receipt gen-audio prints. A non-zero gen-audio exit fails the
command with the tail of gen-audio's stderr.

Defaults come from the environment when a flag is omitted: `GEN_AUDIO_PYTHON`,
`GEN_AUDIO_ROOT` (its `src` is prepended to `PYTHONPATH`), `YUMLOG_GEN_AUDIO_ENGINE`
(else `kokoro_onnx`), `YUMLOG_GEN_AUDIO_VOICE`, `YUMLOG_GEN_AUDIO_LANGUAGE`
(else `en-us`), `GEN_AUDIO_VIBEVOICE_ASR_MODEL`, and `YUMLOG_GEN_AUDIO_DEVICE`
(else `cpu`). Studio additionally scans the configured `DLM_LIB_ROOT` and common
gen-audio checkout locations. A detected `G:\gen-audio` checkout selects its
`.venv-kokoro-onnx\Scripts\python.exe`, `kokoro_onnx`, and
`kokoro_onnx.af_heart` defaults. VibeVoice ASR is left unset unless an actual
checkpoint folder is present, conventionally
`<dlm-lib>\models\vibevoice-asr-hf`.

Studio exposes editable detected paths in a searchable Local Tools page, plus
"Transcribe with gen-audio VibeVoice" on Transcript and "Render with gen-audio"
on Voices. Saving a DLM library root creates its `models` and `services`
subfolders without moving model files.

Wingen local review defaults to the DarbotLM/winlm OpenAI-compatible runtime at
`http://127.0.0.1:8004` with model alias `winlm-local`. It reads `/v1/models` for
readiness and sends image review batches to `/v1/chat/completions`; the existing
source-linked evidence and confidence/provenance contract is unchanged.

### Wingen image

```
image status [--omniparser url] [--local-endpoint url] [--local-model name]
             [--no-omni] [--no-review]
image provision --feature ocr|description|all
image analyze --input path --out directory [--omniparser url]
              [--local-endpoint url] [--local-model name] [--no-omni]
              [--no-review] [--grid-cell-size n]
              [--provision-windows-models]
image eval --input image --reference json --analysis json --out directory
           [--hevc decoded-image] [--hevc-analysis json]
image version
image selftest
```

`image` also accepts `wingen` as its command prefix. `status` and `analyze` read
`WingenImage:*` defaults from the component's `appsettings.json`, then apply
environment variables and an optional operator settings file named by the
`settings` key. Explicit endpoint, model, and `--no-*` options can further narrow
that policy; they cannot re-enable an operator-disabled provider. Provisioning
and `--provision-windows-models` require
`WingenImage:EnableProvisioning=true`. Exit codes are `0` for completed results,
`2` for partial results, and `1` for runtime failure; argument errors use `64`.

`WingenImage:OmniParserEndpoint` is the direct image-analysis provider
(`127.0.0.1:9157` by default). `Backends:OmniParser:Origin` is the separately
owned Studio proxy target (`127.0.0.1:8000` by default), not a conflicting
fallback for direct Wingen analysis.

### record

```
record [--config path] [--out-file path] [--fps n] [--duration n]
       [--backend auto|nvenc|x265|ffmpeg] [--lossless true|false] [--preset name]
       [--container mp4] [--x265 path] [--capture-backend wgc]
       [--monitor-index n] [--disable-capture-border true|false]
       [--timed-metadata-out path]
```

`--timed-metadata-out` writes the `.mdkg` metadata sidecar that `runbook` and
`reason` consume. Without it you get video only and the reasoning commands have
nothing to read.

Backends fall back in order when `--backend auto`: NVENC, then x265, then
FFmpeg. `probe.nvenc.driverDll` in `selftest` reports whether
`nvEncodeAPI64.dll` is present on the machine.

```powershell
& $exe record --out-file .\out.mp4 --timed-metadata-out .\out.mdkg `
              --duration 4 --fps 15 --backend nvenc
```

### runbook

```
runbook --input path.mdkg [--json-out path] [--markdown-out path]
```

Emits an ordered list of steps, each carrying **proofs**: claim / path / value
triples where the path is a resolvable `mdkg://` citation.

```json
{ "claim": "frame index at this step",
  "path":  "mdkg://timing@0#/frameIndex",
  "value": "0" }
```

Every proof re-resolves against the source file, so a runbook can be verified
rather than trusted. `intel.runbook.proofsVerify` in `selftest` asserts this.
Measured on `hevc-swarm-out\baseline\artifacts\r2-churn2.mdkg`: **155 steps,
310 proofs** (two per step).

### reason

```
reason --input path.mdkg [--question text] [--model dir]
       [--provider cpu|auto] [--high-water 0..1]
       [--max-tokens n] [--max-segments n] [--json-out path]
```

The shipped ONNX Runtime GenAI package is the CPU build. `cpu` clears providers
declared by a copied model; `auto` preserves the model's own provider
declaration and may fail if it requires a package Yumlog does not ship. Values
such as `webgpu`, `dml`, `cuda`, and `qnn` are rejected explicitly rather than
reported as available accelerators.

See [ON-DEVICE-REASONING.md](ON-DEVICE-REASONING.md) for how grounding works and
what the model can and cannot see.

### watch

```
watch [--duration n] [--fps n] [--change-threshold n] [--ocr none|auto]
      [--narrate-every seconds] [--question text] [--out dir]
      [--model dir] [--provider cpu|auto] [--high-water 0..1]
      [--max-tokens n] [--json-out path]
```

Observes the live screen and narrates on an interval. Frames below
`--change-threshold` are skipped, so a static screen costs almost nothing.

> **Testing note.** Do not validate `watch` by generating synthetic full-screen
> windows. Fabricated input proves only that the tool can see the fabrication.
> Drive it with real application activity, with the operator's consent.

### selftest

```powershell
& $exe selftest
```

Returns JSON with top-level keys `passed`, `passedCount`, `failedCount`, and
**`cases`** (not `results` or `checks`).

| Group | Checks |
|---|---|
| `mdkg.*` | `layerTable.roundTrip`, `header.fixed128`, `timing.roundTrip`, `timing.coverageNoOverlap`, `semanticGraph.reconstruct`, `carrier.symmetry`, `unknownLayer.skip` |
| `intel.*` | `path.parseFormat`, `path.resolve`, `path.missingIsNone`, `timeline.ordered`, `timeline.window`, `runbook.deterministic`, `runbook.proofsVerify`, `runbook.markdown` |
| `probe.*` | `nvenc.driverDll` |

`mdkg.timing.coverageNoOverlap` ships with a negative control: it asserts that a
deliberately overlapping timeline *fails*, so the check cannot pass vacuously.

> **Build before you trust it.** Build output is not source. Rebuild before
> reading `selftest` as current.

## Configuration

Defaults live in `config\yumlog.native.json`; every value has a command-line
override. `config init --force` rewrites the file.

## Known rough edges

- **Unknown options fail fast.** A typo such as `--output` instead of
  `--out-file` exits 1 with the unsupported option name.
- **CLI JSON has trailing non-JSON text.** Slice between the first `{` and the
  last `}` before parsing.
- The unpackaged executable reports OCR `CapabilityMissing` by design; Windows AI
  OCR needs package identity with `systemAIModels`.

## update-check and specs (0.7.0)

```powershell
Yumlog.Native update-check [--repo owner/name] [--api url] [--timeout-ms n] [--json-out path]
Yumlog.Native specs [--out-dir path] [--capture-method auto|printwindow|screen] [--collect-only true] [--json-out path]
Yumlog.Native.exe --capture-specs   # Studio: capture Settings > System > About into the library after launch
```

Both read the `update` and `specs` sections of `config\yumlog.native.json`, then
`%LOCALAPPDATA%\DarbotLabs\Yumlog\yumlog.settings.json`, then `YUMLOG_UPDATE_*` / `YUMLOG_SPECS_*`.
Studio runs the update check on every launch; results go to `<data root>\logs\update-check.log`.
