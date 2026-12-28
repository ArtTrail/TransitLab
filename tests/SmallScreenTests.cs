using System.Reflection;
using System.Text.RegularExpressions;
using TransitLab.Views;
using TransitLab.Views.Tabs;

// Issue #81: the heights of the setup windows on small screens, and what the views need so that nothing is cut off.
static class SmallScreenTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("small screens: " + message);
    }

    static double Call(Type view, string method, params object[] args) =>
        (double)view.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args)!;

    public static void Run()
    {
        // The smaller of the usual height and the room above the taskbar, less 40 for the title bar.
        // 700 and 520: Python & EXOTIC Setup, as it opens and at its smallest; 560: Plate Solve Setup.
        foreach (var (screen, area, scaling, setup, smallest, solve) in new (string, double, double, double, double, double)[]
        {
            ("a large screen",                 1040, 1,    700, 520, 560),
            ("1366×768",                        728, 1,    688, 520, 560),
            ("1366×768 at 125%",                728, 1.25, 542.4, 520, 542.4),
            ("1366×768 at 150%",                728, 1.5,  728 / 1.5 - 40, 728 / 1.5 - 40, 728 / 1.5 - 40),
            ("1366×768 at 80%",                 728, 0.8,  700, 520, 560),
            ("a screen that gives no scaling",  728, 0,    688, 520, 560),
            ("a scaling below 0",               728, -1,   688, 520, 560),
            ("a scaling that isn't a number",   728, double.NaN, 688, 520, 560),
            ("340 pixels",                      340, 1,    300, 300, 300),
            ("almost no height",                 20, 1,    300, 300, 300),
            ("no height",                         0, 1,    300, 300, 300),
        })
            foreach (var (usual, expected) in new[] { (700.0, setup), (520.0, smallest), (560.0, solve) })
            {
                double height = Call(typeof(MainWindow), "HeightOn", area, scaling, usual);
                Check(Math.Abs(height - expected) < 1e-9, $"a window of {usual} on {screen} is {expected} high ({height})");
            }

        // The cards get what the rest of the window leaves, and never less than 120.
        Check(Call(typeof(SetupView), "CardsHeight", 506.0, 241.0) == 265, "the cards get the room that is left");
        Check(Call(typeof(SetupView), "CardsHeight", 361.0, 241.0) == 120, "just 120 is left for the cards");
        Check(Call(typeof(SetupView), "CardsHeight", 360.0, 241.0) == 120, "the cards keep 120 in a low window");
        Check(Call(typeof(SetupView), "CardsHeight", 0.0, 241.0) == 120, "the cards keep 120 before the window has a size");

        var tabs = Path.Combine(UserGuideTests.RepoRoot(), "Views", "Tabs");

        // Python & EXOTIC Setup: the cards are in a scrolling area, with its bar beside them and only when it is needed.
        var xaml = File.ReadAllText(Path.Combine(tabs, "SetupView.axaml"));
        Check(Regex.IsMatch(xaml, "<DockPanel x:Name=\"RootPanel\""), "FitCards measures the whole panel");
        var cards = Regex.Match(xaml, "<ScrollViewer x:Name=\"CardsScroll\"([^>]*)>\\s*<Grid ColumnDefinitions=\"\\*,10,\\*\">(.*)</Grid>\\s*</ScrollViewer>", RegexOptions.Singleline);
        Check(cards.Success && cards.Groups[2].Value.Contains("InstallBranchCommand") && !cards.Groups[2].Value.Contains("LogBox"), "both cards scroll, and the log doesn't scroll with them");
        foreach (var needed in new[] { "DockPanel.Dock=\"Top\"", "Margin=\"0,0,0,8\"", "AllowAutoHide=\"False\"", "HorizontalScrollBarVisibility=\"Disabled\"", "VerticalScrollBarVisibility=\"Auto\"" })
            Check(cards.Groups[1].Value.Contains(" " + needed), $"the cards' scrolling area has {needed}");

        // Archive: a Padding on a ScrollViewer isn't taken off when its content is measured, which cut off the Remove buttons.
        xaml = File.ReadAllText(Path.Combine(tabs, "ArchiveView.axaml"));
        var areas = Regex.Matches(xaml, "<ScrollViewer[^>]*>");
        Check(areas.Count == 3 && areas.All(a => !a.Value.Contains("Padding")), $"Archive: no ScrollViewer has a Padding ({areas.Count})");
        Check(Regex.IsMatch(xaml, "<ScrollViewer x:Name=\"SettingsScroll\"[^>]*AllowAutoHide=\"False\">\\s*<StackPanel Margin=\"0,0,16,8\""), "Archive: room beside and below the settings");
        Check(Regex.IsMatch(xaml, "<ScrollViewer MaxHeight=\"330\"[^>]*AllowAutoHide=\"False\">\\s*<ItemsControl Margin=\"0,0,14,0\" ItemsSource=\"{Binding Rows}\""), "Archive: room beside the rows");

        // Visualizer: the status text has the only column that gives way, so the Parameters button stays on the window.
        xaml = File.ReadAllText(Path.Combine(tabs, "TransitView.axaml"));
        var status = Regex.Match(xaml, "<TextBlock Grid.Column=\"(\\d+)\"\\s+Text=\"{Binding Transit.StatusText}\"[^>]*>");
        var columns = Regex.Match(xaml, "<Grid ColumnDefinitions=\"([^\"]*)\">").Groups[1].Value.Split(',');
        Check(status.Success && columns.Length == 13 && columns.Select((c, i) => c == (i == int.Parse(status.Groups[1].Value) ? "*" : "Auto")).All(ok => ok), $"Visualizer: only the status text gives way ({string.Join(",", columns)})");
        Check(status.Value.Contains("TextTrimming=\"CharacterEllipsis\"") && status.Value.Contains("ToolTip.Tip=\"{Binding Transit.StatusText}\""), "Visualizer: a status text that is cut short shows in full in its tooltip");
        Console.WriteLine("Small screen checks passed.");
    }
}
