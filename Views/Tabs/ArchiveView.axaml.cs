using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using TransitLab.Services;
using TransitLab.ViewModels;

namespace TransitLab.Views.Tabs;

/// <summary>Issue #100 — Archive tab (layout and behaviour shared with VariLab's #149).</summary>
public partial class ArchiveView : UserControl
{
    private const string HelpText =
        "Archives your frames, one row per target.\n\n" +
        "FOR EACH TICKED ROW, Run:\n" +
        "1. Zips every FITS frame in the target's folder (.fits, .fit, .fts, .fz) into one file, Name_frames.zip, keeping its subfolders " +
        "(Debayered, calibration folders, ...). .fz frames are already compressed, so they are stored as they are (fast); uncompressed FITS frames are compressed.\n" +
        "2. Checks the zip: every frame's size and checksum (SHA-256) against the original.\n" +
        "3. Copies everything else (EXOTIC output, TransitLab results, AAVSO reports, plots, CSV files) beside the zip as plain files, each checked " +
        "the same way, so old results can be found and opened without unzipping.\n" +
        "4. Writes archive_manifest.txt listing every file with its size and checksum.\n" +
        "5. Only then renames the target's folder with ARCHIVED_ in front (Tonight becomes ARCHIVED_Tonight), so you can see it is done. " +
        "TransitLab never deletes the originals: delete an ARCHIVED_ folder yourself when you no longer need it. A row whose folder starts with ARCHIVED_ " +
        "is skipped; rename the folder back to archive it again. If the folder can't be renamed (a file in it is open, or EXOTIC or a plate solve is working with it), " +
        "the archive is still complete and the row says why.\n" +
        "All of it is made in a working folder, Name.partial, which gets its final name when everything is checked. " +
        "A row that fails or is cancelled never touches the originals, and removes what it wrote. Only a complete archive that couldn't get its name, " +
        "because another program kept a file in it open, stays: the row says where it is.\n\n" +
        "THE ARCHIVE: Archive folder \\ Name \\ (the zip, the results, the manifest).\n\n" +
        "TARGET AND DATE are filled in from the light frames when you choose the folder, and again when you press Run: Target from their OBJECT header " +
        "(the most common one; otherwise the parent folder's name), Date from their DATE-OBS as the evening date where the telescope is (a folder named " +
        "12_20_2026 usually holds the night of 12/19). Without the site's longitude in the headers, it is the date in UT minus 12 hours. " +
        "What you type yourself stays; the line under the row says when the frames differ from it.\n\n" +
        "FILENAME STANDARD: a pattern for the archive's name, from {Target}, {Date} (yyyy-MM-dd), {Filters} (e.g. V-SR-SI), {Frames} " +
        "(number of frames), {Folder} (the source folder's name) and {Today}. The preview under each row shows the result.\n\n" +
        "If an archive of that name already exists you choose: Replace, Save as _2, or Skip. The question says how many files are only in that archive " +
        "and no longer in the source folder: Replace deletes those for good. It makes and checks the new archive first (there has to be room for both), " +
        "then deletes the old one, which is called Name.replaced meanwhile. " +
        "A folder without archive_manifest.txt isn't an archive, and can't be replaced.\n\n" +
        "LEFT ALONE: links (such as one to a shared dark library) aren't archived. A folder that EXOTIC or a plate solve " +
        "is working with is left out: press Run again afterwards.\n\n" +
        "TWO ARCHIVES of one folder (this PC and a NAS, for example): give it two rows. The folder is renamed after the last of them.\n\n" +
        "VariLab has the same tab, and its archives have the same layout.";

    private Window? _window;   // remembered for the questions: while another tab is open, this one isn't in any window

    public ArchiveView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => _window = TopLevel.GetTopLevel(this) as Window ?? _window;
        RootGrid.SizeChanged += (_, _) => FitSettings();
        ActionBar.SizeChanged += (_, _) => FitSettings();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not ArchiveViewModel vm) return;
            vm.PickFolderFunc = PickFolderAsync;
            vm.AskFunc = async (t, m, yes, no) => await ChooseAsync(t, m, [yes, no], null) == 0;
            vm.ChooseFunc = (t, m, b) => ChooseAsync(t, m, b, null);
            vm.PropertyChanged += OnVmPropertyChanged;
        };
    }

    private void FitSettings()
    {
        double avail = RootGrid.Bounds.Height - ActionBar.Bounds.Height - ActionBar.Margin.Top - 150 - 8;
        SettingsScroll.MaxHeight = System.Math.Max(140, avail);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ArchiveViewModel.Log) && sender is ArchiveViewModel vm)
        {
            LogTextBox.CaretIndex = vm.Log.Length;
            if (_popLog is not null) _popLog.CaretIndex = vm.Log.Length;
        }
    }

    private async Task<string?> PickFolderAsync(string title, string? start)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;
        IStorageFolder? sf = string.IsNullOrWhiteSpace(start) || !System.IO.Directory.Exists(start) ? null
            : await top.StorageProvider.TryGetFolderFromPathAsync(start);
        var r = await top.StorageProvider.OpenFolderPickerLoggedAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false, SuggestedStartLocation = sf });
        return r.Count > 0 ? r[0].TryGetLocalPath() : null;
    }

    /// <summary>A message with one button per choice (the first is the primary one), and an optional extra control
    /// (the "Don't ask again" box). Returns the index of the button clicked, or -1 when the window is closed.</summary>
    private async Task<int> ChooseAsync(string title, string message, string[] buttons, Control? extra)
    {
        if (_window is not { } owner) return -1;
        int result = -1;
        var text = new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        var scroll = new ScrollViewer { Content = text, MaxHeight = 420, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var row = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window
        {
            Title = title, Width = 560, MinWidth = 380, SizeToContent = SizeToContent.Height, CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        for (int i = 0; i < buttons.Length; i++)
        {
            int k = i;
            // a single _ marks a shortcut key
            var b = new Button { Content = buttons[i].Replace("_", "__"), MinWidth = 90, Margin = new Thickness(10, 0, 0, 0) };
            b.Classes.Add(i == 0 ? "primary" : "toolbar");
            b.Click += (_, _) => { result = k; dialog.Close(); };
            row.Children.Add(b);
        }
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 18), Spacing = 14 };
        panel.Children.Add(scroll);
        if (extra is not null) panel.Children.Add(extra);
        panel.Children.Add(row);
        dialog.Content = panel;
        await dialog.ShowDialog(owner);
        return result;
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
            Title = "Archive", Content = layout, Width = 600, MaxHeight = 700, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = true, ShowInTaskbar = false,
        };
        btn.Click += (_, _) => dialog.Close();
        _ = dialog.ShowDialog(owner);
    }

    // ── Pop Out: the progress log in its own resizable window, kept live
    private Window? _popWindow;
    private TextBox? _popLog;

    private void OnPopOutLogClick(object? sender, RoutedEventArgs e)
    {
        if (_popWindow is not null) { _popWindow.Activate(); return; }
        if (DataContext is not ArchiveViewModel vm) return;
        var box = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,DejaVu Sans Mono,monospace"), FontSize = 14,
            BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            Watermark = "Progress appears here while archiving.",
            [!TextBox.TextProperty] = new Avalonia.Data.Binding(nameof(ArchiveViewModel.Log)) { Source = vm, Mode = Avalonia.Data.BindingMode.OneWay },
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var w = new Window
        {
            Title = "Archive — progress log", Width = 1100, Height = 760, MinWidth = 500, MinHeight = 300, CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(10), Child = box },
        };
        w.Opened += (_, _) => box.CaretIndex = vm.Log.Length;
        w.Closed += (_, _) => { _popWindow = null; _popLog = null; };
        _popWindow = w; _popLog = box;
        if (TopLevel.GetTopLevel(this) is Window owner) w.Show(owner); else w.Show();
    }
}
