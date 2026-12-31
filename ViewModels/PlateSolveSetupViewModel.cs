using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TransitLab.Services;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.ViewModels;

public partial class PlateSolveSetupViewModel : ViewModelBase
{
    // ── Solver choice ─────────────────────────────────────────────────────────
    [ObservableProperty] private bool _useAstrometryNet = true;
    [ObservableProperty] private bool _useAstap         = false;
    [ObservableProperty] private bool _useNextAstro      = false;
    [ObservableProperty] private bool _useStarFix        = false;
    [ObservableProperty] private bool _useStarFixOnline  = false;   // #133

    // NextAstroPlateSolution only exists in EXOTIC 4.3.2 and later, development builds included
    // ("4.3.2.dev<N>+g<hash>.d<date>"). Defaults to false (grayed out) until
    // CheckNextAstroSupportAsync confirms it.
    [ObservableProperty] private bool _isNextAstroSupported = false;

    public string NextAstroRequirementNote { get; } =
        "⚠  Requires the EXOTIC 4.3.2 pre-release dev build — install via Tools → Python & EXOTIC Setup → Pre-release / Development Build.";

    // ── ASTAP settings ────────────────────────────────────────────────────────
    // Windows-specific wording would wrongly suggest a .exe is required on Linux/macOS,
    // where the binary has no fixed extension (issue #50).
    public string AstapPathWatermark { get; } = OperatingSystem.IsWindows()
        ? "Path to astap_cli.exe or astap.exe…"
        : OperatingSystem.IsMacOS()
            ? "Path to the astap binary inside ASTAP.app, or the .app bundle itself…"
            : "Path to the astap or astap_cli binary…";

    [ObservableProperty] private string _astapExePath    = "";
    [ObservableProperty] private string _astapCatalogDir = "";  // blank = same dir as exe
    [ObservableProperty] private int    _searchRadius    = 60;   // arcminutes
    [ObservableProperty] private int    _downsample      = 0;
    [ObservableProperty] private bool   _solveAllFrames  = false;

    // StarFix runs wherever it publishes a build (#70): Windows, Apple Silicon Macs and x64
    // Linux. Elsewhere (Intel Macs, ARM Linux) the option is disabled with the reason shown.
    public bool   StarFixSupported         => StarFixService.IsPlatformSupported;
    public string StarFixUnsupportedReason => StarFixService.UnsupportedReason;
    public string StarFixInstallHint =>
        OperatingSystem.IsWindows()
            ? "Download & Install fetches the latest StarFix installer and launches it — you'll finish the install wizard yourself. Once installed, click Auto-detect (or restart this dialog) to pick it up."
            : OperatingSystem.IsMacOS()
                ? "Download & Install fetches the latest StarFix and copies StarFix.app into Applications for you. Then open StarFix once (Tools → Download Gaia Catalog) to download its star catalog."
                : "Download & Install fetches the latest StarFix and installs it in " + StarFixService.LinuxInstallDir + ". Then open StarFix once (Tools → Download Gaia Catalog) to download its star catalog.";

    // ── StarFix settings ──────────────────────────────────────────────────────
    [ObservableProperty] private string _starFixExePath        = "";  // install root, contains StarFix.exe
    [ObservableProperty] private bool   _isStarFixInstalled     = false;
    [ObservableProperty] private string _starFixStatus          = "";
    [ObservableProperty] private bool   _isStarFixDownloading   = false;
    [ObservableProperty] private double _starFixDownloadProgress = 0;

    // ── StarFix Online (#133) ─────────────────────────────────────────────────
    [ObservableProperty] private string _starFixOnlineStatus = "";
    [ObservableProperty] private bool   _isRequestingAccess  = false;
    /// <summary>Registers this installation and saves the token (wired by MainWindow.axaml.cs).</summary>
    public Func<Task<StarFixOnlineService.Registration>>? RequestAccessFunc { get; set; }

    public bool ShowStarFixOnlineSettings => UseStarFixOnline || SelectedFallback == StarFixOnlineService.Label;
    public string RequestAccessLabel => StarFixOnlineService.IsRegistered ? "Request new access key" : "Request solver access";

    /// <summary>Whether this installation has access, its daily quota, and what the last solve said is left.</summary>
    public void RefreshStarFixOnlineStatus()
    {
        StarFixOnlineStatus = !StarFixOnlineService.IsRegistered
            ? "Not registered yet: click Request solver access. It is free and anonymous (no name or email)."
            : "✓  Access granted" +
              (StarFixOnlineService.DailyQuota > 0 ? $" — {StarFixOnlineService.DailyQuota} solves a day" : "") +
              (StarFixOnlineService.QuotaRemaining is int q ? $", {q} left today (as of the last solve)" : "") + ".";
        OnPropertyChanged(nameof(RequestAccessLabel));
    }

    [RelayCommand]
    private async Task RequestAccessAsync()
    {
        if (RequestAccessFunc is null || IsRequestingAccess) return;
        IsRequestingAccess = true;
        StarFixOnlineStatus = "⟳  Requesting access…";
        try
        {
            var r = await RequestAccessFunc();
            if (r.Ok) RefreshStarFixOnlineStatus();
            else StarFixOnlineStatus = "✗  " + r.Message;
        }
        catch (Exception ex)
        {
            StarFixOnlineStatus = $"✗  The request failed ({ex.Message.TrimEnd('.')}).";
        }
        finally { IsRequestingAccess = false; }
    }

    // ── Status ────────────────────────────────────────────────────────────────
    [ObservableProperty] private string _testStatus     = "";
    [ObservableProperty] private string _catalogStatus  = "";
    [ObservableProperty] private bool   _isTestRunning  = false;

    // ── Callbacks (wired by MainWindow.axaml.cs) ──────────────────────────────
    public Func<Task<string?>>?  BrowseAstapFunc       { get; set; }
    public Func<Task<string?>>?  BrowseCatalogDirFunc  { get; set; }
    public Func<Task<string?>>?  BrowseStarFixFunc     { get; set; }
    public Func<string>?         GetDownloadTempDirFunc { get; set; }
    public Action<string, string, string, int, int, bool, string, string>? SaveCallback { get; set; }
    public Action? CloseCallback { get; set; }
    public Func<string, string, Task>? ShowInfoFunc { get; set; }

    // ── Fallback solver (issue #94) ───────────────────────────────────────────
    // Tried on a frame the active solver fails. ASTAP and StarFix when installed, NextAstro when the
    // EXOTIC in use has it, Astrometry.net, and never the active solver itself. The list holds the
    // names the user sees ("Astrometry.net"); config.json holds the keys ("AstrometryNet").
    [ObservableProperty] private System.Collections.ObjectModel.ObservableCollection<string> _fallbackChoices = ["None"];
    [ObservableProperty] private string _selectedFallback = "None";
    [ObservableProperty] private string _fallbackNote = "";
    private string _savedFallback = "None";   // the last choice, kept while the list can't offer it
    private bool   _rebuildingFallbackChoices;

    public bool ShowAstapSettings   => UseAstap   || SelectedFallback == "ASTAP";
    public bool ShowStarFixSettings => UseStarFix || SelectedFallback == "StarFix";
    /// <summary>Search radius is used by ASTAP, StarFix and StarFix Online (active or fallback), not by
    /// Astrometry.net or NextAstro.</summary>
    public bool ShowSearchRadius    => ShowAstapSettings || ShowStarFixSettings || ShowStarFixOnlineSettings;

    /// <summary>#134: StarFix Online is the fallback for first-frame solves only.</summary>
    public string StarFixOnlineFallbackNote =>
        SolveAllFrames && SelectedFallback == StarFixOnlineService.Label
            ? "StarFix Online is the fallback for first-frame solves only: while Solve ALL images is checked, it isn't used."
            : "";

    partial void OnSelectedFallbackChanged(string value)
    {
        OnPropertyChanged(nameof(StarFixOnlineFallbackNote));
        OnPropertyChanged(nameof(ShowAstapSettings));
        OnPropertyChanged(nameof(ShowStarFixSettings));
        OnPropertyChanged(nameof(ShowStarFixOnlineSettings));
        OnPropertyChanged(nameof(ShowSearchRadius));
        // The user picked something, and "None" is a choice too.
        if (!_rebuildingFallbackChoices && !string.IsNullOrEmpty(value)) _savedFallback = value;
        // Fill in StarFix's folder, as choosing it as the active solver does.
        if (value == "StarFix") RefreshStarFixDetection();
    }

    private string ActiveSolverKey => UseAstap ? "ASTAP" : UseNextAstro ? "NextAstro" : UseStarFix ? "StarFix"
                                    : UseStarFixOnline ? StarFixOnlineService.Key : "AstrometryNet";

    /// <summary>Rebuilds the fallback list for the current active solver and install state.</summary>
    public void RefreshFallbackChoices()
    {
        var want = SelectedFallback is { Length: > 0 } s && s != "None" ? s : _savedFallback;
        var choices = new System.Collections.Generic.List<string> { "None" };
        var missing = new System.Collections.Generic.List<string>();
        if (ActiveSolverKey != "StarFix" && StarFixSupported)
        {
            if (IsStarFixInstalled || StarFixService.DetectInstalledPath() is not null) choices.Add("StarFix");
            else missing.Add("StarFix");
        }
        if (ActiveSolverKey != "ASTAP")
        {
            if (!string.IsNullOrWhiteSpace(AstapExePath) && File.Exists(AstapExePath)) choices.Add("ASTAP");
            else missing.Add("ASTAP");
        }
        // The online services, for the nights one of them is down (#94). NextAstro is in EXOTIC 4.3.2 and later only.
        if (ActiveSolverKey != StarFixOnlineService.Key) choices.Add(StarFixOnlineService.Label);
        if (ActiveSolverKey != "NextAstro" && IsNextAstroSupported) choices.Add("NextAstro");
        if (ActiveSolverKey != "AstrometryNet") choices.Add(PlateSolveService.SolverLabel("AstrometryNet"));
        var rebuilding = _rebuildingFallbackChoices;
        _rebuildingFallbackChoices = true;   // a new list also clears the drop-down for a moment
        if (!choices.SequenceEqual(FallbackChoices)) FallbackChoices = new(choices);
        SelectedFallback = choices.Contains(want) ? want : "None";
        _rebuildingFallbackChoices = rebuilding;
        FallbackNote = missing.Count == 0 ? ""
            : $"{string.Join(" and ", missing)} can be the fallback once {(missing.Count == 1 ? "it is" : "they are")} set up: select {(missing.Count == 1 ? "it" : "each")} as the active solver once to install or locate {(missing.Count == 1 ? "it" : "them")}.";
        OnPropertyChanged(nameof(ShowAstapSettings));
        OnPropertyChanged(nameof(ShowStarFixSettings));
        OnPropertyChanged(nameof(ShowStarFixOnlineSettings));
        OnPropertyChanged(nameof(ShowSearchRadius));
    }

    // ── Radio button change handlers ──────────────────────────────────────────
    partial void OnUseAstapChanged(bool value)
    {
        if (value) { UseAstrometryNet = false; UseNextAstro = false; UseStarFix = false; UseStarFixOnline = false; }
        RefreshFallbackChoices();
    }

    partial void OnUseStarFixOnlineChanged(bool value)
    {
        if (value)
        {
            UseAstap = false;
            UseAstrometryNet = false;
            UseNextAstro = false;
            UseStarFix = false;
            RefreshStarFixOnlineStatus();
        }
        RefreshFallbackChoices();
    }

    partial void OnUseAstrometryNetChanged(bool value)
    {
        if (value)
        {
            UseAstap = false;
            UseNextAstro = false;
            UseStarFix = false;
            UseStarFixOnline = false;
            CheckOnlineSolveAllWarning();
        }
        RefreshFallbackChoices();
    }

    partial void OnUseNextAstroChanged(bool value)
    {
        if (value)
        {
            UseAstap = false;
            UseAstrometryNet = false;
            UseStarFix = false;
            UseStarFixOnline = false;
            CheckOnlineSolveAllWarning();
        }
        RefreshFallbackChoices();
    }

    partial void OnUseStarFixChanged(bool value)
    {
        if (value)
        {
            UseAstap = false;
            UseAstrometryNet = false;
            UseNextAstro = false;
            UseStarFixOnline = false;
            RefreshStarFixDetection();
        }
        RefreshFallbackChoices();
    }

    partial void OnSolveAllFramesChanged(bool value)
    {
        OnPropertyChanged(nameof(StarFixOnlineFallbackNote));
        CheckOnlineSolveAllWarning();
    }

    partial void OnIsNextAstroSupportedChanged(bool value) => RefreshFallbackChoices();

    // Astrometry.net/NextAstro solve one frame per network round-trip to a hosted service —
    // solving every frame in a directory can take a while, unlike ASTAP's instant local solve.
    // Warn whenever the combination (online solver + Solve All Frames) becomes active, whichever
    // of the two settings changed to cause it.
    private void CheckOnlineSolveAllWarning()
    {
        if (!SolveAllFrames || UseAstap || UseStarFix || UseStarFixOnline || ShowInfoFunc is null) return;
        var solverName = UseNextAstro ? "NextAstro" : "Astrometry.net";
        _ = ShowInfoFunc("Solving All Frames May Take a While",
            $"{solverName} solves each frame with its own network round-trip to a hosted service, " +
            "unlike ASTAP's instant local solve. Solving every frame in a large directory can take " +
            "significantly longer — the solve will still run, just expect it to take a while for " +
            "a full night's worth of frames.");
    }

    partial void OnAstapExePathChanged(string value)
    {
        RefreshCatalogStatus();
        RefreshFallbackChoices();
        TestAstapCommand.NotifyCanExecuteChanged();
    }

    partial void OnAstapCatalogDirChanged(string value) => RefreshCatalogStatus();

    // ── Commands ──────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task BrowseAstapAsync()
    {
        if (BrowseAstapFunc is null) return;
        var path = await BrowseAstapFunc();
        if (path is not null)
        {
            AstapExePath = path;
            TestStatus   = "";
            RefreshCatalogStatus();
        }
    }

    [RelayCommand]
    private void AutoDetect()
    {
        string[] candidates;
        string notFoundMsg;
        if (OperatingSystem.IsWindows())
        {
            // Prefer astap_cli.exe (headless CLI build) over astap.exe
            candidates   = [@"C:\Program Files\astap\astap_cli.exe", @"C:\Program Files\astap\astap.exe"];
            notFoundMsg  = @"⚠  ASTAP not found at C:\Program Files\astap\ — use Browse";
        }
        else if (OperatingSystem.IsMacOS())
        {
            var userApps = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile), "Applications");
            candidates  =
            [
                "/Applications/ASTAP.app/Contents/MacOS/astap",
                Path.Combine(userApps, "ASTAP.app", "Contents", "MacOS", "astap"),
            ];
            notFoundMsg = "⚠  ASTAP not found in /Applications — use Browse to locate ASTAP.app";
        }
        else  // Linux
        {
            candidates  = ["/usr/bin/astap", "/usr/local/bin/astap"];
            notFoundMsg = "⚠  ASTAP not found at /usr/bin/astap — use Browse";
        }

        var candidate = candidates.FirstOrDefault(File.Exists);
        if (candidate is not null)
        {
            AstapExePath = candidate;
            TestStatus   = "✓  ASTAP found at default location";
            RefreshCatalogStatus();
        }
        else
        {
            TestStatus = notFoundMsg;
        }
    }

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAstapAsync()
    {
        IsTestRunning = true;
        TestStatus    = "⟳  Testing…";
        try
        {
            var (ok, msg) = await PlateSolveService.TestAstapAsync(AstapExePath, CancellationToken.None);
            TestStatus = ok ? msg : $"✗  {msg}";
            if (ok) RefreshCatalogStatus();
        }
        finally
        {
            IsTestRunning = false;
        }
    }
    private bool CanTest() => !string.IsNullOrWhiteSpace(AstapExePath) && !IsTestRunning;

    partial void OnIsTestRunningChanged(bool value) => TestAstapCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private async Task BrowseCatalogDirAsync()
    {
        if (BrowseCatalogDirFunc is null) return;
        var path = await BrowseCatalogDirFunc();
        if (path is not null)
        {
            AstapCatalogDir = path;
            RefreshCatalogStatus();
        }
    }

    [RelayCommand]
    private void Save()
    {
        var solver   = ActiveSolverKey;
        var fallback = PlateSolveService.SolverKey(SelectedFallback ?? "None");
        SaveCallback?.Invoke(solver, AstapExePath, AstapCatalogDir, SearchRadius, Downsample, SolveAllFrames, StarFixExePath,
                             PlateSolveService.FallbackSolvers.Contains(fallback) && fallback != solver ? fallback : "None");
        CloseCallback?.Invoke();
    }

    // ── StarFix ───────────────────────────────────────────────────────────────

    partial void OnStarFixExePathChanged(string value)
    {
        IsStarFixInstalled = StarFixService.IsValidInstall(value);
        RefreshFallbackChoices();
    }

    /// <summary>Re-checks StarFix's install state (Windows registry entry; macOS/Linux known locations).</summary>
    private void RefreshStarFixDetection()
    {
        if (IsStarFixInstalled) return;  // already known-good (e.g. from a saved path) — don't clobber it
        var detected = StarFixService.DetectInstalledPath();
        if (detected is not null)
        {
            StarFixExePath  = detected;
            StarFixStatus   = "✓  StarFix found";
        }
        else
        {
            StarFixStatus = "StarFix is not installed.";
        }
    }

    [RelayCommand]
    private async Task BrowseStarFixAsync()
    {
        if (BrowseStarFixFunc is null) return;
        var path = await BrowseStarFixFunc();
        if (path is not null)
        {
            StarFixExePath = StarFixService.NormalizeInstallRoot(path);
            StarFixStatus  = IsStarFixInstalled ? "✓  StarFix found" : "⚠  StarFix not found at that location";
        }
    }

    [RelayCommand]
    private async Task DownloadAndInstallStarFixAsync()
    {
        if (!StarFixSupported)   // safety net — the UI is gated, but never fetch a build this computer can't run
        {
            StarFixStatus = StarFixUnsupportedReason;
            return;
        }
        IsStarFixDownloading    = true;
        StarFixDownloadProgress = 0;
        StarFixStatus           = "⟳  Checking latest StarFix release…";
        try
        {
            var release = await StarFixService.CheckLatestAsync();
            if (release is null)
            {
                StarFixStatus = "✗  Could not reach the StarFix release page — check your internet connection.";
                return;
            }

            var tempDir  = GetDownloadTempDirFunc?.Invoke() ?? Path.GetTempPath();

            StarFixStatus = $"⟳  Downloading StarFix v{release.Version}…";
            var progress = new Progress<(long done, long total)>(t =>
            {
                if (t.total > 0)
                {
                    StarFixDownloadProgress = (double)t.done / t.total * 100;
                    StarFixStatus = $"⟳  Downloading StarFix v{release.Version}… {t.done / 1_048_576.0:F1} MB / {t.total / 1_048_576.0:F1} MB";
                }
            });
            var status = new Progress<string>(m => StarFixStatus = "⟳  " + m);
            var root = await StarFixService.DownloadAndInstallAsync(release, tempDir, progress, status, default);

            if (root is null)
                StarFixStatus = "✓  Installer launched — finish the setup wizard, then click Auto-detect below.";
            else
            {
                StarFixExePath = root;
                StarFixStatus  = $"✓  StarFix v{release.Version} installed. Open StarFix once and use Tools → Download Gaia Catalog if you haven't already.";
                SessionLogService.Write($"[StarFix] v{release.Version} installed: {root}");
            }
        }
        catch (Exception ex)
        {
            StarFixStatus = $"✗  {ex.Message}";
        }
        finally
        {
            IsStarFixDownloading = false;
        }
    }

    [RelayCommand]
    private void AutoDetectStarFix()
    {
        var detected = StarFixService.DetectInstalledPath();
        if (detected is not null)
        {
            StarFixExePath = detected;
            StarFixStatus  = "✓  StarFix found";
        }
        else
        {
            StarFixStatus = "⚠  StarFix not found — install it above, or use Browse if it's in a non-default location.";
        }
    }

    [RelayCommand]
    private void Close() => CloseCallback?.Invoke();

    [RelayCommand]
    private void OpenAstapWebsite()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName        = "https://www.hnsky.org/astap.htm",
                UseShellExecute = true,
            });
        }
        catch { /* best-effort */ }
    }

    [RelayCommand]
    private void OpenStarFixWebsite()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName        = "https://github.com/ArtTrail/StarFix/releases/latest",
                UseShellExecute = true,
            });
        }
        catch { /* best-effort */ }
    }

    [RelayCommand]
    private void OpenNextAstroWebsite()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName        = "https://nextastro.org",
                UseShellExecute = true,
            });
        }
        catch { /* best-effort */ }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void RefreshCatalogStatus()
    {
        // Use explicit catalog dir if set, otherwise fall back to exe's directory
        var dir = string.IsNullOrWhiteSpace(AstapCatalogDir) ? AstapExePath : AstapCatalogDir;
        CatalogStatus = PlateSolveService.CheckAstapCatalog(dir, isCatalogDir: !string.IsNullOrWhiteSpace(AstapCatalogDir));
    }

    public void LoadFromConfig(string solver, string astapPath, string catalogDir, int searchRadius, int downsample, bool solveAllFrames = false, string starFixPath = "", string fallbackSolver = "None")
    {
        fallbackSolver   = PlateSolveService.SolverLabel(fallbackSolver);
        _savedFallback   = fallbackSolver;
        StarFixExePath   = starFixPath;   // set before UseStarFix so detection reflects the saved path, not a fresh registry lookup
        UseAstap         = solver == "ASTAP";
        UseNextAstro     = solver == "NextAstro";
        UseStarFix       = solver == "StarFix" && StarFixSupported;   // no StarFix build for this computer — fall back below
        UseStarFixOnline = solver == StarFixOnlineService.Key;
        UseAstrometryNet = !UseAstap && !UseNextAstro && !UseStarFix && !UseStarFixOnline;
        AstapExePath     = astapPath;
        AstapCatalogDir  = catalogDir;
        SearchRadius     = searchRadius;
        Downsample       = downsample;
        SolveAllFrames   = solveAllFrames;
        RefreshCatalogStatus();
        if (UseStarFix && IsStarFixInstalled) StarFixStatus = "✓  StarFix found";
        RefreshStarFixOnlineStatus();
        SelectedFallback = fallbackSolver;
        RefreshFallbackChoices();
    }

    /// <summary>
    /// Detects whether the installed EXOTIC is 4.3.2 or later, the versions that contain
    /// NextAstroPlateSolution, and enables/disables the NextAstro option accordingly. If a
    /// previously-saved config had NextAstro selected but it's no longer supported (e.g. the
    /// user reinstalled stable EXOTIC since last saving), falls back to Astrometry.net rather
    /// than leaving an unusable solver selected.
    /// </summary>
    /// <param name="activeEnvironmentPythonExePath">
    /// The python.exe of whichever environment (Stable or Pre-release) is currently active
    /// in Setup, per <c>ExoticSetupViewModel.ActiveEnvironmentName</c>. NextAstro only exists
    /// in the Pre-release build, so this must reflect the actual selected environment rather
    /// than whatever generic Python <see cref="ExoticInstallService.FindPythonAsync"/> happens
    /// to find on the system (v2.8.0's multi-environment install means that's frequently the
    /// Stable environment even while Pre-release is the one selected/in use). Falls back to
    /// FindPythonAsync only when no active-environment path is available (e.g. pre-2.8.0 config).
    /// </param>
    public async Task CheckNextAstroSupportAsync(string? activeEnvironmentPythonExePath = null)
    {
        try
        {
            var pythonExe = !string.IsNullOrWhiteSpace(activeEnvironmentPythonExePath)
                ? activeEnvironmentPythonExePath
                : (await ExoticInstallService.FindPythonAsync())?.ExePath;
            var version = pythonExe is not null
                ? await ExoticInstallService.GetExoticVersionAsync(pythonExe)
                : null;
            IsNextAstroSupported = ExoticRuntimeService.HasPrereleaseFeatures(version);
        }
        catch
        {
            IsNextAstroSupported = false;
        }

        if (!IsNextAstroSupported && UseNextAstro)
        {
            UseNextAstro     = false;
            UseAstrometryNet = true;
        }
    }
}
