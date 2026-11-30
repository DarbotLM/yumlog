import subprocess
import tempfile
import time
from pathlib import Path

import ApplicationServices as AX
import Quartz
from AppKit import NSWorkspace
from PIL import Image

from .core import Shot, TEXT_LIMIT


def attribute(element, key):
    error, value = AX.AXUIElementCopyAttributeValue(element, key, None)
    return value if error == AX.kAXErrorSuccess else None


def accessible_text(pid, title):
    if not title or not AX.AXIsProcessTrusted():
        return ""
    app = AX.AXUIElementCreateApplication(pid)
    AX.AXUIElementSetMessagingTimeout(app, 0.5)
    deadline = time.monotonic() + 4
    # Identical titles cannot reliably associate an AX tree with a CG window.
    matches = [w for w in attribute(app, "AXWindows") or [] if attribute(w, "AXTitle") == title]
    if len(matches) != 1:
        return ""
    stack = matches
    lines, seen = [], set()
    length = 0
    for _ in range(1000):
        if not stack or length >= TEXT_LIMIT or time.monotonic() >= deadline:
            break
        element = stack.pop()
        if attribute(element, "AXSubrole") == "AXSecureTextField":
            continue
        for key in ("AXTitle", "AXValue", "AXDescription"):
            value = attribute(element, key)
            if isinstance(value, str) and value and value not in seen:
                seen.add(value)
                lines.append(value[:TEXT_LIMIT - length])
                length += len(lines[-1]) + 1
                if length >= TEXT_LIMIT:
                    break
        children = attribute(element, "AXChildren") or []
        stack.extend(reversed(children[:1000 - len(stack)]))
    return "\n".join(lines)


def front_window(include_text):
    app = NSWorkspace.sharedWorkspace().frontmostApplication()
    if app is None:
        raise RuntimeError("Bring an application window to the front.")
    pid = app.processIdentifier()
    flags = Quartz.kCGWindowListOptionOnScreenOnly | Quartz.kCGWindowListExcludeDesktopElements
    windows = Quartz.CGWindowListCopyWindowInfo(flags, Quartz.kCGNullWindowID) or []
    window = next((w for w in windows if w.get("kCGWindowOwnerPID") == pid
                   and w.get("kCGWindowLayer") == 0), None)
    if window is None:
        raise RuntimeError("No capturable window. Check macOS Screen Recording permission.")
    title = str(window.get("kCGWindowName", ""))
    with tempfile.TemporaryDirectory() as temp:
        path = Path(temp) / "window.png"
        subprocess.run(["/usr/sbin/screencapture", "-x", "-o",
                        f"-l{window['kCGWindowNumber']}", str(path)], check=True, timeout=10)
        with Image.open(path) as frame:
            image = frame.convert("RGB")
    text = accessible_text(pid, title) if include_text else ""
    return Shot(image, title or str(app.localizedName()), text, "Accessibility" if text else "none")
