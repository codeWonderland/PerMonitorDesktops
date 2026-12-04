using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace PerMonitorDesktops.UI;

public static class WindowPlacementHelper
{
    /// <summary>Make a WPF window a non-activating tool window that never shows in Alt+Tab.</summary>
    public static void MakeToolWindow(Window w, bool clickThrough)
    {
        var h = new WindowInteropHelper(w).EnsureHandle();
        long ex = Native.GetExStyle(h) | Native.WS_EX_TOOLWINDOW;
        if (clickThrough) ex |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT;
        Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(ex));
    }

    /// <summary>
    /// Position in physical pixels. Done twice: moving onto a monitor with a different DPI makes
    /// WPF rescale the window, so the second call sets the exact size.
    /// </summary>
    public static void SetPixelBounds(Window w, RECT r)
    {
        var h = new WindowInteropHelper(w).EnsureHandle();
        const uint flags = Native.SWP_NOZORDER | Native.SWP_NOACTIVATE;
        Native.SetWindowPos(h, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, flags);
        Native.SetWindowPos(h, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, flags);
    }
}

/// <summary>Brief "Desktop 2" pill shown on the monitor that switched.</summary>
public sealed class SwitchIndicator : Window
{
    private readonly TextBlock _label;
    private readonly StackPanel _dots;
    private readonly DispatcherTimer _hideTimer;

    public SwitchIndicator()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 240;
        Height = 96;

        _label = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
        };
        _dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(_label);
        stack.Children.Add(_dots);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x1E, 0x1F, 0x26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Child = stack,
        };

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
            fade.Completed += (_, _) => { if (Opacity == 0) Hide(); };
            BeginAnimation(OpacityProperty, fade);
        };
        SourceInitialized += (_, _) => WindowPlacementHelper.MakeToolWindow(this, clickThrough: true);
    }

    public void ShowOn(MonitorInfo mon, int index, int count)
    {
        _label.Text = $"Desktop {index + 1}";
        _dots.Children.Clear();
        for (int i = 0; i < count; i++)
        {
            _dots.Children.Add(new Ellipse
            {
                Width = 9,
                Height = 9,
                Margin = new Thickness(4, 0, 4, 0),
                Fill = i == index ? new SolidColorBrush(Color.FromRgb(0x6E, 0x9C, 0xFF)) : new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
            });
        }

        // Size in physical pixels for the target monitor's DPI.
        uint dpi = GetDpiForMonitor(mon.Handle);
        double scale = dpi / 96.0;
        int w = (int)(Width * scale), h = (int)(Height * scale);
        var b = mon.Bounds;
        int x = b.Left + (b.Width - w) / 2;
        int y = b.Top + (int)(b.Height * 0.78) - h / 2;

        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        WindowPlacementHelper.SetPixelBounds(this, new RECT(x, y, x + w, y + h));
        if (!IsVisible) Show();
        WindowPlacementHelper.SetPixelBounds(this, new RECT(x, y, x + w, y + h));
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    [System.Runtime.InteropServices.DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dpiX, out uint dpiY);

    public static uint GetDpiForMonitor(IntPtr hmon) =>
        GetDpiForMonitor(hmon, 0, out uint x, out _) == 0 && x > 0 ? x : 96;
}
