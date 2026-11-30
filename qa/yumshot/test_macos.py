import os
import sys
import time
import unittest


@unittest.skipUnless(sys.platform == "darwin", "macOS WindowServer fixture")
class MacWindowTests(unittest.TestCase):
    def test_front_window(self):
        import ApplicationServices as AX
        import AppKit as A
        import Quartz
        from yumshot.macos import front_window

        if not Quartz.CGPreflightScreenCaptureAccess():
            self.skipTest("Screen Recording permission is unavailable")
        app = A.NSApplication.sharedApplication()
        app.setActivationPolicy_(A.NSApplicationActivationPolicyRegular)
        rect = A.NSMakeRect(30, 30, 320, 160)
        window = A.NSWindow.alloc().initWithContentRect_styleMask_backing_defer_(
            rect, A.NSWindowStyleMaskTitled, A.NSBackingStoreBuffered, False)
        window.setReleasedWhenClosed_(False)
        try:
            window.setTitle_("Yumshot macOS fixture")
            scroll = A.NSScrollView.alloc().initWithFrame_(A.NSMakeRect(0, 0, 320, 160))
            view = A.NSTextView.alloc().initWithFrame_(A.NSMakeRect(0, 0, 320, 3000))
            view.setString_("Visible sample\n" * 80 + "YUMSHOT-OFFSCREEN-END")
            scroll.setDocumentView_(view)
            window.setContentView_(scroll)
            app.finishLaunching()
            window.makeKeyAndOrderFront_(None)
            app.activateIgnoringOtherApps_(True)
            deadline = time.monotonic() + 4
            while time.monotonic() < deadline:
                A.NSRunLoop.currentRunLoop().runUntilDate_(A.NSDate.dateWithTimeIntervalSinceNow_(0.1))
                if A.NSWorkspace.sharedWorkspace().frontmostApplication().processIdentifier() == os.getpid():
                    break
            else:
                self.skipTest("Runner has no interactive foreground session")
            frame = front_window(True)
            self.assertEqual(frame.title, window.title())
            self.assertGreaterEqual(frame.image.width, 320)
            self.assertLessEqual(frame.image.width, 700)
            self.assertTrue(any(lo < hi for lo, hi in frame.image.getextrema()))
            if AX.AXIsProcessTrusted():
                self.assertIn("YUMSHOT-OFFSCREEN-END", frame.text)
        finally:
            window.close()
