"""Take a single frame from a user-selected window through the desktop portal."""
import asyncio
import io
import os
import subprocess
from uuid import uuid4

from dbus_next import Message, MessageType, Variant
from dbus_next.aio import MessageBus
from PIL import Image

from .core import Shot

PORTAL = "org.freedesktop.portal.Desktop"
ROOT = "/org/freedesktop/portal/desktop"
CAST = "org.freedesktop.portal.ScreenCast"


async def pick_window():
    bus = await MessageBus(negotiate_unix_fd=True).connect()
    session = None
    pending = {}
    sender = bus.unique_name[1:].replace(".", "_")

    async def call(message):
        reply = await asyncio.wait_for(bus.call(message), 15)
        if reply.message_type == MessageType.ERROR:
            raise RuntimeError(f"Desktop portal {message.member} failed: {reply.error_name}")
        return reply

    def response(message):
        if (message.message_type == MessageType.SIGNAL and message.member == "Response"
                and message.interface == "org.freedesktop.portal.Request"):
            future = pending.get(message.path)
            if future and not future.done():
                future.set_result(message.body)

    async def request(member, signature, args, options):
        token = "yumshot" + uuid4().hex
        path = f"{ROOT}/request/{sender}/{token}"
        future = asyncio.get_running_loop().create_future()
        pending[path] = future
        options["handle_token"] = Variant("s", token)
        reply = await call(Message(destination=PORTAL, path=ROOT, interface=CAST,
                                   member=member, signature=signature, body=[*args, options]))
        if reply.body != [path]:
            raise RuntimeError("This portal does not support token-based requests.")
        status, result = await asyncio.wait_for(future, 120)
        if status == 1:
            raise RuntimeError("Window selection was cancelled.")
        if status:
            raise RuntimeError(f"The desktop portal refused {member}. Check that the compositor supports window sharing and PipeWire is running.")
        return result

    try:
        bus.add_message_handler(response)
        rule = f"type='signal',sender='{PORTAL}',interface='org.freedesktop.portal.Request',member='Response'"
        await call(Message(destination="org.freedesktop.DBus", path="/org/freedesktop/DBus",
                           interface="org.freedesktop.DBus", member="AddMatch", signature="s", body=[rule]))
        created = await request("CreateSession", "a{sv}", [],
                                {"session_handle_token": Variant("s", "yumshot" + uuid4().hex)})
        session = created["session_handle"].value
        await request("SelectSources", "oa{sv}", [session],
                      {"types": Variant("u", 2), "multiple": Variant("b", False)})
        result = await request("Start", "osa{sv}", [session, ""], {})
        streams = result["streams"].value
        if len(streams) != 1:
            raise RuntimeError("The desktop portal must return one window.")
        node, info = streams[0]
        if "source_type" in info and info["source_type"].value != 2:
            raise RuntimeError("The selected source is not a window.")
        remote = await call(Message(destination=PORTAL, path=ROOT, interface=CAST,
                                    member="OpenPipeWireRemote", signature="oa{sv}", body=[session, {}]))
        fd = remote.unix_fds[remote.body[0]]
        try:
            frame = subprocess.run(
                ["gst-launch-1.0", "-q", "pipewiresrc", f"fd={fd}", f"path={node}", "num-buffers=1",
                 "!", "videoconvert", "!", "pngenc", "!", "fdsink", "fd=1"],
                pass_fds=(fd,), capture_output=True, check=True, timeout=15,
            )
        finally:
            os.close(fd)
        with Image.open(io.BytesIO(frame.stdout)) as source:
            return Shot(source.convert("RGB"), "Selected Wayland window", "", "none")
    finally:
        try:
            if session:
                await call(Message(destination=PORTAL, path=session,
                                   interface="org.freedesktop.portal.Session", member="Close"))
        finally:
            bus.disconnect()
