using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace TransitLab.Views;

public partial class AdvancedSettingsView : UserControl
{
    public AdvancedSettingsView()
    {
        InitializeComponent();
    }

    private void OnHelpNonInteractive_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Don't Stop for Questions",
            "Some situations during an EXOTIC run normally pause and ask you a question — for example, when the target's RA/Dec looks wrong, or when the observation filter isn't one EXOTIC recognizes. On: EXOTIC resolves those by itself instead of waiting for an answer. Off (the default): EXOTIC stops and asks.\n\n" +
            "• Invalid RA/Dec — falls back to NASA Exoplanet Archive coordinates if available; the run aborts if there's no archive match.\n\n" +
            "• Unrecognized limb-darkening filter — the run aborts unless a minimum and maximum wavelength are already provided. TransitLab always supplies these, so this case shouldn't come up.\n\n" +
            "Target pixel-coordinate mismatches are already handled separately by TransitLab itself, so this switch mainly matters for the two cases above.\n\n" +
            "How it relates to Auto prompts (Results tab): this switch stops EXOTIC from asking these two questions at all. Auto prompts is TransitLab's: when EXOTIC does ask something, it answers the questions TransitLab knows (use TransitLab's parameters, keep TransitLab's target position, candidate auto-fill). The two don't conflict. With this switch Off, an RA/Dec or filter question appears in the input box under the log even when Auto prompts is on.\n\n" +
            "This is EXOTIC's --non-interactive-run option.\n\n" +
            "Requires the EXOTIC 4.3.2 pre-release dev build — ignored otherwise.");

    private void OnHelpVariabilityServer_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("NextAstro Variability Server",
            "Before fitting a transit, EXOTIC checks that each comparison star isn't itself a variable star, which would corrupt the light curve. Normally it looks each star up individually against the AAVSO Variable Star Index (VSX).\n\n" +
            "Turning this on checks all comparison stars in a single batch request to NextAstro's variability server instead, which can be faster when several comp stars are selected. If the server returns an error, EXOTIC automatically falls back to checking each star against VSX individually — the same as when this is off.\n\n" +
            "This is unrelated to TransitLab's own NextAstro plate-solve option — that's a separate feature.\n\n" +
            "Requires the EXOTIC 4.3.2 pre-release dev build — ignored otherwise.");

    private void OnHelpEnsemble_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Use Ensemble Photometry",
            "By default, EXOTIC picks a single comparison star for the transit fit: it tests every comp star TransitLab supplies independently, ranks them by fit quality/stability, and uses only the single best-ranked one — the rest are a candidate pool, not contributors to the final light curve.\n\n" +
            "Turning this on changes that: EXOTIC combines multiple non-rejected comparison stars into one median-normalized reference and fits against that combined ensemble instead of a single star. A star can still be excluded if its own flux data is too unstable to include.\n\n" +
            "By default (with \"Use exactly the comps provided\" off), EXOTIC still re-ranks the supplied comp stars itself and caps the ensemble to its own top 5. That is the recommended setup. Turn \"Use exactly the comps provided\" on only if you need a fixed set of comparison stars (see its [?] for what EXOTIC stops checking).\n\n" +
            "Default: On. Requires the EXOTIC 4.3.2 pre-release dev build — ignored otherwise.");

    private void OnHelpExactComps_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Use Exactly The Comps Provided",
            "Off (recommended): EXOTIC vets the comparison stars TransitLab supplies. It rejects known variable stars, checks each star's stability, ranks them by fit quality, caps an ensemble to its own top 5, and may add up to 2 AAVSO comparison stars of its own.\n\n" +
            "On: EXOTIC uses exactly the supplied stars as a fixed set, with none of those checks — no variable-star rejection, stability vetting, ranking, cap or additions. Useful when you want the same fixed set of comparison stars across several nights. If \"Continue with available ensemble members\" is on, stars that can't be measured are left out and listed in the results; if it's off, the run stops instead.\n\n" +
            "Default: Off. Requires the EXOTIC 4.3.2 pre-release dev build — ignored otherwise.");

    // ── v2.10.4 options (issue #88) ───────────────────────────────────────────
    private const string NeedsUpdatedPrerelease =
        "Requires an EXOTIC pre-release installed or updated recently (late 2026) — older pre-release builds and Stable ignore it.";

    private void OnHelpBadPixelsDarks_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Find Hot Pixels From Darks",
            "Hot pixels and other defective pixels can land inside a star's aperture and add false signal to a measurement.\n\n" +
            "On: EXOTIC examines your dark frames to find the camera's hot and bad pixels, then repairs those pixels in every science frame before measuring the stars.\n\n" +
            "Off: no dark-based detection.\n\n" +
            "Only has an effect when dark frames are supplied.\n\n" +
            "Default: On. " + NeedsUpdatedPrerelease);

    private void OnHelpLowPixels_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Find Dead (Low) Pixels",
            "Some pixels read abnormally low — dead or \"cold\" pixels. Inside an aperture they remove signal from a star.\n\n" +
            "On: EXOTIC also flags these low pixels and repairs them before photometry, along with any hot pixels found.\n\n" +
            "Default: On. " + NeedsUpdatedPrerelease);

    private void OnHelpBadPixelMap_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Bad Pixel Map",
            "Optional. A FITS image that marks your camera's known bad pixels — for example one exported from your capture or calibration software.\n\n" +
            "When set, EXOTIC repairs the pixels it marks in every science frame, in addition to any automatic detection above. Leave blank if you don't have one.\n\n" +
            "If the file can't be found when a run starts, TransitLab leaves it out and notes this in the diagnostics log.\n\n" +
            NeedsUpdatedPrerelease);

    private void OnHelpBaselineHour_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Fit Only 1 Hour Around The Transit",
            "On: EXOTIC still measures every good frame, but the transit fit uses only the frames from 1 hour before ingress to 1 hour after egress. Frames outside that window are shown in blue in the Diagnostics full-data light curve plot.\n\n" +
            "This keeps long stretches of baseline — which can carry slow trends from airmass or changing conditions — from pulling the fit.\n\n" +
            "Off: every good frame is used in the fit.\n\n" +
            "Default: On. " + NeedsUpdatedPrerelease);

    private void OnHelpHeavyFit_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Thorough Final Fit (Slower)",
            "EXOTIC's final transit fit uses UltraNest, a nested sampler. Occasionally the sampler ends with too few points describing the result (a \"sparse posterior\").\n\n" +
            "On: EXOTIC may continue the final fit with more sampling in that case, giving a better-described result at the cost of extra run time — sometimes a lot of extra time.\n\n" +
            "Off: EXOTIC never starts that heavier continuation.\n\n" +
            "Default: Off. " + NeedsUpdatedPrerelease);

    private void OnHelpInflateUnc_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Scale Error Bars To The Data's Scatter",
            "Expert setting.\n\n" +
            "On: before the final fit, EXOTIC scales up each data point's uncertainty so it matches the scatter actually seen around the model (reduced chi-squared = 1). If the error bars were too small, the fitted parameters' uncertainties would be too optimistic; this makes them more honest.\n\n" +
            "Off: the measured uncertainties are used as-is.\n\n" +
            "Default: On. " + NeedsUpdatedPrerelease);

    private void OnHelpForceInc_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Always Fit Inclination",
            "Expert setting.\n\n" +
            "EXOTIC normally decides for itself whether your data can constrain the orbit's inclination (or impact parameter) — for example it may hold it fixed for a partial transit or noisy data, using the published value.\n\n" +
            "On: inclination is always fitted, overriding those rules. This also applies to Quick Look.\n\n" +
            "Default: Off. " + NeedsUpdatedPrerelease);

    private void OnHelpCpuGate_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Wait For A Quiet CPU Before Each Fit",
            "On: before each UltraNest fit, EXOTIC checks total CPU use on the computer and waits until it is at or below the threshold (default 50%), checking again every 5 seconds. There is no time limit.\n\n" +
            "This stops EXOTIC competing with other heavy work. But if something else keeps the computer busy — capture software while imaging, another reduction, or Multiprocessing below — a run can sit waiting and look stuck. EXOTIC's log reports that it is waiting.\n\n" +
            "Off: fits start immediately. Or raise the threshold; 100 means never wait.\n\n" +
            "Photometry and the quick least-squares fits are not affected.\n\n" +
            "Default: On, 50%. " + NeedsUpdatedPrerelease);

    private void OnHelpCandidateEstimator_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("NextAstro Candidate Auto-Fill",
            "For planet candidates (such as TOIs) that are missing some parameters, EXOTIC can fill the missing values from NextAstro, using catalogue and Gaia values and labelled starting approximations. Values you supplied are never overwritten.\n\n" +
            "Ask: EXOTIC asks during the run. With Auto prompts on (Results tab), TransitLab answers Yes for you; otherwise the question is shown to you.\n\n" +
            "On: always fill missing parameters, without asking.\n\n" +
            "Off: never fill them.\n\n" +
            "Only applies to candidates with missing parameters; known planets are unaffected.\n\n" +
            "With Ask or On, Save & Run lets you leave Rp/Rs, a/Rs, inclination, Teff, metallicity and log g blank, for NextAstro to fill. The target RA/Dec, host star name, orbital period and mid-transit time must still be entered: NextAstro can't supply them. For a \"TIC nnnn\" name that isn't in the NASA Exoplanet Archive, Fetch from NEA fills the RA/Dec, proper motion and host star name from ExoFOP. With Off, every field is required.\n\n" +
            "Default: Ask. " + NeedsUpdatedPrerelease);

    private void OnHelpDebayerWith_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Debayer Color-Camera Frames With",
            "Only matters for color (one-shot-color) cameras, whose raw frames carry a Bayer color pattern.\n\n" +
            "Either way, TransitLab still makes its own debayered copies (the Debayered folders), because it needs them to check frames, plate solve, pick comparison stars and show images.\n\n" +
            "TransitLab: EXOTIC is given those debayered copies of the lights, darks, flats and biases. This is how every earlier version worked.\n\n" +
            "EXOTIC: EXOTIC is given the original raw frames instead. It applies the darks, flats and biases to the raw frames first, then debayers them itself, keeping the green channel at full resolution. Your target and comparison-star positions stay the same. For each run, TransitLab puts a temporary copy of the raw lights, with the plate solution added, in a folder called " + Services.ExoticDebayerService.StagingFolderName + " beside them, and deletes it when the run ends. Your original files are never changed.\n\n" +
            "If a run can't use EXOTIC debayering (for example, a calibration folder isn't from the same color camera), TransitLab uses its own debayered frames for that run and says so in the session log.\n\n" +
            "Works with both Stable (4.3.1) and Pre-release EXOTIC.\n\n" +
            "Default: TransitLab.");

    private void OnHelpPartialEnsemble_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Continue With Available Ensemble Members",
            "Sometimes a comparison star can't be measured — for example, it's saturated, or it falls off the edge of some frames.\n\n" +
            "On: EXOTIC carries on with the comparison stars it can measure. In each frame it uses whichever stars were measured there. Every star it leaves out, and why, is shown in a notice on the Results tab and recorded in EXOTIC's report.\n\n" +
            "Off: EXOTIC requires every supplied comparison star. With \"Use exactly the comps provided\" on, one unmeasurable star stops the whole run with \"The complete supplied comparison ensemble could not be measured.\"\n\n" +
            "It matters most with \"Use exactly the comps provided\" on, but EXOTIC also uses it for ordinary ensembles and the stellar-variability ensemble.\n\n" +
            "Default: On. Requires an EXOTIC pre-release installed or updated on or after 2026-11-04 — older pre-release builds ignore it.");

    private void OnHelpFrameAlignmentCount_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Frame Alignment — Process Count",
            "Frame alignment lines up each science frame against a reference before photometry can run — plus a fallback image-transformation step for frames that don't align cleanly on the first pass.\n\n" +
            "Enter a number to have EXOTIC do this work across that many CPU processes at once instead of one at a time. Leave blank to keep TransitLab's normal single-process behavior — the safest default.\n\n" +
            "Requires the EXOTIC 4.3.2 pre-release dev build — ignored otherwise.");

    private void OnHelpLightcurveFitsCount_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Light-Curve Fits — Process Count",
            "When evaluating which comparison-star candidate produces the best light-curve fit, EXOTIC can test multiple candidates in parallel instead of one at a time.\n\n" +
            "Enter a number of CPU processes to use for this step. Leave blank to keep TransitLab's normal single-process behavior — the safest default.\n\n" +
            "Requires the EXOTIC 4.3.2 pre-release dev build — ignored otherwise.");

    private void OnHelpMultiprocessing_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Multiprocessing",
            "Lets EXOTIC use multiple CPU processes for two of its more time-consuming steps, instead of doing all the work on a single process:\n\n" +
            "• Frame alignment — process count: parallelizes aligning frames to each other (and the fallback image-transformation step).\n\n" +
            "• Light-curve fits — process count: parallelizes evaluating candidate comparison-star light-curve fits.\n\n" +
            "Leave either field blank to keep TransitLab's normal single-process behavior — that's the safest default. Enter a number to use that many processes for that step. Windows multiprocessing has a history of edge cases, so it's worth trying a value on a real dataset outside of a time-critical run first.\n\n" +
            "Requires the EXOTIC 4.3.2 pre-release dev build — ignored otherwise.");

    private void ShowHelpPopup(string title, string message)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;

        var tb = new TextBlock
        {
            Text         = message,
            TextWrapping = TextWrapping.Wrap,
            Margin       = new Thickness(16, 14, 16, 10),
            MaxWidth     = 440,
            FontSize     = 15,
        };
        var scroll = new ScrollViewer
        {
            Content                       = tb,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
        };
        var btn = new Button
        {
            Content             = "OK",
            HorizontalAlignment = HorizontalAlignment.Center,
            MinWidth            = 70,
            Margin              = new Thickness(0, 2, 0, 14),
        };
        var layout = new DockPanel();
        DockPanel.SetDock(btn, Dock.Bottom);
        layout.Children.Add(btn);
        layout.Children.Add(scroll);
        var dialog = new Window
        {
            Title                 = title,
            Content               = layout,
            Width                 = 480,
            MaxHeight             = 700,
            SizeToContent         = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize             = true,
            ShowInTaskbar         = false,
        };
        btn.Click += (_, _) => dialog.Close();
        _ = dialog.ShowDialog(owner);
    }
}
