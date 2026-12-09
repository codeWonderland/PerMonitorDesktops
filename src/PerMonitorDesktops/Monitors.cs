using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace PerMonitorDesktops;

public sealed class MonitorInfo
{
    /// <summary>Stable identifier: the monitor's device interface path (survives sleep, reboots and re-plugging into the same port).</summary>
    public required string Id { get; init; }
    public required IntPtr Handle { get; init; }
    public required RECT Bounds { get; init; }
    public required RECT WorkArea { get; init; }
    public required bool IsPrimary { get; init; }
    /// <summary>
    /// A real, physically attached monitor (it has a device interface path). With no screens
    /// attached (lid closed, asleep, on battery) Windows can expose a virtual 1024x768 display
    /// with no such path; that must never be treated as a place to keep windows.
    /// </summary>
    public bool IsPhysical => Id.StartsWith(@"\\?\", StringComparison.Ordinal);
    /// <summary>1-based position, left to right.</summary>
    public int Number { get; set; }
}

public static class Monitors
{
    public static List<MonitorInfo> GetAll()
    {
        var list = new List<MonitorInfo>();
        var seenIds = new HashSet<string>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!Native.GetMonitorInfo(hMon, ref info)) return true;
            string id = ResolveDeviceId(info.szDevice);
            // Mirrored/duplicated displays could produce the same id; disambiguate.
            if (!seenIds.Add(id)) { id = $"{id}|{info.rcMonitor.Left},{info.rcMonitor.Top}"; seenIds.Add(id); }
            list.Add(new MonitorInfo
            {
                Id = id,
                Handle = hMon,
                Bounds = info.rcMonitor,
                WorkArea = info.rcWork,
                IsPrimary = (info.dwFlags & Native.MONITORINFOF_PRIMARY) != 0,
            });
            return true;
        }, IntPtr.Zero);

        list = list.OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).ToList();
        for (int i = 0; i < list.Count; i++) list[i].Number = i + 1;
        return list;
    }

    private static string ResolveDeviceId(string adapterDevice)
    {
        // adapterDevice is like \\.\DISPLAY1 (which can be renumbered); the monitor's
        // device interface path is tied to the physical monitor + port.
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        for (uint i = 0; Native.EnumDisplayDevices(adapterDevice, i, ref dd, Native.EDD_GET_DEVICE_INTERFACE_NAME); i++)
        {
            const int DISPLAY_DEVICE_ACTIVE = 0x1;
            if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0 && !string.IsNullOrEmpty(dd.DeviceID))
                return dd.DeviceID;
            dd.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return adapterDevice;
    }

    public static MonitorInfo? FromWindow(IntPtr hwnd, List<MonitorInfo> monitors)
    {
        IntPtr h = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        return monitors.FirstOrDefault(m => m.Handle == h) ?? monitors.FirstOrDefault(m => m.IsPrimary);
    }

    public static MonitorInfo? FromPoint(POINT pt, List<MonitorInfo> monitors)
    {
        IntPtr h = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
        return monitors.FirstOrDefault(m => m.Handle == h) ?? monitors.FirstOrDefault(m => m.IsPrimary);
    }

    public static MonitorInfo? UnderCursor(List<MonitorInfo> monitors)
    {
        Native.GetCursorPos(out var pt);
        return FromPoint(pt, monitors);
    }

    /// <summary>Signature used to detect topology changes.</summary>
    public static string Signature(List<MonitorInfo> monitors) =>
        string.Join(";", monitors.OrderBy(m => m.Id).Select(m => $"{m.Id}@{m.Bounds}"));
}
