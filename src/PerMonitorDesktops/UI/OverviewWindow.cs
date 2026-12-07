using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PerMonitorDesktops.UI;

/// <summary>
/// Full-screen overlay for ONE monitor, showing only that monitor's desktops. Every window appears
/// exactly once. Drag a window onto another desktop card (on this or another monitor) to move it.
/// </summary>
public sealed class OverviewWindow : Window
{
    public const string DragFormat = "PerMonitorDesktops.Window";
    public const string DesktopDragFormat = "PerMonitorDesktops.Desktop";

    private static readonly Brush Backdrop = Frozen(new SolidColorBrush(Color.FromArgb(0xC8, 0x08, 0x09, 0x0D)));
    private static readonly Brush CardBg = Frozen(new SolidColorBrush(Color.FromArgb(0xF0, 0x1A, 0x1B, 0x21)));
    private static readonly Brush CardBorder = Frozen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush Accent = Frozen(new SolidColorBrush(Color.FromRgb(0x6E, 0x9C, 0xFF)));
    private static readonly Brush AccentSoft = Frozen(new SolidColorBrush(Color.FromArgb(0x30, 0x6E, 0x9C, 0xFF)));
    private static readonly Brush TileBg = Frozen(new SolidColorBrush(Color.FromRgb(0x26, 0x27, 0x2F)));
    private static readonly Brush TileBorder = Frozen(new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush TileHover = Frozen(new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush TextMain = Frozen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF3, 0xF7)));
    private static readonly Brush TextDim = Frozen(new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF)));
    private static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");

    private readonly OverviewController _controller;
    private readonly UniformGrid _cardsHost = new();
    private readonly TextBlock _title = new();
    private readonly List<Border> _cards = new();
    private readonly Dictionary<IntPtr, Image> _images = new();
    private MonitorView _view;

    public MonitorInfo Monitor => _view.Monitor;

    public OverviewWindow(OverviewController controller, MonitorView view, int monitorCount)
    {
        _controller = controller;
        _view = view;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Backdrop;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 400; Height = 300;
        AllowDrop = true;

        _title.Text = monitorCount > 1 ? $"Display {view.Monitor.Number}" : "Desktops";
        _title.FontFamily = Font;
        _title.FontSize = 15;
        _title.Foreground = TextDim;
        _title.HorizontalAlignment = HorizontalAlignment.Center;
        _title.Margin = new Thickness(0, 0, 0, 18);

        var hint = new TextBlock
        {
            Text = "Click a desktop or window to go there  ·  Drag windows between desktops  ·  Drag a desktop to reorder  ·  Esc to close",
            FontFamily = Font, FontSize = 12, Foreground = TextDim,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0),
        };

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(_title);
        stack.Children.Add(_cardsHost);
        stack.Children.Add(hint);
        Content = stack;

        SourceInitialized += (_, _) =>
        {
            WindowPlacementHelper.MakeToolWindow(this, clickThrough: false);
            WindowPlacementHelper.SetPixelBounds(this, view.Monitor.Bounds);
        };
        SizeChanged += (_, _) => LayoutCards();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) _controller.Close(); };
        MouseLeftButtonUp += (_, e) => { if (!e.Handled) _controller.Close(); };
        DragOver += (_, e) => { e.Effects = DragDropEffects.None; e.Handled = true; _controller.HighlightTarget(null); };

        Build();
    }

    public void SetView(MonitorView view)
    {
        _view = view;
        Build();
    }

    public void UpdateThumbnail(IntPtr h, BitmapSource bmp)
    {
        if (_images.TryGetValue(h, out var img)) { img.Source = bmp; img.Visibility = Visibility.Visible; }
    }

    public void SetHighlight(Border? card)
    {
        foreach (var c in _cards)
        {
            var d = (DesktopView)c.Tag;
            c.BorderBrush = c == card ? Accent : d.IsCurrent ? Accent : CardBorder;
            c.Background = c == card ? AccentSoft : CardBg;
            c.BorderThickness = new Thickness(c == card || d.IsCurrent ? 2 : 1);
        }
    }

    private void Build()
    {
        _cards.Clear();
        _images.Clear();
        _cardsHost.Children.Clear();
        int n = _view.Desktops.Count;
        int rows = Math.Max(1, (int)Math.Ceiling(n / 5.0));
        _cardsHost.Rows = rows;
        _cardsHost.Columns = (int)Math.Ceiling(n / (double)rows);
        foreach (var d in _view.Desktops) _cardsHost.Children.Add(BuildCard(d));
        SetHighlight(null);
        LayoutCards();
    }

    private void LayoutCards()
    {
        if (ActualWidth <= 0 || _cards.Count == 0) return;
        int rows = _cardsHost.Rows, cols = _cardsHost.Columns;
        const double gap = 18;
        double availW = ActualWidth * 0.94, availH = ActualHeight * 0.78;
        double cardW = (availW - (cols - 1) * gap) / cols;
        double cardH = (availH - (rows - 1) * gap) / rows;
        cardH = Math.Min(cardH, cardW * 1.15);
        cardW = Math.Min(cardW, 560);
        foreach (var c in _cards)
        {
            c.Width = cardW;
            c.Height = cardH;
            c.Margin = new Thickness(gap / 2);
        }
    }

    private Border BuildCard(DesktopView d)
    {
        var header = new DockPanel { Margin = new Thickness(4, 0, 4, 10), LastChildFill = false };
        var name = new TextBlock { Text = $"Desktop {d.Index + 1}", FontFamily = Font, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = TextMain };
        var count = new TextBlock
        {
            Text = d.Windows.Count == 0 ? "" : d.Windows.Count == 1 ? "1 window" : $"{d.Windows.Count} windows",
            FontFamily = Font, FontSize = 12, Foreground = TextDim, VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(name, Dock.Left);
        DockPanel.SetDock(count, Dock.Right);
        header.Children.Add(name);
        header.Children.Add(count);
        if (d.IsCurrent)
        {
            var badge = new Border
            {
                Background = AccentSoft, CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 1, 7, 2),
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "current", FontFamily = Font, FontSize = 11, Foreground = Accent },
            };
            DockPanel.SetDock(badge, Dock.Left);
            header.Children.Add(badge);
        }

        bool isNewDesktop = d.Windows.Count == 0 && d.Index == _view.Desktops.Count - 1;
        UIElement body;
        if (isNewDesktop)
        {
            var hint = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            hint.Children.Add(new TextBlock
            {
                Text = "+", FontFamily = Font, FontSize = 44, FontWeight = FontWeights.Light, Foreground = TextDim,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -10, 0, 0),
            });
            hint.Children.Add(new TextBlock
            {
                Text = "New desktop", FontFamily = Font, FontSize = 13, Foreground = TextDim,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            body = hint;
        }
        else if (d.Windows.Count == 0)
        {
            body = new TextBlock
            {
                Text = "Empty", FontFamily = Font, FontSize = 13, Foreground = TextDim,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            var grid = new TileGrid();
            foreach (var h in d.Windows) grid.Children.Add(BuildTile(h));
            body = grid;
        }

        var dock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(body);

        var card = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 12, 14, 14),
            Child = dock,
            Tag = d,
            AllowDrop = true,
            Cursor = Cursors.Hand,
        };
        // Drag the card itself (from anywhere that isn't a window tile) to reorder desktops.
        Point? down = null;
        bool dragged = false;
        card.MouseLeftButtonDown += (_, e) => { down = e.GetPosition(this); dragged = false; };
        card.MouseMove += (_, e) =>
        {
            if (down == null || e.LeftButton != MouseButtonState.Pressed || isNewDesktop) return;
            var p = e.GetPosition(this);
            if (Math.Abs(p.X - down.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(p.Y - down.Value.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            dragged = true;
            down = null;
            card.Opacity = 0.5;
            DragDrop.DoDragDrop(card, new DataObject(DesktopDragFormat, $"{_view.Monitor.Id}|{d.Index}"), DragDropEffects.Move);
            card.Opacity = 1;
            _controller.HighlightTarget(null);
        };
        card.MouseLeftButtonUp += (_, e) =>
        {
            if (e.Handled) return;
            e.Handled = true;
            bool wasClick = !dragged;
            down = null;
            dragged = false;
            if (wasClick) _controller.SwitchTo(_view.Monitor.Id, d.Index);
        };
        card.DragOver += (_, e) =>
        {
            bool accept = e.Data.GetDataPresent(DragFormat) ||
                          (DraggedDesktop(e.Data) is var (mon, from) && mon == _view.Monitor.Id && from != d.Index);
            e.Effects = accept ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
            _controller.HighlightTarget(accept ? card : null);
        };
        card.Drop += (_, e) =>
        {
            e.Handled = true;
            _controller.HighlightTarget(null);
            if (e.Data.GetData(DragFormat) is long hwnd)
                _controller.MoveWindow(new IntPtr(hwnd), _view.Monitor.Id, d.Index);
            else if (DraggedDesktop(e.Data) is var (mon, from) && mon == _view.Monitor.Id && from != d.Index)
                _controller.MoveDesktop(mon, from, d.Index);
        };
        _cards.Add(card);
        return card;
    }

    private FrameworkElement BuildTile(IntPtr h)
    {
        var icon = WindowIcons.Get(h);
        var thumb = _controller.Thumbnail(h);

        var image = new Image { Stretch = Stretch.Uniform, Source = thumb, Visibility = thumb == null ? Visibility.Collapsed : Visibility.Visible };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        _images[h] = image;

        var placeholder = new Image { Source = icon, Width = 40, Height = 40, Opacity = 0.85, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var preview = new Grid { ClipToBounds = true };
        preview.Children.Add(placeholder);
        preview.Children.Add(image);
        image.IsVisibleChanged += (_, _) => placeholder.Visibility = image.IsVisible ? Visibility.Hidden : Visibility.Visible;
        placeholder.Visibility = thumb != null ? Visibility.Hidden : Visibility.Visible;

        var caption = new DockPanel { Margin = new Thickness(2, 6, 2, 0), Height = 20 };
        if (icon != null)
        {
            var smallIcon = new Image { Source = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(smallIcon, BitmapScalingMode.HighQuality);
            DockPanel.SetDock(smallIcon, Dock.Left);
            caption.Children.Add(smallIcon);
        }
        string title = Native.GetWindowTitle(h);
        caption.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(title) ? "(untitled)" : title,
            FontFamily = Font, FontSize = 12, Foreground = TextMain,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        });

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(caption, 1);
        layout.Children.Add(preview);
        layout.Children.Add(caption);

        var tile = new Border
        {
            Background = TileBg,
            BorderBrush = TileBorder,
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6),
            Child = layout,
            ToolTip = string.IsNullOrWhiteSpace(title) ? null : title,
        };
        tile.MouseEnter += (_, _) => tile.BorderBrush = TileHover;
        tile.MouseLeave += (_, _) => tile.BorderBrush = TileBorder;

        Point? down = null;
        bool dragged = false;
        tile.MouseLeftButtonDown += (_, e) => { down = e.GetPosition(this); dragged = false; e.Handled = true; };
        tile.MouseMove += (_, e) =>
        {
            if (down == null || e.LeftButton != MouseButtonState.Pressed) return;
            var p = e.GetPosition(this);
            if (Math.Abs(p.X - down.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(p.Y - down.Value.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            dragged = true;
            down = null;
            tile.Opacity = 0.45;
            DragDrop.DoDragDrop(tile, new DataObject(DragFormat, h.ToInt64()), DragDropEffects.Move);
            tile.Opacity = 1;
            _controller.HighlightTarget(null);
        };
        tile.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            bool wasClick = down != null && !dragged;
            down = null;
            if (wasClick) _controller.ActivateWindow(h);
        };
        return tile;
    }

    private static (string Monitor, int Index)? DraggedDesktop(IDataObject data)
    {
        if (data.GetData(DesktopDragFormat) is not string s) return null;
        int i = s.LastIndexOf('|');
        return i > 0 && int.TryParse(s[(i + 1)..], out int idx) ? (s[..i], idx) : null;
    }

    private static Brush Frozen(SolidColorBrush b) { b.Freeze(); return b; }
}
