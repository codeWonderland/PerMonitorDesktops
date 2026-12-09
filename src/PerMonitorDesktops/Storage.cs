using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PerMonitorDesktops;

public static class Paths
{
    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PerMonitorDesktops");
    public static string Settings => Path.Combine(Dir, "settings.json");
    public static string State => Path.Combine(Dir, "state.json");
    public static string Log => Path.Combine(Dir, "log.txt");

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        IncludeFields = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Write via temp file + rename so a crash mid-write never corrupts the file.</summary>
    public static void AtomicWrite(string path, string content)
    {
        Directory.CreateDirectory(Dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class Settings
{
    public bool WrapAround { get; set; } = false;
    public bool ShowSwitchIndicator { get; set; } = true;
    /// <summary>"cursor" = the monitor under the mouse; "focus" = the monitor of the focused window.</summary>
    public string TargetMonitor { get; set; } = "cursor";
    /// <summary>When an app brings back a window on another desktop (e.g. a notification was clicked), switch to that desktop.</summary>
    public bool FollowActivatedWindows { get; set; } = true;
    public Dictionary<string, string> Hotkeys { get; set; } = new()
    {
        ["PreviousDesktop"] = "Alt+Left",
        ["NextDesktop"] = "Alt+Right",
        ["Overview"] = "Alt+Q",
        ["MoveWindowToPreviousDesktop"] = "Alt+Shift+Left",
        ["MoveWindowToNextDesktop"] = "Alt+Shift+Right",
    };

    [JsonIgnore] public bool IsFirstRun { get; private set; }

    public static Settings Load()
    {
        try
        {
            if (File.Exists(Paths.Settings))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Paths.Settings), Paths.Json) ?? new Settings();
                var defaults = new Settings().Hotkeys;
                foreach (var kv in defaults) s.Hotkeys.TryAdd(kv.Key, kv.Value);
                return s;
            }
        }
        catch (Exception ex) { Log.Write($"Failed to read settings, using defaults: {ex.Message}"); }
        var fresh = new Settings { IsFirstRun = !File.Exists(Paths.Settings) };
        fresh.Save();
        return fresh;
    }

    public void Save()
    {
        try { Paths.AtomicWrite(Paths.Settings, JsonSerializer.Serialize(this, Paths.Json)); }
        catch (Exception ex) { Log.Write($"Failed to save settings: {ex.Message}"); }
    }
}

/// <summary>One tracked window. Persisted so a restart (or crash) never strands hidden windows.</summary>
public sealed class WindowEntry
{
    public long Hwnd { get; set; }
    public int Pid { get; set; }
    public string Class { get; set; } = "";
    public string MonitorId { get; set; } = "";
    public int Desktop { get; set; }
    /// <summary>True when this app hid the window (it lives on a non-visible desktop).</summary>
    public bool HiddenByUs { get; set; }
    public SavedPos? Pos { get; set; }
    /// <summary>Stacking position at hide time (lower = closer to top).</summary>
    public int ZOrder { get; set; }
    /// <summary>
    /// Set when this window was moved off a monitor that disconnected: where it lived before, so it
    /// goes back there when that monitor returns. Cleared if the user moves the window themselves.
    /// </summary>
    public string? HomeMonitorId { get; set; }
    public int HomeDesktop { get; set; }
    public SavedPos? HomePos { get; set; }

    [JsonIgnore] public IntPtr Handle => new(Hwnd);
    /// <summary>Async show/hide was just issued; visibility may lag for a moment.</summary>
    [JsonIgnore] public DateTime PendingUntil { get; set; }
}

public sealed class PersistedState
{
    public Dictionary<string, int> CurrentDesktop { get; set; } = new();
    /// <summary>Number of desktops per monitor (derived from usage; see DesktopManager.Normalize).</summary>
    public Dictionary<string, int> DesktopCounts { get; set; } = new();
    /// <summary>Current desktop of monitors that are disconnected, restored when they return.</summary>
    public Dictionary<string, int> ParkedCurrentDesktop { get; set; } = new();
    public List<WindowEntry> Windows { get; set; } = new();

    public static PersistedState Load()
    {
        try
        {
            if (File.Exists(Paths.State))
                return JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(Paths.State), Paths.Json) ?? new();
        }
        catch (Exception ex) { Log.Write($"Failed to read state: {ex.Message}"); }
        return new();
    }

    public void Save()
    {
        try { Paths.AtomicWrite(Paths.State, JsonSerializer.Serialize(this, Paths.Json)); }
        catch (Exception ex) { Log.Write($"Failed to save state: {ex.Message}"); }
    }
}

public static class Log
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Paths.Dir);
                var fi = new FileInfo(Paths.Log);
                if (fi.Exists && fi.Length > 1_000_000)
                    File.Move(Paths.Log, Paths.Log + ".old", overwrite: true);
                File.AppendAllText(Paths.Log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch { /* logging must never throw */ }
    }
}
