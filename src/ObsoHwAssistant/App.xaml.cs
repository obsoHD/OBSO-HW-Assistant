using System.Threading;
using System.Windows;
using ObsoHwAssistant.Tray;

namespace ObsoHwAssistant;

public partial class App : Application
{
    const string MutexName = @"Local\ObsoHwAssistant.App";
    const string ShowEventName = @"Local\ObsoHwAssistant.Show";

    Mutex? _mutex;
    EventWaitHandle? _showEvent;
    AppController? _controller;
    TrayIcon? _tray;
    MainWindow? _window;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Uninstall: give other RGB software back everything OBSO took over, then exit. No window, no tray.
        if (e.Args.Contains("--hand-back-all", StringComparer.OrdinalIgnoreCase))
        {
            int code;
            try { code = Services.RgbTakeover.HandBackAllHeadless(); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Hand back failed: {0}", ex); code = 1; }
            Shutdown(code);
            return;
        }

        // Single instance: a second launch just asks the running one to show its window
        _mutex = new Mutex(true, MutexName, out bool first);
        if (!first)
        {
            // The other instance may just be exiting (restart/update): give it a moment to let go
            try { first = _mutex.WaitOne(2000); }
            catch (AbandonedMutexException) { first = true; }
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!first)
        {
            _showEvent.Set();
            Shutdown();
            return;
        }
        new Thread(() =>
        {
            while (_showEvent.WaitOne())
                Dispatcher.BeginInvoke(ShowWindow);
        }) { IsBackground = true, Name = "show-listener" }.Start();

        _controller = new AppController();
        // Whatever goes wrong, fans must not be left at a fixed speed: hand them back first
        AppDomain.CurrentDomain.UnhandledException += (_, _) => _controller?.Fans.EmergencyRestore();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _controller?.Fans.EmergencyRestore();
        DispatcherUnhandledException += (_, _) => _controller?.Fans.EmergencyRestore(); // not handled: the app still crashes
        // Sign-out and shutdown: hand the fans back synchronously, before Windows ends the process
        SessionEnding += (_, _) => _controller?.Fans.SessionEnding();
        _tray = new TrayIcon(_controller, ShowWindow, ShowPage);
        bool startHidden = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        if (!startHidden) ShowWindow();
        // --page=discord|settings opens the window on that page
        if (e.Args.FirstOrDefault(a => a.StartsWith("--page=", StringComparison.OrdinalIgnoreCase)) is { } page)
        {
            ShowWindow();
            _window!.ShowPage(page["--page=".Length..]);
        }
        // Fix up a start-with-Windows task made by an older version (it had a 72 h kill limit)
        _ = Task.Run(() => { try { Services.StartupTask.RepairIfNeeded(); } catch { } });
        await _controller.StartAsync();
    }

    void ShowWindow()
    {
        if (_controller == null) return;
        if (_window == null)
        {
            _window = new MainWindow(_controller);
            _window.Closed += (_, _) => _window = null;
        }
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    void ShowPage(string page)
    {
        ShowWindow();
        _window?.ShowPage(page);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _controller?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
