import argparse
import sys
import time

from .core import capture, save


def parser():
    root = argparse.ArgumentParser(prog="yumshot", description="Capture one app window for a chat.")
    commands = root.add_subparsers(dest="command", required=True)
    for name in ("review", "capture"):
        sub = commands.add_parser(name, help="review before sharing" if name == "review" else "save to local files")
        sub.add_argument("--delay", type=int, choices=range(0, 16), default=0, metavar="0..15",
                         help="seconds to switch to the desired window")
        sub.add_argument("--image-only", action="store_true", help="skip accessible text collection")
        if name == "review":
            sub.add_argument("--destination", choices=("automatic", "current", "new", "files"),
                             default="automatic")
            caller = sub.add_mutually_exclusive_group()
            caller.add_argument("--in-chat", action="store_true", help=argparse.SUPPRESS)
            caller.add_argument("--paperboy", action="store_true", help="review and return the bundle source directory")
    commands.add_parser("mcp", help="serve local tools over stdio")
    return root


def execute(args):
    if args.command == "mcp":
        from .server import server
        server.run()
        return 0
    time.sleep(args.delay)
    shot = capture(not args.image_only)
    if args.command == "review":
        from .review import review
        directory = review(shot, args.destination, args.in_chat, args.paperboy)
        if directory is None:
            return 2
    else:
        directory = save(shot)
    if sys.stdout is not None:
        print(directory.name if getattr(args, "in_chat", False) else directory)
    return 0


def main():
    try:
        return execute(parser().parse_args())
    except Exception as error:
        print(f"Yumshot: {error}", file=sys.stderr)
        return 1


def desktop():
    try:
        return execute(parser().parse_args(["review", *sys.argv[1:]]))
    except Exception as error:
        from tkinter import messagebox
        messagebox.showerror("Yumshot", str(error))
        return 1


if __name__ == "__main__":
    sys.exit(main())
