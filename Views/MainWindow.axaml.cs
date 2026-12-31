using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Platform.Storage;
using TransitLab.Services;
using TransitLab.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace TransitLab.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.SaveFilePickerFunc              = SaveFileAsync;
                vm.OpenFilePickerFunc              = OpenFileAsync;
                vm.OpenAavsoFilePickerFunc         = OpenAavsoFileAsync;
                vm.BrowseExoticFunc                = BrowseExoticAsync;
                vm.SelectTabFunc                   = idx => MainTabs.SelectedIndex = idx;
                vm.UpdateExoticPrereleaseFunc      = () => UpdateExoticPrereleaseFromNoticeAsync(vm);
                vm.ShowErrorFunc                   = ShowErrorAsync;
                vm.ShowConfirmFunc                 = ShowConfirmAsync;
                vm.BrowseUpdateFolderFunc          = BrowseUpdateFolderAsync;
                vm.ShowInfoFunc                    = ShowInfoAsync;
                vm.ShowDebayerProgressFunc         = ShowDebayerProgressWindow;
                vm.DebayerCompleteFunc             = msg => _debayerProgressVm?.MarkComplete(msg);
                vm.RequestAppExitAction            = () => Close();
                vm.EquipmentTarget.ShowInfoFunc    = ShowErrorAsync;
                vm.EquipmentTarget.ShowStellarVariabilityWarningFunc = async () =>
                {
                    var dontShowAgain = await ShowStellarVariabilityWarningAsync();
                    if (dontShowAgain)
                        vm.SuppressStellarVariabilityWarning = true;
                };
                vm.PlaySoundAction         = PlayCompletionSound;
                vm.PlayStatusSoundAction   = PlayStatusSound;
                // History file pickers
                vm.Results.ShowPasswordWarningFunc = () => ShowInfoAsync(
                    "Password Not Encrypted",
                    "⚠  Your AAVSO password will be stored in plain text.\n\n" +
                    $"It is saved in config.json inside:\n{ConfigService.AppDataDir}\n\n" +
                    "and is not encrypted or otherwise protected.\n\n" +
                    "Uncheck \"Save Password\" at any time to remove it from disk.");
                vm.History.SaveCsvFunc     = () => SaveHistoryFileAsync("csv");
                vm.History.SaveXlsxFunc    = () => SaveHistoryFileAsync("xlsx");
                vm.History.OpenJsonFunc    = () => OpenHistoryFileAsync("json");
                vm.History.OpenCsvXlsxFunc = () => OpenHistoryFileAsync("csvxlsx");
            }
        };

        Opened += async (_, _) =>
        {
            FitToScreen();
            if (DataContext is MainWindowViewModel vm)
            {
                await vm.RunStartupUpdateCheckAsync();
                await ShowWhatsNewAsync(vm);
                await ShowTipOfDayAsync(vm);
            }
        };

        Closing += (_, e) =>
        {
            if (DataContext is not MainWindowViewModel vm) return;
            // Signing out, shutting down and an installer close the app as well, and a question would hold
            // them up. A Mac's Quit comes in the same way.
            bool mustClose = e.CloseReason == WindowCloseReason.OSShutdown || e.CloseReason == WindowCloseReason.ApplicationShutdown && !OperatingSystem.IsMacOS();
            // Update Now downloading or unpacking: it stops and cleans up first, then closes the window (#125).
            if (!mustClose && vm.StopUpdateBeforeClosing()) { e.Cancel = true; return; }
            if ((vm.Archive.IsRunning || vm.IsRunActive && !_closeDuringRun) && !mustClose)
            {
                e.Cancel = true;
                if (!_closeDuringRun) ConfirmCloseDuringRun(vm);   // else the archive is cleaning up, and the window closes after that
                return;
            }
            vm.SaveOnExit();
        };
    }

    private bool _closeDuringRun, _askingToClose;

    private async void ConfirmCloseDuringRun(MainWindowViewModel vm)
    {
        if (_askingToClose) return;
        string title, text;
        if (vm.IsRunActive && vm.Archive.IsRunning)
        {
            title = "EXOTIC and an Archive Are Still Running";
            text = "Closing TransitLab stops both. What EXOTIC has worked out so far is lost, and a folder that isn't archived completely stays as it was.";
        }
        else if (vm.Archive.IsRunning)
        {
            title = "An Archive Is Still Running";
            text = "Closing TransitLab stops the archive. A folder that isn't archived completely stays as it was.";
        }
        else
        {
            title = "EXOTIC Is Still Running";
            text = "Closing TransitLab stops this run, and what it has worked out so far is lost.";
        }
        _askingToClose = true;
        try { _closeDuringRun = await ShowConfirmAsync(title, text + "\n\nChoose Cancel to let it finish."); }
        finally { _askingToClose = false; }
        if (!_closeDuringRun) return;
        await vm.Archive.StopAsync();
        Close();
    }

    private const double FrameHeight = 40;

    /// <summary>Issue #81: on a small screen (e.g. 1366×768) the default size is larger than the
    /// usable area, so shrink the window to the screen's working area (taskbar excluded) and
    /// move it fully on screen. Larger screens keep the default size.</summary>
    private void FitToScreen()
    {
        var screen = Screens?.ScreenFromWindow(this) ?? Screens?.Primary;
        if (screen is null) return;
        var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var wa = screen.WorkingArea;
        // Outer frame (title bar + borders) is outside Width/Height; leave room for it.
        double frameW = 16, frameH = FrameHeight;
        double availW = wa.Width / scale - frameW, availH = wa.Height / scale - frameH;
        bool changed = false;
        if (Width  > availW) { Width  = Math.Max(MinWidth,  availW); changed = true; }
        if (Height > availH) { Height = Math.Max(MinHeight, availH); changed = true; }
        if (changed)
            Position = new Avalonia.PixelPoint(wa.X, wa.Y);
    }

    /// <summary>Issue #81: this height, or what this screen has room for when that is less.</summary>
    private double HeightThatFits(double height)
    {
        var screen = Screens?.ScreenFromWindow(this) ?? Screens?.Primary;
        return screen is null ? height : HeightOn(screen.WorkingArea.Height, screen.Scaling, height);
    }

    // At least 300, the smallest height of Plate Solve Setup.
    private static double HeightOn(double workingArea, double scaling, double height) =>
        Math.Min(height, Math.Max(300, workingArea / (scaling > 0 ? scaling : 1.0) - FrameHeight));

    // ── Recent Sessions flyout ────────────────────────────────────────────────

    private void OnExoticSetupClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        // Auto-detect both environments' Python + EXOTIC status as soon as the window is up,
        // so each card shows current state without the user having to click Check System first.
        OpenExoticSetupWindow(vm);
        _ = vm.ExoticSetup.DetectAllAsync();
    }

    /// <summary>Issue #96: the pre-release update notice's Update button — the Setup window's own
    /// reinstall-from-branch path (Install Environment, which asks before it starts).</summary>
    private async Task UpdateExoticPrereleaseFromNoticeAsync(MainWindowViewModel vm)
    {
        OpenExoticSetupWindow(vm);
        await vm.ExoticSetup.DetectAllAsync();
        vm.ExoticSetup.BranchUrl = ExoticSetupViewModel.WbomBranchUrl;
        if (vm.ExoticSetup.InstallBranchCommand.CanExecute(null))
            await vm.ExoticSetup.InstallBranchCommand.ExecuteAsync(null);
        else
            vm.ExoticSetup.HeadlineText = "Couldn't start the update — the Pre-release environment's Python wasn't found. Click Check System on the Pre-release card, then Install Environment.";
    }

    private Window OpenExoticSetupWindow(MainWindowViewModel vm)
    {
        var win = new Window
        {
            Title     = "Python & EXOTIC Setup",
            Width     = 900,
            Height    = HeightThatFits(700),
            MinWidth  = 640,
            MinHeight = HeightThatFits(520),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Tabs.SetupView { DataContext = vm.ExoticSetup },
        };

        // Confirmation pop-up for Install Environment, owned by the Setup window so it
        // sits over it (not the main window).
        vm.ExoticSetup.ShowConfirmAsync = (title, message) => ShowSetupConfirmAsync(win, title, message);

        win.Show(this);
        return win;
    }

    private static async Task<bool> ShowSetupConfirmAsync(Window owner, string title, string message)
    {
        var result = false;
        var proceed = new Avalonia.Controls.Button
        {
            Content = "Continue", MinWidth = 90,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Classes = { "primary" },
        };
        var cancel = new Avalonia.Controls.Button
        {
            Content = "Cancel", MinWidth = 90,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        var dialog = new Window
        {
            Title                 = title,
            Width                 = 470,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar         = false,
            Content = new Avalonia.Controls.StackPanel
            {
                Margin   = new Avalonia.Thickness(28, 24, 28, 20),
                Spacing  = 18,
                Children =
                {
                    new Avalonia.Controls.TextBlock
                    {
                        Text         = message,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                    new Avalonia.Controls.StackPanel
                    {
                        Orientation         = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing             = 10,
                        Children            = { cancel, proceed },
                    },
                },
            },
        };
        proceed.Click += (_, _) => { result = true;  dialog.Close(); };
        cancel.Click  += (_, _) => { result = false; dialog.Close(); };
        await dialog.ShowDialog(owner);
        return result;
    }

    private void OnQuickStartClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var win = new Window
        {
            Title                 = "Quick Start",
            Width                 = 700,
            Height                = 640,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new QuickStartView(),
        };
        win.Show(this);
    }

    private async void OnUserGuidePdfClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await Services.UserGuidePdfService.SaveWithPickerAsync(this);

    private void OnUserGuideClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var win = new Window
        {
            Title        = "User Guide",
            Width        = 820,
            Height       = 620,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content      = new Tabs.InstructionsView(),
        };
        win.Show(this);
    }

    private void OnBugReportClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Window? win = null;
        var vm = new BugReportViewModel();
        vm.CloseCallback = () => win?.Close();

        win = new Window
        {
            Title                 = "Submit Feedback",
            Width                 = 480,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new BugReportView { DataContext = vm },
        };
        win.Show(this);
    }

    // Issue #93: Help → Support.
    private void OnSupportClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var view = new SupportView();
        var win = new Window
        {
            Title                 = "Support",
            Width                 = 500,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            MinWidth              = 360,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = view,
        };
        view.OpenFeedback = () => { win.Close(); OnBugReportClick(null, new Avalonia.Interactivity.RoutedEventArgs()); };
        win.Show(this);
    }

    private void OnAboutClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        // Content (logo, Acknowledgements, License) has grown long enough that SizeToContent
        // could ask for a window taller than a smaller screen's own working area. Default to
        // ~2/3 of the current screen's height instead — long enough to avoid an immediate
        // scrollbar on most screens, short enough to always fit — and let the ScrollViewer
        // inside AboutView handle whatever doesn't fit. Resizable now that scrolling exists,
        // so a small-screen user can shrink further or a large-screen user can expand.
        var screen = this.Screens?.ScreenFromWindow(this) ?? this.Screens?.Primary;
        // WorkingArea is in physical pixels; Height is in scaled units, so divide by Scaling.
        var workingHeight = screen is null ? 900 : screen.WorkingArea.Height / (screen.Scaling > 0 ? screen.Scaling : 1.0);
        var targetHeight  = workingHeight * 2.0 / 3.0;

        var win = new Window
        {
            Title         = "About TransitLab",
            Width         = 520,
            Height        = targetHeight,
            MinHeight     = 400,
            CanResize     = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content      = new AboutView(),
        };
        win.Show(this);
    }

    /// <summary>
    /// First-launch "What's New" popup: the version's short list from WhatsNewData (highlights
    /// first, emphasized; other items brief), falling back to its Rev History bullets when the
    /// version has no short list. Details stay in Help → Revision History.
    /// A scrollable, resizable dialog like ShowHelpPopup (some versions run 30+ bullets), but
    /// truly awaited like ShowInfoAsync so it finishes before ShowTipOfDayAsync runs next.
    /// </summary>
    private async Task ShowWhatsNewAsync(MainWindowViewModel vm)
    {
        if (vm.LastSeenWhatsNewVersion == AppInfo.Version) return;
        vm.LastSeenWhatsNewVersion = AppInfo.Version;

        var body = WhatsNewContent.Build(AppInfo.Version);
        if (body is null) return;   // dev/test build not in the data yet — nothing to show

        var scroll = new Avalonia.Controls.ScrollViewer
        {
            Content                       = body,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility   = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        var btn = new Avalonia.Controls.Button
        {
            Content             = "OK",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            MinWidth            = 70,
            Margin              = new Avalonia.Thickness(0, 2, 0, 14),
        };
        var layout = new Avalonia.Controls.DockPanel();
        Avalonia.Controls.DockPanel.SetDock(btn, Avalonia.Controls.Dock.Bottom);
        layout.Children.Add(btn);
        layout.Children.Add(scroll);
        var dialog = new Window
        {
            Title                 = $"What's New in TransitLab v{AppInfo.Version}",
            Content               = layout,
            Width                 = 480,
            MaxHeight             = 700,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize             = true,
            ShowInTaskbar         = false,
        };
        btn.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private async Task ShowTipOfDayAsync(MainWindowViewModel vm)
    {
        if (!vm.ShowTipsAtStartup) return;
        var tipVm = new TipOfDayViewModel(vm.NextTipIndex, vm.ShowTipsAtStartup);
        Window? win = null;
        win = new Window
        {
            Title                 = "Tip of the Day",
            Width                 = 500,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new TipOfDayView { DataContext = tipVm },
        };
        win.Closed += (_, _) =>
        {
            vm.ShowTipsAtStartup = tipVm.ShowAtStartup;
            vm.NextTipIndex      = (tipVm.CurrentIndex + 1) % Services.TipService.Tips.Length;
        };
        await win.ShowDialog(this);
    }

    private void OnNotificationsSettingsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        Window? win = null;
        var settingsVm = new SettingsViewModel
        {
            SelectedSound        = NormalizeSoundPreset(vm.CompletionSound),
            CustomSoundPath      = vm.CompletionSoundPath,
            StatusAlertsEnabled  = vm.StatusAlertsEnabled,
            ShowTipsAtStartup    = vm.ShowTipsAtStartup,
            SaveCallback         = (sound, path, alerts, showTips) =>
            {
                vm.CompletionSound      = sound;
                vm.CompletionSoundPath  = path;
                vm.StatusAlertsEnabled  = alerts;
                vm.ShowTipsAtStartup    = showTips;
            },
        };
        settingsVm.IsCustom        = settingsVm.SelectedSound == "Custom…";
        settingsVm.BrowseSoundFunc = BrowseSoundFileAsync;
        settingsVm.TestSoundFunc   = PlayCompletionSound;
        settingsVm.CloseCallback   = () => win?.Close();

        win = new Window
        {
            Title                 = "Settings",
            Width                 = 480,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new SettingsView { DataContext = settingsVm },
        };
        win.Show(this);
    }

    private void OnAdvancedSettingsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        Window? win = null;
        var advVm = new AdvancedSettingsViewModel
        {
            SaveCallback = a =>
            {
                a.ApplyTo(vm.AdvancedConfig);
                vm.SaveAdvancedConfig();
                SessionLogService.Write("[Settings] Advanced EXOTIC options saved.");
            },
        };
        advVm.LoadFrom(vm.AdvancedConfig);
        advVm.CloseCallback = () => win?.Close();
        advVm.BrowseBadPixelMapFunc = async () =>
        {
            if (win is null) return null;
            var results = await win.StorageProvider.OpenFilePickerLoggedAsync(
                new Avalonia.Platform.Storage.FilePickerOpenOptions
                {
                    Title          = "Select Bad Pixel Map FITS",
                    AllowMultiple  = false,
                    FileTypeFilter = new System.Collections.Generic.List<Avalonia.Platform.Storage.FilePickerFileType>
                    {
                        new("FITS files") { Patterns = new[] { "*.fits", "*.fit", "*.fts" } },
                        new("All files")  { Patterns = new[] { "*" } },
                    },
                });
            return results.Count > 0 ? results[0].Path.LocalPath : null;
        };

        // Content scrolls (see AdvancedSettingsView), so cap the height to fit small
        // screens such as 1366×768 (issue #81) instead of sizing to the full option list.
        var screenH = Screens.ScreenFromWindow(this)?.WorkingArea.Height / (Screens.ScreenFromWindow(this)?.Scaling ?? 1.0);
        win = new Window
        {
            Title                 = "Advanced",
            Width                 = 600,
            Height                = Math.Min(760, Math.Max(420, (screenH ?? 800) - 60)),
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new AdvancedSettingsView { DataContext = advVm },
        };
        win.Show(this);
    }

    private void OnStoneSettingsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        Window? win = null;
        var stoneVm = new StoneSettingsViewModel
        {
            MaxCompStars  = vm.MaxCompStars,
            SaveCallback  = maxComps => vm.MaxCompStars = maxComps,
            CloseCallback = () => win?.Close(),
        };

        win = new Window
        {
            Title                 = "Comp Stars",
            Width                 = 460,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new StoneSettingsView { DataContext = stoneVm },
        };
        win.Show(this);
    }

    private void OnAutomationSettingsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        Window? win = null;
        vm.Automation.BrowseFolderFunc = BrowseAutomationFolderAsync;
        vm.Automation.CloseCallback    = () => win?.Close();
        var (origFolder, origStart)    = (vm.Automation.MonitorFolder, vm.Automation.StartTime);
        vm.Automation.CancelCallback   = () =>
        {
            vm.Automation.MonitorFolder = origFolder;
            vm.Automation.StartTime     = origStart;
            win?.Close();
        };

        win = new Window
        {
            Title                 = "Automation",
            Width                 = 700,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            MinWidth              = 640,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new AutomationSettingsView { DataContext = vm.Automation },
        };
        win.Closing += (_, _) => vm.SaveAutomationConfig();
        win.Show(this);
    }

    private async Task<string?> BrowseSoundFileAsync()
    {
        var results = await StorageProvider.OpenFilePickerLoggedAsync(new FilePickerOpenOptions
        {
            Title          = "Select Sound File",
            AllowMultiple  = false,
            FileTypeFilter = new List<FilePickerFileType>
            {
                new("Audio files") { Patterns = ["*.wav", "*.mp3", "*.aiff", "*.aif"] },
                new("All files")   { Patterns = ["*"] },
            }
        });
        return results.Count > 0 ? results[0].Path.LocalPath : null;
    }

    private async Task<string?> BrowseUpdateFolderAsync()
    {
        var defaultPath = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        var downloadsPath = System.IO.Path.Combine(defaultPath, "Downloads");
        var startPath = System.IO.Directory.Exists(downloadsPath) ? downloadsPath : defaultPath;

        var folder = await StorageProvider.OpenFolderPickerLoggedAsync(new FolderPickerOpenOptions
        {
            Title                  = "Choose download folder",
            AllowMultiple          = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(startPath),
        });
        return folder.Count > 0 ? folder[0].Path.LocalPath : null;
    }

    private async Task<string?> BrowseAutomationFolderAsync()
    {
        var folder = await StorageProvider.OpenFolderPickerLoggedAsync(new FolderPickerOpenOptions
        {
            Title         = "Select Folder to Monitor",
            AllowMultiple = false,
        });
        return folder.Count > 0 ? folder[0].Path.LocalPath : null;
    }

    private void OnPlateSolveSetupClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        var (solver, astapPath, catalogDir, searchRadius, downsample, solveAllFrames, starFixPath, fallbackSolver) = vm.GetPlateSolverConfig();
        var setupVm = new PlateSolveSetupViewModel();
        setupVm.LoadFromConfig(solver, astapPath, catalogDir, searchRadius, downsample, solveAllFrames, starFixPath, fallbackSolver);

        Window? win = null;
        setupVm.BrowseAstapFunc        = () => BrowseAstapExeAsync();
        setupVm.BrowseCatalogDirFunc   = () => BrowseCatalogDirAsync();
        setupVm.BrowseStarFixFunc      = () => BrowseStarFixFolderAsync();
        setupVm.GetDownloadTempDirFunc = GetDownloadTempDir;
        setupVm.SaveCallback           = (s, p, c, r, d, a, sf, fb) => vm.ApplyPlateSolverSettings(s, p, c, r, d, a, sf, fb);
        setupVm.CloseCallback          = () => win?.Close();
        setupVm.ShowInfoFunc           = ShowInfoAsync;
        setupVm.RequestAccessFunc      = vm.RequestStarFixOnlineAccessAsync;

        win = new Window
        {
            Title                 = "Plate Solve Setup",
            Width                 = 680,
            // shorter than its content: the settings scroll, Save/Close stay below
            Height                = HeightThatFits(560),
            MinHeight             = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new PlateSolveSetupView { DataContext = setupVm },
        };
        win.Opened += async (_, _) => await setupVm.CheckNextAstroSupportAsync(vm.GetActiveEnvironmentPythonExePath());
        win.Show(this);
    }

    private async Task<string?> BrowseStarFixFolderAsync()
    {
        var folder = await StorageProvider.OpenFolderPickerLoggedAsync(new FolderPickerOpenOptions
        {
            Title         = OperatingSystem.IsMacOS() ? "Select the folder containing StarFix.app (usually Applications)" : "Select StarFix install folder",
            AllowMultiple = false,
        });
        return folder.Count > 0 ? folder[0].Path.LocalPath : null;
    }

    private static string GetDownloadTempDir()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TransitLab");
        System.IO.Directory.CreateDirectory(dir);
        return dir;
    }

    private async Task<string?> BrowseAstapExeAsync()
    {
        var isMac     = OperatingSystem.IsMacOS();
        var isWindows = OperatingSystem.IsWindows();

        // On Windows the binary is always named astap_cli.exe/astap.exe, so a named filter
        // narrows the list usefully. On Linux/macOS there's no single guaranteed binary name
        // (source builds, distro packages, AppImages, user renames) — a named filter there risks
        // hiding a valid file behind a picker-backend glob quirk (issue #50), so "All files" is
        // the default/first filter and the named one is offered only as a secondary option.
        var namedFilter = isWindows
            ? new FilePickerFileType("ASTAP executable")  { Patterns = ["astap_cli.exe", "astap.exe", "astap"] }
            : isMac
                ? new FilePickerFileType("ASTAP application") { Patterns = ["ASTAP.app", "*.app", "astap", "astap_cli"] }
                : new FilePickerFileType("ASTAP executable")  { Patterns = ["astap", "astap_cli"] };
        var allFilesFilter = new FilePickerFileType("All files") { Patterns = ["*"] };

        var results = await StorageProvider.OpenFilePickerLoggedAsync(new FilePickerOpenOptions
        {
            Title          = "Locate ASTAP Executable",
            AllowMultiple  = false,
            FileTypeFilter = isWindows
                ? new List<FilePickerFileType> { namedFilter, allFilesFilter }
                : new List<FilePickerFileType> { allFilesFilter, namedFilter },
        });
        if (results.Count == 0) return null;
        var path = results[0].Path.LocalPath;

        // On macOS, the user may select the .app bundle — resolve to the binary inside
        if (isMac && path.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            var binary = Path.Combine(path, "Contents", "MacOS", "astap");
            if (File.Exists(binary)) return binary;
            // Fallback: first executable (no extension) in Contents/MacOS
            var macosDir = Path.Combine(path, "Contents", "MacOS");
            if (Directory.Exists(macosDir))
            {
                var exe = Directory.GetFiles(macosDir)
                                   .FirstOrDefault(f => !Path.GetFileName(f).Contains('.'));
                if (exe is not null) return exe;
            }
        }
        return path;
    }

    private async Task<string?> BrowseCatalogDirAsync()
    {
        var folder = await StorageProvider.OpenFolderPickerLoggedAsync(new FolderPickerOpenOptions
        {
            Title         = "Select ASTAP Catalog Folder",
            AllowMultiple = false,
        });
        return folder.Count > 0 ? folder[0].Path.LocalPath : null;
    }

    private void OnPreviousVersionsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Window? win = null;
        var vm = new PreviousVersionViewModel();
        vm.BrowseFolderFunc = BrowseUpdateFolderAsync;
        vm.CloseCallback    = () => win?.Close();

        win = new Window
        {
            Title                 = "Previous Versions",
            Width                 = 580,
            Height                = 420,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new PreviousVersionView { DataContext = vm },
        };
        win.Show(this);
    }

    private void OnRevisionHistoryClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var win = new Window
        {
            Title        = "Revision History",
            Width        = 720,
            Height       = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content      = new RevisionHistoryView(),
        };
        win.Show(this);
    }

    private void OnRecentSessionsMenuClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (sender is not MenuItem parent) return;

        parent.Items.Clear();
        if (vm.RecentSessions.Count == 0)
        {
            parent.Items.Add(new MenuItem { Header = "(no recent sessions)", IsEnabled = false });
            return;
        }
        foreach (var session in vm.RecentSessions)
        {
            var item = new MenuItem { Header = session.Label };
            var captured = session;
            item.Click += (_, _) => vm.LoadRecentSessionCommand.Execute(captured);
            parent.Items.Add(item);
        }
    }

    // ── [?] help popup (scrollable text + OK button) ───────────────────────────

    private void ShowHelpPopup(string title, string message)
    {
        var tb = new Avalonia.Controls.TextBlock
        {
            Text         = message,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin       = new Avalonia.Thickness(16, 14, 16, 10),
            MaxWidth     = 440,
            FontSize     = 13,
        };
        var scroll = new Avalonia.Controls.ScrollViewer
        {
            Content                       = tb,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility   = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        var btn = new Avalonia.Controls.Button
        {
            Content             = "OK",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            MinWidth            = 70,
            Margin              = new Avalonia.Thickness(0, 2, 0, 14),
        };
        var layout = new Avalonia.Controls.DockPanel();
        Avalonia.Controls.DockPanel.SetDock(btn, Avalonia.Controls.Dock.Bottom);
        layout.Children.Add(btn);
        layout.Children.Add(scroll);
        var dialog = new Window
        {
            Title                 = title,
            Content               = layout,
            Width                 = 480,
            MaxHeight             = 700,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize             = true,
            ShowInTaskbar         = false,
        };
        btn.Click += (_, _) => dialog.Close();
        _ = dialog.ShowDialog(this);
    }

    // ── Info dialog (centered text + centered OK button) ──────────────────────

    private async Task ShowInfoAsync(string title, string message)
    {
        var btn = new Avalonia.Controls.Button
        {
            Content                    = "OK",
            HorizontalAlignment        = Avalonia.Layout.HorizontalAlignment.Center,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            MinWidth                   = 70,
            Classes                    = { "primary" },
        };

        var dialog = new Window
        {
            Title                 = title,
            Width                 = 320,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Avalonia.Controls.StackPanel
            {
                Margin   = new Avalonia.Thickness(28, 24, 28, 20),
                Spacing  = 18,
                Children =
                {
                    new Avalonia.Controls.TextBlock
                    {
                        Text              = message,
                        TextWrapping      = Avalonia.Media.TextWrapping.Wrap,
                        TextAlignment     = Avalonia.Media.TextAlignment.Center,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    },
                    btn,
                }
            },
        };

        btn.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    // ── Error dialog ──────────────────────────────────────────────────────────

    private async Task ShowErrorAsync(string title, string message)
    {
        var dialog = new Window
        {
            Title                 = title,
            Width                 = 420,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Avalonia.Controls.StackPanel
            {
                Margin  = new Avalonia.Thickness(28, 24, 28, 20),
                Spacing = 18,
                Children =
                {
                    new Avalonia.Controls.TextBlock
                    {
                        Text            = message,
                        TextWrapping    = Avalonia.Media.TextWrapping.Wrap,
                        TextAlignment   = Avalonia.Media.TextAlignment.Left,
                    },
                    new Avalonia.Controls.Button
                    {
                        Content             = "OK",
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        MinWidth            = 70,
                        Classes             = { "primary" },
                    },
                }
            },
        };

        // Wire OK button to close the dialog
        var panel = (Avalonia.Controls.StackPanel)dialog.Content!;
        var btn   = (Avalonia.Controls.Button)panel.Children[1];
        btn.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(this);
    }

    // ── Confirm dialog ────────────────────────────────────────────────────────

    private async Task<bool> ShowConfirmAsync(string title, string message)
    {
        var result = false;

        var headerText = new Avalonia.Controls.TextBlock
        {
            Text         = message,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };

        var scrollViewer = new Avalonia.Controls.ScrollViewer
        {
            MaxHeight = 380,
            Content   = headerText,
        };

        var cancelBtn = new Avalonia.Controls.Button
        {
            Content  = "Cancel",
            MinWidth = 80,
        };
        var proceedBtn = new Avalonia.Controls.Button
        {
            Content  = "Proceed",
            MinWidth = 80,
            Classes  = { "primary" },
        };

        var buttonRow = new Avalonia.Controls.StackPanel
        {
            Orientation         = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing             = 10,
            Children            = { cancelBtn, proceedBtn },
        };

        var dialog = new Window
        {
            Title                 = title,
            Width                 = 460,
            CanResize             = false,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Avalonia.Controls.StackPanel
            {
                Margin   = new Avalonia.Thickness(28, 24, 28, 20),
                Spacing  = 16,
                Children = { scrollViewer, buttonRow },
            },
        };

        cancelBtn.Click  += (_, _) => { result = false; dialog.Close(); };
        proceedBtn.Click += (_, _) => { result = true;  dialog.Close(); };

        await dialog.ShowDialog(this);
        return result;
    }

    // ── Stellar Variability Only warning ───────────────────────────────────────

    private async Task<bool> ShowStellarVariabilityWarningAsync()
    {
        var text = new Avalonia.Controls.TextBlock
        {
            Text         = "⚠  Not For Transit Data\n\n" +
                           "Stellar Variability Only skips transit fitting entirely — EXOTIC will not model or " +
                           "report a transit signal for this reduction.\n\n" +
                           "Only enable this for straight variability monitoring on data that does not contain a " +
                           "transit. If this dataset does include a transit, leave it unchecked so EXOTIC can fit it normally.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };

        var dontShowAgainBox = new Avalonia.Controls.CheckBox { Content = "Don't show this warning again" };

        var okBtn = new Avalonia.Controls.Button
        {
            Content             = "OK",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            MinWidth            = 70,
            Classes             = { "primary" },
        };

        var dialog = new Window
        {
            Title                 = "Stellar Variability Only",
            Width                 = 440,
            CanResize             = false,
            SizeToContent         = Avalonia.Controls.SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Avalonia.Controls.StackPanel
            {
                Margin   = new Avalonia.Thickness(28, 24, 28, 20),
                Spacing  = 18,
                Children = { text, dontShowAgainBox, okBtn },
            },
        };

        okBtn.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(this);
        return dontShowAgainBox.IsChecked == true;
    }

    // ── File pickers ──────────────────────────────────────────────────────────

    private async Task<string?> SaveFileAsync(string suggestedName, string initialDir)
    {
        var file = await StorageProvider.SaveFilePickerLoggedAsync(new FilePickerSaveOptions
        {
            Title             = "Save inits.json",
            SuggestedFileName = suggestedName,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(initialDir),
            FileTypeChoices   = new List<FilePickerFileType>
            {
                new("JSON files") { Patterns = ["*.json"] },
                new("All files")  { Patterns = ["*"]      },
            }
        });
        return file?.Path.LocalPath;
    }

    private async Task<string?> OpenFileAsync(string initialDir)
    {
        var results = await StorageProvider.OpenFilePickerLoggedAsync(new FilePickerOpenOptions
        {
            Title          = "Load inits.json",
            AllowMultiple  = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(initialDir),
            FileTypeFilter = new List<FilePickerFileType>
            {
                new("JSON files") { Patterns = ["*.json"] },
                new("All files")  { Patterns = ["*"]      },
            }
        });
        return results.Count > 0 ? results[0].Path.LocalPath : null;
    }

    private async Task<string?> OpenAavsoFileAsync(string initialDir)
    {
        var results = await StorageProvider.OpenFilePickerLoggedAsync(new FilePickerOpenOptions
        {
            Title          = "Import AAVSO Report",
            AllowMultiple  = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(initialDir),
            FileTypeFilter = new List<FilePickerFileType>
            {
                new("AAVSO report (AAVSO_*.txt)") { Patterns = ["AAVSO_*.txt"] },
                new("Text files") { Patterns = ["*.txt"] },
                new("All files")  { Patterns = ["*"]      },
            }
        });
        return results.Count > 0 ? results[0].Path.LocalPath : null;
    }

    private async Task<string?> BrowseExoticAsync(string title)
    {
        var results = await StorageProvider.OpenFilePickerLoggedAsync(new FilePickerOpenOptions
        {
            Title          = title,
            AllowMultiple  = false,
            FileTypeFilter = new List<FilePickerFileType>
            {
                new("Python / EXOTIC executable") { Patterns = ["python.exe", "python3.exe", "python", "python3", "exotic.exe", "exotic"] },
                new("All files")                  { Patterns = ["*"] },
            }
        });
        return results.Count > 0 ? results[0].Path.LocalPath : null;
    }

    // Live debayer session-log popup — kept as fields so DebayerCompleteFunc can enable OK.
    private DebayerProgressViewModel? _debayerProgressVm;
    private Window?                    _debayerProgressWin;

    /// <summary>Opens (or re-focuses) the live session-log popup shown over the GUI while
    /// TransitLab debayers one-shot-color data. Non-modal so debayering keeps running and
    /// streaming into it; the OK button (enabled on completion) closes it.</summary>
    private void ShowDebayerProgressWindow()
    {
        // A pass can touch several directories in one call — reuse the open window rather
        // than stacking a second one.
        if (_debayerProgressWin is not null)
        {
            _debayerProgressWin.Activate();
            return;
        }

        var vm = new DebayerProgressViewModel();
        Window win = new Window
        {
            Title                 = "TransitLab — Debayering",
            Width                 = 680,
            Height                = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Topmost               = true,
            Content               = new DebayerProgressView { DataContext = vm },
        };
        vm.CloseCallback = () => win.Close();
        win.Opened += (_, _) => vm.Connect();
        win.Closed += (_, _) =>
        {
            vm.Disconnect();
            _debayerProgressVm  = null;
            _debayerProgressWin = null;
        };
        _debayerProgressVm  = vm;
        _debayerProgressWin = win;
        win.Show(this);
    }

    private void OnDiagnosticsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Window? win = null;
        var diagVm = new DiagnosticsViewModel();
        diagVm.SaveFileFunc    = SaveDiagnosticsLogAsync;
        diagVm.OpenLogFileFunc = OpenPreviousLogAsync;
        diagVm.CloseCallback   = () => win?.Close();

        win = new Window
        {
            Title                 = "Diagnostics — Session Log",
            Width                 = 820,
            Height                = 540,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new DiagnosticsView { DataContext = diagVm },
        };
        win.Opened += (_, _) => diagVm.Connect();
        win.Closed  += (_, _) => diagVm.Disconnect();
        win.Show(this);
    }

    private void OnDownloadLdtkLibraryClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Window? win = null;
        var ldtkVm = new LdtkLibraryDownloadViewModel();
        ldtkVm.CloseCallback = () => win?.Close();

        win = new Window
        {
            Title                 = "Download Full ldtk Library",
            Width                 = 560,
            Height                = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new LdtkLibraryDownloadView { DataContext = ldtkVm },
        };
        win.Opened += async (_, _) => await ldtkVm.StartAsync();
        win.Show(this);
    }

    private async Task<string?> OpenPreviousLogAsync()
    {
        var logsDir = System.IO.Path.Combine(Services.ConfigService.AppDataDir, "logs");

        var results = await StorageProvider.OpenFilePickerLoggedAsync(new FilePickerOpenOptions
        {
            Title          = "Open Previous Session Log",
            AllowMultiple  = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(logsDir),
            FileTypeFilter = new List<FilePickerFileType>
            {
                new("Log files") { Patterns = ["*.log"] },
                new("All files") { Patterns = ["*"]     },
            }
        });
        return results.Count > 0 ? results[0].Path.LocalPath : null;
    }

    private async Task<string?> SaveDiagnosticsLogAsync()
    {
        var vm = DataContext as MainWindowViewModel;
        var startDir = vm?.LastDiagnosticsLogDir ?? "";

        // Never fall through to the OS's shared "last used folder" memory here — it isn't
        // scoped per-dialog, so a null SuggestedStartLocation would silently pick up
        // whatever folder was most recently browsed anywhere else in the app (e.g. the
        // Data tab). Default to the app's own logs folder instead, same as "Open Previous Log".
        if (string.IsNullOrEmpty(startDir))
            startDir = System.IO.Path.Combine(ConfigService.AppDataDir, "logs");

        var file = await StorageProvider.SaveFilePickerLoggedAsync(new FilePickerSaveOptions
        {
            Title             = "Save Session Log",
            SuggestedFileName = $"TransitLab_diagnostics_log_{System.DateTime.Now:yyyyMMdd_HHmmss}.txt",
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(startDir),
            FileTypeChoices   = new List<FilePickerFileType>
            {
                new("Text files") { Patterns = ["*.txt"] },
                new("All files")  { Patterns = ["*"]     },
            }
        });

        var path = file?.Path.LocalPath;
        if (path is not null && vm is not null)
            vm.LastDiagnosticsLogDir = System.IO.Path.GetDirectoryName(path) ?? vm.LastDiagnosticsLogDir;

        return path;
    }

    private async Task<string?> SaveHistoryFileAsync(string type)
    {
        bool isCsv  = type == "csv";
        var file = await StorageProvider.SaveFilePickerLoggedAsync(new FilePickerSaveOptions
        {
            Title             = isCsv ? "Save History as CSV" : "Save History as XLSX",
            SuggestedFileName = isCsv ? "aavso_submission_history.csv" : "aavso_submission_history.xlsx",
            FileTypeChoices   = new List<FilePickerFileType>
            {
                isCsv ? new("CSV files")  { Patterns = ["*.csv"]  }
                      : new("Excel files"){ Patterns = ["*.xlsx"] },
                new("All files") { Patterns = ["*"] },
            }
        });
        return file?.Path.LocalPath;
    }

    private async Task<string?> OpenHistoryFileAsync(string type)
    {
        bool isJson = type == "json";
        var results = await StorageProvider.OpenFilePickerLoggedAsync(new FilePickerOpenOptions
        {
            Title          = isJson ? "Select FinalParams JSON" : "Import History from CSV or XLSX",
            AllowMultiple  = false,
            FileTypeFilter = isJson
                ? new List<FilePickerFileType>
                  {
                      new("JSON files")  { Patterns = ["*.json"] },
                      new("All files")   { Patterns = ["*"]      },
                  }
                : new List<FilePickerFileType>
                  {
                      new("CSV / Excel files") { Patterns = ["*.csv", "*.xlsx"] },
                      new("CSV files")         { Patterns = ["*.csv"]           },
                      new("Excel files")       { Patterns = ["*.xlsx"]          },
                      new("All files")         { Patterns = ["*"]               },
                  },
        });
        return results.Count > 0 ? results[0].Path.LocalPath : null;
    }

    // ── Sound ─────────────────────────────────────────────────────────────────

    private static string NormalizeSoundPreset(string preset)
    {
        if (System.OperatingSystem.IsMacOS() && !MacPresetFiles.ContainsKey(preset)
            && preset != "None" && preset != "Custom…")
            return "Glass";
        if (System.OperatingSystem.IsWindows() && !WindowsPresetFiles.ContainsKey(preset)
            && preset != "None" && preset != "Custom…")
            return "Tada";
        return preset;
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern bool PlaySound(string pszSound, nint hmod, uint fdwSound);

    private static readonly Dictionary<string, string> WindowsPresetFiles = new()
    {
        ["Tada"]  = "tada.wav",
        ["Chime"] = "Windows Notify.wav",
        ["Ding"]  = "Windows Ding.wav",
    };

    private static readonly Dictionary<string, string> MacPresetFiles = new()
    {
        ["Glass"]  = "Glass.aiff",
        ["Ping"]   = "Ping.aiff",
        ["Tink"]   = "Tink.aiff",
        ["Funk"]   = "Funk.aiff",
        ["Hero"]   = "Hero.aiff",
        ["Sosumi"] = "Sosumi.aiff",
    };

    private static void AfPlay(string path)
    {
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("afplay", $"\"{path}\"")
                    { UseShellExecute = false };
                System.Diagnostics.Process.Start(psi)?.WaitForExit();
            }
            catch { }
        });
    }

    private static void PlayCompletionSound(string preset, string customPath)
    {
        if (preset == "None") return;

        if (System.OperatingSystem.IsMacOS())
        {
            if (preset == "Custom…")
            {
                if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
                    AfPlay(customPath);
                return;
            }
            // Unknown preset (e.g. Windows name saved on Mac) → fall back to Glass
            var macFileName = MacPresetFiles.TryGetValue(preset, out var mf) ? mf : "Glass.aiff";
            var macPath = $"/System/Library/Sounds/{macFileName}";
            if (File.Exists(macPath)) AfPlay(macPath);
            return;
        }

        if (preset == "Custom…")
        {
            if (string.IsNullOrWhiteSpace(customPath) || !File.Exists(customPath)) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    using var reader = new NAudio.Wave.AudioFileReader(customPath);
                    using var output = new NAudio.Wave.WaveOutEvent();
                    output.Init(reader);
                    output.Play();
                    while (output.PlaybackState == NAudio.Wave.PlaybackState.Playing)
                        System.Threading.Thread.Sleep(50);
                }
                catch { }
            });
            return;
        }

        if (!System.OperatingSystem.IsWindows()) return;
        if (!WindowsPresetFiles.TryGetValue(preset, out var fileName)) return;
        var path = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows),
            "Media", fileName);
        if (File.Exists(path))
            PlaySound(path, nint.Zero, 0x00020001u); // SND_FILENAME | SND_ASYNC
    }

    private static void PlayStatusSound(bool success)
    {
        if (System.OperatingSystem.IsMacOS())
        {
            var soundFile = success
                ? "/System/Library/Sounds/Glass.aiff"
                : "/System/Library/Sounds/Sosumi.aiff";
            if (File.Exists(soundFile)) AfPlay(soundFile);
            return;
        }
        if (!System.OperatingSystem.IsWindows()) return;
        var alias = success ? "DeviceConnect" : "DeviceDisconnect";
        PlaySound(alias, nint.Zero, 0x00010001u); // SND_ALIAS | SND_ASYNC
    }
}
