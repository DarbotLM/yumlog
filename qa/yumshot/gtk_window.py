"""Synthetic X11 window used by the desktop smoke test under Xvfb."""
import gi
gi.require_version("Gtk", "3.0")
from gi.repository import Gtk

window = Gtk.Window(title="Yumshot fixture")
window.set_default_size(370, 150)
view = Gtk.TextView()
view.get_buffer().set_text("Public sample\n" * 100 + "YUMSHOT-OFFSCREEN-END")
scroll = Gtk.ScrolledWindow()
scroll.add(view)
window.add(scroll)
window.show_all()
Gtk.main()
