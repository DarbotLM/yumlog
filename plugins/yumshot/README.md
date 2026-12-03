# Yumshot

Yumshot attaches a single window image and the text its application exposes to a chat. A local preview lets you inspect the image, edit or omit the text, and choose where it goes. The chat plugin speaks MCP over stdio. Capture and review run on the computer with the display.

## Install

From the Yumlog repository root, run:

```sh
uv tool install ./plugins/yumshot
uv tool update-shell
```

Restart the terminal and any MCP host that needs the updated PATH. Python 3.10+ with Tk is required for the preview (`yumlog-yumshot 0.2.0` uses Pillow 13+ and MCP SDK 2.3+ `MCPServer`). An alternative is `python -m pip install ./plugins/yumshot` in an activated virtual environment. Use the installed executable's absolute path in clients that have a different PATH.

| Desktop | Window selection and text | Setup |
| --- | --- | --- |
| Windows | Foreground HWND, window rendering, and UI Automation document text and control values | Windows PowerShell 5.1 and the installed Python dependencies |
| macOS | Frontmost app window, Core Graphics window ID, and the corresponding Accessibility window | Grant Screen Recording permission to the launching application. Grant Accessibility for text. A missing or ambiguous accessible window produces an image-only capture. |
| Linux X11 | Active X11 window ID, window image and AT-SPI text matched by PID and window title | Install `xdotool`, `xwd`, ImageMagick, and your distribution's `python3-pyatspi`. AT-SPI uses `/usr/bin/python3`. GTK applications must expose accessibility information. |
| Linux Wayland | The system picker asks you to select one window. Yumshot reads one PipeWire frame. This backend provides an image only. | A portal backend offering **window** screencasts, PipeWire, and GStreamer with `gst-launch-1.0`, `pipewiresrc`, `videoconvert` and `pngenc`. Monitor-only portals cannot capture a Yumshot. |

On Debian-family distributions, `x11-apps` supplies `xwd`. Install `python3-tk` if the interpreter lacks Tk. The current-chat clipboard option on Linux also needs a clipboard provider such as `xclip` or `wl-copy`.

## Try a capture

```sh
yumshot review --delay 3 --destination current
```

Switch to the desired application during the delay. Inspect **Window** and **Available text**, then choose **Use Yumshot**. Accessible text can include lines above and below the viewport, up to 40,000 characters. App support varies. A protected or GPU-rendered window may return a blank image. Cancel the preview to discard the capture. Use `--image-only` to skip text collection entirely.

| Destination | Behavior |
| --- | --- |
| Current | Copies a prompt with the exact capture ID. Paste it into any chat with the local Yumshot plugin connected. |
| New | Opens a new Codex desktop draft with a Yumshot plugin mention and the ID. You can enter your question before sending. |
| Automatic | A capture requested by an MCP chat returns to that chat after review. A standalone shortcut opens a new Codex draft. Generic MCP clients do not expose another app's last-active chat. |
| Files | Saves the reviewed PNG, UTF-8 text, and versioned JSON manifest and displays their directory. |

For a keyboard shortcut, point your OS at `yumshot-desktop --destination current`. On Windows run `.\plugins\yumshot\Install-YumshotShortcut.ps1 -Destination current` to register **Ctrl+Alt+Y** in the Start menu. Pass `-Hotkey` to change it or delete the Yumshot Start menu shortcut to remove it. On macOS, assign a keyboard shortcut to a Shortcuts **Run Shell Script** action using the full executable path. On Linux, use the desktop's custom keyboard shortcut settings. The shortcut starts Yumshot on demand.

## Connect a chat

With the CLI installed, register the repository marketplace in Codex from the repository root:

```sh
codex plugin marketplace add .
codex plugin add yumshot@yumlog
```

Start a local chat and ask **“Take a Yumshot in five seconds so I can show you the error.”** Switch windows and approve the local preview. For an existing capture, ask **“Attach Yumshot <ID> and explain the error.”**

Other local MCP clients can launch the same executable:

```json
{
  "mcpServers": {
    "yumshot": { "command": "yumshot", "args": ["mcp"] }
  }
}
```

`yumshot_capture` opens the local review and returns the approved image and text in the calling chat. `yumshot_attach` accepts a saved UUID. Both return standard MCP text and image content. A client must support image tool results to display the image.

## Files and Yumlog integrations

`yumshot capture --delay 3` saves directly and prints the directory. Each capture gets a unique directory containing `window.png`, `window.txt`, and `yumshot.json`. Set `YUMSHOT_HOME` for both capture and MCP processes to select a library location. By default the library is under the user's platform data directory. Remove a capture's folder to delete the local copy. A chat that has already received the content retains its own copy according to that host's settings.

- **Paperboy Desktop, tray, and 9bit widget.** Choose **Add Yumshot**, switch to the target window within three seconds, then choose **Add to Paperboy** in the review. Paperboy adds the complete directory to the current payload. Use its existing Pack, Inspect, Unpack, or Toss commands to deliver it. The extension catalog lists the stdio server under `yumlog.yumshot.mcp`.
- **Yumlog Studio and Native CLI.** Studio's screenshot-directory picker can open the capture folder. For native image analysis and MDKG, run `dotnet run --project apps/Yumlog.Native/Yumlog.Native.Cli -c Release -- handoff --input "<capture-dir>/window.png" --out-dir "<new-output-dir>" --ocr none` on Windows. The original accessible text stays with the capture folder. The legacy Windows launcher supports `yumlog.cmd yumshot`.
- **Widget Studio.** The Paperboy capability-mesh sample declares Yumshot as a manually activated MCP capability. Widget Studio includes the declaration in its capability index, preview and exported package. The executable widget action lives in Paperboy Desktop.
- **APIM, recording, OCR and the NPU emulator.** Yumshot works without a running service or model. Its PNG is available for existing downstream OCR workflows. Recording and APIM use their existing interfaces.

Yumshot is distributed under the [Yumlog MIT license](LICENSE.txt).
