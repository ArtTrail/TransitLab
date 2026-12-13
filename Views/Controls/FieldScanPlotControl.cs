using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TransitLab.Services;
using TransitLab.ViewModels;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TransitLab.Views.Controls;

/// <summary>
/// Field Scan light curve of the selected star: detrended relative flux per frame (dots),
/// 10-minute bins (larger dots), the fitted box dip (shaded, with its depth as a line) and any
/// setup changes during the night (dashed lines). Time axis in UT hours.
/// </summary>
public class FieldScanPlotControl : Control
{
    public static readonly StyledProperty<FieldScanViewModel?> ViewModelProperty =
        AvaloniaProperty.Register<FieldScanPlotControl, FieldScanViewModel?>(nameof(ViewModel));

    public FieldScanViewModel? ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    static FieldScanPlotControl() => AffectsRender<FieldScanPlotControl>(ViewModelProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ViewModelProperty) return;
        if (change.OldValue is FieldScanViewModel o) o.SelectionChanged -= InvalidateVisual;
        if (change.NewValue is FieldScanViewModel n) n.SelectionChanged += InvalidateVisual;
    }

    private static readonly IBrush Bg      = new SolidColorBrush(Color.Parse("#0d0d1a"));
    private static readonly IBrush Label   = new SolidColorBrush(Color.Parse("#8892a0"));
    private static readonly IBrush Point   = new SolidColorBrush(Color.FromArgb(110, 136, 192, 208));
    private static readonly IBrush Bin     = new SolidColorBrush(Color.Parse("#ebcb8b"));
    private static readonly IBrush BoxFill = new SolidColorBrush(Color.FromArgb(45, 191, 97, 106));
    private static readonly IPen   Axis    = new Pen(new SolidColorBrush(Color.Parse("#4a5568")), 1);
    private static readonly IPen   Grid    = new Pen(new SolidColorBrush(Color.FromArgb(40, 150, 170, 200)), 1, DashStyle.Dash);
    private static readonly IPen   Model   = new Pen(new SolidColorBrush(Color.Parse("#bf616a")), 1.6);
    private static readonly IPen   BreakPen = new Pen(new SolidColorBrush(Color.FromArgb(160, 180, 142, 173)), 1, DashStyle.Dash);
    private static readonly Typeface Face  = new("Segoe UI,Helvetica Neue,Arial");

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 40 || h < 40) return;
        ctx.DrawRectangle(Bg, null, new Rect(0, 0, w, h));

        var c = ViewModel?.Selected?.C;
        if (c is null || c.Jd.Length == 0)
        {
            Text(ctx, "Select a star in the table to see its light curve", w / 2, h / 2, 13, Label, center: true);
            return;
        }

        // UT hours, continuous across midnight
        double day0 = Math.Floor(c.Jd.Min() - 0.5) + 0.5;
        double Hr(double jd) => (jd - day0) * 24;
        var t = c.Jd.Select(Hr).ToArray();
        var f = c.Flux;

        var fin = f.Where(double.IsFinite).OrderBy(v => v).ToArray();
        if (fin.Length < 3) return;
        // y range: robust limits that always include the dip model
        double lo = fin[(int)(fin.Length * 0.01)], hi = fin[(int)(fin.Length * 0.99)];
        lo = Math.Min(lo, 1 - c.DepthFrac * 1.4); hi = Math.Max(hi, 1 + c.DepthFrac * 0.4);
        double pad = (hi - lo) * 0.08; lo -= pad; hi += pad;
        double t0 = t.Min(), t1 = t.Max(); double tp = Math.Max((t1 - t0) * 0.02, 0.05); t0 -= tp; t1 += tp;

        const double L = 62, R = 14, T = 12, B = 34;
        double pw = w - L - R, ph = h - T - B;
        double X(double hr) => L + (hr - t0) / (t1 - t0) * pw;
        double Y(double v) => T + (hi - v) / (hi - lo) * ph;

        // Grid + axes
        for (int i = 0; i <= 4; i++)
        {
            double v = lo + (hi - lo) * i / 4;
            ctx.DrawLine(Grid, new Point(L, Y(v)), new Point(L + pw, Y(v)));
            Text(ctx, v.ToString("0.000", CultureInfo.InvariantCulture), L - 6, Y(v) - 7, 11, Label, right: true);
        }
        double step = (t1 - t0) > 8 ? 2 : (t1 - t0) > 3 ? 1 : 0.5;
        for (double hr = Math.Ceiling(t0 / step) * step; hr <= t1; hr += step)
        {
            ctx.DrawLine(Grid, new Point(X(hr), T), new Point(X(hr), T + ph));
            var hh = ((hr % 24) + 24) % 24;
            Text(ctx, $"{(int)hh:00}:{(int)Math.Round((hh % 1) * 60):00}", X(hr), T + ph + 4, 11, Label, center: true);
        }
        ctx.DrawRectangle(null, Axis, new Rect(L, T, pw, ph));
        Text(ctx, "UT", L + pw, T + ph + 18, 11, Label, right: true);
        Text(ctx, "relative flux (detrended)", L, T + ph + 18, 11, Label);

        // Box
        double bx0 = X(Hr(c.StartJd)), bx1 = X(Hr(c.EndJd));
        ctx.DrawRectangle(BoxFill, null, new Rect(bx0, T, Math.Max(bx1 - bx0, 1), ph));

        // Setup changes
        if (ViewModel?.LastResult?.Breaks is { } brk)
            foreach (var (jd, _) in brk)
            {
                double x = X(Hr(jd));
                if (x > L && x < L + pw) ctx.DrawLine(BreakPen, new Point(x, T), new Point(x, T + ph));
            }

        // Points
        for (int i = 0; i < t.Length; i++)
            if (double.IsFinite(f[i]) && f[i] >= lo && f[i] <= hi)
                ctx.DrawEllipse(Point, null, new Point(X(t[i]), Y(f[i])), 1.6, 1.6);

        // 10-minute bins
        double bin = 10.0 / 60;
        foreach (var g in Enumerable.Range(0, t.Length).Where(i => double.IsFinite(f[i])).GroupBy(i => Math.Floor(t[i] / bin)))
        {
            var idx = g.ToList();
            if (idx.Count < 2) continue;
            double mt = idx.Average(i => t[i]), mf = idx.Average(i => f[i]);
            if (mf >= lo && mf <= hi) ctx.DrawEllipse(Bin, null, new Point(X(mt), Y(mf)), 3, 3);
        }

        // Box model: baseline 1, depth inside the box
        double yb = Y(1), yd = Y(1 - c.DepthFrac);
        ctx.DrawLine(Model, new Point(L, yb), new Point(bx0, yb));
        ctx.DrawLine(Model, new Point(bx0, yb), new Point(bx0, yd));
        ctx.DrawLine(Model, new Point(bx0, yd), new Point(bx1, yd));
        ctx.DrawLine(Model, new Point(bx1, yd), new Point(bx1, yb));
        ctx.DrawLine(Model, new Point(bx1, yb), new Point(L + pw, yb));
    }

    private static void Text(DrawingContext ctx, string s, double x, double y, double size, IBrush brush,
        bool center = false, bool right = false)
    {
        var ft = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, brush);
        if (center) x -= ft.Width / 2;
        else if (right) x -= ft.Width;
        if (center && y > 0 && size >= 13) y -= ft.Height / 2;
        ctx.DrawText(ft, new Point(x, y));
    }
}
