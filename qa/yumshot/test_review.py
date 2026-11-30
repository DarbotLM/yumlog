import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from PIL import Image
from yumshot.core import Shot
from yumshot.review import review


@unittest.skipUnless(sys.platform == "win32" or os.environ.get("DISPLAY"), "requires Tk display")
class ReviewTests(unittest.TestCase):
    def exercise(self, button, change_text):
        import tkinter as tk
        from tkinter import ttk

        shot = Shot(Image.new("RGB", (80, 40), "blue"), "Preview fixture", "Private sample", "fixture")
        root = tk.Tk()
        root.withdraw()
        def descendants(widget):
            for child in widget.winfo_children():
                yield child
                yield from descendants(child)

        def choose():
            for control in descendants(root):
                if change_text and isinstance(control, tk.Text):
                    control.delete("1.0", "end")
                    control.insert("1.0", "Reviewed excerpt")
                if isinstance(control, ttk.Button) and control.cget("text") == button:
                    control.invoke()
                    return
        root.after_idle(choose)
        root.after(3000, root.destroy)
        with tempfile.TemporaryDirectory() as temp, patch.dict(os.environ, YUMSHOT_HOME=temp):
            with patch("tkinter.Tk", return_value=root):
                result = review(shot, "files", paperboy=True)
            if button == "Cancel":
                self.assertIsNone(result)
                self.assertEqual(list(Path(temp).iterdir()), [])
            else:
                self.assertIsNotNone(result)
                self.assertEqual((result / "window.txt").read_text(), "Reviewed excerpt")

    def test_cancel_leaves_library_empty(self):
        self.exercise("Cancel", False)

    def test_paperboy_receives_edited_text(self):
        self.exercise("Add to Paperboy", True)
