using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace PerMonitorDesktops.UI;

public sealed class OverviewController
{
    private readonly DesktopManager _mgr;
    private readonly List<OverviewWindow> _windows = new();
    private bool _closing;

    public bool IsOpen => _windows.Count > 0;

    public OverviewController(DesktopManager mgr)
    {
        _mgr = mgr;
        _mgr.Thumbs.Updated += h =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                var bmp = _mgr.Thumbs.Get(h);
                if (bmp == null) return;
                foreach (var w in _windows) w.UpdateThumbnail(h, bmp);
            });
    }

    public void Toggle()
    {
        if (IsOpen) Close();
        else Open();
    }

    public void Open()
    {
        if (IsOpen) return;
        var views = _mgr.BuildView();
        // Refresh previews of visible windows (hidden ones were captured when they were hidden).
        _mgr.Thumbs.CaptureInBackground(views.SelectMany(v => v.Desktops).SelectMany(d => d.Windows)
            .Where(h => !_mgr.IsHiddenByUs(h)));

        foreach (var v in views)
        {
            var w = new OverviewWindow(this, v, views.Count);
            _windows.Add(w);
            w.Show();
            WindowPlacementHelper.SetPixelBounds(w, v.Monitor.Bounds);
        }

        var under = Monitors.UnderCursor(views.Select(v => v.Monitor).ToList());
        var focus = _windows.FirstOrDefault(w => w.Monitor.Id == under?.Id) ?? _windows.FirstOrDefault();
        if (focus != null)
        {
            Native.SetForegroundWindow(new WindowInteropHelper(focus).Handle);
            focus.Activate();
            focus.Focus();
        }
    }

    public void Close()
    {
        if (_closing) return;
        _closing = true;
        try
        {
            foreach (var w in _windows.ToList()) w.Close();
            _windows.Clear();
        }
        finally { _closing = false; }
    }

    /// <summary>Rebuild after a change, keeping the overlays open.</summary>
    public void Refresh()
    {
        if (!IsOpen) return;
        var views = _mgr.BuildView();
        bool sameMonitors = views.Count == _windows.Count && views.All(v => _windows.Any(w => w.Monitor.Id == v.Monitor.Id));
        if (!sameMonitors) { Close(); Open(); return; }
        foreach (var v in views) _windows.First(w => w.Monitor.Id == v.Monitor.Id).SetView(v);
    }

    public BitmapSource? Thumbnail(IntPtr h) => _mgr.Thumbs.Get(h);

    public void HighlightTarget(Border? card)
    {
        foreach (var w in _windows) w.SetHighlight(card != null && Window.GetWindow(card) == w ? card : null);
    }

    public void MoveWindow(IntPtr h, string monitorId, int desktop)
    {
        Safe(() => _mgr.MoveWindow(h, monitorId, desktop));
        Refresh();
        // Keep the overview in front after moving a window onto a visible desktop.
        foreach (var w in _windows) { w.Topmost = false; w.Topmost = true; }
    }

    public void MoveDesktop(string monitorId, int from, int to)
    {
        Safe(() => _mgr.MoveDesktop(monitorId, from, to));
        Refresh();
    }

    public void ActivateWindow(IntPtr h)
    {
        Close();
        Safe(() => _mgr.ActivateWindow(h));
    }

    public void SwitchTo(string monitorId, int desktop)
    {
        Close();
        Safe(() => _mgr.Switch(monitorId, desktop));
    }

    private static void Safe(Action a)
    {
        try { a(); }
        catch (Exception ex) { Log.Write($"Overview action failed: {ex}"); }
    }
}
