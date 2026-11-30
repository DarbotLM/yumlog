import os
import subprocess
import sys
from urllib.parse import urlencode


def open_draft(shot_id):
    prompt = f"[@Yumshot](plugin://yumshot@yumlog) Attach Yumshot {shot_id}."
    url = "codex://new?" + urlencode({"prompt": prompt})
    if sys.platform == "win32":
        os.startfile(url)
    else:
        subprocess.run(["open" if sys.platform == "darwin" else "xdg-open", url], check=True)


def review(shot, destination, in_chat=False, paperboy=False):
    import tkinter as tk
    from tkinter import messagebox, ttk
    from PIL import ImageTk
    from .core import save

    root = tk.Tk()
    root.title("Review Yumshot")
    root.minsize(480, 350)
    root.attributes("-topmost", True)
    frame = ttk.Frame(root, padding=12)
    frame.pack(fill="both", expand=True)
    ttk.Label(frame, text=shot.title, wraplength=520).pack(anchor="w")
    tabs = ttk.Notebook(frame)
    tabs.pack(expand=True, fill="both", pady=8)
    thumbnail = shot.image.copy()
    thumbnail.thumbnail((680, 380))
    photo = ImageTk.PhotoImage(thumbnail)
    tabs.add(ttk.Label(tabs, image=photo, anchor="center"), text="Window")
    editor = tk.Text(tabs, width=60, height=12, wrap="word")
    editor.insert("1.0", shot.text)
    tabs.add(editor, text=f"Available text ({len(shot.text):,} characters)")
    include = tk.BooleanVar(value=bool(shot.text))
    checkbox = ttk.Checkbutton(frame, text="Include text from this window, including off-screen text",
                               variable=include)
    checkbox.pack(anchor="w")
    result = None
    saved = None
    choice = tk.StringVar(value=destination)
    if not (in_chat or paperboy):
        modes = {"automatic": "Automatic", "current": "Copy for current chat",
                 "new": "New Codex chat", "files": "Save files"}
        row = ttk.Frame(frame)
        row.pack(fill="x", pady=6)
        ttk.Label(row, text="Destination").pack(side="left")
        ttk.OptionMenu(row, choice, destination, *modes.keys()).pack(side="left", padx=4)
        description = ttk.Label(row)
        description.pack(side="left")
        def describe(*_):
            label = modes[choice.get()]
            description.configure(text="New Codex draft from shortcut" if label == "Automatic" else label)
        choice.trace_add("write", describe)
        describe()
    actions = ttk.Frame(frame)
    actions.pack(anchor="e", pady=(8, 0))

    def accept():
        nonlocal result, saved
        try:
            if saved is None:
                shot.text = editor.get("1.0", "end-1c") if include.get() else ""
                if not shot.text:
                    shot.source = "none"
                saved = save(shot)
                editor.configure(state="disabled")
                checkbox.state(["disabled"])
                dismiss.configure(text="Close")
            mode = choice.get()
            if not (in_chat or paperboy):
                if mode == "current":
                    import pyperclip
                    pyperclip.copy(f"Attach Yumshot {saved.name} using the Yumshot plugin.")
                elif mode in ("automatic", "new"):
                    open_draft(saved.name)
                else:
                    messagebox.showinfo("Saved Yumshot", str(saved), parent=root)
            result = saved
            root.destroy()
        except Exception as error:
            # A failed handoff can be retried using the already reviewed files.
            detail = f"{error}\n\nYour reviewed files are in {saved}." if saved else str(error)
            messagebox.showerror("Yumshot", detail, parent=root)

    dismiss = ttk.Button(actions, text="Cancel", command=root.destroy)
    dismiss.pack(side="left", padx=6)
    action = "Add to Paperboy" if paperboy else "Attach to this chat" if in_chat else "Use Yumshot"
    ttk.Button(actions, text=action,
               command=accept).pack(side="left")
    root.mainloop()
    return result
