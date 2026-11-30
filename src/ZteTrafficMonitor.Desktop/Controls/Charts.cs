using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Controls;

/// <summary>One data series for the lightweight built-in charts.</summary>
public sealed class ChartSeries
{
    public ChartSeries(string name, string brushKey, IReadOnlyList<double> values)
    {
        Name = name;
        BrushKey = brushKey;
        Values = values;
    }

    public string Name { get; }

    /// <summary>Theme resource key, e.g. "Brush.Download".</summary>
    public string BrushKey { get; }

    public IReadOnlyList<double> Values { get; }
}

/// <summary>Shared drawing helpers. Charts are always drawn left-to-right (time axis), also in Arabic.</summary>
public abstract class ChartBase : FrameworkElement
{
    protected ChartBase()
    {
        FlowDirection = FlowDirection.LeftToRight;
        MinHeight = 100;
        SnapsToDevicePixels = true;
    }

    public Func<double, string> Formatter { get; set; } = v => v.ToString("N1", CultureInfo.InvariantCulture);

    public string EmptyText { get; set; } = string.Empty;

    protected FormattedText Label(string text, double size, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected static double NiceCeiling(double value)
    {
        if (value <= 0)
        {
            return 1;
        }

        var exponent = Math.Floor(Math.Log10(value));
        var fraction = value / Math.Pow(10, exponent);
        var nice = fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 2.5 ? 2.5 : fraction <= 5 ? 5 : 10;
        return nice * Math.Pow(10, exponent);
    }

    protected void DrawEmpty(DrawingContext dc)
    {
        if (string.IsNullOrEmpty(EmptyText))
        {
            return;
        }

        var ft = Label(EmptyText, 13, ThemeManager.Brush("Brush.TextMuted"));
        ft.MaxTextWidth = Math.Max(10, ActualWidth - 20);
        dc.DrawText(ft, new Point(Math.Max(10, (ActualWidth - ft.Width) / 2), Math.Max(5, (ActualHeight - ft.Height) / 2)));
    }

    protected void DrawLegend(DrawingContext dc, IReadOnlyList<ChartSeries> series, double x, double y)
    {
        foreach (var s in series)
        {
            var brush = ThemeManager.Brush(s.BrushKey);
            dc.DrawRoundedRectangle(brush, null, new Rect(x, y + 3, 10, 10), 2, 2);
            var ft = Label(s.Name, 11, ThemeManager.Brush("Brush.TextMuted"));
            dc.DrawText(ft, new Point(x + 14, y));
            x += 24 + ft.Width;
        }
    }

    protected void DrawYAxis(DrawingContext dc, double left, double top, double plotWidth, double plotHeight, double max)
    {
        var gridPen = new Pen(ThemeManager.Brush("Brush.Grid"), 1);
        var textBrush = ThemeManager.Brush("Brush.TextMuted");
        for (var k = 0; k <= 4; k++)
        {
            var y = top + plotHeight * (1 - k / 4.0);
            dc.DrawLine(gridPen, new Point(left, y), new Point(left + plotWidth, y));
            var ft = Label(Formatter(max * k / 4.0), 10, textBrush);
            dc.DrawText(ft, new Point(Math.Max(0, left - ft.Width - 6), y - ft.Height / 2));
        }
    }
}

/// <summary>Bar chart (stacked or grouped).</summary>
public sealed class BarChart : ChartBase
{
    private IReadOnlyList<string> _labels = Array.Empty<string>();
    private IReadOnlyList<ChartSeries> _series = Array.Empty<ChartSeries>();

    public bool Stacked { get; set; } = true;

    public void SetData(IReadOnlyList<string> labels, IReadOnlyList<ChartSeries> series)
    {
        _labels = labels;
        _series = series;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 60 || h < 60)
        {
            return;
        }

        var n = _labels.Count;
        double max = 0;
        for (var i = 0; i < n; i++)
        {
            var values = _series.Select(s => i < s.Values.Count ? Math.Max(0, s.Values[i]) : 0).ToList();
            var v = Stacked ? values.Sum() : (values.Count == 0 ? 0 : values.Max());
            max = Math.Max(max, v);
        }

        if (n == 0 || max <= 0)
        {
            DrawEmpty(dc);
            return;
        }

        const double left = 64;
        const double top = 24;
        const double bottomPad = 22;
        const double right = 8;
        var plotW = w - left - right;
        var plotH = h - top - bottomPad;
        var niceMax = NiceCeiling(max);
        DrawYAxis(dc, left, top, plotW, plotH, niceMax);
        DrawLegend(dc, _series, left, 2);

        var slot = plotW / n;
        var groupWidth = slot * 0.72;
        var barWidth = Stacked || _series.Count == 0 ? groupWidth : groupWidth / _series.Count;
        var bottom = top + plotH;
        for (var i = 0; i < n; i++)
        {
            var x0 = left + i * slot + (slot - groupWidth) / 2;
            var yBase = bottom;
            for (var j = 0; j < _series.Count; j++)
            {
                var s = _series[j];
                var v = i < s.Values.Count ? Math.Max(0, s.Values[i]) : 0;
                var hh = v / niceMax * plotH;
                if (hh <= 0)
                {
                    continue;
                }

                var brush = ThemeManager.Brush(s.BrushKey);
                if (Stacked)
                {
                    dc.DrawRectangle(brush, null, new Rect(x0, yBase - hh, Math.Max(1, groupWidth), hh));
                    yBase -= hh;
                }
                else
                {
                    dc.DrawRectangle(brush, null, new Rect(x0 + j * barWidth, bottom - hh, Math.Max(1, barWidth - 1), hh));
                }
            }
        }

        var textBrush = ThemeManager.Brush("Brush.TextMuted");
        var step = Math.Max(1, (int)Math.Ceiling(n * 58 / Math.Max(1, plotW)));
        for (var i = 0; i < n; i += step)
        {
            var ft = Label(_labels[i], 10, textBrush);
            var cx = left + i * slot + slot / 2;
            dc.DrawText(ft, new Point(cx - ft.Width / 2, bottom + 4));
        }
    }
}

/// <summary>Time-series line chart (live traffic).</summary>
public sealed class LineChart : ChartBase
{
    private IReadOnlyList<DateTimeOffset> _times = Array.Empty<DateTimeOffset>();
    private IReadOnlyList<ChartSeries> _series = Array.Empty<ChartSeries>();

    public void SetData(IReadOnlyList<DateTimeOffset> times, IReadOnlyList<ChartSeries> series)
    {
        _times = times;
        _series = series;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 60 || h < 60)
        {
            return;
        }

        var n = _times.Count;
        var max = _series.SelectMany(s => s.Values).DefaultIfEmpty(0).Max();
        if (n < 2 || max <= 0)
        {
            DrawEmpty(dc);
            return;
        }

        const double left = 70;
        const double top = 24;
        const double bottomPad = 22;
        const double right = 8;
        var plotW = w - left - right;
        var plotH = h - top - bottomPad;
        var niceMax = NiceCeiling(max);
        DrawYAxis(dc, left, top, plotW, plotH, niceMax);
        DrawLegend(dc, _series, left, 2);

        var t0 = _times[0];
        var span = Math.Max(1, (_times[n - 1] - t0).TotalSeconds);
        foreach (var s in _series)
        {
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                var started = false;
                for (var i = 0; i < n && i < s.Values.Count; i++)
                {
                    var x = left + (_times[i] - t0).TotalSeconds / span * plotW;
                    var y = top + plotH - Math.Max(0, s.Values[i]) / niceMax * plotH;
                    if (!started)
                    {
                        ctx.BeginFigure(new Point(x, y), false, false);
                        started = true;
                    }
                    else
                    {
                        ctx.LineTo(new Point(x, y), true, true);
                    }
                }
            }

            geometry.Freeze();
            dc.DrawGeometry(null, new Pen(ThemeManager.Brush(s.BrushKey), 2) { LineJoin = PenLineJoin.Round }, geometry);
        }

        var textBrush = ThemeManager.Brush("Brush.TextMuted");
        foreach (var idx in new[] { 0, n / 2, n - 1 })
        {
            var ft = Label(_times[idx].ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), 10, textBrush);
            var x = left + (_times[idx] - t0).TotalSeconds / span * plotW;
            dc.DrawText(ft, new Point(Math.Min(w - ft.Width, Math.Max(left, x - ft.Width / 2)), top + plotH + 4));
        }
    }
}

/// <summary>270-degree usage gauge.</summary>
public sealed class Gauge : FrameworkElement
{
    private double _percent;
    private string _caption = string.Empty;

    public Gauge()
    {
        FlowDirection = FlowDirection.LeftToRight;
        Width = 150;
        Height = 150;
    }

    public void SetPercent(double percent, string caption)
    {
        _percent = double.IsNaN(percent) ? 0 : Math.Max(0, percent);
        _caption = caption;
        InvalidateVisual();
    }

    private static Point OnCircle(Point c, double r, double degrees)
    {
        var rad = degrees * Math.PI / 180;
        return new Point(c.X + r * Math.Cos(rad), c.Y + r * Math.Sin(rad));
    }

    private static void DrawArc(DrawingContext dc, Pen pen, Point c, double r, double startDeg, double sweepDeg)
    {
        if (sweepDeg <= 0.1)
        {
            return;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(OnCircle(c, r, startDeg), false, false);
            ctx.ArcTo(OnCircle(c, r, startDeg + sweepDeg), new Size(r, r), 0, sweepDeg > 180, SweepDirection.Clockwise, true, false);
        }

        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size < 40)
        {
            return;
        }

        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        var thickness = size * 0.09;
        var r = size / 2 - thickness;
        var track = new Pen(ThemeManager.Brush("Brush.Grid"), thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        DrawArc(dc, track, c, r, 135, 270);

        var brushKey = _percent >= 95 ? "Brush.Bad" : _percent >= 75 ? "Brush.Warn" : "Brush.Good";
        var valuePen = new Pen(ThemeManager.Brush(brushKey), thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        DrawArc(dc, valuePen, c, r, 135, 270 * Math.Min(100, _percent) / 100.0);

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var big = new FormattedText(_percent.ToString("N1", CultureInfo.InvariantCulture) + "%", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), size * 0.16, ThemeManager.Brush("Brush.Text"), dpi);
        dc.DrawText(big, new Point(c.X - big.Width / 2, c.Y - big.Height / 2 - size * 0.04));
        var small = new FormattedText(_caption, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size * 0.075, ThemeManager.Brush("Brush.TextMuted"), dpi);
        small.MaxTextWidth = size * 0.8;
        small.TextAlignment = TextAlignment.Center;
        dc.DrawText(small, new Point(c.X - small.MaxTextWidth / 2, c.Y + big.Height / 2 - size * 0.02));
    }
}
