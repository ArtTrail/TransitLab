using System.ComponentModel;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TransitLab;
using TransitLab.Services;
using TransitLab.ViewModels;
using TransitLab.Views.Controls;
using TransitLab.Views.Tabs;

// Issue #138: the Field Scan light curve's Pop Out window, driven through the real view in a
// headless Avalonia app (clicks, arrow keys, the table's sort order, closing). Runs last: it
// starts Avalonia's headless platform for the rest of the process.
static class FieldScanPopOutTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Field Scan pop-out: " + message);
    }

    static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static void Pump() => Dispatcher.UIThread.RunJobs();

    static Window? PopOut(FieldScanView v) =>
        (Window?)typeof(FieldScanView).GetProperty("PopOutWindow", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(v);

    static (double, double) Size(double w, double h, double s) =>
        ((double, double))typeof(FieldScanView).GetMethod("PopOutSize", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { w, h, s })!;

    public static void Run()
    {
        // The window's size on different screens: 1200 × 760 where there's room, 90% of a smaller
        // screen in the window's own units, never below the minimum 420 × 300.
        foreach (var (w, h, s, ew, eh, what) in new (double, double, double, double, double, string)[]
        {
            (2560, 1400, 1,   1200, 760,   "a large screen"),
            (1366, 728,  1,   1200, 655.2, "1366×768"),
            (1366, 728,  1.5, 819.6, 436.8, "1366×768 at 150%"),
            (3072, 1728, 2,   1200, 760,   "a 3072×1728 screen at 200%"),
            (0,    0,    0,   1200, 760,   "no screen information"),
            (1366, 728,  double.NaN, 1200, 655.2, "a scaling that isn't a number"),
            (300,  200,  1,   420,  300,   "a tiny screen"),
        })
        {
            var (gw, gh) = Size(w, h, s);
            Check(Math.Abs(gw - ew) < 1e-9 && Math.Abs(gh - eh) < 1e-9, $"on {what} it opens {ew} × {eh} ({gw} × {gh})");
        }

        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true }).SetupWithoutStarting();

        var vm = new FieldScanViewModel();
        var stars = new[] { (1, 14.2), (2, 11.0), (3, 13.1), (4, 12.0) }
            .Select(t => new FieldScanRow(new FieldScanService.Candidate { Rank = t.Item1, GaiaId = $"10{t.Item1}", G = t.Item2, StartJd = 2461405.70, EndJd = 2461405.78, DurationH = 1.9 }))
            .ToList();
        foreach (var r in stars) vm.Rows.Add(r);
        vm.HasResult = true;
        vm.Selected = stars[0];

        var view = new FieldScanView { DataContext = vm };
        var main = new Window { Content = view, Width = 1100, Height = 750 };
        main.Show();
        Pump();

        var detail = view.FindControl<FieldScanDetailView>("Detail")!;
        var popOutButton = detail.FindControl<Button>("PopOutButton")!;
        Check(popOutButton.IsVisible && !detail.FindControl<Button>("NextButton")!.IsVisible, "the tab shows Pop Out, not Previous / Next");
        Check(PopOut(view) is null, "no pop-out before the button is clicked");

        Click(popOutButton);
        Pump();
        var win = PopOut(view);
        Check(win is { IsVisible: true } && win.Title == "Field Scan — Light Curve", "Pop Out opens the light-curve window");
        Check(win!.Owner == main && win.CanResize, "it belongs to the main window and can be resized");
        var popped = (FieldScanDetailView)((Border)win.Content!).Child!;
        Check(!popped.FindControl<Button>("PopOutButton")!.IsVisible
              && popped.FindControl<Button>("PreviousButton")!.IsVisible && popped.FindControl<Button>("NextButton")!.IsVisible,
              "the pop-out shows Previous / Next instead of Pop Out");
        Check(popped.FindControl<FieldScanPlotControl>("Plot")!.ViewModel == vm && popped.FindControl<ZtfPlotControl>("ZtfPlot")!.ViewModel == vm,
              "both of its plots draw from the Field Scan results");
        var title = popped.GetLogicalDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("h2"));
        Check(title.Text == vm.SelectedTitle && title.Text!.StartsWith("#1 "), $"it shows the selected star ({title.Text})");

        Click(popOutButton);
        Pump();
        Check(PopOut(view) == win && main.OwnedWindows.Count == 1, "a second click brings the same window forward, not a second one");

        // Previous / Next follow the table's sort order: sort by G, brightest first = #2, #4, #3, #1.
        var grid = view.FindControl<DataGrid>("CandidateGrid")!;
        grid.Columns.First(c => (c.Header as string) == "G").Sort(ListSortDirection.Ascending);
        Pump();
        var next = popped.FindControl<Button>("NextButton")!;
        var prev = popped.FindControl<Button>("PreviousButton")!;
        vm.Selected = stars[1];   // #2, the first row now
        Pump();
        Click(next); Pump();
        Check(vm.Selected == stars[3] && title.Text!.StartsWith("#4 "), $"Next selects the next row in the sorted table (#{vm.Selected?.Rank}) and the title follows");
        Click(next); Pump();
        Click(next); Pump();
        Check(vm.Selected == stars[0], $"Next reaches the last row (#{vm.Selected?.Rank})");
        Click(next); Pump();
        Check(vm.Selected == stars[0], "Next stays on the last row");
        Click(prev); Pump();
        Check(vm.Selected == stars[2], $"Previous goes back one row (#{vm.Selected?.Rank})");
        Check(grid.SelectedItem == stars[2], "the table's selection moves with it");
        grid.SelectedItem = stars[0]; Pump();
        Check(vm.Selected == stars[0] && title.Text!.StartsWith("#1 "), "clicking a row in the table selects that star, and the pop-out follows");
        vm.Selected = stars[2]; Pump();

        // The arrow keys, pressed in the pop-out window.
        win.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None); Pump();
        Check(vm.Selected == stars[3], $"Left arrow = Previous (#{vm.Selected?.Rank})");
        win.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None); Pump();
        Check(vm.Selected == stars[2], $"Right arrow = Next (#{vm.Selected?.Rank})");
        win.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Shift); Pump();
        Check(vm.Selected == stars[2], "Shift+Right does nothing");

        // No selection: Next starts at the first row.
        vm.Selected = null; Pump();
        Check(title.Text == "", "with no star selected the title is empty");
        Click(next); Pump();
        Check(vm.Selected == stars[1], $"with nothing selected, Next picks the first row (#{vm.Selected?.Rank})");

        // The main window shows another tab (the Field Scan view leaves the window): stepping still works.
        main.Content = new TextBlock { Text = "another tab" }; Pump();
        Check(!view.IsAttachedToVisualTree(), "the Field Scan view is off screen");
        Click(next); Pump();
        Check(vm.Selected == stars[3], $"Next works while another tab is shown (#{vm.Selected?.Rank})");
        win.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None); Pump();
        Check(vm.Selected == stars[1], $"Left arrow works while another tab is shown (#{vm.Selected?.Rank})");
        var popTabs = popped.GetLogicalDescendants().OfType<TabControl>().First();
        popTabs.SelectedIndex = 1; Pump();
        Check(vm.DetailTab == 1 && popTabs.SelectedIndex == 1, $"ZTF archive can be chosen in the pop-out while another tab is shown ({vm.DetailTab}, {popTabs.SelectedIndex})");
        popTabs.SelectedIndex = 0; Pump();
        Check(vm.DetailTab == 0 && popTabs.SelectedIndex == 0, "and This night again");
        main.Content = view; Pump();
        Check(grid.SelectedItem == stars[1], "back on the Field Scan tab, the table shows the star chosen in the pop-out");

        // A scan finishes while another tab is shown: the rows are replaced and a new star selected.
        main.Content = new TextBlock { Text = "another tab" }; Pump();
        var fresh = new[] { (7, 12.5), (8, 10.5) }
            .Select(t => new FieldScanRow(new FieldScanService.Candidate { Rank = t.Item1, GaiaId = $"20{t.Item1}", G = t.Item2, StartJd = 2461405.70, EndJd = 2461405.78, DurationH = 1.9 }))
            .ToList();
        vm.Rows.Clear();
        foreach (var r in fresh) vm.Rows.Add(r);
        vm.Selected = fresh[0]; Pump();
        Check(vm.Selected == fresh[0] && title.Text!.StartsWith("#7 "), $"the new scan's star is shown in the pop-out (#{vm.Selected?.Rank})");
        main.Content = view; Pump();
        Check(vm.Selected == fresh[0] && grid.SelectedItem == fresh[0], $"back on the Field Scan tab, the new star stays selected (vm #{vm.Selected?.Rank}, table #{(grid.SelectedItem as FieldScanRow)?.Rank})");
        vm.Rows.Clear();
        foreach (var r in stars) vm.Rows.Add(r);
        vm.Selected = stars[1]; Pump();

        // A minimized pop-out comes back when Pop Out is clicked again.
        win.WindowState = WindowState.Minimized; Pump();
        Click(popOutButton); Pump();
        Check(PopOut(view) == win && win.WindowState == WindowState.Normal, "Pop Out restores a minimized pop-out");

        // The tab choice is shared.
        var tabs = popped.GetLogicalDescendants().OfType<TabControl>().First();
        var mainTabs = detail.GetLogicalDescendants().OfType<TabControl>().First();
        tabs.SelectedIndex = 1; Pump();
        Check(vm.DetailTab == 1 && mainTabs.SelectedIndex == 1, "choosing ZTF archive in the pop-out switches the tab too");
        tabs.SelectedIndex = 0; Pump();

        // A new scan with no rows: Previous / Next are off.
        vm.HasResult = false; Pump();
        Check(!next.IsEnabled && !prev.IsEnabled, "Previous / Next are off without results");
        vm.HasResult = true; Pump();

        // Closing the window disconnects it.
        var poppedPlot = popped.FindControl<FieldScanPlotControl>("Plot")!;
        win.Close(); Pump();
        Check(PopOut(view) is null && poppedPlot.ViewModel is null, "closing the pop-out disconnects its plots");
        Check(detail.FindControl<FieldScanPlotControl>("Plot")!.ViewModel == vm, "the tab's plot keeps working");
        Click(popOutButton); Pump();
        var win2 = PopOut(view);
        Check(win2 is { IsVisible: true } && win2 != win, "Pop Out opens again after it was closed");

        // Closing TransitLab's window closes the pop-out.
        main.Close(); Pump();
        Check(!win2!.IsVisible && PopOut(view) is null, "closing the main window closes the pop-out");

        Console.WriteLine("Field Scan pop-out checks passed.");
    }
}
