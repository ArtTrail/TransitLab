using System;
using System.Collections;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TransitLab.ViewModels;
using TransitLab.Views.Controls;

namespace TransitLab.Views.Tabs;

public partial class FieldScanView : UserControl
{
    public FieldScanView()
    {
        InitializeComponent();
        Detail.PopOutRequested += OpenPopOut;
        CandidateGrid.SelectionChanged += OnGridSelectionChanged;
        // Back on screen: the DataGrid may raise SelectionChanged with its old selection while it is
        // put back, so its changes are ignored until the view model's choice has been shown again.
        CandidateGrid.DetachedFromVisualTree += (_, _) => _tableReady = false;
        CandidateGrid.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            _tableReady = true;
            ShowSelectionInTable();
        }, DispatcherPriority.Background);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not FieldScanViewModel vm) return;
            Detail.Attach(vm);
            if (!ReferenceEquals(_syncedVm, vm))
            {
                if (_syncedVm is not null) _syncedVm.PropertyChanged -= OnVmPropertyChanged;
                vm.PropertyChanged += OnVmPropertyChanged;
                _syncedVm = vm;
            }
            ShowSelectionInTable();
            vm.CopyToClipboardFunc = async text =>
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
            };
        };
    }

    internal const string HelpText =
        "Field Scan looks for other transit-like dips among the stars in your field, using the same night's frames, after EXOTIC has made your target's light curve.\n\n" +
        "Before you scan\n" +
        "• Run EXOTIC on your target first (Results tab). Scan Field is greyed out until its light curve exists.\n" +
        "• Every frame needs its own plate solution: in the Plate Solve setup choose a solver other than StarFix Online (which solves the first frame only), tick \"Solve ALL images\", then click Plate Solve on the Parameters tab.\n" +
        "• Calibration: Field Scan uses the master frames EXOTIC wrote during your run (MasterDark / MasterFlat / MasterBias.fits; the pre-release EXOTIC writes these, the Stable 4.3.1 build does not). Frames that are already calibrated (a _CAL file name, or calibration keywords in the header) are used as they are. If another program calibrated them without leaving a trace, tick \"Frames are already calibrated\". Field Scan never builds master frames itself.\n" +
        "• Frames you excluded on the Image Analysis tab are left out.\n\n" +
        "What it does\n" +
        "1. Finds every Gaia DR3 star down to G 15 inside the frame.\n" +
        "2. Measures each star in every frame at the position from that frame's plate solution. The aperture is 1.5 × the frame's star width (FWHM) for small, undersampled stars and 2.5 × for well-sampled stars; the sky comes from a ring around it.\n" +
        "3. Divides each star by a reference made from the brightest well-behaved stars, then removes trends that many stars share (haze, airmass). A meridian flip, a re-centred field or a refocus is treated as a break: each star gets its own level on either side, fitted together with any dip.\n" +
        "4. Searches each star for one box-shaped dip from 30 minutes to 5 hours long, and scores it against that star's own noise (SNR). Only dips at or above Min SNR are listed. Your target is always listed first as a check.\n" +
        "5. Checks each dip: do many other stars dip at the same time (cloud)? Are the frames in the dip hazy or blurred? Does it start or end at a setup change? Is a Gaia neighbour inside the aperture that could be the real source? Does the star's light centre move during the dip? Is the star near the frame edge, a known variable (VSX or Gaia), a known planet host (NASA Exoplanet Archive) or a TOI (ExoFOP)? Is it too deep for a planet, using the star's Gaia radius? It also looks up each star's TESS Input Catalog (TIC) number.\n\n" +
        "Light-centre check\n" +
        "If a dip is on the star itself, the centre of its light stays put. If a fainter star close by is the one dimming, the centre moves away from it during the dip. Field Scan compares the star's centre inside and outside the dip, and measures how far the other stars of similar brightness \"move\" over the same time (refraction, a meridian flip or refocusing move them all a little). A shift far outside that spread (4σ and at least 0.05″) adds a warning and, if a Gaia neighbour lies in the opposite direction, names it.\n\n" +
        "Reading the table\n" +
        "• Status sums up the checks. \"Candidate\" means no warning was raised: it is worth a closer look, not a discovery.\n" +
        "• Depth is the average drop inside the box, in parts per thousand. Radius is the planet size that depth implies for the star's Gaia radius (blank when Gaia has no radius).\n" +
        "• Click a row to see the star's light curve (dots = frames, yellow = 10-minute averages, red = the fitted dip, dashed purple = setup changes) and a cut-out of the star with its aperture. The detail line shows the light-centre shift and the TIC number.\n" +
        "• ⤢ Pop Out (beside the star's title) opens the light curves in their own resizable window, for a closer look on a small screen. It follows the row selected in the table; ◀ Previous / Next ▶, or the Left and Right arrow keys, step through the table in its current order.\n" +
        "• VSX and SIMBAD open the star's position in those catalogues; an empty VSX page means no known variable star there. TESS (ExoFOP) opens the star's ExoFOP page by its TIC number: which TESS sectors observed it, and any TOI. ASAS-SN opens Sky Patrol, with years of light curves for stars brighter than about mag 13.\n" +
        "• ZTF archive (next to This night) downloads the star's Zwicky Transient Facility light curve: about 2018 onward, sky north of about −30°, for stars fainter than about mag 12.5 (ZTF saturates on brighter stars). The answer usually takes 1–3 minutes and is saved for 30 days. The plot marks your dip's depth (dashed red) and your night (purple). Repeated eclipses as deep as your dip appear as points scattered down near the dashed line. ZTF's precision (about 1% per point) is too coarse to show a shallow dip.\n\n" +
        "What to expect\n" +
        "One night shows at most one dip per star, so there is no period. Most real finds are eclipsing binaries and new variable stars, which you can report to VSX / AAVSO. A planet candidate needs repeat nights. How shallow a dip can be found depends on each star's scatter (listed per star in field_scan_all_stars.csv; the best is in the summary line). In tests on two real nights, fake two-hour dips about three times a star's per-frame scatter were found roughly two times in three, and shallower ones mostly were not. Hazy nights, refocusing and re-centring during the night all make it harder.\n\n" +
        "Files\n" +
        "Open Results Folder shows the FieldScan folder inside your EXOTIC results folder: field_scan_candidates.csv (the table), field_scan_lightcurves.csv (each listed star's light curve) and field_scan_all_stars.csv (every star measured, its scatter, or why it was skipped).";

    // ── Table ⇄ selected star ────────────────────────────────────────────────
    // Kept in step here instead of a SelectedItem binding: while the table is off screen (another tab
    // chosen in the main window) the DataGrid undoes any change of selection, so a star picked in the
    // pop-out would snap back. The table is only synced while it is on screen, and catches up when it
    // comes back.

    private FieldScanViewModel? _syncedVm;
    private bool _syncing;
    private bool _tableReady = true;

    private void OnGridSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !_tableReady || DataContext is not FieldScanViewModel vm || !CandidateGrid.IsAttachedToVisualTree()) return;
        vm.Selected = CandidateGrid.SelectedItem as FieldScanRow;
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FieldScanViewModel.Selected)) ShowSelectionInTable();
    }

    private void ShowSelectionInTable()
    {
        if (!_tableReady || DataContext is not FieldScanViewModel vm || !CandidateGrid.IsAttachedToVisualTree()) return;
        if (ReferenceEquals(CandidateGrid.SelectedItem, vm.Selected)) return;
        _syncing = true;
        try
        {
            CandidateGrid.SelectedItem = vm.Selected;
            if (vm.Selected is not null) CandidateGrid.ScrollIntoView(vm.Selected, null);
        }
        finally { _syncing = false; }
    }

    // ── Pop out (issue #138) ──────────────────────────────────────────────────

    private Window? _popOut;

    /// <summary>The open pop-out window, or null (for the tests).</summary>
    internal Window? PopOutWindow => _popOut;

    private void OpenPopOut()
    {
        if (_popOut is not null)
        {
            if (_popOut.WindowState == WindowState.Minimized) _popOut.WindowState = WindowState.Normal;
            _popOut.Activate();
            return;
        }
        if (DataContext is not FieldScanViewModel vm) return;

        var detail = new FieldScanDetailView { DataContext = vm };
        detail.ShowStepButtons();
        detail.Attach(vm);
        detail.StepRequested += Step;

        var owner = TopLevel.GetTopLevel(this) as Window;
        var screen = owner?.Screens.ScreenFromWindow(owner);
        var (width, height) = PopOutSize(screen?.WorkingArea.Width ?? 0, screen?.WorkingArea.Height ?? 0, screen?.Scaling ?? 1);
        var win = new Window
        {
            Title = "Field Scan — Light Curve",
            Content = new Border { Padding = new Thickness(10), Child = detail },
            Width = width, Height = height, MinWidth = 420, MinHeight = 300,
            CanResize = true, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        // Left / Right step through the table. Caught before the controls inside see them: keyboard
        // navigation would otherwise use the arrow keys to move the focus. Nothing in this window
        // takes typed text, so the keys aren't needed there.
        win.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None) return;
            if (e.Key == Key.Left)       { Step(-1); e.Handled = true; }
            else if (e.Key == Key.Right) { Step(+1); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        win.Closed += (_, _) =>
        {
            detail.StepRequested -= Step;
            detail.Attach(null);
            _popOut = null;
        };
        _popOut = win;
        if (owner is not null) win.Show(owner);
        else win.Show();
    }

    // 1200 × 760 where the screen has room; on a smaller screen 90% of its working area
    // (in the window's own units), and never below the window's minimum size.
    internal static (double Width, double Height) PopOutSize(double areaWidth, double areaHeight, double scaling)
    {
        double s = scaling > 0 && double.IsFinite(scaling) ? scaling : 1.0;
        double w = areaWidth > 0 ? areaWidth / s * 0.9 : 1200;
        double h = areaHeight > 0 ? areaHeight / s * 0.9 : 760;
        return (Math.Max(420, Math.Min(1200, w)), Math.Max(300, Math.Min(760, h)));
    }

    /// <summary>Selects the star <paramref name="delta"/> rows away in the table's current sort order
    /// (the first star when none is selected); stops at the first and last rows.</summary>
    internal void Step(int delta)
    {
        if (DataContext is not FieldScanViewModel vm) return;
        var rows = new List<object>();
        if (CandidateGrid.CollectionView is IEnumerable view)
            foreach (var r in view) rows.Add(r);
        if (rows.Count == 0)
            foreach (var r in vm.Rows) rows.Add(r);
        if (rows.Count == 0) return;
        int i = vm.Selected is null ? -1 : rows.IndexOf(vm.Selected);
        int j = i < 0 ? 0 : Math.Clamp(i + delta, 0, rows.Count - 1);
        if (j == i) return;
        vm.Selected = (FieldScanRow)rows[j];   // the table follows through ShowSelectionInTable
    }

    private void OnHelp_Click(object? sender, RoutedEventArgs e)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;
        var tb = new TextBlock { Text = HelpText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 14, 16, 10), MaxWidth = 560, FontSize = 13 };
        var scroll = new ScrollViewer { Content = tb, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var btn = new Button { Content = "OK", HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 70, Margin = new Thickness(0, 2, 0, 14) };
        var layout = new DockPanel();
        DockPanel.SetDock(btn, Dock.Bottom);
        layout.Children.Add(btn);
        layout.Children.Add(scroll);
        var dialog = new Window
        {
            Title = "Field Scan", Content = layout, Width = 600, MaxHeight = 700, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = true, ShowInTaskbar = false,
        };
        btn.Click += (_, _) => dialog.Close();
        _ = dialog.ShowDialog(owner);
    }
}
