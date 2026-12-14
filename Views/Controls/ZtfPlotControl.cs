using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TransitLab.ViewModels;
using System;
using System.Globalization;
using System.Linq;

namespace TransitLab.Views.Controls;

/// <summary>
/// ZTF archive light curve of the selected Field Scan star: magnitude relative to the star's
/// usual brightness (fainter is down) against date, g in green and r in red. A dashed line marks
/// the depth of the dip found on your night, and a purple line your night's date.
/// </summary>
public class ZtfPlotControl : Control
{
    public static readonly StyledProperty<FieldScanViewModel?> ViewModelProperty =
        AvaloniaProperty.Register<ZtfPlotControl, FieldScanViewModel?>(nameof(ViewModel));

    public FieldScanViewModel? ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    static ZtfPlotControl() => AffectsRender<ZtfPlotControl>(ViewModelProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ViewModelProperty) return;
        if (change.OldValue is FieldScanViewModel o) o.ZtfChanged -= InvalidateVisual;
        if (change.NewValue is FieldScanViewModel n) n.ZtfChanged += InvalidateVisual;
    }

    private static readonly IBrush Bg     = new SolidColorBrush(Color.Parse("#0d0d1a"));
    private static readonly IBrush Label  = new SolidColorBrush(Color.Parse("#8892a0"));
    private static readonly IBrush GBrush = new SolidColorBrush(Color.FromArgb(150, 163, 190, 140));
    private static readonly IBrush RBrush = new SolidColorBrush(Color.FromArgb(150, 208, 135, 112));
    private static readonly IBrush IBrush_ = new SolidColorBrush(Color.FromArgb(150, 180, 142, 173));
    private static readonly IPen   Axis   = new Pen(new SolidColorBrush(Color.Parse("#4a5568")), 1);
    private static readonly IPen   Grid   = new Pen(new SolidColorBrush(Color.FromArgb(40, 150, 170, 200)), 1, DashStyle.Dash);
    private static readonly IPen   DipPen = new Pen(new SolidColorBrush(Color.Parse("#bf616a")), 1.2, DashStyle.Dash);
    private static readonly IPen   NightPen = new Pen(new SolidColorBrush(Color.FromArgb(170, 180, 142, 173)), 1.2);
    private static readonly Typeface Face = new("Segoe UI,Helvetica Neue,Arial");

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 40 || h < 40) return;
        ctx.DrawRectangle(Bg, null, new Rect(0, 0, w, h));

        var vm = ViewModel;
        var pts = vm?.ZtfPoints;
        if (vm is null || pts is null || pts.Count == 0)
        {
            Text(ctx, vm?.ZtfPlaceholder ?? "", w / 2, h / 2, 13, Label, center: true);
            return;
        }

        static double Year(double mjd) => 2000.0 + (mjd - 51544.5) / 365.25;
        var c = vm.Selected?.C;
        double dipMag = c is null ? 0 : -2.5 * Math.Log10(Math.Max(1e-6, 1 - Math.Max(c.DepthFrac, 0)));
        double nightYear = c is null ? double.NaN : Year(c.MidJd - 2400000.5);

        var d = pts.Select(p => p.DMag).OrderBy(v => v).ToArray();
        double lo = d[(int)(d.Length * 0.005)], hi = d[Math.Min(d.Length - 1, (int)(d.Length * 0.995))];
        lo = Math.Min(lo, -0.03); hi = Math.Max(hi, Math.Max(0.03, dipMag * 1.3));
        double pad = (hi - lo) * 0.08; lo -= pad; hi += pad;

        double t0 = Year(pts.Min(p => p.Mjd)), t1 = Year(pts.Max(p => p.Mjd));
        if (double.IsFinite(nightYear)) { t0 = Math.Min(t0, nightYear); t1 = Math.Max(t1, nightYear); }
        double tp = Math.Max((t1 - t0) * 0.02, 0.05); t0 -= tp; t1 += tp;

        const double L = 62, R = 14, T = 12, B = 34;
        double pw = w - L - R, ph = h - T - B;
        double X(double yr) => L + (yr - t0) / (t1 - t0) * pw;
        double Y(double dm) => T + (dm - lo) / (hi - lo) * ph;   // fainter (positive Δmag) is down

        for (int i = 0; i <= 4; i++)
        {
            double v = lo + (hi - lo) * i / 4;
            ctx.DrawLine(Grid, new Point(L, Y(v)), new Point(L + pw, Y(v)));
            Text(ctx, v.ToString("+0.000;-0.000;0.000", CultureInfo.InvariantCulture), L - 6, Y(v) - 7, 11, Label, right: true);
        }
        double span = t1 - t0, step = span > 6 ? 2 : span > 2 ? 1 : 0.5;
        for (double yr = Math.Ceiling(t0 / step) * step; yr <= t1; yr += step)
        {
            ctx.DrawLine(Grid, new Point(X(yr), T), new Point(X(yr), T + ph));
            Text(ctx, yr.ToString(step < 1 ? "0.0" : "0", CultureInfo.InvariantCulture), X(yr), T + ph + 4, 11, Label, center: true);
        }
        ctx.DrawRectangle(null, Axis, new Rect(L, T, pw, ph));
        Text(ctx, "magnitude relative to usual (fainter ↓)", L, T + ph + 18, 11, Label);
        Text(ctx, "year", L + pw, T + ph + 18, 11, Label, right: true);

        if (dipMag > 0 && dipMag < hi)
        {
            ctx.DrawLine(DipPen, new Point(L, Y(dipMag)), new Point(L + pw, Y(dipMag)));
            Text(ctx, "your dip depth", L + pw - 4, Y(dipMag) - 15, 11, Label, right: true);
        }
        if (double.IsFinite(nightYear))
            ctx.DrawLine(NightPen, new Point(X(nightYear), T), new Point(X(nightYear), T + ph));

        foreach (var p in pts)
        {
            if (p.DMag < lo || p.DMag > hi) continue;
            var br = p.Band == "g" ? GBrush : p.Band == "r" ? RBrush : IBrush_;
            ctx.DrawEllipse(br, null, new Point(X(Year(p.Mjd)), Y(p.DMag)), 1.6, 1.6);
        }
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
