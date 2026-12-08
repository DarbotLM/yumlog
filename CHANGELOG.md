# Changelog

All notable changes to Yumlog are recorded here. Versions follow `major.minor.patch`, and the product version is
kept in sync by `toolbox.ps1 -Step Uprev`.

## 0.9.6 - 2026-12-08

- Unified the managed runtime into one F# project and one `Yumlog.Native.exe`.
  Paperboy UI, MCP, Widget Studio, Wingen, review import, Studio, CLI, ACP and
  APIM now compile into the same executable and package payload.
- Replaced the generated WPF code-behind projects with runtime-loaded XAML
  modules owned by the F# app.
- Centralized managed build output under ignored `dist\build` via one
  `Directory.Build.props`; `toolbox.ps1 Gate` enforces the one-project topology.
- Removed Python and PowerShell test harnesses; the native and Widget self-tests
  plus existing PowerShell build/launch entry points are the release gate.
- Consolidated APIM, ACP stdio/HTTP, MCP JSON/SSE, plugin operations, image adapters,
  and runtime containment into F# sources compiled directly into `Yumlog.Native.dll`.
- Studio and its loopback API now share `Yumlog.Native.exe`; `--service` runs the same
  executable headless. Removed the separate APIM and Protocols projects and package component.
- Service launchers retain existing SCM registration and operator state for upgrades,
  but install and launch `Yumlog.Native.exe --service`.

## 0.9.5 - 2026-12-03

- Studio updates its saved FFmpeg directory when upgrading from an earlier managed Yumlog installation. Custom FFmpeg locations are preserved.
- Windows production packages include a verified FFmpeg 9.1 full build and the matching ffprobe. Studio and its CLI use the bundled tools.
- Studio, its native components and the NPU emulator share product version 0.9.5. The separately versioned Yumshot plugin ships as 0.2.0.

### Changed

- Studio Local Tools now auto-detects a `dlm-lib`, bundled/PATH FFmpeg, gen-audio
  checkout/Python, Kokoro engine/voice, and a real VibeVoice ASR checkpoint.
- Wingen local image review uses the DarbotLM/winlm OpenAI-compatible runtime at
  `127.0.0.1:8004` with the stable `winlm-local` alias.
- Native/APIM readiness includes `/bitnet` and `/wingen` on port 5118, with
  loopback-only provider diagnostics and DLM-root discovery.
- Direct Windows App SDK packages are aligned at 2.7.0, ONNX Runtime GenAI at
  0.20.0, and WebView2 at 1.0.4370.26 across native and Wingen projects.
- `Install-YumlogProduction.ps1` stops running `Yumlog.Native`, `Paperboy`,
  `Yumlog.APIM.Service`, and `Yumlog.WidgetStudio` processes before `-Force`
  replacement to prevent file-lock failures during in-place upgrades.
- Upgraded `plugins/yumshot` to `0.2.0` on **Pillow 13.0.0** and **MCP SDK 2.3.0** (`MCPServer`), plus `platformdirs>=4.14.8`, `pyperclip>=1.11.0`, `pywin32>=312`, and `setuptools>=84.0`.
- Upgraded `website/` (`yumlog-studio-wiki`) to **github-slugger 2.0.0** (ESM-compatible loader in `semantic-cards.js`) and verified Docusaurus production build.
- Aligned Gen-Audio Studio Local Tools integration with `DarbotLM/gen-audio v0.8.0`
  and the unified Python 3.15.2 `py315-2026.12.02` speech wheel stack (`DarbotLM/fonnx`).

## 0.9.0 - 2026-12-01

This release moves the product version from the in-source `0.7.2` to `0.9.0` for all components
(`Yumlog.Native`, `Yumlog.Native.Cli`, `Paperboy`, `Paperboy.Mcp`, `Yumlog.APIM.Service`,
`Yumlog.WidgetStudio`, `Yumlog.Protocols`, `Wingen.Image.Core`, `wingen.image`, the NPU emulator package, and the
`Yumlog.Native` MSIX manifest). The last published GitHub release is `v0.7.1`; no `0.8.x` version appears in the
source history, and `0.7.2` was never tagged. The changes below are the commits since `v0.7.1`.

The `0.9.0` build installed under `%LOCALAPPDATA%\DarbotLabs\Yumlog\0.9.0` was produced from commit `41d87b6`
(2026-11-25), which is an ancestor of this release. Commits listed from 2026-11-26 onward landed after that build.

### Added

- Graded workspace harvest (`a61dbb3`) and a side-by-side image vision provider comparison in Yumlog Studio (`a34cd20`).
- Yumlog product website with a dedicated `/wiki/` route, a navigable Studio wiki deck, front/back documentation cards
  and sidebar section navigation (2026-11-26 to 2026-11-28).
- Cross-platform Yumshot window attachments with Paperboy integration, plus Wayland and macOS capture verification
  (2026-11-29).
- Data-preserving MSIX package revisions (`41d87b6`), verified screenshot gallery and production installation, and
  bundled media probing required for production installs (2026-11-25).
- Yumlog Studio card runtime brought forward (`822d86a`).

### Changed

- Wingen image SDK and CLI use the shared `YumlogDotnetTfm` target selection so production builds work on both the
  .NET 10 and 11 SDKs (`00f4309`, `3f8e52c`).
- The Studio screenshot gallery resolves per Windows user (`163da68`).
- Studio smoke and APIM round-trip scripts are StrictMode-safe (`6c2b6ac`, `ea8b6d2`, `26a5683`).
- Product version and docs updated to 0.9.0 (README, `docs/NATIVE-CLI.md`, Paperboy and Native guides).

### Fixed and hardened

- The production installer verifies every component payload and native assembly against `release-manifest.json`
  before replacing an existing install (`f2e5dc6`).
- Paperboy tagging rejects linked (reparse) paths before validation and again at file open, keeping read-only HTTP
  analysis inside allowlisted roots (`b65be8d`).
- Harvest similarity graphs are bounded: exact duplicates use star edges and non-exact candidates keep a
  deterministic global top-N (`fd10ec8`).
- Paperboy Agent Card JSON repaired so card and extension catalogs parse (`40c45d9`).

## 0.7.1

Last published release. See the `v0.7.1` GitHub release and tag.