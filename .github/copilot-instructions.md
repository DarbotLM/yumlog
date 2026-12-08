# GitHub Copilot Instructions for Yumlog

## Project Overview

Darbot Yumlog is a local-first Windows toolkit with PowerShell/FFmpeg utilities,
native F# capture and HEVC recording, a WebView2 Agent Card Studio with Video,
Screenshot, Audio, Transcript, Agents, Voices, Insights, Harvest, and Settings,
typed MDKG metadata, verifiable runbooks, on-device reasoning, Paperboy WPF and
MCP apps, a local APIM/ACP service foundation, and Widget Studio authoring.

## Core Principles

- **Lightweight**: Keep the codebase minimal and dependencies minimal
- **Simple**: Easy to understand, use, and maintain
- **Efficient**: Optimize for performance using FFmpeg
- **Reliable**: Ensure consistent behavior across runs
- **Robust**: Handle edge cases and errors gracefully
- **Evidence over assertion**: Claims about a recording should carry a resolvable citation

## Architecture

### Ownership boundary
- Yumlog owns capture, recording, OCR, native domain/configuration/serialization, and MDKG.
- The Paperboy runtime inside the unified tree owns delivery/orchestration, SDK, executable APIM integration, and widget lifecycle.
- Retain this checkout's documented Paperboy components and existing commands; ownership is not deprecation.
- Publish native contract changes here with explicit format/schema compatibility evidence; downstream consumers adopt reviewed commits.
- Never copy private downstream code or data into this public repository without explicit publication approval.

### Directory Structure
- `Skills/`: Reusable PowerShell functions/modules (core functionality)
- `launchers/`: Top-level PowerShell scripts for user interaction
- `apps/Yumlog.Native/Yumlog.Native.fsproj`: the single F# project for the Yumlog Studio/CLI executable
- `docs/`: `NATIVE-CLI.md`, `ON-DEVICE-REASONING.md`
- `config/`: Configuration files (`tools.json`, `yumlog.native.json`)
- `.tools/`: Auto-installed dependencies (FFmpeg)
- `apps/Yumlog.Native/NativeServiceHost.fs`, `Protocol*.fs`: F# APIM/ACP/MCP implementation compiled into Yumlog.Native.dll; Studio and API share Yumlog.Native.exe
- `apps/Yumlog.Native/Paperboy/`: Paperboy WPF, bundle, capability, and MCP modules
- `apps/Yumlog.Native/Wingen/`: image-analysis modules
- `apps/Yumlog.Native/WidgetStudio/`: widget validation, preview, and package modules
- `apps/Yumlog.Native/src-tauri/`: NPU emulator build asset driven by the repository launcher

### Key Components
1. **Record-Screen.ps1**: Desktop video recording using FFmpeg
2. **Capture-Screens.ps1**: Periodic screenshot capture
3. **Run-FFmpeg.ps1**: FFmpeg execution wrapper
4. **yumlog.ps1**: Unified CLI for all operations
5. **yumlog-manager.html**: Web-based UI for managing recordings
6. **WgcCapture.fs / NvencHevc.fs / X265Encoder.fs / HevcMux.fs**: Native capture and HEVC encode path
7. **Mdkg.fs / MdkgIntel.fs**: `.mdkg` container plus timeline, citations, and runbooks
8. **OnDeviceLlm.fs**: Offline model reasoning and live screen watching
9. **SelfTest.fs**: Built-in correctness suite

## Working on the native stack

- Build `apps/Yumlog.Native/Yumlog.Native.fsproj` for both Studio and CLI automation; all managed components target .NET 11.
- Keep the nine Studio modes and their Paperboy flip-card/side-pane contracts aligned with `DesktopLibrary.tabs`.
- `bin/` and `obj/` are committed despite appearing in `.gitignore`. **Rebuild before trusting `selftest`**; compare `passedCount` and `failedCount` with the emitted `cases` array instead of assuming a fixed count.
- `selftest` JSON keys are `passed`, `passedCount`, `failedCount`, `cases`.
- CLI JSON output has trailing non-JSON text; slice between the first `{` and last `}`.
- Unknown CLI options are rejected with `Unknown option(s) for <command>` and a non-zero exit, so a flag typo fails loudly.
- To make a fact visible to `reason`, put it in the grounding string in `OnDeviceLlm.fs`. Runbook proofs are **not** sent to the model.

### Testing the screen-observation features

**Never fabricate screen content to test screen observation.** Generating synthetic full-screen windows proves only that the tool can see the fabrication, and it hijacks the operator's display. Validate `watch` and `follow` against real application activity, with explicit consent.

Prefer control experiments over single passing cases. Frame-rate reporting is verified at 12, 15, and 30 fps precisely because one passing rate cannot distinguish a correct read from a latched constant.

## Development Guidelines

### PowerShell Scripts
- Use `[CmdletBinding()]` for advanced function features
- Set `$ErrorActionPreference = 'Stop'` for proper error handling
- Provide sensible defaults for all parameters
- Include inline comments for complex logic
- Export functions when imported as modules
- Follow existing naming conventions (Verb-Noun)

### Configuration
- Keep PowerShell configuration in `config/tools.json` and native configuration in `config/yumlog.native.json`
- Preserve backward compatibility for missing native configuration sections
- Keep APIM settings in its component configuration; supply secrets through local environment/configuration, never tracked files
- Support command-line parameter overrides
- Use relative paths for portability

### Agent rules (mandatory)
- **No new Python test scripts.** Do not add `test_*.py`, `*_test.py`, `unittest`/`pytest` files, or Python smoke harnesses anywhere in this repository.
- **No new test scripts of any kind.** Do not add `*.Tests.ps1`, `Test-*.ps1`, `*.test.*`, or `qa/` harnesses. The repository ships builds and launches, not test suites.
- **Improve and enhance existing code.** Edit the existing file, module, or script that already owns the behavior. Do not create parallel copies, `-v2`/`-new`/`-fixed` variants, scratch scripts, or temporary worktrees/build directories in the repo.
- **Use the PowerShell build scripts, not ad-hoc commands.** Build, package, install, and launch only through the existing scripts: `toolbox.ps1` and `launchers/Build-*.ps1`, `Install-*.ps1`, `Start-*.ps1`, `Invoke-*.ps1`. Do not hand-run `dotnet build`, `cargo`, `npm`, or `msbuild` as a substitute; if a script lacks a capability, extend the script.
- Build output stays out of the tree: `Release/`, `Debug/`, `bin/`, `obj/`, `dist/`, and `target/` are ignored and must never be committed.

### Builds and launches
- Prefer builds and launches over test scripts
- Run the native extensibility script for native contract changes
- Validate APIM against `Yumlog.Native.exe --service` on an isolated loopback port; use Widget Studio `self-test` for widget changes
- Never install a Windows Service, register MSIX packages, provision OCR models, or capture a user's desktop as an ordinary unit-test step

### FFmpeg Integration
- Auto-install FFmpeg if not present
- Use `gdigrab` for screen capture on Windows
- Record HEVC with `libx265` (preset `medium`) by default; `libx264` (H.264) stays supported as an option
- Output to MP4 for videos, PNG for screenshots

### Code Style
- 4-space indentation
- Clear, descriptive variable names
- Minimal line length for readability
- Avoid unnecessary complexity

## Common Tasks

### Adding a New Command
1. Implement in the owning component; use Skills/*.ps1 for PowerShell functions
2. Wire the component's CLI, capability registry, or launcher as appropriate
3. Keep typed contracts, schema validation, and declared invocation behavior consistent
4. Preserve existing defaults and document capability/runtime requirements
5. Extend the existing native or Widget Studio self-test in the owning source file; do not create a new test script
6. Update README.md, Tasklist.md, and the affected component guide

### Modifying Core Functionality
1. Update the relevant Skills/*.ps1 file
2. Ensure backward compatibility or document breaking changes
3. Extend the owning component's existing in-code self-test when executable coverage is needed
4. Exercise the existing PowerShell build/validation entry point with focused scenarios
5. Update documentation

### Adding Configuration Options
1. Add to config/tools.json with sensible defaults
2. Update PowerShell scripts to read new config
3. Document in README.md
4. Update HTML manager UI if user-configurable

## Integration Points

- **CLI**: PowerShell scripts in launchers/
- **Web UI**: yumlog-manager.html for visual management
- **Automation**: Scripts are designed for CI/CD integration
- **AI Tools**: JSON config and structured output for programmatic access

## Testing Strategy

- Use the native in-code self-test and Widget Studio self-test for repeatable managed validation.
- Use `toolbox.ps1 Gate` as the primary build and validation entry point.
- Use focused existing PowerShell launchers only for the contract they already own.
- Keep FFmpeg, Windows package, OCR provisioning, and desktop-capture validation opt-in.

## Performance Considerations

- Use FFmpeg's hardware acceleration when available
- Minimize file I/O operations
- Keep memory footprint low
- Optimize for fast startup time

## Security & Privacy

- **Local-first**: Recordings, bundles, metadata, and logs can contain private user data
- **Explicit networking**: Dependency/model downloads and configured HTTP connectors may use the network; do not claim all operations are offline
- **Credentials**: Never commit API keys, environment secrets, or signing certificates
- **Publication**: Do not newly stage generated outputs or downloaded third-party archives; inspect explicit staged paths
- **Execution**: A declarative capability is not proof of an executable backend or a sandbox; document implementation limits honestly

## Documentation

- Keep README.md concise and user-focused
- Tasklist.md contains detailed technical documentation
- Component READMEs and the native extension/MDKG guides define component-specific contracts
- Keep historical research notes distinct from current implementation documentation
- Inline comments for complex logic
- Update affected guides alongside source changes; keep examples runnable from the repository root

## Best Practices for AI Agents

When working on this repository:
1. Always check existing tests before making changes
2. Maintain backward compatibility
3. Keep changes minimal and focused
4. Test with actual FFmpeg operations when possible
5. Update documentation alongside code changes
6. Follow the established directory structure
7. Preserve the "no telemetry" and "local execution" principles
8. Keep the tool simple and avoid feature creep
