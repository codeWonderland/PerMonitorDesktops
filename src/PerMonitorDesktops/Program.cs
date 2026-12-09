using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using PerMonitorDesktops.UI;
using Forms = System.Windows.Forms;

namespace PerMonitorDesktops;

public static class Program
{
    public const string RepoUrl = "https://github.com/codeWonderland/PerMonitorDesktops";

    [STAThread]
    public static int Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\PerMonitorDesktops.SingleInstance", out bool isFirst);
        if (!isFirst) return 0;

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        AppHost? host = null;
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Write($"Unhandled UI exception: {e.Exception}");
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Write($"Fatal exception: {e.ExceptionObject}");
            try { host?.Manager.ShowAll(); } catch { }
        };
        app.Startup += (_, _) =>
        {
            try { host = new AppHost(); }
            catch (Exception ex)
            {
                Log.Write($"Startup failed: {ex}");
                MessageBox.Show($"PerMonitorDesktops failed to start:\n\n{ex.Message}", "PerMonitorDesktops");
                app.Shutdown(1);
            }
        };
        return app.Run();
    }
}

public sealed class AppHost
{
    public DesktopManager Manager { get; }
    private readonly Settings _settings;
    private readonly MessageWindow _messages;
    private readonly HotkeyManager _hotkeys;
    private readonly WindowEventHook _windowEvents;
    private readonly OverviewController _overview;
    private readonly SwitchIndicator _indicator = new();
    private readonly Forms.NotifyIcon _tray;
    private readonly DispatcherTimer _timer;

    public AppHost()
    {
        _settings = Settings.Load();
        if (_settings.IsFirstRun) StartupRegistration.Set(true);

        Manager = new DesktopManager(_settings);
        _overview = new OverviewController(Manager);
        Manager.Switched += (mon, index, count) =>
        {
            if (_settings.ShowSwitchIndicator) _indicator.ShowOn(mon, index, count);
        };

        _messages = new MessageWindow();
        _messages.Hotkey += OnHotkey;
        _messages.DisplayChanged += () => { _overview.Close(); Manager.OnDisplayChange(); };
        _messages.PoweringDown += why => { _overview.Close(); Manager.OnSuspendOrDisplayOff(why); };
        _messages.PoweredUp += why => Manager.OnResumeOrDisplayOn(why);

        // An app re-showing one of our hidden windows (e.g. notification clicked): go to its desktop.
        // Claimed synchronously, acted on right after, so we never act inside a nested message loop.
        _windowEvents = new WindowEventHook();
        _windowEvents.WindowShownOrActivated += h =>
        {
            // Windows Hello / passkey prompts often open behind other windows without focus.
            if (WindowOps.IsCredentialPrompt(h) && Native.GetForegroundWindow() != h)
            {
                Dispatcher.CurrentDispatcher.BeginInvoke(() =>
                {
                    try { WindowOps.BringToFront(h); Log.Write($"Credential prompt {h} shown; brought it to the front."); }
                    catch (Exception ex) { Log.Write($"Raising credential prompt {h} failed: {ex}"); }
                });
                return;
            }
            if (!Manager.TryClaimSelfShownWindow(h)) return;
            Dispatcher.CurrentDispatcher.BeginInvoke(() =>
            {
                try { _overview.Close(); Manager.FollowWindow(h); }
                catch (Exception ex) { Log.Write($"Following window {h} failed: {ex}"); }
            });
        };

        _hotkeys = new HotkeyManager(_messages.Handle);
        foreach (var (action, spec) in _settings.Hotkeys) _hotkeys.Register(action, spec);

        _tray = BuildTray();

        if (_hotkeys.Failures.Count > 0)
        {
            string msg = string.Join("\n", _hotkeys.Failures);
            Log.Write($"Hotkey registration problems: {msg}");
            _tray.ShowBalloonTip(8000, "Some shortcuts are unavailable", msg + "\n\nIs another virtual desktop tool still running?", Forms.ToolTipIcon.Warning);
        }
        else if (_settings.IsFirstRun)
        {
            _tray.ShowBalloonTip(6000, "PerMonitorDesktops is running",
                "Alt+Left / Alt+Right switch desktops on the monitor under your mouse. Alt+Q shows the overview.", Forms.ToolTipIcon.Info);
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            try { Manager.Tick(); }
            catch (Exception ex) { Log.Write($"Tick failed: {ex}"); }
        };
        _timer.Start();
    }

    private void OnHotkey(int id)
    {
        string? action = _hotkeys.ActionFor(id);
        if (action == null) return;
        Native.SendMenuMaskKey();
        try
        {
            if (action == "Overview") { _overview.Toggle(); return; }
            if (_overview.IsOpen) return;
            switch (action)
            {
                case "PreviousDesktop": Manager.SwitchRelative(-1); break;
                case "NextDesktop": Manager.SwitchRelative(+1); break;
                case "MoveWindowToPreviousDesktop": Manager.MoveForegroundRelative(-1); break;
                case "MoveWindowToNextDesktop": Manager.MoveForegroundRelative(+1); break;
                default:
                    if (action.StartsWith("GoToDesktop", StringComparison.Ordinal) && int.TryParse(action["GoToDesktop".Length..], out int n))
                    {
                        var mon = Manager.TargetMonitor();
                        if (mon != null) Manager.Switch(mon.Id, n - 1);
                    }
                    break;
            }
        }
        catch (Exception ex) { Log.Write($"Hotkey {action} failed: {ex}"); }
    }

    private Forms.NotifyIcon BuildTray()
    {
        var menu = new Forms.ContextMenuStrip();

        menu.Items.Add("Show overview", null, (_, _) => _overview.Open());
        menu.Items.Add(new Forms.ToolStripSeparator());

        menu.Items.Add(Toggle("Wrap around at first/last desktop", () => _settings.WrapAround, v => { _settings.WrapAround = v; _settings.Save(); }));
        menu.Items.Add(Toggle("Switch to a window's desktop when its app opens it (e.g. notifications)", () => _settings.FollowActivatedWindows, v => { _settings.FollowActivatedWindows = v; _settings.Save(); }));
        menu.Items.Add(Toggle("Show desktop indicator when switching", () => _settings.ShowSwitchIndicator, v => { _settings.ShowSwitchIndicator = v; _settings.Save(); }));
        menu.Items.Add(Toggle("Start with Windows", () => StartupRegistration.IsEnabled, StartupRegistration.Set));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Show all windows (recover)", null, (_, _) => Manager.ShowAll());
        menu.Items.Add("Edit settings (restart to apply)…", null, (_, _) => OpenPath(Paths.Settings));
        menu.Items.Add("Open log folder", null, (_, _) => OpenPath(Paths.Dir));
        menu.Items.Add("About / source code", null, (_, _) => OpenPath(Program.RepoUrl));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit (shows all windows)", null, (_, _) => Exit());

        var tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application,
            Text = "PerMonitorDesktops",
            ContextMenuStrip = menu,
            Visible = true,
        };
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) _overview.Toggle(); };
        return tray;
    }

    private static Forms.ToolStripMenuItem Toggle(string text, Func<bool> get, Action<bool> set)
    {
        var item = new Forms.ToolStripMenuItem(text) { Checked = get() };
        item.Click += (_, _) =>
        {
            try { set(!item.Checked); item.Checked = get(); }
            catch (Exception ex) { Log.Write($"Toggle '{text}' failed: {ex.Message}"); }
        };
        return item;
    }

    private static void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write($"Couldn't open {path}: {ex.Message}"); }
    }

    private void Exit()
    {
        _timer.Stop();
        _overview.Close();
        try { Manager.ShowAll(); } catch (Exception ex) { Log.Write($"ShowAll on exit failed: {ex}"); }
        _hotkeys.Dispose();
        _windowEvents.Dispose();
        _messages.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        Log.Write("Exited.");
        Application.Current.Shutdown();
    }
}
