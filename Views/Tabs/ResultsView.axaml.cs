using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TransitLab.ViewModels;
using System.Collections.Specialized;

namespace TransitLab.Views.Tabs;

public partial class ResultsView : UserControl
{
    public ResultsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        AavsoEmailBox.AttachedToVisualTree += (_, _) => SizeAavsoEmailBox();
    }

    /// <summary>
    /// Issue #98: the AAVSO email box must show 25 characters in full. The width is measured
    /// from the box's own font (so it follows the theme and font size) using the widest
    /// characters an email address can contain, plus the box's padding and border.
    /// </summary>
    private void SizeAavsoEmailBox()
    {
        var box = AavsoEmailBox;
        var typeface = new Typeface(box.FontFamily, box.FontStyle, box.FontWeight);
        double widest = 0;
        foreach (var ch in "@MWmw")
        {
            var ft = new FormattedText(new string(ch, 25), System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, box.FontSize, null);
            widest = System.Math.Max(widest, ft.WidthIncludingTrailingWhitespace);
        }
        box.MinWidth = System.Math.Ceiling(widest + box.Padding.Left + box.Padding.Right +
                                           box.BorderThickness.Left + box.BorderThickness.Right + 6);
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (DataContext is ResultsViewModel vm)
        {
            vm.LogLines.CollectionChanged += OnLogLinesChanged;
            vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ResultsViewModel.IsPromptActive) &&
            DataContext is ResultsViewModel vm && vm.IsPromptActive)
        {
            PromptTextBox?.Focus();
        }
    }

    private void OnPromptKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.Enter && DataContext is ResultsViewModel vm)
        {
            vm.SendPromptCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnLogLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add) return;
        if (DataContext is ResultsViewModel vm && vm.IsLogFrozen) return;
        var last = LogListBox.ItemCount - 1;
        if (last >= 0)
            LogListBox.ScrollIntoView(last);
    }

    // ── [?] Help buttons ──────────────────────────────────────────────────

    private void OnHelpExoticLog_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("EXOTIC Log",
            "Auto prompts — when on, TransitLab answers the EXOTIC questions it knows without interrupting the run: 'Enter 1 or 2' (use TransitLab's parameters), a target pixel-coordinate mismatch (keep TransitLab's proper-motion-corrected position) and NextAstro candidate auto-fill (yes). When off, those questions appear in the input box below the log for you to answer. Any other question always appears there. Your secondary observer code, an 'alternate image extension' question and the darks/flats/bias folders are always answered from TransitLab's settings, whether this is on or off.\n\n" +
            "Auto prompts doesn't conflict with Tools → Settings → Advanced → \"Don't stop for questions\": that switch stops EXOTIC from asking about an invalid RA/Dec or an unrecognized filter at all, which Auto prompts doesn't answer.\n\n" +
            "Pause Log — temporarily stops the log from auto-scrolling so you can read earlier output. The run continues unaffected in the background; click again to resume auto-scrolling.\n\n" +
            "To save a copy of the log: open Tools → Diagnostics and click 'Save Log'. The diagnostics log captures the full EXOTIC output for the current session and can be exported as a .txt file.");

    private void OnHelpSubmitResults_Click(object? sender, RoutedEventArgs e) =>
        ShowHelpPopup("Submit Results",
            "AAVSO Login — enter the email address and password you use to log in to aavso.org (not your AAVSO username) and click Login before uploading. 'Save password' stores your credentials locally so you don't need to re-enter them each session.\n\n" +
            "AAVSO Exoplanet (exosite) — uploads your EXOTIC report file and light curve image directly to the AAVSO Exoplanet Watch database.\n\n" +
            "  • Site — select the observatory site registered in your AAVSO account that matches where the observation was made.\n\n" +
            "  • Equipment Package — select the camera/telescope combination registered in your AAVSO account for this observation.\n\n" +
            "  • I accept the GDPR terms — must be checked before uploading.\n\n" +
            "  • Upload to AAVSO Exoplanet — submits the report and image. The button is enabled after a successful EXOTIC run.\n\n" +
            "AAVSO Variability (WebObs) —\n\n" +
            "  • Open WebObs in Browser — opens the AAVSO WebObs submission portal in your default browser. WebObs submissions require manual review and approval by AAVSO staff before they appear in the database.\n\n" +
            "  • Open Transit Post Generator — opens Exoplanet Slacker's Transit Post Generator for creating a formatted social media post about your transit observation. Courtesy of Douglas James.");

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
