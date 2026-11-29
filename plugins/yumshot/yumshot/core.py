import json
import os
import shutil
import sys
import tempfile
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from uuid import UUID, uuid4

from PIL import Image
from platformdirs import user_data_path

TEXT_LIMIT = 40000


@dataclass
class Shot:
    image: Image.Image
    title: str
    text: str
    source: str


def capture(include_text=True):
    if sys.platform == "win32":
        from .windows import front_window
    elif sys.platform == "darwin":
        from .macos import front_window
    elif sys.platform.startswith("linux"):
        from .linux import front_window
    else:
        raise RuntimeError(f"Unsupported desktop: {sys.platform}")
    return front_window(include_text)


def library():
    custom = os.environ.get("YUMSHOT_HOME")
    return Path(custom) if custom else user_data_path("Yumshot", "Yumlog") / "shots"


def save(shot):
    root = library()
    root.mkdir(parents=True, exist_ok=True, mode=0o700)
    shot_id = str(uuid4())
    stage = Path(tempfile.mkdtemp(dir=root, prefix=".pending-"))
    destination = root / shot_id
    try:
        shot.image.save(stage / "window.png", "PNG")
        (stage / "window.txt").write_text(shot.text[:TEXT_LIMIT], encoding="utf-8")
        metadata = {
            "schema": "yumlog.yumshot/1", "id": shot_id, "windowTitle": shot.title,
            "capturedOn": sys.platform, "savedAt": datetime.now(timezone.utc).isoformat(),
            "textSource": shot.source, "image": "window.png", "text": "window.txt",
            "width": shot.image.width, "height": shot.image.height,
        }
        (stage / "yumshot.json").write_text(json.dumps(metadata, indent=2), encoding="utf-8")
        stage.rename(destination)
    finally:
        if stage.exists():
            shutil.rmtree(stage)
    return destination


def attachment_dir(shot_id):
    try:
        canonical = str(UUID(shot_id))
    except (ValueError, TypeError, AttributeError):
        raise ValueError("Supply the UUID shown in the Yumshot preview.") from None
    directory = library() / canonical
    if not directory.is_dir():
        raise ValueError("This Yumshot is unavailable in the local library.")
    return directory
