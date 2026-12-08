# Yumlog NPU Emulator Container

Yumlog NPU Emulator Container is a native Rust/Tauri app for building an inspectable CPU-native runtime layer that mirrors the lifecycle of NPU-gated Windows AI workloads. It is intentionally framed as an emulated NPU harness, not as a fallback OCR path and not as evidence of physical NPU execution.

The app is the lifecycle research surface for future model/package provisioning,
containerized execution, trace capture, and output projection into Yumlog-compatible
OCR records. Those DTOs and probes are executable today; the worker and OCR
pipeline are not.

## MVP scope

- Native Tauri desktop shell.
- Rust runtime state machine for `systemAIModels`-style readiness.
- First-class `npu-emulated-cpu` target.
- Container runtime probe and explicit worker-unavailable state.
- Trace records for readiness and recognition attempts.
- Tauri command surface that Yumlog.Native can call through a local bridge in a later phase.

## Development

```powershell
cd apps\Yumlog.Native\Yumlog.NpuEmulator
npm install --ignore-scripts
npm run dev
```

The desktop runtime uses the Tauri 3 CEF/GTK4 stack. It keeps the Chromium
runtime consistent across platforms and resolves the GTK2-era `glib 0.18`
dependency outside the patched range. Tauri 3 is currently alpha, and CEF builds
require Rust 1.95+, CMake, Ninja, and a C/C++ toolchain. The first build downloads
the pinned CEF distribution; later builds reuse it.
The CEF dependency chain pins an older Kuchikiki PHF generator, so the repository
patches that build-only crate in `src-tauri/vendor/phf_generator-randfix` to use
`rand 0.8.6` and avoids retaining the vulnerable `rand 0.7` family.

Rust-only validation:

```powershell
cd apps\Yumlog.Native\Yumlog.NpuEmulator
npm run test
npm run check
npm run build:exe
```

The wrapper keeps Cargo output under the short `C:\y\npu` path, avoiding the
Windows path-length limit in nested Tauri/CEF objects. `npm run build` produces
the installer/MSIX production bundle.

## Runtime model

The emulator mirrors Windows AI feature states. Docker availability is only a
probe: it never changes the feature to `Ready`.

| State | Meaning in emulator |
|---|---|
| `Ready` | Worker image/runtime is available and a model session is warm. |
| `NotReady` | Capability is known, but the worker/model has not been provisioned. |
| `NotSupportedOnCurrentSystem` | Host cannot run the configured container/runtime path. |
| `DisabledByUser` | The feature was explicitly disabled in emulator config. |
| `CapabilityMissing` | The emulated feature is not registered in the local registry. |
| `NotCompatibleWithSystemHardware` | The selected emulation profile cannot satisfy required execution semantics. |
| `OSUpdateNeeded` | Host runtime dependencies are too old for the requested profile. |

## Contract

The UI currently calls Tauri commands directly. A local HTTP or named-pipe bridge should be added once Yumlog.Native integrates with the emulator.

Primary commands:

- `get_features`
- `get_text_recognizer_state`
- `ensure_text_recognizer_ready` (records that no worker is bundled)
- `recognize_text`
- `probe_container_runtime`
- `list_models`
- `list_traces`

## Why this exists

Windows AI `TextRecognizer` exposes an opaque NPU-gated API. Yumlog needs an adaptive runtime layer that can observe and reproduce the harness shape on CPU-native infrastructure for research and validation. This app is the place to build that layer directly.

## Executable status

The executable Tauri app currently provides state DTOs, Docker probing, model
metadata, request validation, and an in-memory trace journal. It does not pull a
worker image, warm a model, or run OCR. A recognition request returns
`isAvailable: false` with an explicit worker-not-implemented message. The
working CPU OCR path in the unified native F# stack is `Windows.Media.Ocr` under
the `npu-emulated` mode; that is CPU emulation only and does not call this
Tauri app. The physical-NPU-capable path is packaged Windows AI
`TextRecognizer`, whose platform-managed execution residency is not exposed by
Yumlog.
