import base64
import io
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from PIL import Image
from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client
from yumshot import core
from yumshot.server import contents


class AttachmentTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.home = Path(directory.name)
        env = patch.dict(os.environ, YUMSHOT_HOME=str(self.home))
        env.start()
        self.addCleanup(env.stop)
        self.shot = core.Shot(Image.new("RGB", (80, 60), "red"), "Fixture", "Off-screen Ω", "fixture")

    def test_no_partial_capture_on_error(self):
        with patch.object(self.shot.image, "save", side_effect=OSError("disk full")):
            with self.assertRaises(OSError):
                core.save(self.shot)
        self.assertEqual(list(self.home.iterdir()), [])

    def test_portable_files_and_unique_ids(self):
        first, second = core.save(self.shot), core.save(self.shot)
        self.assertNotEqual(first, second)
        metadata = json.loads((first / "yumshot.json").read_text())
        self.assertEqual(metadata["id"], first.name)
        self.assertEqual((first / metadata["text"]).read_text(encoding="utf-8"), self.shot.text)
        self.assertTrue((first / metadata["image"]).is_file())
        with self.assertRaises(ValueError):
            contents("../sensitive")

    def test_backend_import(self):
        if sys.platform == "darwin":
            from yumshot import macos
            self.assertTrue(callable(macos.AX.AXUIElementCopyAttributeValue))
        elif sys.platform == "win32":
            from yumshot.windows import window_image
            self.assertTrue(callable(window_image))
        else:
            from yumshot.wayland import pick_window
            self.assertTrue(callable(pick_window))

    async def test_real_stdio_attachment(self):
        directory = core.save(self.shot)
        server = StdioServerParameters(command=sys.executable, args=["-m", "yumshot.cli", "mcp"],
                                      env={"YUMSHOT_HOME": str(self.home)})
        async with stdio_client(server) as streams, ClientSession(*streams) as client:
            await client.initialize()
            tools = await client.list_tools()
            self.assertEqual({t.name for t in tools.tools}, {"yumshot_attach", "yumshot_capture"})
            reply = await client.call_tool("yumshot_attach", {"shot_id": directory.name})
            self.assertFalse(reply.is_error)
            description, frame = reply.content
            self.assertEqual(json.loads(description.text)["windowText"], self.shot.text)
            with Image.open(io.BytesIO(base64.b64decode(frame.data))) as image:
                self.assertEqual(image.getpixel((20, 20)), (255, 0, 0))
            bad = await client.call_tool("yumshot_capture", {"delay_seconds": -1})
            self.assertTrue(bad.is_error)
