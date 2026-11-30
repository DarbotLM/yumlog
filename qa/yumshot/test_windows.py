import subprocess
import sys
import unittest
from unittest.mock import patch


@unittest.skipUnless(sys.platform == "win32", "Windows HWND and UI Automation fixture")
class WindowsWindowTests(unittest.TestCase):
    def test_targeted_window_and_offscreen_edit(self):
        from yumshot.windows import front_window
        # Use an off-screen fixture and supply its HWND so CI never captures the host desktop.
        setup = r"""
Add-Type -AssemblyName System.Windows.Forms
Add-Type -WarningAction SilentlyContinue -ReferencedAssemblies System.Windows.Forms -TypeDefinition @'
public class FixtureWindow : System.Windows.Forms.Form {
    protected override bool ShowWithoutActivation { get { return true; } }
}
'@
$form = New-Object FixtureWindow
$form.Text = 'Yumshot QA'
$form.StartPosition = 'Manual'
$form.Location = [Drawing.Point]::new(-16000, -16000)
$form.ClientSize = [Drawing.Size]::new(320, 180)
$form.ShowInTaskbar = $false
$edit = New-Object Windows.Forms.TextBox
$edit.Multiline = $true
$edit.Dock = 'Fill'
$edit.Text = ("Sample line" + [Environment]::NewLine) * 60 + 'YUMSHOT-OFFSCREEN-END'
$form.Controls.Add($edit)
$form.Show()
$null = $edit.Handle
[Console]::WriteLine($form.Handle.ToInt64())
[Console]::Out.Flush()
[Windows.Forms.Application]::Run()
"""
        proc = subprocess.Popen(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", setup],
                                stdout=subprocess.PIPE, text=True,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            hwnd = int(proc.stdout.readline())
            with patch("win32gui.GetForegroundWindow", return_value=hwnd):
                shot = front_window(True)
            self.assertEqual(shot.title, "Yumshot QA")
            self.assertGreaterEqual(shot.image.width, 320)
            self.assertLess(shot.image.width, 500)
            self.assertGreater(len(shot.image.getcolors(shot.image.width * shot.image.height)), 1)
            self.assertIn("YUMSHOT-OFFSCREEN-END", shot.text)
        finally:
            proc.terminate()
            proc.wait(timeout=8)
            proc.stdout.close()
