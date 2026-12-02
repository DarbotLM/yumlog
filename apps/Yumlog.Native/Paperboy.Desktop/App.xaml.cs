using Paperboy.Desktop.Mcp;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;

namespace Paperboy.Desktop;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    private MainWindow? _mainWindow;
    private WidgetWindow? _widgetWindow;
    private TrayIconController? _trayIcon;
    private bool _reviewingYumshot;

    internal async void AddYumshotToBundle()
    {
        if (_reviewingYumshot) return;
        _reviewingYumshot = true;
        try
        {
            var start = new ProcessStartInfo("yumshot.exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                ArgumentList = { "review", "--paperboy", "--delay", "3" }
            };
            start.Environment["PYTHONIOENCODING"] = "utf-8";
            using var process = Process.Start(start) ?? throw new IOException("Yumshot could not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var directory = (await output).Trim();
            var message = (await error).Trim();
            if (process.ExitCode == 2) return;
            if (process.ExitCode != 0 || !File.Exists(Path.Combine(directory, "yumshot.json")))
                throw new IOException(message.Length > 0 ? message : "Yumshot did not return a capture.");
            ShowPaperboyWindow();
            _mainWindow!.AddSources([directory]);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            System.Windows.MessageBox.Show("Install the Yumshot plugin CLI and put yumshot.exe on PATH, then restart Paperboy.", "Add Yumshot");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Add Yumshot");
        }
        finally { _reviewingYumshot = false; }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Any(arg => string.Equals(arg, "--mcp", StringComparison.OrdinalIgnoreCase)))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await PaperboyMcpServer.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), e.Args);
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        base.OnStartup(e);
        _trayIcon = new TrayIconController(this);
        ShowPaperboyWindow();
        ShowWidgetWindow();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        base.OnExit(e);
    }

    public void ShowPaperboyWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow();
            _mainWindow.Closed += (_, _) => _mainWindow = null;
        }

        ShowAndActivate(_mainWindow);
    }

    public void ShowWidgetWindow()
    {
        if (_widgetWindow is null)
        {
            _widgetWindow = new WidgetWindow();
            _widgetWindow.Closed += (_, _) => _widgetWindow = null;
        }

        ShowAndActivate(_widgetWindow);
    }

    private static void ShowAndActivate(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Show();
        window.Activate();
    }
}

