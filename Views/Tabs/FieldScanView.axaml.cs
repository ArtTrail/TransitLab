using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TransitLab.ViewModels;

namespace TransitLab.Views.Tabs;

public partial class FieldScanView : UserControl
{
    public FieldScanView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not FieldScanViewModel vm) return;
            Plot.ViewModel = vm;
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
        "• Every frame needs its own plate solution: in the Plate Solve setup tick \"Solve ALL images\", then click Plate Solve on the Parameters tab.\n" +
        "• Calibration: Field Scan uses the master frames EXOTIC wrote during your run (MasterDark / MasterFlat / MasterBias.fits; the pre-release EXOTIC writes these, the Stable 4.3.1 build does not). Frames that are already calibrated (a _CAL file name, or calibration keywords in the header) are used as they are. If another program calibrated them without leaving a trace, tick \"Frames are already calibrated\". Field Scan never builds master frames itself.\n" +
        "• Frames you excluded on the Image Analysis tab are left out.\n\n" +
        "What it does\n" +
        "1. Finds every Gaia DR3 star down to G 15 inside the frame.\n" +
        "2. Measures each star in every frame at the position from that frame's plate solution. The aperture is 1.5 × the frame's star width (FWHM) for small, undersampled stars and 2.5 × for well-sampled stars; the sky comes from a ring around it.\n" +
        "3. Divides each star by a reference made from the brightest well-behaved stars, then removes trends that many stars share (haze, airmass). A meridian flip, a re-centred field or a refocus is treated as a break: each star gets its own level on either side, fitted together with any dip.\n" +
        "4. Searches each star for one box-shaped dip from 30 minutes to 5 hours long, and scores it against that star's own noise (SNR). Only dips at or above Min SNR are listed. Your target is always listed first as a check.\n" +
        "5. Checks each dip: do many other stars dip at the same time (cloud)? Are the frames in the dip hazy or blurred? Does it start or end at a setup change? Is a Gaia neighbour inside the aperture that could be the real source? Is the star near the frame edge, a known variable (VSX or Gaia), a known planet host (NASA Exoplanet Archive) or a TOI (ExoFOP)? Is it too deep for a planet, using the star's Gaia radius?\n\n" +
        "Reading the table\n" +
        "• Status sums up the checks. \"Candidate\" means no warning was raised: it is worth a closer look, not a discovery.\n" +
        "• Depth is the average drop inside the box, in parts per thousand. Radius is the planet size that depth implies for the star's Gaia radius (blank when Gaia has no radius).\n" +
        "• Click a row to see the star's light curve (dots = frames, yellow = 10-minute averages, red = the fitted dip, dashed purple = setup changes) and a cut-out of the star with its aperture. VSX, SIMBAD and ExoFOP open the star in those catalogues.\n\n" +
        "What to expect\n" +
        "One night shows at most one dip per star, so there is no period. Most real finds are eclipsing binaries and new variable stars, which you can report to VSX / AAVSO. A planet candidate needs repeat nights. How shallow a dip can be found depends on each star's scatter (listed per star in field_scan_all_stars.csv; the best is in the summary line). In tests on two real nights, fake two-hour dips about three times a star's per-frame scatter were found roughly two times in three, and shallower ones mostly were not. Hazy nights, refocusing and re-centring during the night all make it harder.\n\n" +
        "Files\n" +
        "Open Results Folder shows the FieldScan folder inside your EXOTIC results folder: field_scan_candidates.csv (the table), field_scan_lightcurves.csv (each listed star's light curve) and field_scan_all_stars.csv (every star measured, its scatter, or why it was skipped).";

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
