#!/bin/sh
set -eu
openbox >/dev/null 2>&1 &
wm=$!
/usr/bin/python3 "$(dirname "$0")/gtk_window.py" &
app=$!
trap 'kill "$app" "$wm" 2>/dev/null || true' EXIT
window=$(timeout 15 xdotool search --sync --onlyvisible --name '^Yumshot fixture$' | head -1)
xdotool windowactivate --sync "$window"
out=$(yumshot capture)
python - "$out" <<'PY'
import json, sys
from pathlib import Path
from PIL import Image
shot = Path(sys.argv[1])
meta = json.loads((shot / "yumshot.json").read_text())
assert meta["windowTitle"] == "Yumshot fixture", meta
assert meta["textSource"] == "AT-SPI", meta
assert "YUMSHOT-OFFSCREEN-END" in (shot / "window.txt").read_text()
with Image.open(shot / "window.png") as frame:
    assert frame.size == (370, 150), frame.size
print("X11 captured one 370 x 150 window and off-screen GTK text.")
PY
