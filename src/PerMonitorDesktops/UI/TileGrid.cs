using System;
using System.Windows;
using System.Windows.Controls;

namespace PerMonitorDesktops.UI;

/// <summary>Lays children out in a uniform grid, choosing the column count that makes tiles largest.</summary>
public sealed class TileGrid : Panel
{
    public double Gap { get; set; } = 10;
    public double TileAspect { get; set; } = 16.0 / 10.0;
    public double CaptionHeight { get; set; } = 28;
    public double MaxTileWidth { get; set; } = 300;

    private double _tileW, _tileH;
    private int _cols;

    protected override Size MeasureOverride(Size available)
    {
        int n = InternalChildren.Count;
        if (n == 0) return new Size(0, 0);
        double W = double.IsInfinity(available.Width) ? 1000 : available.Width;
        double H = double.IsInfinity(available.Height) ? 1000 : available.Height;

        double bestW = 0; int bestCols = 1;
        for (int cols = 1; cols <= n; cols++)
        {
            int rows = (int)Math.Ceiling(n / (double)cols);
            double byWidth = (W - (cols - 1) * Gap) / cols;
            double rowH = (H - (rows - 1) * Gap) / rows;
            double byHeight = (rowH - CaptionHeight) * TileAspect;
            double w = Math.Min(Math.Min(byWidth, byHeight), MaxTileWidth);
            if (w > bestW + 0.5) { bestW = w; bestCols = cols; }
        }
        _tileW = Math.Max(40, bestW);
        _tileH = _tileW / TileAspect + CaptionHeight;
        _cols = bestCols;
        foreach (UIElement c in InternalChildren) c.Measure(new Size(_tileW, _tileH));
        int r = (int)Math.Ceiling(n / (double)_cols);
        return new Size(Math.Min(W, _cols * _tileW + (_cols - 1) * Gap), Math.Min(H, r * _tileH + (r - 1) * Gap));
    }

    protected override Size ArrangeOverride(Size final)
    {
        int n = InternalChildren.Count;
        if (n == 0) return final;
        int rows = (int)Math.Ceiling(n / (double)_cols);
        double gridH = rows * _tileH + (rows - 1) * Gap;
        double top = Math.Max(0, (final.Height - gridH) / 2);
        for (int i = 0; i < n; i++)
        {
            int row = i / _cols, col = i % _cols;
            int inRow = Math.Min(_cols, n - row * _cols);
            double rowW = inRow * _tileW + (inRow - 1) * Gap;
            double left = Math.Max(0, (final.Width - rowW) / 2);
            InternalChildren[i].Arrange(new Rect(left + col * (_tileW + Gap), top + row * (_tileH + Gap), _tileW, _tileH));
        }
        return final;
    }
}
