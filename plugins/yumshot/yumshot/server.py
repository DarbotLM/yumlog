import asyncio
import base64
import io
import json
import sys
from uuid import UUID

from mcp.server.mcpserver import MCPServer
from mcp.types import ImageContent, TextContent
from PIL import Image

from .core import attachment_dir, TEXT_LIMIT

server = MCPServer("Yumshot")


def contents(shot_id):
    directory = attachment_dir(shot_id)
    metadata = json.loads((directory / "yumshot.json").read_text(encoding="utf-8"))
    text = (directory / "window.txt").read_text(encoding="utf-8")[:TEXT_LIMIT]
    path = directory / "window.png"
    mime = "image/png"
    if path.stat().st_size <= 3_000_000:
        data = path.read_bytes()
    else:
        # Keep a full-resolution PNG on disk and send a bounded chat rendition.
        with Image.open(path) as original:
            frame = original.convert("RGB")
            frame.thumbnail((1920, 1920))
            output = io.BytesIO()
            frame.save(output, format="JPEG", quality=80)
            data = output.getvalue()
            mime = "image/jpeg"
    label = {"id": str(shot_id), "windowTitle": metadata["windowTitle"],
             "textSource": metadata["textSource"], "windowText": text}
    return [
        TextContent(type="text", text=json.dumps(label, ensure_ascii=False)),
        ImageContent(type="image", mimeType=mime, data=base64.b64encode(data).decode("ascii")),
    ]


@server.tool(structured_output=False)
def yumshot_attach(shot_id: UUID):
    """Attach the saved window image and text identified by the user's Yumshot ID."""
    return contents(str(shot_id))


@server.tool(structured_output=False)
async def yumshot_capture(delay_seconds: int = 3, image_only: bool = False):
    """Capture one window after a short delay. The user reviews it on their desktop before sharing it in this chat."""
    if not 0 <= delay_seconds <= 15:
        raise ValueError("delay_seconds must be between 0 and 15.")
    args = [sys.executable, "-m", "yumshot.cli", "review", "--in-chat", "--delay", str(delay_seconds)]
    if image_only:
        args.append("--image-only")
    proc = await asyncio.create_subprocess_exec(*args, stdout=asyncio.subprocess.PIPE,
                                                stderr=asyncio.subprocess.PIPE)
    try:
        stdout, stderr = await proc.communicate()
    finally:
        if proc.returncode is None:
            proc.kill()
            await proc.wait()
    if proc.returncode == 2:
        raise ValueError("The user cancelled the Yumshot.")
    if proc.returncode != 0:
        raise RuntimeError(stderr.decode(errors="replace").strip() or "Window capture failed.")
    return contents(stdout.decode("ascii").strip())
