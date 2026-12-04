using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PerMonitorDesktops;

/// <summary>
/// Window previews. Hidden windows can't be rendered, so each window is captured just before it
/// is hidden (and visible windows are refreshed when the overview opens).
/// </summary>
public sealed class Thumbnails
{
    private const int MaxWidth = 480;
    private readonly ConcurrentDictionary<IntPtr, BitmapSource> _cache = new();

    public event Action<IntPtr>? Updated;

    public BitmapSource? Get(IntPtr h) => _cache.TryGetValue(h, out var b) ? b : null;
    public void Forget(IntPtr h) => _cache.TryRemove(h, out _);

    /// <summary>Capture in parallel, waiting at most <paramref name="timeoutMs"/> (slow captures finish in the background).</summary>
    public void CaptureMany(IEnumerable<IntPtr> windows, int timeoutMs)
    {
        var tasks = windows.Select(h => Task.Run(() => CaptureOne(h))).ToArray();
        if (tasks.Length > 0) Task.WaitAll(tasks, timeoutMs);
    }

    public void CaptureInBackground(IEnumerable<IntPtr> windows)
    {
        foreach (var h in windows) Task.Run(() => CaptureOne(h));
    }

    private void CaptureOne(IntPtr h)
    {
        try
        {
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h) || Native.IsHungAppWindow(h)) return;
            var bmp = Capture(h);
            if (bmp != null)
            {
                _cache[h] = bmp;
                Updated?.Invoke(h);
            }
        }
        catch (Exception ex) { Log.Write($"Thumbnail capture failed for {h}: {ex.Message}"); }
    }

    private static BitmapSource? Capture(IntPtr h)
    {
        Native.GetWindowRect(h, out var wr);
        var frame = Native.GetFrameBounds(h);
        if (wr.IsEmpty || frame.IsEmpty) return null;

        int fullW = wr.Width, fullH = wr.Height;
        // Crop away the invisible resize borders.
        int cx = Math.Max(0, frame.Left - wr.Left), cy = Math.Max(0, frame.Top - wr.Top);
        int cw = Math.Min(frame.Width, fullW - cx), ch = Math.Min(frame.Height, fullH - cy);
        if (cw <= 0 || ch <= 0) return null;

        double scale = Math.Min(1.0, (double)MaxWidth / cw);
        int tw = Math.Max(1, (int)(cw * scale)), th = Math.Max(1, (int)(ch * scale));

        IntPtr screen = Native.GetDC(IntPtr.Zero);
        IntPtr fullDc = Native.CreateCompatibleDC(screen);
        IntPtr thumbDc = Native.CreateCompatibleDC(screen);
        IntPtr fullBmp = CreateDib(screen, fullW, fullH, out _);
        IntPtr thumbBmp = CreateDib(screen, tw, th, out IntPtr thumbBits);
        IntPtr oldFull = Native.SelectObject(fullDc, fullBmp);
        IntPtr oldThumb = Native.SelectObject(thumbDc, thumbBmp);
        try
        {
            if (!Native.PrintWindow(h, fullDc, Native.PW_RENDERFULLCONTENT)) return null;
            Native.SetStretchBltMode(thumbDc, Native.HALFTONE);
            Native.SetBrushOrgEx(thumbDc, 0, 0, IntPtr.Zero);
            Native.StretchBlt(thumbDc, 0, 0, tw, th, fullDc, cx, cy, cw, ch, Native.SRCCOPY);

            int stride = tw * 4;
            var pixels = new byte[stride * th];
            Marshal.Copy(thumbBits, pixels, 0, pixels.Length);
            if (IsBlank(pixels)) return null;
            // GDI leaves alpha undefined; force opaque.
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            var src = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            src.Freeze();
            return src;
        }
        finally
        {
            Native.SelectObject(fullDc, oldFull);
            Native.SelectObject(thumbDc, oldThumb);
            Native.DeleteObject(fullBmp);
            Native.DeleteObject(thumbBmp);
            Native.DeleteDC(fullDc);
            Native.DeleteDC(thumbDc);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static IntPtr CreateDib(IntPtr dc, int w, int h, out IntPtr bits)
    {
        var bmi = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = w,
            biHeight = -h, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        return Native.CreateDIBSection(dc, ref bmi, 0, out bits, IntPtr.Zero, 0);
    }

    /// <summary>All-black (or all one colour) captures mean the app didn't render for us.</summary>
    private static bool IsBlank(byte[] px)
    {
        if (px.Length < 8) return true;
        int step = Math.Max(4, (px.Length / 4 / 64) * 4);
        byte b = px[0], g = px[1], r = px[2];
        for (int i = 0; i + 2 < px.Length; i += step)
            if (Math.Abs(px[i] - b) > 8 || Math.Abs(px[i + 1] - g) > 8 || Math.Abs(px[i + 2] - r) > 8) return false;
        return true;
    }
}

public static class WindowIcons
{
    private static readonly Dictionary<IntPtr, ImageSource?> ByWindow = new();
    private static readonly Dictionary<string, ImageSource?> ByExe = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Must be called on the UI thread.</summary>
    public static ImageSource? Get(IntPtr h)
    {
        if (ByWindow.TryGetValue(h, out var cached)) return cached;
        ImageSource? img = null;
        try
        {
            IntPtr hIcon = IntPtr.Zero;
            foreach (int type in new[] { Native.ICON_BIG, Native.ICON_SMALL2, Native.ICON_SMALL })
            {
                Native.SendMessageTimeout(h, Native.WM_GETICON, (IntPtr)type, IntPtr.Zero, Native.SMTO_ABORTIFHUNG, 50, out hIcon);
                if (hIcon != IntPtr.Zero) break;
            }
            if (hIcon == IntPtr.Zero) hIcon = Native.GetClassLongPtr(h, Native.GCLP_HICON);
            if (hIcon == IntPtr.Zero) hIcon = Native.GetClassLongPtr(h, Native.GCLP_HICONSM);
            if (hIcon != IntPtr.Zero)
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                img = src;
            }
            else
            {
                img = FromExe(Native.GetProcessPath(Native.GetPid(h)));
            }
        }
        catch { img = null; }
        ByWindow[h] = img;
        return img;
    }

    private static ImageSource? FromExe(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (ByExe.TryGetValue(path, out var cached)) return cached;
        ImageSource? img = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon != null)
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                img = src;
            }
        }
        catch { }
        ByExe[path] = img;
        return img;
    }
}
