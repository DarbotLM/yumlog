import asyncio
import io
import os
import shutil
import subprocess
from pathlib import Path

from PIL import Image

from .core import Shot, TEXT_LIMIT


def run(*args, data=None):
    return subprocess.run(args, input=data, capture_output=True, check=True, timeout=10).stdout


def front_window(include_text):
    if os.environ.get("WAYLAND_DISPLAY") or os.environ.get("XDG_SESSION_TYPE") == "wayland":
        from .wayland import pick_window
        return asyncio.run(pick_window())
    if not os.environ.get("DISPLAY"):
        raise RuntimeError("Run Yumshot in an interactive X11 or Wayland session.")
    window = run("xdotool", "getactivewindow").decode().strip()
    if not window.isdecimal() or int(window) <= 0:
        raise RuntimeError("No active application window.")
    title = run("xdotool", "getwindowname", window).decode(errors="replace").strip()
    dump = run("xwd", "-silent", "-id", window)
    png = run(shutil.which("magick") or "convert", "xwd:-", "png:-", data=dump)
    with Image.open(io.BytesIO(png)) as frame:
        image = frame.convert("RGB")
    text = ""
    if include_text:
        try:
            pid = run("xdotool", "getwindowpid", window).decode().strip()
            text = run("/usr/bin/python3", str(Path(__file__).with_name("atspi.py")),
                       pid, title).decode("utf-8").strip()[:TEXT_LIMIT]
        except (OSError, subprocess.SubprocessError):
            pass
    return Shot(image, title, text, "AT-SPI" if text else "none")
