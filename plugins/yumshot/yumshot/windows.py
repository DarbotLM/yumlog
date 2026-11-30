import ctypes
import subprocess
from pathlib import Path

import win32gui
import struct
from PIL import Image

from .core import Shot, TEXT_LIMIT


def window_image(hwnd):
    left, top, right, bottom = win32gui.GetWindowRect(hwnd)
    width, height = right - left, bottom - top
    if width <= 0 or height <= 0:
        raise RuntimeError("The active window has no drawable area.")
    dc = win32gui.GetWindowDC(hwnd)
    target = win32gui.CreateCompatibleDC(dc)
    bitmap = win32gui.CreateCompatibleBitmap(dc, width, height)
    try:
        previous = win32gui.SelectObject(target, bitmap)
        try:
            pointer = ctypes.c_void_p
            if not ctypes.windll.user32.PrintWindow(pointer(hwnd), pointer(target), 2):
                raise RuntimeError("This window did not provide a capture image.")
        finally:
            win32gui.SelectObject(target, previous)
        # Request top-down 32-bit pixels regardless of the display's color depth.
        header = ctypes.create_string_buffer(struct.pack("<IiiHHIIiiII", 40, width, -height, 1, 32, 0, 0, 0, 0, 0, 0))
        pixels = ctypes.create_string_buffer(width * height * 4)
        rows = ctypes.windll.gdi32.GetDIBits(pointer(dc), pointer(int(bitmap)), 0, height,
                                             pixels, header, 0)
        if rows != height:
            raise RuntimeError("Windows returned an incomplete frame.")
        return Image.frombytes("RGB", (width, height), pixels.raw, "raw", "BGRX")
    finally:
        win32gui.DeleteObject(bitmap)
        win32gui.DeleteDC(target)
        win32gui.ReleaseDC(hwnd, dc)


def front_window(include_text):
    ctypes.windll.user32.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))
    hwnd = win32gui.GetForegroundWindow()
    if not hwnd or hwnd in (win32gui.GetDesktopWindow(), ctypes.windll.user32.GetShellWindow()):
        raise RuntimeError("Bring an application window to the front and try again.")
    title = win32gui.GetWindowText(hwnd)
    image = window_image(hwnd)
    text = ""
    if include_text:
        script = Path(__file__).with_name("window-text.ps1")
        try:
            output = subprocess.run(
                ["powershell.exe", "-NoProfile", "-NonInteractive", "-File", str(script), str(hwnd)],
                capture_output=True, timeout=7, creationflags=subprocess.CREATE_NO_WINDOW,
            )
            if output.returncode == 0:
                text = output.stdout.decode("utf-8-sig", errors="replace").strip()[:TEXT_LIMIT]
        except (OSError, subprocess.TimeoutExpired):
            pass
    return Shot(image, title, text, "UI Automation" if text else "none")
