using System;
using System.Collections.Generic;
using System.Linq;

namespace PerMonitorDesktops;

public sealed record DesktopView(int Index, bool IsCurrent, List<IntPtr> Windows);
public sealed record MonitorView(MonitorInfo Monitor, List<DesktopView> Desktops);

/// <summary>
/// Core model. Invariant: every visible managed window belongs to the *current* desktop of the
/// monitor it is on; windows on other desktops are hidden by us and remember their exact position.
///
/// Display-topology protection: when monitors disconnect/reconnect (sleep, display power-off,
/// DisplayPort monitors dropping out) Windows shuffles windows around. While that is happening we
/// "freeze": no reassignment and no snapshots. When the displays have settled we put every window
/// back to its last known good position on its own monitor.
/// </summary>
public sealed class DesktopManager
{
    private static readonly TimeSpan PendingWindow = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan MissingMonitorGrace = TimeSpan.FromSeconds(90);

    private readonly Settings _settings;
    private readonly PersistedState _state;
    private readonly Dictionary<IntPtr, WindowEntry> _entries = new();
    private readonly Dictionary<IntPtr, SavedPos> _lastGood = new();
    private readonly Dictionary<string, DateTime> _missingSince = new();
    private List<MonitorInfo> _monitors = new();
    private string _stableSignature = "";

    private bool _frozen;
    private DateTime _frozenAt;
    private DateTime? _settleUntil;
    private DateTime? _secondPassAt;
    private bool _dirty;
    private int _tick;

    public Thumbnails Thumbs { get; } = new();
    public Settings Settings => _settings;
    public int DesktopCount => _settings.DesktopsPerMonitor;
    public bool IsFrozen => _frozen;

    /// <summary>Raised after a desktop switch: (monitor, new index, count).</summary>
    public event Action<MonitorInfo, int, int>? Switched;

    public DesktopManager(Settings settings)
    {
        _settings = settings;
        _state = PersistedState.Load();
        _monitors = Monitors.GetAll();
        _stableSignature = Monitors.Signature(_monitors);

        // Re-adopt windows from a previous run (e.g. after a crash or update) so hidden ones aren't lost.
        int adopted = 0;
        foreach (var e in _state.Windows)
        {
            var h = e.Handle;
            if (!Native.IsWindow(h) || Native.GetPid(h) != e.Pid || Native.GetClassName(h) != e.Class) continue;
            if (e.HiddenByUs && Native.IsWindowVisible(h)) e.HiddenByUs = false;
            _entries[h] = e;
            if (e.HiddenByUs) adopted++;
        }
        Log.Write($"Started. Monitors: {string.Join(", ", _monitors.Select(m => $"#{m.Number} {m.Bounds}"))}. Re-adopted {adopted} hidden windows.");

        Reconcile();
        TakeSnapshot();
        Save();
    }

    // ---------------------------------------------------------------- queries

    public List<MonitorInfo> CurrentMonitors() => _monitors = Monitors.GetAll();

    public int CurrentDesktop(string monitorId) =>
        _state.CurrentDesktop.TryGetValue(monitorId, out int d) ? Math.Clamp(d, 0, DesktopCount - 1) : 0;

    private void SetCurrentDesktop(string monitorId, int d) { _state.CurrentDesktop[monitorId] = d; _dirty = true; }

    public MonitorInfo? TargetMonitor()
    {
        var mons = CurrentMonitors();
        if (_settings.TargetMonitor.Equals("focus", StringComparison.OrdinalIgnoreCase))
        {
            var fg = Native.GetForegroundWindow();
            if (fg != IntPtr.Zero && WindowOps.IsManageable(fg)) return Monitors.FromWindow(fg, mons);
        }
        return Monitors.UnderCursor(mons);
    }

    public bool IsHiddenByUs(IntPtr h) => _entries.TryGetValue(h, out var e) && e.HiddenByUs;

    public List<MonitorView> BuildView()
    {
        PrepareForAction();
        var mons = CurrentMonitors();
        var z = WindowOps.ZOrderIndex();
        var result = new List<MonitorView>();
        foreach (var mon in mons)
        {
            int cur = CurrentDesktop(mon.Id);
            var desktops = new List<DesktopView>();
            for (int d = 0; d < DesktopCount; d++)
            {
                var wins = _entries.Values
                    .Where(e => e.MonitorId == mon.Id && e.Desktop == d && IsRootWindow(e.Handle))
                    .Where(e => e.HiddenByUs || Native.IsWindowVisible(e.Handle))
                    .OrderBy(e => e.HiddenByUs ? e.ZOrder : z.GetValueOrDefault(e.Handle, int.MaxValue))
                    .Select(e => e.Handle)
                    .ToList();
                desktops.Add(new DesktopView(d, d == cur, wins));
            }
            result.Add(new MonitorView(mon, desktops));
        }
        return result;
    }

    /// <summary>Owned windows (dialogs) travel with their owner and aren't shown separately.</summary>
    private bool IsRootWindow(IntPtr h)
    {
        IntPtr owner = WindowOps.Owner(h);
        while (owner != IntPtr.Zero)
        {
            if (_entries.ContainsKey(owner)) return false;
            owner = WindowOps.Owner(owner);
        }
        return true;
    }

    private IEnumerable<WindowEntry> GroupOf(IntPtr root) =>
        _entries.Values.Where(e => e.Handle == root || Native.GetAncestor(e.Handle, Native.GA_ROOTOWNER) == root).ToList();

    // ---------------------------------------------------------------- reconcile & snapshot

    /// <summary>Bring the model in line with reality: visible windows belong to their monitor's current desktop.</summary>
    public void Reconcile()
    {
        if (_frozen) return;
        var mons = CurrentMonitors();
        var present = mons.ToDictionary(m => m.Id);
        var now = DateTime.UtcNow;
        var visible = WindowOps.EnumManageable();
        var visibleSet = new HashSet<IntPtr>(visible);

        foreach (var h in visible)
        {
            var mon = Monitors.FromWindow(h, mons);
            if (mon == null) continue;
            if (_entries.TryGetValue(h, out var e))
            {
                if (e.PendingUntil > now) continue;
                if (e.HiddenByUs) { e.HiddenByUs = false; _dirty = true; } // the app re-showed itself, or hiding was refused (elevated window)
                if (!present.ContainsKey(e.MonitorId) && InMissingGrace(e.MonitorId)) continue; // its monitor will probably come back
                int cur = CurrentDesktop(mon.Id);
                if (e.MonitorId != mon.Id || e.Desktop != cur) { e.MonitorId = mon.Id; e.Desktop = cur; _dirty = true; }
            }
            else
            {
                _entries[h] = new WindowEntry
                {
                    Hwnd = h.ToInt64(),
                    Pid = Native.GetPid(h),
                    Class = Native.GetClassName(h),
                    MonitorId = mon.Id,
                    Desktop = CurrentDesktop(mon.Id),
                };
                _dirty = true;
            }
        }

        foreach (var e in _entries.Values.ToList())
        {
            var h = e.Handle;
            bool dead = !Native.IsWindow(h) || Native.GetPid(h) != e.Pid;
            bool goneByItself = !dead && !e.HiddenByUs && !visibleSet.Contains(h) && e.PendingUntil <= now;
            if (dead || goneByItself)
            {
                _entries.Remove(h);
                _lastGood.Remove(h);
                if (dead) Thumbs.Forget(h);
                _dirty = true;
            }
        }
    }

    private bool InMissingGrace(string monitorId) =>
        !_missingSince.TryGetValue(monitorId, out var since) || DateTime.UtcNow - since < MissingMonitorGrace;

    /// <summary>Record last-known-good positions of visible windows, but only while the display topology is stable.</summary>
    private void TakeSnapshot()
    {
        if (_frozen) return;
        var mons = CurrentMonitors();
        if (Monitors.Signature(mons) != _stableSignature) return;
        var present = mons.Select(m => m.Id).ToHashSet();
        var now = DateTime.UtcNow;
        foreach (var e in _entries.Values)
        {
            var h = e.Handle;
            if (e.HiddenByUs || e.PendingUntil > now || !Native.IsWindowVisible(h)) continue;
            // Don't overwrite a good snapshot for a window whose monitor is temporarily missing.
            if (_lastGood.TryGetValue(h, out var old) && !present.Contains(old.MonitorId)) continue;
            var mon = Monitors.FromWindow(h, mons);
            if (mon != null) _lastGood[h] = WindowOps.Capture(h, mon);
        }
        foreach (var h in _lastGood.Keys.Where(k => !_entries.ContainsKey(k)).ToList()) _lastGood.Remove(h);
    }

    private void RestoreFromSnapshot(string reason)
    {
        var mons = CurrentMonitors();
        var present = mons.ToDictionary(m => m.Id);
        var fg = Native.GetForegroundWindow();
        int moved = 0;
        foreach (var (h, pos) in _lastGood.ToList())
        {
            if (!Native.IsWindow(h) || !Native.IsWindowVisible(h)) continue;
            if (_entries.TryGetValue(h, out var e) && e.HiddenByUs) continue;
            if (!present.TryGetValue(pos.MonitorId, out var mon)) continue;

            var curMon = Monitors.FromWindow(h, mons);
            bool wrongMonitor = curMon?.Id != pos.MonitorId;
            bool wrongState = pos.State switch
            {
                SavedPos.Maximized => !Native.IsZoomed(h),
                SavedPos.Minimized => !Native.IsIconic(h),
                _ => Native.IsZoomed(h) || Native.IsIconic(h),
            };
            bool wrongRect = false;
            if (pos.State == SavedPos.Normal && !wrongState)
            {
                Native.GetWindowRect(h, out var r);
                wrongRect = !r.SameAs(WindowOps.MapRect(pos.WindowRect, pos.MonitorBounds, mon));
            }
            if (!wrongMonitor && !wrongState && !wrongRect) continue;

            WindowOps.Apply(h, pos, mon, show: false);
            if (e != null) e.PendingUntil = DateTime.UtcNow + PendingWindow;
            moved++;
        }
        if (fg != IntPtr.Zero && Native.GetForegroundWindow() != fg) Native.SetForegroundWindow(fg);
        if (moved > 0) Log.Write($"Restored {moved} window position(s) after {reason}.");
    }

    // ---------------------------------------------------------------- display / power events

    public void OnDisplayChange() => Freeze("display change", indefinite: false);
    public void OnSuspendOrDisplayOff(string why) => Freeze(why, indefinite: true);

    public void OnResumeOrDisplayOn(string why)
    {
        // Windows also reports "display on" right when we register; nothing to recover from then.
        // A resume without a prior suspend notification still warrants a settle + restore.
        if (!_frozen)
        {
            if (why == "display on") return;
            _frozen = true;
            _frozenAt = DateTime.UtcNow;
        }
        _settleUntil = DateTime.UtcNow + SettleDelay;
        Log.Write($"{why}: waiting for displays to settle.");
    }

    private void Freeze(string why, bool indefinite)
    {
        // A display change while the screens are off (indefinite freeze) must not start the settle clock.
        bool wasIndefinite = _frozen && _settleUntil == null;
        if (!_frozen)
        {
            _frozen = true;
            _frozenAt = DateTime.UtcNow;
            Log.Write($"Frozen ({why}).");
        }
        if (indefinite) _settleUntil = null;
        else if (!wasIndefinite) _settleUntil = DateTime.UtcNow + SettleDelay;
        _secondPassAt = null;
    }

    private void EndSettle(string reason)
    {
        _frozen = false;
        _settleUntil = null;
        RestoreFromSnapshot(reason);
        _stableSignature = Monitors.Signature(CurrentMonitors());
        _secondPassAt = DateTime.UtcNow + TimeSpan.FromSeconds(2.5);
        Log.Write($"Displays settled ({reason}). Monitors: {string.Join(", ", _monitors.Select(m => $"#{m.Number} {m.Bounds}"))}");
        Reconcile();
        Save();
    }

    /// <summary>Called every second from a UI timer.</summary>
    public void Tick()
    {
        var now = DateTime.UtcNow;
        if (_frozen)
        {
            if (_settleUntil == null)
            {
                // Fallback in case the "display on" notification never arrives: user input means the screens are on.
                var lastInput = now - TimeSpan.FromMilliseconds(Native.MillisecondsSinceLastInput());
                if (lastInput > _frozenAt + TimeSpan.FromSeconds(1)) _settleUntil = now + SettleDelay;
            }
            if (_settleUntil != null && now >= _settleUntil) EndSettle("settle timeout");
            return;
        }

        if (_secondPassAt != null && now >= _secondPassAt)
        {
            _secondPassAt = null;
            RestoreFromSnapshot("display change (second pass)");
        }

        if (++_tick % 2 == 0)
        {
            Reconcile();
            TakeSnapshot();
            CheckMissingMonitors();
        }
        if (_dirty) Save();
    }

    /// <summary>
    /// Before acting on user input: if we're waiting for displays to settle but the monitor set is
    /// back to what it was, settle now so the user isn't blocked.
    /// </summary>
    private void PrepareForAction()
    {
        if (_frozen && Monitors.Signature(CurrentMonitors()) == _stableSignature)
            EndSettle("user action");
        Reconcile();
    }

    private void CheckMissingMonitors()
    {
        var present = _monitors.Select(m => m.Id).ToHashSet();
        var known = _entries.Values.Select(e => e.MonitorId).Concat(_state.CurrentDesktop.Keys).ToHashSet();
        var now = DateTime.UtcNow;
        foreach (var id in known)
        {
            if (present.Contains(id)) _missingSince.Remove(id);
            else _missingSince.TryAdd(id, now);
        }
        foreach (var (id, since) in _missingSince.ToList())
        {
            if (present.Contains(id)) { _missingSince.Remove(id); continue; }
            if (now - since >= MissingMonitorGrace) MigrateMissingMonitor(id);
        }
    }

    /// <summary>A monitor has been gone for a while (e.g. undocked): bring its windows to the primary monitor.</summary>
    private void MigrateMissingMonitor(string id)
    {
        var mons = CurrentMonitors();
        var primary = mons.FirstOrDefault(m => m.IsPrimary) ?? mons.FirstOrDefault();
        if (primary == null) return;
        int count = 0;
        foreach (var e in _entries.Values.Where(e => e.MonitorId == id).ToList())
        {
            count++;
            if (!e.HiddenByUs)
            {
                var mon = Monitors.FromWindow(e.Handle, mons) ?? primary;
                e.MonitorId = mon.Id;
                e.Desktop = CurrentDesktop(mon.Id);
                continue;
            }
            e.MonitorId = primary.Id;
            e.Desktop = Math.Min(e.Desktop, DesktopCount - 1);
            if (e.Pos != null) e.Pos = Remap(e.Pos, primary);
            if (e.Desktop == CurrentDesktop(primary.Id)) ShowEntry(e, primary);
        }
        foreach (var h in _lastGood.Where(kv => kv.Value.MonitorId == id).Select(kv => kv.Key).ToList()) _lastGood.Remove(h);
        _missingSince.Remove(id);
        _state.CurrentDesktop.Remove(id);
        _dirty = true;
        Log.Write($"Monitor {id} missing for {MissingMonitorGrace.TotalSeconds}s; moved {count} window(s) to the primary monitor.");
    }

    // ---------------------------------------------------------------- actions

    public void SwitchRelative(int delta)
    {
        var mon = TargetMonitor();
        if (mon == null) return;
        int cur = CurrentDesktop(mon.Id);
        int target = cur + delta;
        if (_settings.WrapAround) target = ((target % DesktopCount) + DesktopCount) % DesktopCount;
        else target = Math.Clamp(target, 0, DesktopCount - 1);
        if (target == cur) { Switched?.Invoke(mon, cur, DesktopCount); return; }
        Switch(mon.Id, target);
    }

    public void Switch(string monitorId, int target)
    {
        PrepareForAction();
        var mons = CurrentMonitors();
        var mon = mons.FirstOrDefault(m => m.Id == monitorId);
        if (mon == null) return;
        target = Math.Clamp(target, 0, DesktopCount - 1);
        int cur = CurrentDesktop(mon.Id);
        if (target == cur) return;

        TakeSnapshot();
        var z = WindowOps.ZOrderIndex();
        var fg = Native.GetForegroundWindow();
        var now = DateTime.UtcNow;

        var toHide = _entries.Values
            .Where(e => e.MonitorId == mon.Id && e.Desktop == cur && !e.HiddenByUs && Native.IsWindowVisible(e.Handle))
            .OrderBy(e => z.GetValueOrDefault(e.Handle, int.MaxValue))
            .ToList();
        Thumbs.CaptureMany(toHide.Where(e => !Native.IsIconic(e.Handle)).Select(e => e.Handle), timeoutMs: 150);
        bool focusWasHere = false;
        for (int i = 0; i < toHide.Count; i++)
        {
            var e = toHide[i];
            e.Pos = WindowOps.Capture(e.Handle, mon);
            e.ZOrder = e.Handle == fg ? -1 : i;
            if (e.Handle == fg) focusWasHere = true;
            e.HiddenByUs = true;
            e.PendingUntil = now + PendingWindow;
            WindowOps.Hide(e.Handle);
        }

        SetCurrentDesktop(mon.Id, target);

        var toShow = _entries.Values
            .Where(e => e.MonitorId == mon.Id && e.Desktop == target && e.HiddenByUs)
            .OrderByDescending(e => e.ZOrder) // bottom first, so the top window ends up on top
            .ToList();
        foreach (var e in toShow) ShowEntry(e, mon);

        var top = toShow.LastOrDefault(e => e.Pos?.State != SavedPos.Minimized);
        if (top != null)
        {
            if (!Native.IsHungAppWindow(top.Handle)) Native.ShowWindow(top.Handle, Native.SW_SHOWNA);
            WindowOps.Activate(top.Handle);
        }
        else if (focusWasHere)
        {
            // Nothing on the new desktop: don't leave focus on a hidden window.
            var shell = Native.GetShellWindow();
            if (shell != IntPtr.Zero) Native.SetForegroundWindow(shell);
        }

        Log.Write($"Monitor #{mon.Number}: desktop {cur + 1} -> {target + 1} (hid {toHide.Count}, showed {toShow.Count}).");
        Save();
        Switched?.Invoke(mon, target, DesktopCount);
    }

    private void ShowEntry(WindowEntry e, MonitorInfo mon)
    {
        e.HiddenByUs = false;
        e.PendingUntil = DateTime.UtcNow + PendingWindow;
        if (e.Pos != null) WindowOps.Apply(e.Handle, e.Pos, mon, show: true);
        else Native.ShowWindowAsync(e.Handle, Native.SW_SHOWNA);
        _dirty = true;
    }

    private static SavedPos Remap(SavedPos p, MonitorInfo target) => new()
    {
        State = p.State,
        RestoreToMaximized = p.RestoreToMaximized,
        WindowRect = WindowOps.MapRect(p.WindowRect, p.MonitorBounds, target),
        NormalRect = WindowOps.MapRect(p.NormalRect, p.MonitorBounds, target),
        MonitorId = target.Id,
        MonitorBounds = target.Bounds,
    };

    /// <summary>Move a window (and its dialogs) to a desktop on any monitor.</summary>
    public void MoveWindow(IntPtr root, string monitorId, int desktop)
    {
        PrepareForAction();
        var mons = CurrentMonitors();
        var target = mons.FirstOrDefault(m => m.Id == monitorId);
        if (target == null || !_entries.ContainsKey(root)) return;
        desktop = Math.Clamp(desktop, 0, DesktopCount - 1);
        bool targetVisible = CurrentDesktop(target.Id) == desktop;
        var now = DateTime.UtcNow;

        foreach (var e in GroupOf(root))
        {
            var h = e.Handle;
            if (e.MonitorId == target.Id && e.Desktop == desktop) continue;

            if (!e.HiddenByUs)
            {
                var srcMon = Monitors.FromWindow(h, mons) ?? target;
                var pos = Remap(WindowOps.Capture(h, srcMon), target);
                if (targetVisible)
                {
                    WindowOps.Apply(h, pos, target, show: true);
                    e.PendingUntil = now + PendingWindow;
                }
                else
                {
                    if (!Native.IsIconic(h)) Thumbs.CaptureMany(new[] { h }, timeoutMs: 150);
                    e.Pos = pos;
                    e.ZOrder = -1;
                    e.HiddenByUs = true;
                    e.PendingUntil = now + PendingWindow;
                    WindowOps.Hide(h);
                }
            }
            else
            {
                if (e.Pos != null) e.Pos = Remap(e.Pos, target);
                e.ZOrder = -1;
                if (targetVisible) ShowEntry(e, target);
            }
            e.MonitorId = target.Id;
            e.Desktop = desktop;
            _dirty = true;
        }
        if (targetVisible && Native.IsWindow(root)) WindowOps.Activate(root);
        Log.Write($"Moved window {root} to monitor #{target.Number} desktop {desktop + 1}.");
        Save();
    }

    /// <summary>Alt+Shift+Arrow: send the focused window to the neighbouring desktop on its monitor and follow it.</summary>
    public void MoveForegroundRelative(int delta)
    {
        PrepareForAction();
        var fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return;
        var root = Native.GetAncestor(fg, Native.GA_ROOTOWNER);
        if (root == IntPtr.Zero) root = fg;
        if (!_entries.TryGetValue(root, out var e)) return;
        int target = e.Desktop + delta;
        if (_settings.WrapAround) target = ((target % DesktopCount) + DesktopCount) % DesktopCount;
        else target = Math.Clamp(target, 0, DesktopCount - 1);
        if (target == e.Desktop) return;
        string mon = e.MonitorId;
        MoveWindow(root, mon, target);
        Switch(mon, target);
        WindowOps.Activate(root);
    }

    /// <summary>Overview click: go to the window's desktop and focus it.</summary>
    public void ActivateWindow(IntPtr h)
    {
        if (_entries.TryGetValue(h, out var e) && e.HiddenByUs) Switch(e.MonitorId, e.Desktop);
        if (Native.IsIconic(h)) Native.ShowWindowAsync(h, Native.SW_RESTORE);
        WindowOps.Activate(h);
    }

    public void SetDesktopCount(int n)
    {
        n = Math.Clamp(n, 1, 9);
        if (n == DesktopCount) return;
        PrepareForAction();
        foreach (var mon in CurrentMonitors())
            if (CurrentDesktop(mon.Id) >= n) Switch(mon.Id, n - 1);
        _settings.DesktopsPerMonitor = n;
        _settings.Save();
        var mons = CurrentMonitors().ToDictionary(m => m.Id);
        foreach (var e in _entries.Values.Where(e => e.Desktop >= n))
        {
            e.Desktop = n - 1;
            if (e.HiddenByUs && mons.TryGetValue(e.MonitorId, out var mon) && CurrentDesktop(mon.Id) == n - 1)
                ShowEntry(e, mon);
        }
        foreach (var k in _state.CurrentDesktop.Keys.ToList())
            _state.CurrentDesktop[k] = Math.Min(_state.CurrentDesktop[k], n - 1);
        _dirty = true;
        Save();
        Log.Write($"Desktops per monitor set to {n}.");
    }

    /// <summary>Emergency / exit: make every window we hid visible again.</summary>
    public void ShowAll()
    {
        var mons = CurrentMonitors();
        var byId = mons.ToDictionary(m => m.Id);
        var primary = mons.FirstOrDefault(m => m.IsPrimary) ?? mons.FirstOrDefault();
        int n = 0;
        foreach (var e in _entries.Values.Where(e => e.HiddenByUs).OrderByDescending(e => e.ZOrder).ToList())
        {
            var mon = byId.GetValueOrDefault(e.MonitorId) ?? primary;
            if (mon == null) { Native.ShowWindowAsync(e.Handle, Native.SW_SHOWNA); continue; }
            if (e.Pos != null && e.Pos.MonitorId != mon.Id) e.Pos = Remap(e.Pos, mon);
            ShowEntry(e, mon);
            e.MonitorId = mon.Id;
            n++;
        }
        foreach (var k in _state.CurrentDesktop.Keys.ToList()) _state.CurrentDesktop[k] = 0;
        foreach (var e in _entries.Values) e.Desktop = 0;
        _dirty = true;
        Save();
        Log.Write($"Showed all windows ({n} were hidden).");
    }

    public void Save()
    {
        _state.Windows = _entries.Values.ToList();
        _state.Save();
        _dirty = false;
    }
}
