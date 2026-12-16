# Yumlog NPU Emulator

The NPU Emulator is a same-origin web interface served by the Yumlog APIM
process at `http://127.0.0.1:5118/npu-emulator`. Yumlog.Native owns the full
feature state, container probe, model catalog, trace journal, and recognition
contract; the former Rust/Tauri shell is not a runtime dependency.

Start the service host and open the UI:

```powershell
.\apps\Yumlog.Native\Yumlog.Native.exe --apim
.\apps\Yumlog.Native\Yumlog.Native.exe --npu-emulator
```

The UI and clients use stateless Streamable MCP at `/mcp` with ordinary JSON
requests. The same endpoint accepts SSE negotiation for streaming clients.
There is no NPU-specific listener or stdio process.

## MCP operations

- `yumlog.npu.features`
- `yumlog.npu.state`
- `yumlog.npu.ensureReady`
- `yumlog.npu.probe`
- `yumlog.npu.models`
- `yumlog.npu.traces`
- `yumlog.npu.recognize`

Recognition requires an image inside `Protocols:AllowedRoots` and preserves the
`npu-emulated-cpu` mode. Provisioning currently performs an explicit container
runtime probe; it never downloads a worker automatically.
