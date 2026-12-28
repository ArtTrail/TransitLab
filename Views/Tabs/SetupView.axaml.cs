using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using System;
using System.Linq;
using System.Threading.Tasks;
using TransitLab.ViewModels;

namespace TransitLab.Views.Tabs;

public partial class SetupView : UserControl
{
    public SetupView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => SubscribeViewModel();
        // LayoutUpdated, not SizeChanged as on the Archive tab: the progress bar comes and goes without
        // the panel's size changing.
        RootPanel.LayoutUpdated += (_, _) => FitCards();
    }

    /// <summary>Issue #81: the two cards get what the rest of the window leaves them, and scroll when
    /// that isn't enough.</summary>
    private void FitCards()
    {
        double others = RootPanel.Children.Where(c => c != CardsScroll)
                                          .Sum(c => c == LogBox ? LogBox.MinHeight : c.DesiredSize.Height);
        CardsScroll.MaxHeight = CardsHeight(RootPanel.Bounds.Height, others + CardsScroll.Margin.Bottom);
    }

    private static double CardsHeight(double panel, double others) => Math.Max(120, panel - others);

    private void SubscribeViewModel()
    {
        if (DataContext is not ExoticSetupViewModel vm) return;

        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ExoticSetupViewModel.LogText))
                ScrollLogToEnd();
        };

        vm.ShowWarningAsync = ShowWarningDialogAsync;
    }

    private void ScrollLogToEnd()
    {
        if (this.FindControl<TextBox>("LogBox") is { } tb)
            tb.CaretIndex = int.MaxValue;
    }

    private void OnHelpEnvironments_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        ShowHelpPopup("EXOTIC Environments",
            "Each card (Stable and Pre-release) is a fully separate, isolated Python environment — installing, uninstalling, or deleting one never affects the other. Each also has its own independently-detected/installed base Python interpreter, shown by the Python row and buttons inside that card: Stable uses Python 3.10–3.12, Pre-release uses Python 3.12–3.14 (some pre-release branches require a newer Python than Stable's releases do, and EXOTIC can't be installed on 3.15 yet). Both are detected automatically when this window opens.\n\n" +
            "Install Environment — creates the isolated environment if it doesn't exist yet, then installs EXOTIC into it. Safe to click even when EXOTIC is already installed — it fully reinstalls it in place, which is how you repair a corrupted install. For Pre-release, this always (re)installs from whichever branch URL is currently selected above, so it's also how you pull in new commits from that branch without uninstalling first.\n\n" +
            "Uninstall EXOTIC — removes only the EXOTIC package from the environment. The environment itself (its Python interpreter and any other installed packages) is left in place, so a later Install Environment is quick.\n\n" +
            "Delete Environment — deletes the entire environment outright, including EXOTIC and Python itself. Use this only if the environment seems broken — a later Install Environment has to rebuild it from scratch, which is slower than recovering from Uninstall EXOTIC.\n\n" +
            "● (radio button) — picks which environment runs when you click Save & Run. Switch this at any time without reinstalling anything.");

    private void ShowHelpPopup(string title, string message)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;

        var tb = new TextBlock
        {
            Text         = message,
            TextWrapping = TextWrapping.Wrap,
            Margin       = new Avalonia.Thickness(16, 14, 16, 10),
            MaxWidth     = 440,
            FontSize     = 13,
        };
        var btn = new Button
        {
            Content             = "OK",
            HorizontalAlignment = HorizontalAlignment.Center,
            MinWidth            = 70,
            Margin              = new Avalonia.Thickness(0, 2, 0, 14),
        };
        var layout = new StackPanel { Children = { tb, btn } };
        var dialog = new Window
        {
            Title                 = title,
            Content               = layout,
            Width                 = 490,
            SizeToContent         = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize             = false,
            ShowInTaskbar         = false,
        };
        btn.Click += (_, _) => dialog.Close();
        _ = dialog.ShowDialog(owner);
    }

    private async Task ShowWarningDialogAsync(string message)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null) return;

        var dlg = new Window
        {
            Title          = "Python Version Warning",
            Width          = 460,
            Height         = 200,
            CanResize      = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content        = new StackPanel
            {
                Margin  = new Avalonia.Thickness(24),
                Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text            = message,
                        TextWrapping    = TextWrapping.Wrap,
                        FontSize        = 12,
                    },
                    new Button
                    {
                        Content             = "OK",
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Width               = 70,
                    }
                }
            }
        };

        var btn = ((StackPanel)dlg.Content).Children[1] as Button;
        if (btn is not null) btn.Click += (_, _) => dlg.Close();

        await dlg.ShowDialog(owner);
    }
}
