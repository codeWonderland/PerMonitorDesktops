using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;

namespace PerMonitorDesktops;

/// <summary>
/// Invisible top-level window that receives hotkeys and display/power broadcasts.
/// (Message-only windows don't receive broadcasts such as WM_DISPLAYCHANGE.)
/// </summary>
public sealed class MessageWindow : IDisposable
{
    private readonly HwndSource _source;
    private readonly IntPtr _powerNotify;

    public IntPtr Handle => _source.Handle;
    public event Action<int>? Hotkey;
    public event Action? DisplayChanged;
    public event Action<string>? PoweringDown;
    public event Action<string>? PoweredUp;

    public MessageWindow()
    {
        var p = new HwndSourceParameters("PerMonitorDesktops.Messages")
        {
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
            ExtendedWindowStyle = (int)Native.WS_EX_TOOLWINDOW,
        };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
        Guid g = Native.GUID_CONSOLE_DISPLAY_STATE;
        _powerNotify = Native.RegisterPowerSettingNotification(_source.Handle, ref g, 0);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        try
        {
            switch (msg)
            {
                case Native.WM_HOTKEY:
                    Hotkey?.Invoke(wParam.ToInt32());
                    handled = true;
                    break;
                case Native.WM_DISPLAYCHANGE:
                    DisplayChanged?.Invoke();
                    break;
                case Native.WM_POWERBROADCAST:
                    int evt = wParam.ToInt32();
                    if (evt == Native.PBT_APMSUSPEND) PoweringDown?.Invoke("suspend");
                    else if (evt is Native.PBT_APMRESUMEAUTOMATIC or Native.PBT_APMRESUMESUSPEND) PoweredUp?.Invoke("resume");
                    else if (evt == Native.PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
                    {
                        var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                        if (setting.PowerSetting == Native.GUID_CONSOLE_DISPLAY_STATE)
                        {
                            // 0 = off, 1 = on, 2 = dimmed
                            if (setting.Data == 0) PoweringDown?.Invoke("display off");
                            else if (setting.Data == 1) PoweredUp?.Invoke("display on");
                        }
                    }
                    break;
            }
        }
        catch (Exception ex) { Log.Write($"WndProc error: {ex}"); }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}

/// <summary>
/// Out-of-context WinEvent hook for windows being shown or activated by other apps. Callbacks
/// arrive on the thread that installed the hook (the UI thread) via its message loop.
/// </summary>
public sealed class WindowEventHook : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const int OBJID_WINDOW = 0;

    private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr hmod, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    private readonly WinEventProc _proc; // keep alive: native code holds a pointer to it
    private readonly IntPtr _foregroundHook, _showHook;

    /// <summary>A top-level window was shown or became the foreground window.</summary>
    public event Action<IntPtr>? WindowShownOrActivated;

    public WindowEventHook()
    {
        _proc = OnEvent;
        const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
        _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc, 0, 0, flags);
        _showHook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, IntPtr.Zero, _proc, 0, 0, flags);
        if (_foregroundHook == IntPtr.Zero || _showHook == IntPtr.Zero) Log.Write("Failed to install window event hooks.");
    }

    private void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == IntPtr.Zero || idObject != OBJID_WINDOW || idChild != 0) return;
        try { WindowShownOrActivated?.Invoke(hwnd); }
        catch (Exception ex) { Log.Write($"Window event handler failed: {ex}"); }
    }

    public void Dispose()
    {
        if (_foregroundHook != IntPtr.Zero) UnhookWinEvent(_foregroundHook);
        if (_showHook != IntPtr.Zero) UnhookWinEvent(_showHook);
    }
}

public sealed class HotkeyManager : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly Dictionary<int, string> _actions = new();
    private int _nextId = 1;

    public List<string> Failures { get; } = new();

    public HotkeyManager(IntPtr hwnd) => _hwnd = hwnd;

    public string? ActionFor(int id) => _actions.GetValueOrDefault(id);

    public void Register(string action, string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;
        if (!TryParse(spec, out uint mods, out uint vk))
        {
            Failures.Add($"{action}: couldn't understand \"{spec}\"");
            return;
        }
        int id = _nextId++;
        if (Native.RegisterHotKey(_hwnd, id, mods | Native.MOD_NOREPEAT, vk)) _actions[id] = action;
        else Failures.Add($"{action}: {spec} is already used by another program");
    }

    public static bool TryParse(string spec, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        foreach (var raw in spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "alt": mods |= Native.MOD_ALT; break;
                case "ctrl": case "control": mods |= Native.MOD_CONTROL; break;
                case "shift": mods |= Native.MOD_SHIFT; break;
                case "win": case "windows": mods |= Native.MOD_WIN; break;
                default:
                    string k = raw.Length == 1 && char.IsDigit(raw[0]) ? "D" + raw : raw;
                    if (!Enum.TryParse<System.Windows.Forms.Keys>(k, true, out var key)) return false;
                    vk = (uint)key;
                    break;
            }
        }
        return vk != 0;
    }

    public void Dispose()
    {
        foreach (var id in _actions.Keys) Native.UnregisterHotKey(_hwnd, id);
        _actions.Clear();
    }
}

public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PerMonitorDesktops";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string s && s.Contains(Environment.ProcessPath ?? "\0", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
