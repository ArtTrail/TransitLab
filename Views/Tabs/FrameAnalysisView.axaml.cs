using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TransitLab.Models;
using TransitLab.ViewModels;
using TransitLab.Views.Controls;
using System.Linq;

namespace TransitLab.Views.Tabs;

public partial class FrameAnalysisView : UserControl
{
    // Whichever FrameViewerControl instance is currently live — the embedded one,
    // or a popped-out one while the image viewer is undocked into its own window.
    private FrameViewerControl _activeViewer = null!;

    public FrameAnalysisView()
    {
        InitializeComponent();

        // DataGrid selection → load image + fit to viewer
        FrameGrid.SelectionChanged += OnFrameGridSelectionChanged;

        _activeViewer   = Viewer;
        Viewer.PoppedOut = OnViewerPoppedOut;

        // Playback stops when the tab leaves the window (app closing, tab torn down) (#82).
        DetachedFromVisualTree += (_, _) => StopPlayback();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is FrameAnalysisViewModel vm)
                vm.Frames.CollectionChanged += (_, _) => { if (vm.Frames.Count == 0) StopPlayback(); UpdateFramePosition(); };
        };
    }

    // ── Pop out / redock ──────────────────────────────────────────────────────

    private void OnViewerPoppedOut(FrameViewerControl poppedControl, Window win)
    {
        _activeViewer = poppedControl;
        Viewer.IsVisible = false;
        PoppedOutPlaceholder.IsVisible = true;

        win.Closed += (_, _) => Redock();
    }

    private void OnBringBackClick(object? sender, RoutedEventArgs e)
    {
        // Closing the pop-out window triggers Redock() via the Closed handler above.
        if (_activeViewer != Viewer && TopLevel.GetTopLevel(_activeViewer) is Window win)
            win.Close();
    }

    private void Redock()
    {
        _activeViewer = Viewer;
        Viewer.IsVisible = true;
        PoppedOutPlaceholder.IsVisible = false;
        Viewer.Reactivate();
    }

    // ── DataGrid selection ────────────────────────────────────────────────────

    private async void OnFrameGridSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateFramePosition();
        if (_playStepping) return;   // the play loop loads the frame itself, keeping the zoom
        if (DataContext is not FrameAnalysisViewModel vm) return;
        if (FrameGrid.SelectedItem is not FrameEntry entry) return;
        if (string.IsNullOrEmpty(entry.Path)) return;

        await vm.LoadFrameAsync(entry.Path);
        _activeViewer.FitToViewerNow();
    }

    // ── Playback (#82, ported from VariLab 1.6.0) ─────────────────────────────
    // Steps the frame list's selection at the chosen speed, in the list's displayed order
    // (so a sorted list plays in that order), wrapping at the end. Each frame finishes loading
    // before the next is timed, so a slow disk slows playback instead of piling up loads.
    private bool _playStepping;

    private void OnPlayClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FrameAnalysisViewModel vm) return;
        if (vm.IsPlaying) { vm.IsPlaying = false; return; }
        if (vm.Frames.Count == 0) return;
        vm.IsPlaying = true;
        Services.SessionLogService.Write($"[Viewer] Play at {vm.PlaySpeed:0.#} frames/s (skip excluded: {vm.PlaySkipsExcluded})");
        _ = PlayLoopAsync(vm);
    }

    private void StopPlayback()
    {
        if (DataContext is FrameAnalysisViewModel vm && vm.IsPlaying) vm.IsPlaying = false;
    }

    private System.Collections.Generic.List<FrameEntry> DisplayedFrames()
    {
        var list = new System.Collections.Generic.List<FrameEntry>();
        if (FrameGrid.CollectionView is System.Collections.IEnumerable view)
            foreach (var o in view) if (o is FrameEntry f) list.Add(f);
        if (list.Count == 0 && DataContext is FrameAnalysisViewModel vm) list.AddRange(vm.Frames);
        return list;
    }

    private void UpdateFramePosition()
    {
        if (DataContext is not FrameAnalysisViewModel vm) return;
        var frames = DisplayedFrames();
        int i = FrameGrid.SelectedItem is FrameEntry f ? frames.IndexOf(f) : -1;
        vm.FramePositionText = i < 0 || frames.Count == 0 ? "" : $"Frame {i + 1} of {frames.Count}";
    }

    private async System.Threading.Tasks.Task PlayLoopAsync(FrameAnalysisViewModel vm)
    {
        while (vm.IsPlaying)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var frames = DisplayedFrames();
            if (frames.Count == 0) { vm.IsPlaying = false; break; }
            int cur = FrameGrid.SelectedItem is FrameEntry sel ? frames.IndexOf(sel) : -1;
            int next = -1;
            for (int k = 1; k <= frames.Count; k++)
            {
                int j = ((cur + k) % frames.Count + frames.Count) % frames.Count;
                if (!vm.PlaySkipsExcluded || !frames[j].IsExcluded) { next = j; break; }
            }
            if (next < 0) { vm.IsPlaying = false; vm.FramePositionText = "Nothing to play: every frame is excluded."; break; }

            var entry = frames[next];
            _playStepping = true;
            try
            {
                FrameGrid.SelectedItem = entry;
                FrameGrid.ScrollIntoView(entry, null);
            }
            finally { _playStepping = false; }

            bool firstImage = !vm.HasCurrentImage;
            try { await vm.LoadFrameAsync(entry.Path); } catch { }
            if (firstImage) _activeViewer.FitToViewerNow();

            int wait = (int)(1000.0 / System.Math.Clamp(vm.PlaySpeed, 0.1, 30) - sw.ElapsedMilliseconds);
            await System.Threading.Tasks.Task.Delay(System.Math.Max(15, wait));
        }
    }

    // ── Excl checkbox click — propagate to selection ─────────────────────────
    //
    // CheckBox.PointerPressed is marked as Handled by the Button base class before
    // it bubbles to the DataGrid row, so clicking the checkbox never disturbs the
    // current row selection.  By the time Click fires, IsExcluded has already been
    // updated through the TwoWay binding, so we just read the new value and mirror
    // it onto every other row in the selection.

    private void OnExclCheckBoxClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb) return;
        if (cb.DataContext is not FrameEntry clickedEntry) return;

        // IsExcluded is already set to the new value by the TwoWay binding.
        bool newValue = clickedEntry.IsExcluded;

        // Only propagate when more than one row is selected and the clicked row
        // is actually part of that selection (guards against accidental edits when
        // a previous range selection is still highlighted).
        var selected = FrameGrid.SelectedItems.OfType<FrameEntry>().ToList();
        if (selected.Count > 1 && selected.Contains(clickedEntry))
        {
            foreach (var entry in selected)
            {
                if (!ReferenceEquals(entry, clickedEntry))
                    entry.IsExcluded = newValue;
            }
        }
    }

    // ── [?] Help button ───────────────────────────────────────────────────────

    private void OnHelpImageAnalysis_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Image Analysis",
            "Scan Files — reads all FITS images in the Lights Directory and computes the background sky level for each frame. Frames with a background significantly above the median are flagged as potential outliers.\n\n" +
            "Flag σ — the threshold (in standard deviations above the median background) at which a frame is flagged. Lower values flag more frames; 3.0 is a typical starting point.\n\n" +
            "Exclude Flagged — marks all flagged frames as excluded so EXOTIC will skip them. Review the list first to confirm the flagged frames are genuinely bad.\n\n" +
            "Restore Excluded — un-excludes all frames so you can start the exclusion process fresh.\n\n" +
            "Dark-subtract before background estimate — subtracts the dark frame from each image before computing the background. Use this if your dark library is well-matched to the science frames. It is greyed out until a Darks folder with dark frames is set on the Parameters tab.\n\n" +
            "Frame list — shows each scanned frame with its background value and status. Check the Excl box on any row to manually exclude or restore that frame. To exclude a range at once: click the first row, hold Shift and click the last row to highlight the range, then click any Excl checkbox in the highlighted selection — all selected rows will be toggled together.\n\n" +
            "VSP chart (FOV / Mag / Star / VSP Chart) — loads the AAVSO Variable Star Plotter comparison chart for the host star at the chosen field-of-view and magnitude limit. Useful for visually identifying comparison star magnitudes in the field.\n\n" +
            "Image viewer — click a row in the frame list to display that frame. Use the Black / White sliders or Auto Stretch to adjust the display contrast. The levels follow each frame's sky: your setting is kept as a distance below and above the sky level, measured in units of the sky's noise, so it looks the same on every frame and adapts when the sky brightens (twilight, moon, cloud). Auto Stretch returns to the default (1 below to 8 above, in sky-noise units). Zoom with +/− /Reset or mouse wheel. Click and drag to pan. Click Pop Out to open the viewer in its own resizable window — handy on a small screen.\n\n" +
            "Play / Pause — steps through the frames in list order at the chosen Speed (0.5–5 frames per second; TransitLab remembers it for next time), handy for spotting clouds, trailing, satellites or a drifting field. Each frame finishes loading before the next is timed, so large frames play slower than the setting. Skip excluded frames (on by default) leaves out excluded frames. Pause stops on the current frame.\n\n" +
            "Pick Target Star — enables click-to-pick mode. Click the target star in the image, then click 'Send to Target Star' to populate the Target Star X,Y field on the Parameters tab.\n\n" +
            "Pick Comp Stars — enables multi-click comp picking mode. Click up to the configured maximum comparison stars (default 10, set via Tools → Settings → Comp Stars), then click 'Send to Comp Stars' to append them to the Comparison Stars list on the Parameters tab.");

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
            FontSize     = 13,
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
