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
    private bool _waitingForPhysicalDisplay;
    private DateTime _frozenAt;
    private DateTime? _settleUntil;
    private DateTime? _secondPassAt;
    private bool _dirty;
    private int _tick;

    public Thumbnails Thumbs { get; } = new();
    public Settings Settings => _settings;
    /// <summary>Desktops on a monitor: every desktop in use, the current one, plus exactly one empty one at the end.</summary>
    public int DesktopCount(string monitorId) =>
        _state.DesktopCounts.TryGetValue(monitorId, out int n) ? Math.Max(1, n) : 1;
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

        // State from before dynamic desktops has no counts: derive them so nothing gets clamped/merged.
        var knownMonitors = _entries.Values.Select(e => e.MonitorId).Concat(_state.CurrentDesktop.Keys).ToHashSet();
        foreach (var id in knownMonitors.Where(id => !_state.DesktopCounts.ContainsKey(id)))
        {
            int maxUsed = _entries.Values.Where(e => e.MonitorId == id).Select(e => e.Desktop).DefaultIfEmpty(0).Max();
            _state.DesktopCounts[id] = Math.Max(maxUsed, _state.CurrentDesktop.GetValueOrDefault(id)) + 1;
        }
        NormalizeAll();

        Reconcile();
        TakeSnapshot();
        Save();
    }

    // ---------------------------------------------------------------- queries

    public List<MonitorInfo> CurrentMonitors() => _monitors = Monitors.GetAll();

    public int CurrentDesktop(string monitorId) =>
        _state.CurrentDesktop.TryGetValue(monitorId, out int d) ? Math.Clamp(d, 0, DesktopCount(monitorId) - 1) : 0;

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
            for (int d = 0; d < DesktopCount(mon.Id); d++)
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
            // A window we hid whose class is now excluded (e.g. a credential prompt tracked by an
            // older version): show it again and stop managing it, rather than leaving it hidden.
            bool nowExcluded = !dead && WindowOps.IsExcludedClass(e.Class);
            if (nowExcluded && e.HiddenByUs) Native.ShowWindowAsync(h, Native.SW_SHOWNA);
            if (dead || goneByItself || nowExcluded)
            {
                _entries.Remove(h);
                _lastGood.Remove(h);
                if (dead) Thumbs.Forget(h);
                _dirty = true;
            }
        }
        NormalizeAll();
    }

    // ---------------------------------------------------------------- dynamic desktops

    private void NormalizeAll()
    {
        foreach (var mon in _monitors) Normalize(mon.Id);
    }

    /// <summary>
    /// Drop empty desktops (except the one you're on) and make sure there's exactly one empty
    /// desktop at the end. Renumbers desktops to stay contiguous.
    /// </summary>
    private void Normalize(string monitorId)
    {
        int cur = _state.CurrentDesktop.GetValueOrDefault(monitorId);
        var used = _entries.Values.Where(e => e.MonitorId == monitorId).Select(e => e.Desktop).ToHashSet();
        int maxIndex = Math.Max(cur, used.Count == 0 ? 0 : used.Max());
        var keep = Enumerable.Range(0, maxIndex + 1).Where(i => used.Contains(i) || i == cur).ToList();
        bool endsEmpty = !used.Contains(keep[^1]);
        int count = keep.Count + (endsEmpty ? 0 : 1);

        var map = new Dictionary<int, int>();
        for (int k = 0; k < keep.Count; k++) map[keep[k]] = k;
        bool renumber = map.Any(kv => kv.Key != kv.Value);
        if (renumber) ApplyMapping(monitorId, map);
        if (renumber || DesktopCount(monitorId) != count || !_state.DesktopCounts.ContainsKey(monitorId))
        {
            _state.DesktopCounts[monitorId] = count;
            _dirty = true;
        }
    }

    private void ApplyMapping(string monitorId, Dictionary<int, int> map)
    {
        foreach (var e in _entries.Values.Where(e => e.MonitorId == monitorId))
            if (map.TryGetValue(e.Desktop, out int d)) e.Desktop = d;
        if (_state.CurrentDesktop.TryGetValue(monitorId, out int cur) && map.TryGetValue(cur, out int nc))
            _state.CurrentDesktop[monitorId] = nc;
        _dirty = true;
    }

    /// <summary>Overview drag: move desktop <paramref name="from"/> to position <paramref name="to"/> on the same monitor.</summary>
    public void MoveDesktop(string monitorId, int from, int to)
    {
        PrepareForAction();
        int count = DesktopCount(monitorId);
        if (from < 0 || from >= count || to < 0 || to >= count || from == to) return;
        var order = Enumerable.Range(0, count).ToList();
        order.RemoveAt(from);
        order.Insert(to, from);
        var map = new Dictionary<int, int>();
        for (int k = 0; k < order.Count; k++) map[order[k]] = k;
        ApplyMapping(monitorId, map);
        Normalize(monitorId);
        Save();
        Log.Write($"Moved desktop {from + 1} to position {to + 1}.");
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

    private static bool HasPhysicalDisplay(List<MonitorInfo> monitors) => monitors.Any(m => m.IsPhysical);

    private void EndSettle(string reason)
    {
        if (!HasPhysicalDisplay(CurrentMonitors()))
        {
            // Only a virtual display is attached: same as the screens being off. Wait for a real one.
            if (!_waitingForPhysicalDisplay) Log.Write($"No physical display attached ({string.Join(", ", _monitors.Select(m => m.Bounds))}); staying frozen.");
            _waitingForPhysicalDisplay = true;
            _settleUntil = null;
            return;
        }
        _waitingForPhysicalDisplay = false;
        // Restart the missing-monitor grace period: a monitor that is slow to come back after
        // sleep shouldn't be treated as having been gone the whole time.
        _missingSince.Clear();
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
            if (_waitingForPhysicalDisplay)
            {
                if (HasPhysicalDisplay(CurrentMonitors())) { _waitingForPhysicalDisplay = false; _settleUntil = now + SettleDelay; }
            }
            else if (_settleUntil == null)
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
        foreach (var mon in _monitors.Where(m => m.IsPhysical).ToList())
            if (_state.ParkedCurrentDesktop.ContainsKey(mon.Id) || _entries.Values.Any(e => e.HomeMonitorId == mon.Id))
                ReturnHome(mon);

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
        var primary = mons.FirstOrDefault(m => m.IsPrimary && m.IsPhysical) ?? mons.FirstOrDefault(m => m.IsPhysical);
        if (primary == null) return;
        int count = 0;
        // Remember where everything was so it can all go back if this monitor returns.
        if (_state.CurrentDesktop.TryGetValue(id, out int parked)) _state.ParkedCurrentDesktop[id] = parked;
        foreach (var e in _entries.Values.Where(e => e.MonitorId == id && e.HomeMonitorId == null))
        {
            e.HomeMonitorId = id;
            e.HomeDesktop = e.Desktop;
            e.HomePos = e.HiddenByUs ? e.Pos : _lastGood.GetValueOrDefault(e.Handle);
        }
        // Each of the missing monitor's hidden desktops becomes a new desktop on the primary monitor.
        Normalize(primary.Id);
        int next = DesktopCount(primary.Id) - 1; // the trailing empty desktop
        var newIndex = new Dictionary<int, int>();
        foreach (var e in _entries.Values.Where(e => e.MonitorId == id).OrderBy(e => e.Desktop).ToList())
        {
            count++;
            if (!e.HiddenByUs)
            {
                var mon = Monitors.FromWindow(e.Handle, mons) ?? primary;
                e.MonitorId = mon.Id;
                e.Desktop = CurrentDesktop(mon.Id);
                continue;
            }
            if (!newIndex.TryGetValue(e.Desktop, out int d)) newIndex[e.Desktop] = d = next++;
            e.MonitorId = primary.Id;
            e.Desktop = d;
            if (e.Pos != null) e.Pos = Remap(e.Pos, primary);
            if (d == CurrentDesktop(primary.Id)) ShowEntry(e, primary);
        }
        _state.DesktopCounts.Remove(id);
        Normalize(primary.Id);
        foreach (var h in _lastGood.Where(kv => kv.Value.MonitorId == id).Select(kv => kv.Key).ToList()) _lastGood.Remove(h);
        _missingSince.Remove(id);
        _state.CurrentDesktop.Remove(id);
        _dirty = true;
        Log.Write($"Monitor {id} missing for {MissingMonitorGrace.TotalSeconds}s; moved {count} window(s) to the primary monitor.");
    }

    /// <summary>A monitor whose windows were moved away has come back: put them all back where they were.</summary>
    private void ReturnHome(MonitorInfo mon)
    {
        var returning = _entries.Values.Where(e => e.HomeMonitorId == mon.Id && Native.IsWindow(e.Handle)).ToList();
        bool hadParked = _state.ParkedCurrentDesktop.Remove(mon.Id, out int parked);
        if (returning.Count == 0 && !hadParked) return;

        int maxHome = returning.Select(e => e.HomeDesktop).DefaultIfEmpty(0).Max();
        _state.DesktopCounts[mon.Id] = Math.Max(DesktopCount(mon.Id), Math.Max(maxHome, hadParked ? parked : 0) + 1);
        if (hadParked) _state.CurrentDesktop[mon.Id] = parked;
        int cur = CurrentDesktop(mon.Id);
        var mons = CurrentMonitors();
        var now = DateTime.UtcNow;

        foreach (var e in returning)
        {
            var h = e.Handle;
            SavedPos? pos = e.HomePos;
            if (pos == null && !e.HiddenByUs && Monitors.FromWindow(h, mons) is { } where) pos = Remap(WindowOps.Capture(h, where), mon);
            else if (pos == null && e.Pos != null) pos = Remap(e.Pos, mon);

            e.MonitorId = mon.Id;
            e.Desktop = e.HomeDesktop;
            e.HomeMonitorId = null;
            e.HomePos = null;
            e.PendingUntil = now + PendingWindow;

            if (e.Desktop == cur)
            {
                e.Pos = pos;
                ShowEntry(e, mon);
            }
            else
            {
                if (!e.HiddenByUs)
                {
                    if (!Native.IsIconic(h)) Thumbs.CaptureMany(new[] { h }, timeoutMs: 150);
                    e.HiddenByUs = true;
                    WindowOps.Hide(h);
                }
                e.Pos = pos;
            }
            _dirty = true;
        }
        NormalizeAll();
        Save();
        Log.Write($"Monitor #{mon.Number} is back; returned {returning.Count} window(s) to it (on desktop {cur + 1}).");
    }

    // ---------------------------------------------------------------- actions

    public void SwitchRelative(int delta)
    {
        var mon = TargetMonitor();
        if (mon == null) return;
        int cur = CurrentDesktop(mon.Id);
        int n = DesktopCount(mon.Id);
        int target = cur + delta;
        if (_settings.WrapAround) target = ((target % n) + n) % n;
        else target = Math.Clamp(target, 0, n - 1);
        if (target == cur) { Switched?.Invoke(mon, cur, n); return; }
        Switch(mon.Id, target);
    }

    public void Switch(string monitorId, int target)
    {
        PrepareForAction();
        var mons = CurrentMonitors();
        var mon = mons.FirstOrDefault(m => m.Id == monitorId);
        if (mon == null) return;
        target = Math.Clamp(target, 0, DesktopCount(mon.Id) - 1);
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
        // Leaving an empty desktop removes it, which may renumber the one we landed on.
        Normalize(mon.Id);
        Save();
        Switched?.Invoke(mon, CurrentDesktop(mon.Id), DesktopCount(mon.Id));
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
        desktop = Math.Clamp(desktop, 0, DesktopCount(target.Id) - 1);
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
            e.HomeMonitorId = null; // the user put it here deliberately
            e.HomePos = null;
            e.MonitorId = target.Id;
            e.Desktop = desktop;
            _dirty = true;
        }
        if (targetVisible && Native.IsWindow(root)) WindowOps.Activate(root);
        Log.Write($"Moved window {root} to monitor #{target.Number} desktop {desktop + 1}.");
        NormalizeAll();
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
        int n = DesktopCount(e.MonitorId);
        int target = e.Desktop + delta;
        if (_settings.WrapAround) target = ((target % n) + n) % n;
        else target = Math.Clamp(target, 0, n - 1);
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

    /// <summary>
    /// Called straight from the window-event hook when a window is shown or activated. If it's one
    /// we hid, its own app brought it back (e.g. a notification was clicked). Returns true if we
    /// should follow it to its desktop; marks it pending so Reconcile doesn't pull it onto the
    /// current desktop in the meantime.
    /// </summary>
    public bool TryClaimSelfShownWindow(IntPtr h)
    {
        if (!_settings.FollowActivatedWindows || _frozen) return false;
        if (!_entries.TryGetValue(h, out var e) || !e.HiddenByUs) return false;
        if (e.PendingUntil > DateTime.UtcNow) return false; // our own show/hide in flight
        if (!_monitors.Any(m => m.Id == e.MonitorId)) return false;
        e.PendingUntil = DateTime.UtcNow + PendingWindow;
        return true;
    }

    /// <summary>Switch the window's monitor to the window's desktop and focus it.</summary>
    public void FollowWindow(IntPtr h)
    {
        if (!_entries.TryGetValue(h, out var e) || !e.HiddenByUs || !Native.IsWindow(h)) return;
        Log.Write($"Window {h} was brought back by its app; switching to its desktop.");
        Switch(e.MonitorId, e.Desktop);
        if (e.HiddenByUs && CurrentMonitors().FirstOrDefault(m => m.Id == e.MonitorId) is { } mon)
            ShowEntry(e, mon); // its desktop was already current
        if (Native.IsIconic(h)) Native.ShowWindowAsync(h, Native.SW_RESTORE);
        WindowOps.Activate(h);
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
        foreach (var e in _entries.Values) { e.Desktop = 0; e.HomeMonitorId = null; e.HomePos = null; }
        _state.ParkedCurrentDesktop.Clear();
        NormalizeAll();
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
