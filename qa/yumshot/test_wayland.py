import io
import os
import subprocess
import sys
import unittest
from unittest.mock import patch

from PIL import Image


@unittest.skipUnless(sys.platform.startswith("linux"), "Linux desktop portal")
class WaylandTests(unittest.IsolatedAsyncioTestCase):
    async def simulate(self, source_type=2, status=0):
        from dbus_next import Message, MessageType, Variant
        from yumshot import wayland

        buffer = io.BytesIO()
        Image.new("RGB", (83, 46), "blue").save(buffer, "PNG")
        calls = []
        handlers = []
        fd = None

        class Bus:
            unique_name = ":1.11"

            async def connect(self):
                return self

            def add_message_handler(self, callback):
                handlers.append(callback)

            def disconnect(self):
                calls.append("disconnect")

            async def call(self, msg):
                nonlocal fd
                calls.append(msg.member)
                msg.serial = len(calls)
                if msg.member in ("AddMatch", "Close"):
                    return Message.new_method_return(msg)
                if msg.member == "OpenPipeWireRemote":
                    fd = os.open(os.devnull, os.O_RDONLY)
                    return Message.new_method_return(msg, "h", [0], unix_fds=[fd])
                options = msg.body[-1]
                request_path = wayland.ROOT + "/request/1_11/" + options["handle_token"].value
                data = {}
                if msg.member == "CreateSession":
                    data["session_handle"] = Variant("s", wayland.ROOT + "/session/1_11/test")
                if msg.member == "SelectSources":
                    assert options["types"].value == 2
                    assert not options["multiple"].value
                if msg.member == "Start":
                    data["streams"] = Variant("a(ua{sv})", [[42, {"source_type": Variant("u", source_type)}]])
                # The portal may signal before the method reply is dispatched.
                handlers[0](Message(path=request_path, interface="org.freedesktop.portal.Request",
                                    member="Response", message_type=MessageType.SIGNAL, signature="ua{sv}",
                                    body=[status if msg.member == "Start" else 0, data]))
                return Message.new_method_return(msg, "o", [request_path])

        def frame(args, **kwargs):
            assert kwargs["pass_fds"] == (fd,)
            assert "path=42" in args and "num-buffers=1" in args
            return subprocess.CompletedProcess(args, 0, stdout=buffer.getvalue())

        with patch.object(wayland, "MessageBus", return_value=Bus()), patch.object(
                wayland.subprocess, "run", side_effect=frame) as render:
            if status or source_type != 2:
                with self.assertRaises(RuntimeError):
                    await wayland.pick_window()
                render.assert_not_called()
                self.assertNotIn("OpenPipeWireRemote", calls)
            else:
                shot = await wayland.pick_window()
                self.assertEqual(shot.image.size, (83, 46))
                self.assertEqual(shot.text, "")
                with self.assertRaises(OSError):
                    os.fstat(fd)
        self.assertEqual(calls[-2:], ["Close", "disconnect"])

    async def test_selected_window_and_fd(self):
        await self.simulate()

    async def test_reject_monitor(self):
        await self.simulate(source_type=1)

    async def test_cancel_closes_session(self):
        await self.simulate(status=1)
