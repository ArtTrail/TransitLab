using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TransitLab.Services;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.ViewModels;

/// <summary>One row of the Field Scan candidate table.</summary>
public sealed class FieldScanRow
{
    public FieldScanRow(FieldScanService.Candidate c) => C = c;
    public FieldScanService.Candidate C { get; }

    public int    Rank      => C.Rank;
    public string Status    => C.Status;
    public string GaiaId    => C.GaiaId;
    public double G         => C.G;
    public string GText     => C.G.ToString("F1", CultureInfo.InvariantCulture);
    public double DepthPpt  => C.DepthFrac * 1000;
    public string DepthText => DepthPpt.ToString(DepthPpt >= 100 ? "F0" : "F1", CultureInfo.InvariantCulture);
    public double DurationH => C.DurationH;
    public string DurationText => C.DurationH.ToString("0.0#", CultureInfo.InvariantCulture);
    public string MidText   => FieldScanService.FromJd(C.MidJd).ToString("HH:mm", CultureInfo.InvariantCulture);
    public double Snr       => C.Snr;
    public string SnrText   => C.Snr.ToString("F1", CultureInfo.InvariantCulture);
    public double RadiusSort => C.PlanetRadiusEarth ?? double.MaxValue;
    public string RadiusText => C.PlanetRadiusEarth is { } r ? r.ToString(r >= 100 ? "F0" : "F1", CultureInfo.InvariantCulture) : "—";
    public string FlagsText => C.Flags.Count == 0 ? "No warnings" : string.Join(" • ", C.Flags);
    public string Position  => string.Create(CultureInfo.InvariantCulture, $"{C.Ra:F5}, {C.Dec:+0.00000;-0.00000}");
}

public partial class FieldScanViewModel : ViewModelBase
{
    // ── Settings ──────────────────────────────────────────────────────────────
    [ObservableProperty] private decimal _minSnr = 7.0m;
    [ObservableProperty] private bool _assumeCalibrated;
    [ObservableProperty] private bool _hideSystematics;

    // ── State ─────────────────────────────────────────────────────────────────
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ScanFieldCommand))] private bool _isRunning;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ScanFieldCommand))] private bool _canStart;
    [ObservableProperty] private string _gateText = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private int _progressDone;
    [ObservableProperty] private int _progressTotal = 1;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _log = "";
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private string _outputDir = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(OpenExoFopCommand))]
    private FieldScanRow? _selected;
    [ObservableProperty] private WriteableBitmap? _cutout;
    [ObservableProperty] private int _detailTab;   // 0 = this night, 1 = ZTF archive
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(GetZtfCommand))] private bool _isZtfLoading;
    [ObservableProperty] private string _ztfStatus = "";
    [ObservableProperty] private string _ztfPlaceholder = "";
    [ObservableProperty] private string _selectedTitle = "";
    [ObservableProperty] private string _selectedDetail = "";

    public bool HasSelection => Selected is not null;

    public ObservableCollection<FieldScanRow> Rows { get; } = new();
    public FieldScanService.Result? LastResult { get; private set; }

    /// <summary>Raised when the selected candidate changes, so the plot redraws.</summary>
    public event Action? SelectionChanged;
    /// <summary>Raised when the ZTF light curve changes, so its plot redraws.</summary>
    public event Action? ZtfChanged;
    /// <summary>ZTF points for the selected star, relative to its usual brightness (null = none loaded).</summary>
    public System.Collections.Generic.List<(double Mjd, double DMag, string Band)>? ZtfPoints { get; private set; }
    private CancellationTokenSource? _ztfCts;

    /// <summary>Builds the scan options from the rest of the app, or returns an error message.</summary>
    public Func<(FieldScanService.Options? Options, string? Error)>? BuildOptionsFunc { get; set; }
    public Func<string, Task>? CopyToClipboardFunc { get; set; }

    private CancellationTokenSource? _cts;

    // ── Gate: EXOTIC must have finished the main target first ────────────────
    public void UpdateGate(bool hasLightCurve, bool exoticRunning)
    {
        CanStart = hasLightCurve && !exoticRunning;
        GateText = exoticRunning
            ? "EXOTIC is running. Field Scan becomes available when your target's light curve is finished."
            : hasLightCurve
                ? ""
                : "Run EXOTIC on your target first (Results tab). Field Scan then searches the rest of the field in the same night's frames.";
    }

    private bool CanScan() => CanStart && !IsRunning;

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanFieldAsync()
    {
        var (opt, err) = BuildOptionsFunc?.Invoke() ?? (null, "Field Scan is not connected.");
        if (opt is null) { Status = "⚠  " + err; return; }
        opt = opt with { MinSnr = (double)MinSnr, AssumeCalibrated = AssumeCalibrated };

        IsRunning = true;
        Rows.Clear(); Selected = null; Cutout = null; HasResult = false; Summary = ""; Log = "";
        Status = "⟳  Scanning the field…";
        ProgressDone = 0; ProgressTotal = 1;
        _cts = new CancellationTokenSource();
        var logSb = new System.Text.StringBuilder();
        var log = new Progress<string>(m => { logSb.AppendLine(m); Log = logSb.ToString(); });
        var prog = new Progress<(int Done, int Total)>(p => { ProgressTotal = Math.Max(1, p.Total); ProgressDone = p.Done; Status = $"⟳  Measuring frames: {p.Done} of {p.Total}"; });
        try
        {
            var r = await FieldScanService.RunAsync(opt, log, prog, _cts.Token);
            LastResult = r.Success ? r : null;
            if (!r.Success) { Status = "⚠  " + r.Message; return; }
            OutputDir = r.OutputDir;
            HasResult = true;
            Summary = $"{r.FramesUsed} frames · {r.StarsSearched} of {r.StarsInField} stars searched · {r.ReferenceStars} reference stars · " +
                      $"best scatter {r.NoiseFloorPpt:F1} ppt · calibration: {r.Calibration}";
            Status = "✓  " + r.Message;
            Refill();
        }
        finally
        {
            IsRunning = false;
            _cts.Dispose(); _cts = null;
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    partial void OnHideSystematicsChanged(bool value) => Refill();

    private void Refill()
    {
        Rows.Clear();
        if (LastResult is null) return;
        foreach (var c in LastResult.Candidates)
            if (!HideSystematics || c.Status != "Likely systematics")
                Rows.Add(new FieldScanRow(c));
        Selected = Rows.FirstOrDefault(r => !r.C.IsTarget) ?? Rows.FirstOrDefault();
    }

    partial void OnSelectedChanged(FieldScanRow? value)
    {
        SelectionChanged?.Invoke();
        ShowZtfForSelection();
        if (value is null) { Cutout = null; SelectedTitle = ""; SelectedDetail = ""; return; }
        var c = value.C;
        SelectedTitle = $"#{c.Rank}  Gaia DR3 {c.GaiaId}  ·  G {c.G:F1}" + (c.BpRp is { } bp ? $"  ·  BP−RP {bp:F2}" : "") + $"  ·  {value.Status}";
        var radius = c.PlanetRadiusEarth is { } rp ? $"  ·  implied radius {rp:F1} R⊕ (star {c.StarRadiusRsun:F2} R☉)" : "";
        var cen = c.CentroidShiftArcsec is { } sh ? $"  ·  light centre shift {sh:F2}″ ({c.CentroidSigma:F1}σ)" : "";
        var tic = string.IsNullOrEmpty(c.Tic) ? "" : $"  ·  TIC {c.Tic}";
        SelectedDetail = $"Depth {value.DepthText} ppt  ·  {c.DurationH:0.0#} h  ·  " +
                         $"{FieldScanService.FromJd(c.StartJd):HH:mm}–{FieldScanService.FromJd(c.EndJd):HH:mm} UT  ·  SNR {c.Snr:F1}  ·  scatter {c.NoisePpt:F1} ppt per frame{radius}{cen}{tic}";
        Cutout = MakeCutout(c);
    }

    // ── Links ─────────────────────────────────────────────────────────────────
    [RelayCommand]
    private void OpenVsx()
    {
        if (Selected?.C is not { } c) return;
        Open(string.Create(CultureInfo.InvariantCulture,
            $"https://vsx.aavso.org/index.php?view=results.get&coords={c.Ra:F6}+{c.Dec:F6}&format=d&size=20&unit=3"));
    }

    [RelayCommand]
    private void OpenSimbad()
    {
        if (Selected?.C is not { } c) return;
        Open(string.Create(CultureInfo.InvariantCulture,
            $"https://simbad.cds.unistra.fr/simbad/sim-coo?Coord={c.Ra:F6}+{c.Dec:F6}&Radius=10&Radius.unit=arcsec"));
    }

    private bool HasTic() => Selected?.C.Tic is { Length: > 0 };

    [RelayCommand(CanExecute = nameof(HasTic))]
    private void OpenExoFop()
    {
        if (Selected?.C.Tic is { Length: > 0 } tic) Open($"https://exofop.ipac.caltech.edu/tess/target.php?id={tic}");
    }

    [RelayCommand]
    private void OpenAsasSn()
    {
        if (Selected?.C is not { } c) return;
        Open(string.Create(CultureInfo.InvariantCulture, $"https://asas-sn.osu.edu/?ra={c.Ra:F5}&dec={c.Dec:F5}"));
    }

    // ── ZTF archive light curve ───────────────────────────────────────────────
    private bool CanGetZtf() => Selected is not null && !IsZtfLoading;

    /// <summary>Shows the saved ZTF light curve for the selected star, if there is one; otherwise
    /// waits for Get ZTF Light Curve (an answer takes 1–3 minutes, so it isn't fetched for every
    /// row you click).</summary>
    private void ShowZtfForSelection()
    {
        _ztfCts?.Cancel();
        GetZtfCommand.NotifyCanExecuteChanged();
        ZtfPoints = null;
        ZtfStatus = "";
        var c = Selected?.C;
        if (c is null) { ZtfPlaceholder = ""; ZtfChanged?.Invoke(); return; }
        if (ZtfLightCurveService.TryCached(c.Ra, c.Dec) is { } cached) ShowZtf(c, cached);
        else ZtfPlaceholder = "Click Get ZTF Light Curve to load this star's ZTF history (takes 1–3 minutes)";
        ZtfChanged?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanGetZtf))]
    private async Task GetZtfAsync()
    {
        var c = Selected?.C;
        if (c is null) return;
        _ztfCts?.Cancel();
        var cts = _ztfCts = new CancellationTokenSource();
        IsZtfLoading = true;
        ZtfStatus = "⟳  Asking NASA/IPAC IRSA for the ZTF light curve (usually 1–3 minutes)";
        ZtfPlaceholder = "Waiting for ZTF";
        ZtfChanged?.Invoke();
        var sw = Stopwatch.StartNew();
        try
        {
            var r = await ZtfLightCurveService.FetchAsync(c.Ra, c.Dec, cts.Token);
            if (!ReferenceEquals(Selected?.C, c)) return;
            SessionLogService.Write($"[FieldScan] ZTF: {r.Points.Count} clean points for {c.GaiaId} in {sw.Elapsed.TotalSeconds:F0} s");
            ShowZtf(c, r);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (ReferenceEquals(Selected?.C, c)) { ZtfStatus = "ZTF request cancelled."; ZtfPlaceholder = ""; }
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[FieldScan] ZTF failed for {c.GaiaId}: {ex.Message}");
            if (ReferenceEquals(Selected?.C, c)) { ZtfStatus = "⚠  ZTF light curve unavailable: " + ex.Message; ZtfPlaceholder = ""; }
        }
        finally
        {
            if (ReferenceEquals(_ztfCts, cts)) { IsZtfLoading = false; _ztfCts = null; }
            cts.Dispose();
            ZtfChanged?.Invoke();
        }
    }

    [RelayCommand]
    private void CancelZtf() => _ztfCts?.Cancel();

    private void ShowZtf(FieldScanService.Candidate c, ZtfLightCurveService.Result r)
    {
        var (pts, stats) = ZtfLightCurveService.Relative(r.Points);
        if (pts.Count == 0)
        {
            ZtfPoints = null;
            ZtfPlaceholder = "ZTF has no clean measurements of this star";
            ZtfStatus = c.G < 13
                ? "No ZTF data. ZTF saturates on stars brighter than about mag 12.5–13, so bright stars are often missing."
                : "No ZTF data. ZTF covers the sky north of about −30°; the star may be outside its fields or blended.";
            return;
        }
        ZtfPoints = pts;
        var inv = CultureInfo.InvariantCulture;
        double y0 = 2000 + (pts[0].Mjd - 51544.5) / 365.25, y1 = 2000 + (pts[^1].Mjd - 51544.5) / 365.25;
        var parts = stats.OrderBy(k => k.Key).Select(k => string.Create(inv,
            $"{k.Key} {k.Value.N:N0} points, scatter {k.Value.Scatter * 1000:F0} mmag, {k.Value.Faint5} more than 5σ fainter"));
        ZtfStatus = string.Create(inv, $"ZTF {y0:F0}–{y1:F0}: ") + string.Join("  ·  ", parts) + (r.FromCache ? "  (saved copy)" : "");
    }

    [RelayCommand]
    private async Task CopyCoordinates()
    {
        if (Selected is null || CopyToClipboardFunc is null) return;
        await CopyToClipboardFunc($"Gaia DR3 {Selected.GaiaId}  {Selected.Position}");
        Status = "✓  Coordinates copied.";
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (Directory.Exists(OutputDir)) Open(OutputDir);
    }

    private static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { SessionLogService.Write($"[FieldScan] Could not open {target}: {ex.Message}"); }
    }

    // ── Image cut-out ─────────────────────────────────────────────────────────
    /// <summary>A square cut-out of the calibrated reference frame around the star (FITS
    /// orientation: row 0 at the bottom), stretched from the local sky to the star's peak, with
    /// the aperture drawn as a ring.</summary>
    private WriteableBitmap? MakeCutout(FieldScanService.Candidate c)
    {
        var img = LastResult?.ReferenceImage;
        if (img is null) return null;
        int rows = img.GetLength(0), cols = img.GetLength(1);
        double apR = LastResult!.ApertureRadiusPx;
        int half = (int)Math.Clamp(apR * 5, 20, 120);
        int cx = (int)Math.Round(c.PixelX - 1), cy = (int)Math.Round(c.PixelY - 1);
        int size = half * 2 + 1;
        var vals = new float[size * size];
        int k = 0;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int ry = cy - half + y, rx = cx - half + x;
                vals[k++] = ry >= 0 && ry < rows && rx >= 0 && rx < cols ? img[ry, rx] : float.NaN;
            }
        var sorted = vals.Where(float.IsFinite).OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return null;
        double lo = sorted[(int)(sorted.Length * 0.25)];
        double hi = sorted[(int)(sorted.Length * 0.995)];
        if (hi <= lo) hi = lo + 1;

        int scale = Math.Max(1, 240 / size);
        int outSize = size * scale;
        var bmp = new WriteableBitmap(new PixelSize(outSize, outSize), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = bmp.Lock())
        {
            var buf = new byte[fb.RowBytes * outSize];
            for (int oy = 0; oy < outSize; oy++)
            {
                int y = size - 1 - oy / scale;   // FITS bottom row at the bottom
                for (int ox = 0; ox < outSize; ox++)
                {
                    int x = ox / scale;
                    float v = vals[y * size + x];
                    double t = float.IsFinite(v) ? Math.Clamp((v - lo) / (hi - lo), 0, 1) : 0;
                    byte g = (byte)(255 * Math.Sqrt(t));   // gentle stretch
                    byte r = g, b = g;
                    // aperture ring
                    double dx = (ox + 0.5) / scale - (half + 0.5), dy = (outSize - oy - 0.5) / scale - (half + 0.5);
                    double rr = Math.Sqrt(dx * dx + dy * dy);
                    if (Math.Abs(rr - apR) < 0.6 / Math.Max(scale / 2.0, 0.5) + 0.25) { r = 0xa3; g = 0xbe; b = 0x8c; }
                    int o = oy * fb.RowBytes + ox * 4;
                    buf[o] = b; buf[o + 1] = g; buf[o + 2] = r; buf[o + 3] = 255;
                }
            }
            System.Runtime.InteropServices.Marshal.Copy(buf, 0, fb.Address, buf.Length);
        }
        return bmp;
    }
}
