using System;
using System.Collections.Generic;

namespace PerMonitorDesktops;

/// <summary>Where a window was and in what state, captured so it can be put back exactly.</summary>
public sealed class SavedPos
{
    public const int Normal = 0, Maximized = 1, Minimized = 2;

    public int State { get; set; }
    /// <summary>For minimized windows: restore into maximized state.</summary>
    public bool RestoreToMaximized { get; set; }
    /// <summary>Actual on-screen window rect (screen coords). Used for normal windows, so snapped layouts survive.</summary>
    public RECT WindowRect { get; set; }
    /// <summary>The placement's restore rect (used for maximized/minimized windows).</summary>
    public RECT NormalRect { get; set; }
    public string MonitorId { get; set; } = "";
    /// <summary>Bounds of the monitor at capture time, so positions can be mapped if the layout moved.</summary>
    public RECT MonitorBounds { get; set; }
}

public static class WindowOps
{
    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow",
        "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
        "ApplicationManager_ImmersiveShellWindow", "Shell_InputSwitchTopLevelWindow", "ForegroundStaging",
        "MultitaskingViewFrame", "Windows.Internal.Shell.TabProxyWindow", "#32768", "tooltips_class32",
        "SysShadow", "Shell_LightDismissOverlay", "EdgeUiInputTopWndClass", "Internet Explorer_Hidden",
        "IME", "MSCTFIME UI", "PseudoConsoleWindow",
        CredentialPromptClass,
    };

    /// <summary>Windows Hello / passkey / "Windows Security" prompts (CredentialUIBroker.exe).</summary>
    public const string CredentialPromptClass = "Credential Dialog Xaml Host";

    private static readonly int OwnPid = Environment.ProcessId;

    public static bool IsExcludedClass(string cls) => ExcludedClasses.Contains(cls);

    public static bool IsCredentialPrompt(IntPtr hwnd) =>
        Native.GetAncestor(hwnd, 2 /* GA_ROOT */) == hwnd && Native.GetClassName(hwnd) == CredentialPromptClass;

    /// <summary>
    /// Should this top-level window be managed (hidden/shown with desktops)? Only called for
    /// currently visible windows.
    /// </summary>
    public static bool IsManageable(IntPtr hwnd)
    {
        if (!Native.IsWindowVisible(hwnd)) return false;
        if (Native.GetPid(hwnd) == OwnPid) return false;
        long style = Native.GetStyle(hwnd);
        if ((style & Native.WS_CHILD) != 0) return false;
        long ex = Native.GetExStyle(hwnd);
        if ((ex & Native.WS_EX_NOACTIVATE) != 0 && (ex & Native.WS_EX_APPWINDOW) == 0) return false;
        if (Native.IsCloaked(hwnd)) return false; // on another native virtual desktop, or a suspended UWP shell
        string cls = Native.GetClassName(hwnd);
        if (ExcludedClasses.Contains(cls)) return false;

        IntPtr owner = Native.GetWindow(hwnd, Native.GW_OWNER);
        bool tool = (ex & Native.WS_EX_TOOLWINDOW) != 0 && (ex & Native.WS_EX_APPWINDOW) == 0;
        if (owner == IntPtr.Zero)
        {
            if (tool) return false;
            if (Native.GetWindowTextLength(hwnd) == 0) return false;
        }
        else
        {
            // Owned windows (dialogs, floating palettes) don't hide with their owner automatically,
            // so manage the ones that look like real windows. Skip popups/menus/tooltips.
            if ((style & Native.WS_CAPTION) != Native.WS_CAPTION && tool) return false;
            if ((style & Native.WS_CAPTION) == 0 && Native.GetWindowTextLength(hwnd) == 0) return false;
        }

        var r = Native.GetFrameBounds(hwnd);
        if (!Native.IsIconic(hwnd) && (r.Width < 20 || r.Height < 20)) return false;
        return true;
    }

    /// <summary>Visible, manageable top-level windows in z-order (topmost first).</summary>
    public static List<IntPtr> EnumManageable()
    {
        var result = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (IsManageable(h)) result.Add(h);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    /// <summary>All top-level windows in z-order, used to record stacking.</summary>
    public static Dictionary<IntPtr, int> ZOrderIndex()
    {
        var map = new Dictionary<IntPtr, int>();
        int i = 0;
        Native.EnumWindows((h, _) => { map[h] = i++; return true; }, IntPtr.Zero);
        return map;
    }

    public static IntPtr Owner(IntPtr hwnd) => Native.GetWindow(hwnd, Native.GW_OWNER);

    public static SavedPos Capture(IntPtr hwnd, MonitorInfo monitor)
    {
        var wp = Native.GetPlacement(hwnd);
        Native.GetWindowRect(hwnd, out var wr);
        int state = Native.IsIconic(hwnd) ? SavedPos.Minimized
                  : Native.IsZoomed(hwnd) ? SavedPos.Maximized
                  : SavedPos.Normal;
        return new SavedPos
        {
            State = state,
            RestoreToMaximized = (wp.flags & Native.WPF_RESTORETOMAXIMIZED) != 0,
            WindowRect = wr,
            NormalRect = wp.rcNormalPosition,
            MonitorId = monitor.Id,
            MonitorBounds = monitor.Bounds,
        };
    }

    /// <summary>Map a rect captured on one monitor onto another (or onto the same monitor after it moved).</summary>
    public static RECT MapRect(RECT r, RECT fromMon, MonitorInfo to)
    {
        RECT toMon = to.Bounds;
        if (fromMon.Width == toMon.Width && fromMon.Height == toMon.Height)
        {
            int dx = toMon.Left - fromMon.Left, dy = toMon.Top - fromMon.Top;
            return new RECT(r.Left + dx, r.Top + dy, r.Right + dx, r.Bottom + dy);
        }

        // Different size: keep the relative center, shrink to fit the work area if needed.
        RECT work = to.WorkArea;
        int w = Math.Min(r.Width, work.Width);
        int h = Math.Min(r.Height, work.Height);
        double cxRatio = fromMon.Width > 0 ? (r.Left + r.Width / 2.0 - fromMon.Left) / fromMon.Width : 0.5;
        double cyRatio = fromMon.Height > 0 ? (r.Top + r.Height / 2.0 - fromMon.Top) / fromMon.Height : 0.5;
        int left = (int)(toMon.Left + cxRatio * toMon.Width - w / 2.0);
        int top = (int)(toMon.Top + cyRatio * toMon.Height - h / 2.0);
        left = Math.Clamp(left, work.Left, Math.Max(work.Left, work.Right - w));
        top = Math.Clamp(top, work.Top, Math.Max(work.Top, work.Bottom - h));
        return new RECT(left, top, left + w, top + h);
    }

    /// <summary>
    /// Ensure the window sits at the saved position on <paramref name="target"/>, optionally making it visible.
    /// Avoids touching windows that are already where they belong (keeps snap state intact).
    /// </summary>
    public static void Apply(IntPtr hwnd, SavedPos pos, MonitorInfo target, bool show)
    {
        if (!Native.IsWindow(hwnd)) return;
        bool hung = Native.IsHungAppWindow(hwnd);

        if (pos.State == SavedPos.Normal)
        {
            RECT want = MapRect(pos.WindowRect, pos.MonitorBounds, target);
            bool needsMove = true;
            if (!Native.IsIconic(hwnd) && !Native.IsZoomed(hwnd))
            {
                Native.GetWindowRect(hwnd, out var cur);
                needsMove = !cur.SameAs(want);
            }
            if (needsMove)
            {
                if (Native.IsIconic(hwnd) || Native.IsZoomed(hwnd))
                {
                    if (hung) return;
                    var wp = Native.GetPlacement(hwnd);
                    wp.rcNormalPosition = want;
                    wp.flags = 0;
                    wp.showCmd = show || Native.IsWindowVisible(hwnd) ? Native.SW_SHOWNOACTIVATE : Native.SW_HIDE;
                    Native.SetWindowPlacement(hwnd, ref wp);
                }
                Native.SetWindowPos(hwnd, IntPtr.Zero, want.Left, want.Top, want.Width, want.Height,
                    Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNCWINDOWPOS);
            }
            if (show) Native.ShowWindowAsync(hwnd, Native.SW_SHOWNA);
            return;
        }

        // Maximized or minimized: position is defined by the restore rect.
        RECT normal = MapRect(pos.NormalRect, pos.MonitorBounds, target);
        bool onRightMonitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST) == target.Handle;
        bool stateMatches = pos.State == SavedPos.Maximized ? Native.IsZoomed(hwnd) : Native.IsIconic(hwnd);
        if (onRightMonitor && stateMatches)
        {
            if (show) Native.ShowWindowAsync(hwnd, Native.SW_SHOWNA);
            return;
        }
        if (hung) { if (show) Native.ShowWindowAsync(hwnd, Native.SW_SHOWNA); return; }
        if (!show && !Native.IsWindowVisible(hwnd))
        {
            // Leave hidden windows alone; they'll be fixed when shown.
            return;
        }

        var p = Native.GetPlacement(hwnd);
        p.rcNormalPosition = normal;
        if (pos.State == SavedPos.Maximized)
        {
            // An already-maximized window ignores a new restore rect on another monitor and stays
            // where it is, so un-maximize onto the target monitor first, then maximize there.
            p.flags = 0;
            if (Native.IsZoomed(hwnd) && !onRightMonitor)
            {
                p.showCmd = Native.SW_SHOWNOACTIVATE;
                Native.SetWindowPlacement(hwnd, ref p);
                Native.ShowWindow(hwnd, Native.SW_SHOWMAXIMIZED);
                return;
            }
            p.showCmd = Native.SW_SHOWMAXIMIZED;
        }
        else
        {
            p.flags = pos.RestoreToMaximized ? Native.WPF_RESTORETOMAXIMIZED : 0;
            p.showCmd = Native.SW_SHOWMINNOACTIVE;
        }
        Native.SetWindowPlacement(hwnd, ref p);
    }

    public static void Hide(IntPtr hwnd) => Native.ShowWindowAsync(hwnd, Native.SW_HIDE);

    /// <summary>
    /// Raise and focus a window when no key was pressed (so Windows' foreground lock applies).
    /// An injected key press grants us foreground rights; if that's not enough, briefly attach to
    /// the foreground thread's input state.
    /// </summary>
    public static bool BringToFront(IntPtr hwnd)
    {
        if (!Native.IsWindow(hwnd)) return false;
        Native.SetWindowPos(hwnd, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW);
        Native.SendMenuMaskKey();
        if (Native.SetForegroundWindow(hwnd) && Native.GetForegroundWindow() == hwnd) return true;

        uint fgThread = Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _);
        uint me = Native.GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && Native.AttachThreadInput(me, fgThread, true);
        try
        {
            Native.BringWindowToTop(hwnd);
            Native.SetForegroundWindow(hwnd);
        }
        finally { if (attached) Native.AttachThreadInput(me, fgThread, false); }
        return Native.GetForegroundWindow() == hwnd;
    }

    public static void Activate(IntPtr hwnd)
    {
        if (!Native.IsWindow(hwnd)) return;
        // A just-issued async show may not have been processed yet; activation needs the window visible.
        if (!Native.IsWindowVisible(hwnd) && !Native.IsHungAppWindow(hwnd)) Native.ShowWindow(hwnd, Native.SW_SHOWNA);
        Native.SetForegroundWindow(hwnd);
    }
}
