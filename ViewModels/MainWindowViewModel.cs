using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TransitLab;
using TransitLab.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TransitLab.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    public string Version { get; } = AppInfo.Version;
    public string Title   { get; } = $"TransitLab  v{AppInfo.Version}";

    public ExoticSetupViewModel     ExoticSetup     { get; } = new();
    public MObsViewModel            MObs            { get; } = new();
    public ObservationViewModel     Observation     { get; } = new();
    public EquipmentTargetViewModel EquipmentTarget { get; } = new();
    public FrameAnalysisViewModel   FrameAnalysis   { get; } = new();
    public TransitViewModel         Transit         { get; } = new();
    public ResultsViewModel         Results         { get; } = new();
    public FieldScanViewModel       FieldScan       { get; } = new();
    public HistoryViewModel         History         { get; } = new();
    public ArchiveViewModel         Archive         { get; } = new();   // issue #100
    public AutomationViewModel      Automation      { get; } = new();

    /// <summary>Wired by MainWindow.axaml.cs to play the completion sound.</summary>
    public Action<string, string>? PlaySoundAction { get; set; }

    /// <summary>Wired by MainWindow.axaml.cs to play a Device Connect/Disconnect status sound.</summary>
    public Action<bool>? PlayStatusSoundAction { get; set; }

    /// <summary>Which preset (or "Custom…"/"None") to play when results appear.</summary>
    public string CompletionSound
    {
        get => _cfg.CompletionSound;
        set { _cfg.CompletionSound = value; ConfigService.Save(_cfg); }
    }

    /// <summary>Path to the user's custom sound file (used only when CompletionSound == "Custom…").</summary>
    public string CompletionSoundPath
    {
        get => _cfg.CompletionSoundPath;
        set { _cfg.CompletionSoundPath = value; ConfigService.Save(_cfg); }
    }

    public bool StatusAlertsEnabled
    {
        get => _cfg.StatusAlertsEnabled;
        set { _cfg.StatusAlertsEnabled = value; ConfigService.Save(_cfg); }
    }

    // ── Advanced EXOTIC options (Settings → Advanced) ───────────────────────────
    // The Advanced window loads/applies the whole option set via AdvancedSettingsViewModel
    // LoadFrom/ApplyTo against this config, then saves once (v2.10.4, issue #88).
    public AppConfig AdvancedConfig => _cfg;
    public void SaveAdvancedConfig() => ConfigService.Save(_cfg);

    // The four CLI switches below only exist in the EXOTIC 4.3.2 pre-release dev build.
    // LaunchExoticAsync only appends them when the active runtime resolves to that build,
    // so these can be freely toggled on even while Stable is active — they're just ignored.
    public bool NonInteractiveRun
    {
        get => _cfg.NonInteractiveRun;
        set { _cfg.NonInteractiveRun = value; ConfigService.Save(_cfg); }
    }

    public bool UseNextAstroVariabilityServer
    {
        get => _cfg.UseNextAstroVariabilityServer;
        set { _cfg.UseNextAstroVariabilityServer = value; ConfigService.Save(_cfg); }
    }

    public int? MultiprocessTransformations
    {
        get => _cfg.MultiprocessTransformations;
        set { _cfg.MultiprocessTransformations = value; ConfigService.Save(_cfg); }
    }

    public int? MultiprocessLightcurveFits
    {
        get => _cfg.MultiprocessLightcurveFits;
        set { _cfg.MultiprocessLightcurveFits = value; ConfigService.Save(_cfg); }
    }

    public bool UseEnsemblePhotometry
    {
        get => _cfg.UseEnsemblePhotometry;
        set { _cfg.UseEnsemblePhotometry = value; ConfigService.Save(_cfg); }
    }

    public bool UseExactlyTheCompsProvided
    {
        get => _cfg.UseExactlyTheCompsProvided;
        set { _cfg.UseExactlyTheCompsProvided = value; ConfigService.Save(_cfg); }
    }

    public bool AllowPartialComparisonEnsemble
    {
        get => _cfg.AllowPartialComparisonEnsemble;
        set { _cfg.AllowPartialComparisonEnsemble = value; ConfigService.Save(_cfg); }
    }

    public bool ShowTipsAtStartup
    {
        get => _cfg.ShowTipsAtStartup;
        set { _cfg.ShowTipsAtStartup = value; ConfigService.Save(_cfg); }
    }

    public int NextTipIndex
    {
        get => _cfg.NextTipIndex;
        set { _cfg.NextTipIndex = value; ConfigService.Save(_cfg); }
    }

    public string LastSeenWhatsNewVersion
    {
        get => _cfg.LastSeenWhatsNewVersion;
        set { _cfg.LastSeenWhatsNewVersion = value; ConfigService.Save(_cfg); }
    }

    /// <summary>Last folder used to save a diagnostics log — tracked independently of the Data tab's directories.</summary>
    public string LastDiagnosticsLogDir
    {
        get => _cfg.LastDiagnosticsLogDir;
        set { _cfg.LastDiagnosticsLogDir = value; ConfigService.Save(_cfg); }
    }

    public bool SuppressStellarVariabilityWarning
    {
        get => _cfg.SuppressStellarVariabilityWarning;
        set
        {
            _cfg.SuppressStellarVariabilityWarning = value;
            ConfigService.Save(_cfg);
            EquipmentTarget.SuppressStellarVariabilityWarning = value;
        }
    }

    /// <summary>Maximum comp stars for the Stone / VSP + Stone pipeline (1–25, default 10).</summary>
    public int MaxCompStars
    {
        get => _cfg.MaxCompStars;
        set
        {
            _cfg.MaxCompStars = Math.Clamp(value, 1, 25);
            ConfigService.Save(_cfg);
            EquipmentTarget.MaxCompStars = _cfg.MaxCompStars;
        }
    }

    // Injected by MainWindow code-behind
    public Func<string, string, Task<string?>>?  SaveFilePickerFunc      { get; set; }
    public Func<string, Task<string?>>?           OpenFilePickerFunc      { get; set; }
    public Func<string, Task<string?>>?           OpenAavsoFilePickerFunc { get; set; }
    public Func<string, Task<string?>>?           BrowseExoticFunc        { get; set; }
    public Action<int>?                           SelectTabFunc           { get; set; }
    public Func<string, string, Task>?            ShowErrorFunc           { get; set; }
    public Func<string, string, Task<bool>>?      ShowConfirmFunc         { get; set; }
    public Func<Task<string?>>?                   BrowseUpdateFolderFunc  { get; set; }
    public Func<string, string, Task>?            ShowInfoFunc            { get; set; }
    /// <summary>Opens the live debayer session-log popup over the GUI (wired in code-behind).</summary>
    public Action?                                ShowDebayerProgressFunc { get; set; }
    /// <summary>Tells the open debayer popup the pass finished (enables its OK button).</summary>
    public Action<string>?                        DebayerCompleteFunc     { get; set; }
    /// <summary>Closes the main window through its normal Closing path (SaveOnExit still runs) — used as a fallback if the installer's own close-and-reinstall doesn't complete promptly during self-update.</summary>
    public Action?                                RequestAppExitAction    { get; set; }

    // ── Update checker ────────────────────────────────────────────────────────
    [ObservableProperty] private bool   _isUpdateAvailable   = false;
    [ObservableProperty] private bool   _isUpdateDownloading = false;
    [ObservableProperty] private bool   _isUpdateDone        = false;
    [ObservableProperty] private bool   _canSelfUpdate       = false;
    [ObservableProperty] private string _updateVersionText   = "";
    [ObservableProperty] private string _updateStatusText    = "";
    [ObservableProperty] private double _updateProgress      = 0;

    private UpdateInfo? _pendingUpdate;
    private UpdateInfo? _pendingInstallerUpdate;
    private System.Threading.Timer? _dailyUpdateCheckTimer;
    private DateTime _lastAutoUpdateCheckUtcDate;

    public async Task RunStartupUpdateCheckAsync()
    {
        _lastAutoUpdateCheckUtcDate = DateTime.UtcNow.Date;
        await RunAutomaticUpdateCheckAsync();
        StartDailyUpdateCheckTimer();
    }

    // Polls every 30 minutes rather than trying to fire a single timer exactly at 00:00 UTC —
    // a long-lived periodic Timer drifts and doesn't reliably survive sleep/resume, but a poll
    // that just asks "has the UTC calendar date changed since the last automatic check?" is
    // robust to both and still lands within 30 minutes of midnight, for a user who leaves
    // TransitLab open indefinitely.
    private void StartDailyUpdateCheckTimer()
    {
        var interval = TimeSpan.FromMinutes(30);
        _dailyUpdateCheckTimer = new System.Threading.Timer(_ =>
        {
            if (DateTime.UtcNow.Date <= _lastAutoUpdateCheckUtcDate) return;
            _lastAutoUpdateCheckUtcDate = DateTime.UtcNow.Date;
            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                await RunAutomaticUpdateCheckAsync();
                await CheckExoticPrereleaseAsync();
            });
        }, null, interval, interval);
    }

    // Shared by the launch-time check and the daily re-check — both are silent when there's
    // nothing new or when the user already clicked Skip for this exact version (persisted in
    // config, since "Skip" means "don't ask about this version again," not "not right now").
    // The manual Check for Updates button (below) deliberately does NOT consult the skipped
    // version, and does report "up to date" — an explicit ask should always tell the truth.
    private async Task RunAutomaticUpdateCheckAsync()
    {
        var info = await UpdateService.CheckAsync(Version);
        if (info is null || info.Version == _cfg.SkippedUpdateVersion) return;

        _pendingUpdate      = info;
        UpdateVersionText   = $"TransitLab v{info.Version} is available";
        IsUpdateDone        = false;
        IsUpdateAvailable   = true;

        await CheckSelfUpdateAsync();
    }

    // Only offered when this copy can be updated in place (an Inno-managed install on Windows, a
    // TransitLab.app on a Mac, any Linux folder) AND the latest release has the file this system
    // installs from: the Windows installer, the DMG for this Mac's processor, the Linux tar.gz (#125).
    private async Task CheckSelfUpdateAsync()
    {
        _pendingInstallerUpdate = null;
        CanSelfUpdate = false;
        if (!UpdateService.IsSelfUpdateCapable()) return;

        var installerInfo = await UpdateService.CheckInstallerAsync(Version);
        if (installerInfo is null || installerInfo.DownloadUrl.Length == 0) return;

        _pendingInstallerUpdate = installerInfo;
        CanSelfUpdate = true;
    }

    // Set while Update Now downloads and unpacks (UpdateInstaller.PrepareAsync), which runs off the UI thread, so
    // the window can be closed meanwhile. Closing then stops the update first (StopUpdateBeforeClosing).
    private CancellationTokenSource? _updateCts;
    private bool _closeAfterUpdate;

    /// <summary>For the window's Closing: while Update Now is downloading or unpacking, stop it and return true (the
    /// window stays open until the update has cleaned up: the download deleted, a mounted DMG detached; then it
    /// closes). Else false.</summary>
    public bool StopUpdateBeforeClosing()
    {
        // A second close while it stops goes ahead: unpacking (hdiutil, ditto, tar) can't be stopped part way, and
        // if it hangs the window must still close.
        if (_updateCts is null || _closeAfterUpdate) return false;
        _closeAfterUpdate = true;
        SessionLogService.Write("[Update] Window closed during Update Now: stopping the update first");
        UpdateStatusText = "Stopping the update — TransitLab closes when it has cleaned up…";
        _updateCts.Cancel();
        return true;
    }

    [RelayCommand]
    private async Task SelfUpdateNowAsync()
    {
        SessionLogService.Write("[Update] User clicked Update Now (self-update)");
        if (_pendingInstallerUpdate is null || await SelfUpdateMustWaitAsync()) return;
        var update = _pendingInstallerUpdate;

        IsUpdateAvailable   = false;
        IsUpdateDownloading = true;
        UpdateStatusText    = "Downloading update…";

        var progress = new Progress<(long done, long total)>(t =>
        {
            if (t.total > 0)
            {
                UpdateProgress   = (double)t.done / t.total * 100;
                UpdateStatusText = $"Downloading update… {t.done / 1_048_576.0:F1} MB / {t.total / 1_048_576.0:F1} MB";
            }
        });
        // Downloads it, checks that the offline TransitLab release key signed it and that it is the TransitLab version
        // announced, and on macOS/Linux unpacks it (UpdateInstaller). Nothing is installed if a check fails, so a
        // tampered or replaced release file can't be installed.
        UpdateOutcome outcome;
        // Off the UI thread: checking the folder, hashing the download and unpacking it (hdiutil, ditto, tar) block.
        _updateCts = new CancellationTokenSource();
        var ct = _updateCts.Token;
        try { outcome = await Task.Run(() => UpdateInstaller.PrepareAsync(update, progress, ct: ct)); }
        catch (Exception ex) { outcome = new UpdateOutcome(false, ex.Message); }
        finally { _updateCts.Dispose(); _updateCts = null; }
        if (_closeAfterUpdate)
        {
            UpdateInstaller.Discard(outcome);   // a refused one has already been removed
            SessionLogService.Write("[Update] Update stopped; closing");
            // The update banner is back as it was, in case the close is cancelled after all (a question about a
            // run in progress, answered Cancel).
            _closeAfterUpdate   = false;
            IsUpdateDownloading = false;
            IsUpdateAvailable   = true;
            UpdateStatusText    = "";
            RequestAppExitAction?.Invoke();
            return;
        }
        if (!outcome.Ok)
        {
            SessionLogService.Write($"[Update] {update.AssetName} not installed: {outcome.Reason}");
            UpdateStatusText    = $"Update not installed: {outcome.Reason}. Download it from TransitLab's releases page on GitHub instead.";
            IsUpdateDownloading = false;
            IsUpdateDone        = true;
            return;
        }
        SessionLogService.Write($"[Update] {update.AssetName}: signature and version checked.");

        if (!await CanInstallUpdateAsync()) { UpdateInstaller.Discard(outcome); return; }

        UpdateStatusText = "Installing update — TransitLab will close and reopen automatically…";
        if (outcome.InstallerPath is not null)
        {
            SessionLogService.Write($"[Update] Launching silent installer: {outcome.InstallerPath}");
            try { UpdateService.LaunchSilentInstall(outcome.InstallerPath); }
            catch (Exception ex)
            {
                UpdateInstaller.Discard(outcome);
                SessionLogService.Write($"[Update] Self-update failed: {ex.Message}");
                UpdateStatusText    = $"Update failed: {ex.Message}";
                IsUpdateDownloading = false;
                IsUpdateDone        = true;
                return;
            }

            // The installer's Restart Manager-based CloseApplications should close this window
            // on its own once it detects the file lock on TransitLab.exe. This is a fallback in
            // case that doesn't happen promptly, so the update never gets stuck with two
            // processes running.
            await Task.Delay(TimeSpan.FromSeconds(5));
            RequestAppExitAction?.Invoke();
            return;
        }

        // macOS/Linux: the script waits for TransitLab to quit, swaps in the new copy and opens it again.
        try { await Task.Run(() => UpdateInstaller.StartRestartScript(outcome.RestartScript!)); }
        catch (Exception ex)
        {
            // After a timeout the script may still start: mark the update cancelled so it installs nothing and
            // cleans up, instead of deleting files it may be using.
            if (ex is TimeoutException) UpdateInstaller.Cancel(outcome);
            else UpdateInstaller.Discard(outcome);
            SessionLogService.Write($"[Update] Could not start the install step: {ex}");
            UpdateStatusText    = $"Update not installed: {ex.Message}. Download it from TransitLab's releases page on GitHub instead.";
            IsUpdateDownloading = false;
            IsUpdateDone        = true;
            return;
        }
        SessionLogService.Write($"[Update] Restarting to install (log: {UpdateInstaller.LogPath}).");
        RequestAppExitAction?.Invoke();
    }

    // A run may have started during the download. Leave Update Now available for another try.
    private async Task<bool> CanInstallUpdateAsync()
    {
        if (!await SelfUpdateMustWaitAsync()) return true;
        IsUpdateDownloading = false;
        IsUpdateAvailable   = true;
        return false;
    }

    /// <summary>True, and the user is told why, when TransitLab can't be updated now: the installer closes
    /// it, which would stop EXOTIC or the Archive tab.</summary>
    private async Task<bool> SelfUpdateMustWaitAsync()
    {
        const string why = "The update closes TransitLab, which would stop it. Let it finish or cancel it, then click Update Now again.";
        if (await MustWaitForRunAsync(why)) return true;
        if (!Archive.IsRunning) return false;
        if (ShowInfoFunc is not null) await ShowInfoFunc("The Archive Tab Is Still Working", why);
        return true;
    }

    [RelayCommand]
    private void SkipUpdate()
    {
        SessionLogService.Write($"[Update] User clicked Skip Update for v{_pendingUpdate?.Version}");
        if (_pendingUpdate is not null)
        {
            _cfg.SkippedUpdateVersion = _pendingUpdate.Version;
            ConfigService.Save(_cfg);
        }
        IsUpdateAvailable = false;
    }

    [RelayCommand]
    private async Task DownloadUpdate()
    {
        SessionLogService.Write("[Update] User clicked Download Update");
        if (_pendingUpdate is null) return;
        if (_pendingUpdate.DownloadUrl.Length == 0)
        {
            // The release has no file for this system: its page has what there is.
            SessionLogService.Write($"[Update] No {_pendingUpdate.AssetName} in the release; opening the release page");
            IsUpdateAvailable = false;
            OpenUrlAction(_pendingUpdate.ReleasePageUrl ?? "https://github.com/ArtTrail/TransitLab/releases/latest");
            return;
        }
        if (BrowseUpdateFolderFunc is null) return;

        var folder = await BrowseUpdateFolderFunc();
        if (folder is null) return;

        var destPath = System.IO.Path.Combine(folder, _pendingUpdate.AssetName);
        IsUpdateAvailable   = false;
        IsUpdateDownloading = true;
        UpdateStatusText    = "Downloading…";

        try
        {
            var progress = new Progress<(long done, long total)>(t =>
            {
                if (t.total > 0)
                {
                    UpdateProgress   = (double)t.done / t.total * 100;
                    UpdateStatusText = $"Downloading… {t.done / 1_048_576.0:F1} MB / {t.total / 1_048_576.0:F1} MB";
                }
            });
            await ExoticInstallService.DownloadFileAsync(_pendingUpdate.DownloadUrl, destPath, progress, default);
            UpdateStatusText    = $"Downloaded to {destPath} — " + (OperatingSystem.IsWindows() ? "extract it to update."
                                  : OperatingSystem.IsMacOS() ? "open it and drag TransitLab to Applications to update." : "unpack it to update.");
            IsUpdateDownloading = false;
            IsUpdateDone        = true;
        }
        catch (Exception ex)
        {
            UpdateStatusText    = $"Download failed: {ex.Message}";
            IsUpdateDownloading = false;
            IsUpdateDone        = true;
        }
    }

    [RelayCommand]
    private void DismissUpdateDone() => IsUpdateDone = false;

    /// <summary>Opens a web page in the browser; tests replace it.</summary>
    internal Action<string> OpenUrlAction { get; set; } = OpenUrl;

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { SessionLogService.Write($"[Update] Could not open {url}: {ex.Message}"); }
    }

    [RelayCommand]
    private async Task CheckForUpdates()
    {
        SessionLogService.Write("[Update] User clicked Check for Updates");
        var info = await UpdateService.CheckAsync(Version);
        if (info is null)
        {
            if (ShowInfoFunc is not null)
                await ShowInfoFunc("Check for Updates", "TransitLab is up to date.");
            return;
        }
        _pendingUpdate    = info;
        UpdateVersionText = $"TransitLab v{info.Version} is available";
        IsUpdateDone      = false;
        IsUpdateAvailable = true;

        await CheckSelfUpdateAsync();
    }

    // Set true while RunAutomationSequenceAsync is running — suppresses all confirm dialogs
    private bool _isAutomationRunning = false;

    // Recent Sessions
    public ObservableCollection<SessionRecord> RecentSessions { get; } = new();

    // EXOTIC process state
    [ObservableProperty] private bool   isExoticRunning = false;
    [ObservableProperty] private string exoticStatusText = "";

    // True while EXOTIC is not running AND FITS header has been read (or no FitsDir set yet)
    public bool CanSaveAndRun => !IsExoticRunning && !Observation.FitsDirNeedsHeaderRead && !Observation.IsDebayering;

    // Quick Look (-ql) only exists in the EXOTIC 4.3.2 pre-release dev build — same detection
    // pattern as PlateSolveSetupViewModel.IsNextAstroSupported. Defaults to false (button
    // greyed out) until RefreshPrereleaseGatingAsync confirms the active environment.
    [ObservableProperty] private bool _isPrereleaseActive = false;
    public bool CanQuickLook => CanSaveAndRun && IsPrereleaseActive;
    public string QuickLookRequirementNote { get; } =
        "⚠  Requires the EXOTIC 4.3.2 pre-release dev build — install via Tools → Python & EXOTIC Setup → Pre-release / Development Build, then select it as the active environment.";
    public string QuickLookTooltip => IsPrereleaseActive
        ? "Runs a fast least-squares fit instead of the full posterior inference — no AAVSO report is produced."
        : QuickLookRequirementNote;

    partial void OnIsExoticRunningChanged(bool value)
    {
        if (value) _runFolders = FormFolders();
        OnPropertyChanged(nameof(CanSaveAndRun));
        OnPropertyChanged(nameof(CanQuickLook));
    }

    partial void OnIsPrereleaseActiveChanged(bool value)
    {
        EquipmentTarget.ExoticIsPrerelease = value;   // its CV and CBB ranges differ (#122)
        OnPropertyChanged(nameof(CanQuickLook));
        OnPropertyChanged(nameof(QuickLookTooltip));
    }

    // ── EXOTIC pre-release update notice (issue #96) ─────────────────────────
    [ObservableProperty] private bool   _isExoticPrereleaseNoticeVisible;
    [ObservableProperty] private string _exoticPrereleaseNoticeText = "";
    private string? _activeExoticVersion;
    private string  _exoticPrereleaseNoticeSha = "";
    private int     _exoticPrereleaseCheckRunning;

    /// <summary>Set by the main window: opens Python &amp; EXOTIC Setup and reinstalls the pre-release from its branch.</summary>
    public Func<Task>? UpdateExoticPrereleaseFunc { get; set; }

    /// <summary>
    /// When the active environment is the EXOTIC 4.3.2 pre-release from the pinned branch, checks
    /// at most once a day (and again after the installed version changes) whether it is behind
    /// the branch, and shows a notice if so. Silent on Stable and on any failure (logged).
    /// </summary>
    private async Task CheckExoticPrereleaseAsync()
    {
        var version = _activeExoticVersion;
        if (!ExoticPrereleaseCheckService.IsPrerelease(version)) { IsExoticPrereleaseNoticeVisible = false; return; }

        var pre = _cfg.ExoticEnvironments.FirstOrDefault(e => e.Name == "Pre-release");
        var src = pre?.SourceBranchUrl;
        if (!string.IsNullOrWhiteSpace(src) &&
            !src.TrimEnd('/').EndsWith("@" + ExoticInstallService.PrereleaseBranchName, StringComparison.OrdinalIgnoreCase))
        {
            SessionLogService.Write($"[EXOTIC pre-release] Update check skipped — installed from another branch ({src}).");
            return;
        }

        var now = DateTime.UtcNow;
        if (_cfg.ExoticPrereleaseLastCheckUtc?.Date == now.Date && _cfg.ExoticPrereleaseLastCheckedVersion == version) return;
        if (Interlocked.Exchange(ref _exoticPrereleaseCheckRunning, 1) == 1) return;
        try
        {
            var r = await ExoticPrereleaseCheckService.CheckAsync(version);
            SessionLogService.Write($"[EXOTIC pre-release] Installed {version}; branch HEAD {r.HeadShort}: {r.State}" +
                                    (r.State == ExoticPrereleaseCheckService.State.Behind ? $", {r.CommitsBehind} commits behind" : "") +
                                    (r.Message.Length > 0 ? $" ({r.Message})" : ""));
            if (r.State == ExoticPrereleaseCheckService.State.CouldNotCheck) return;   // try again next time

            _cfg.ExoticPrereleaseLastCheckUtc       = now;
            _cfg.ExoticPrereleaseLastCheckedVersion = version!;
            ConfigService.Save(_cfg);

            if (r.State == ExoticPrereleaseCheckService.State.Behind && r.HeadSha != _cfg.ExoticPrereleaseDismissedSha)
            {
                _exoticPrereleaseNoticeSha       = r.HeadSha;
                ExoticPrereleaseNoticeText       = ExoticPrereleaseCheckService.Describe(r) + " Update?";
                IsExoticPrereleaseNoticeVisible  = true;
            }
            else IsExoticPrereleaseNoticeVisible = false;
        }
        catch (Exception ex) { SessionLogService.Write($"[EXOTIC pre-release] Update check failed: {ex.Message}"); }
        finally { Interlocked.Exchange(ref _exoticPrereleaseCheckRunning, 0); }
    }

    [RelayCommand]
    private async Task UpdateExoticPrereleaseAsync()
    {
        SessionLogService.Write("[EXOTIC pre-release] User clicked Update on the update notice.");
        if (await MustWaitForRunAsync("The update replaces files this run is using. Let the run finish or cancel it, then click Update again.")) return;
        HideExoticPrereleaseNotice();
        if (UpdateExoticPrereleaseFunc is not null) await UpdateExoticPrereleaseFunc();
    }

    [RelayCommand]
    private void DismissExoticPrereleaseVersion()
    {
        _cfg.ExoticPrereleaseDismissedSha = _exoticPrereleaseNoticeSha;
        ConfigService.Save(_cfg);
        IsExoticPrereleaseNoticeVisible = false;
        SessionLogService.Write($"[EXOTIC pre-release] Won't remind about branch HEAD {_exoticPrereleaseNoticeSha} again.");
    }

    [RelayCommand]
    private void HideExoticPrereleaseNotice() => IsExoticPrereleaseNoticeVisible = false;

    [RelayCommand]
    private void OpenExoticPrereleaseCommits()
    {
        try { Process.Start(new ProcessStartInfo(ExoticPrereleaseCheckService.CommitsUrl) { UseShellExecute = true }); }
        catch (Exception ex) { SessionLogService.Write($"[EXOTIC pre-release] Could not open {ExoticPrereleaseCheckService.CommitsUrl}: {ex.Message}"); }
    }

    /// <summary>
    /// Detects whether the active EXOTIC environment is 4.3.2 or later, development builds included,
    /// for gating Quick Look mode and the Advanced settings' CLI switches. Called at startup and
    /// whenever the active environment changes in Setup.
    /// </summary>
    private async Task RefreshPrereleaseGatingAsync()
    {
        try
        {
            var pythonExe = GetActiveEnvironmentPythonExePath();
            var version = !string.IsNullOrWhiteSpace(pythonExe)
                ? await ExoticInstallService.GetExoticVersionAsync(pythonExe)
                : null;
            IsPrereleaseActive = ExoticRuntimeService.HasPrereleaseFeatures(version);
            _activeExoticVersion = version;
        }
        catch
        {
            IsPrereleaseActive = false;
            _activeExoticVersion = null;
        }
        _ = CheckExoticPrereleaseAsync();

        if (IsPrereleaseActive && !_cfg.HasSeenWbomFeaturesAlert)
        {
            _cfg.HasSeenWbomFeaturesAlert = true;
            ConfigService.Save(_cfg);
            if (ShowInfoFunc is not null)
                await ShowInfoFunc("New in v2.9.1 — EXOTIC 4.3.2 Pre-Release Features",
                    "TransitLab detected the EXOTIC 4.3.2 pre-release dev build is active. Six new options unique to that build are now available:\n\n" +
                    "• Quick Look — a fast preliminary fit button next to Save & Run EXOTIC\n\n" +
                    "In Tools → Settings → Advanced:\n" +
                    "• Don't stop for questions\n" +
                    "• NextAstro variability server\n" +
                    "• Multiprocessing (frame alignment / light-curve fits)\n" +
                    "• Use ensemble photometry\n" +
                    "• Use exactly the comps provided\n\n" +
                    "Each has a [?] explaining what it does. This message only appears once.");
        }
    }

    private CancellationTokenSource? _exoticCts;
    private Process?                  _exoticProcess;
    private ExclusionSession?         _activeExclSession;
    private bool                      _ldtkCorruptionAlerted;
    // The two positions EXOTIC prints before "re-enter the pixel coordinates?", for this run.
    private (int X, int Y)?           _exoticInputXY, _exoticCalculatedXY;
    private bool                      _sawLdtkTracebackFrame;
    private bool                      _ldtkNetworkFailureDetected;
    private List<string>              _readyMasters = [];        // master frames this run took ready-made from a calibration folder
    private bool                      _runStarted;               // from the click on: it takes a moment until EXOTIC itself runs
    // what EXOTIC works on; set when it starts, because the next night can be picked meanwhile
    private string[]?                 _runFolders;
    // the user's Save Plots folder and the run's own, which ob.SaveDir holds for now
    private (string Own, string Run)? _saveDirs;
    // the form's values the run started with (#124)
    private RunValues? _run;

    /// <summary>The form's values when a run starts. EXOTIC reads only its inits file, but TransitLab
    /// answers its questions and fetches files for it while the form may already hold the next target.</summary>
    private sealed record RunValues(string FitsDir, string DarksDir, string FlatsDir, string BiasDir, string PlanetName,
        string SecondaryCode, string PmRa, string PmDec, string PixelScale,
        string Teff, string TeffPlus, string TeffMinus, string Logg, string LoggPlus, string LoggMinus,
        string Metallicity, string MetallicityPlus, string MetallicityMinus);

    private RunValues FormValues()
    {
        var (ob, et) = (Observation, EquipmentTarget);
        return new(ob.FitsDir ?? "", ob.DarksDir ?? "", ob.FlatsDir ?? "", ob.BiasDir ?? "", et.PlanetName ?? "",
            ob.SecondaryCode ?? "", et.PmRa, et.PmDec, et.PixelScale,
            et.Teff, et.TeffPlus, et.TeffMinus, et.Logg, et.LoggPlus, et.LoggMinus,
            et.Metallicity, et.MetallicityPlus, et.MetallicityMinus);
    }

    /// <summary>True while the form still holds the run's target and frames.</summary>
    private bool FormHoldsRun(RunValues run)
    {
        static bool Same(string a, string b)
        {
            (a, b) = (a.Trim(), b.Trim());
            if (a.Length == 0 || b.Length == 0) return a.Length == b.Length;
            try { return ArchiveService.SamePlace(ArchiveService.FullPath(a), ArchiveService.FullPath(b)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }   // a path typed half-way
        }
        return string.Equals((EquipmentTarget.PlanetName ?? "").Trim(), run.PlanetName.Trim(), StringComparison.OrdinalIgnoreCase)
            && Same(Observation.FitsDir ?? "", run.FitsDir);
    }

    private AppConfig _cfg;
    private string?   _detectedExoticVersion;
    private ExoticDebayerService.Plan? _exoticDebayerPlan;   // set only for the duration of one run

    public MainWindowViewModel()
    {
        _cfg = ConfigService.Load();
        Archive.InUseFunc = FindFolderUser;
        Observation.IsReadByRunFunc = folder => IsExoticRunning && (_runFolders ?? []).Any(d => !string.IsNullOrWhiteSpace(d)
            && ArchiveService.SamePlace(ArchiveService.FullPath(folder), ArchiveService.FullPath(d), orIn: true));
        Archive.Init(_cfg);
        FrameAnalysis.Init(_cfg);
        Observation.EquipmentTarget    = EquipmentTarget;
        Observation.ConfigSaveCallback = SaveObservationLists;
        ExoticSetup.ConfigSaveCallback = SaveExoticSetupLists;
        ExoticSetup.ActiveEnvironmentChanged = envName =>
        {
            SaveExoticSetupLists();
            _ = RefreshPrereleaseGatingAsync();
        };
        ExoticSetup.IsExoticRunningFunc = () => IsRunActive;
        ExoticSetup.PrereleaseInstalled = () =>
        {
            IsExoticPrereleaseNoticeVisible = false;
            _ = RefreshPrereleaseGatingAsync();
        };
        FrameAnalysis.FitsDirFunc      = () => Observation.FitsDir;
        FrameAnalysis.TargetNameFunc   = () =>
        {
            var hn = EquipmentTarget.HostStarName;
            return string.IsNullOrWhiteSpace(hn) ? EquipmentTarget.PlanetName : hn;
        };
        // The VSP Star field is populated by FrameAnalysisViewModel.ScanFiles() when images
        // are loaded, and follows when another target is looked up on the same images.
        EquipmentTarget.TargetNameChanged = FrameAnalysis.SuggestVspStar;

        // Wire transit visualizer to equipment target
        Transit.Connect(EquipmentTarget);

        // Wire sound notification when light curve results appear
        Results.LightCurveReadySound = () => { if (CompletionSound != "None") PlaySoundAction?.Invoke(CompletionSound, CompletionSoundPath); };

        // Wire operation status sounds (NEA fetch, plate solve, AAVSO comp fetch)
        EquipmentTarget.PlayStatusSoundAction = success => { if (StatusAlertsEnabled) PlayStatusSoundAction?.Invoke(success); };

        // Wire Cancel on the Results tab to the actual EXOTIC-cancelling logic here
        Results.CancelExoticAction = CancelExotic;

        // Stone pipeline settings
        EquipmentTarget.MaxCompStars  = _cfg.MaxCompStars;

        // Stellar Variability Only warning popup — restore "don't show again" setting
        EquipmentTarget.SuppressStellarVariabilityWarning = _cfg.SuppressStellarVariabilityWarning;

        // Stream Stone Method verbose log into the Results tab log window
        EquipmentTarget.CompLogAction = msg => AppendLog(msg);
        Observation.AutoScanAndGetFitsFunc = FrameAnalysis.ScanExcludeAndGetFirstAsync;
        Observation.CancelScanFunc         = FrameAnalysis.CancelScan;
        Observation.SelectTabFunc          = i => SelectTabFunc?.Invoke(i);
        // Live debayer session-log popup (forward to whatever the View wired at call time)
        Observation.ShowDebayerProgressAction = () => ShowDebayerProgressFunc?.Invoke();
        Observation.DebayerCompleteAction     = msg => DebayerCompleteFunc?.Invoke(msg);
        FrameAnalysis.EquipmentTarget = EquipmentTarget;
        FrameAnalysis.DarksDirFunc = () => Observation.DarksDir;
        FrameAnalysis.RefreshDarksAvailability();
        Observation.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ObservationViewModel.DarksDir))
                FrameAnalysis.RefreshDarksAvailability();
        };
        // Field Scan (#11): available once EXOTIC has made the target's light curve.
        FieldScan.BuildOptionsFunc = BuildFieldScanOptions;
        FieldScan.UpdateGate(Results.HasLightCurve, Results.IsExoticRunning);
        Results.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ResultsViewModel.HasLightCurve) or nameof(ResultsViewModel.IsExoticRunning))
                FieldScan.UpdateGate(Results.HasLightCurve, Results.IsExoticRunning);
        };
        EquipmentTarget.FitsDirFunc   = () => Observation.FitsDir;
        EquipmentTarget.GetFirstNonExcludedFitsFunc = FrameAnalysis.ScanExcludeAndGetFirstAsync;
        EquipmentTarget.GetExcludedPathsFunc        = FrameAnalysis.GetExcludedPaths;
        // Late-bound closures: ShowConfirmFunc may be assigned by the View after this
        // constructor runs, so forward to whatever it is at call time, not wiring time.
        Observation.ShowConfirmFunc = (title, msg) => ShowConfirmFunc?.Invoke(title, msg) ?? Task.FromResult(false);
        Observation.TriggerScanFramesFunc = () => FrameAnalysis.ScanAsync();
        MObs.UseDataCallback = (scienceDir, darksDir) =>
        {
            Observation.UseLights(scienceDir, darksDir);   // no stale bias/flats from a prior reduction (wrong camera/dimensions)
            Observation.SaveDir  = scienceDir;  // override parent-default; save plots into the science folder
            SelectTabFunc?.Invoke(0); // stay on Data=0
        };
        // Using other data ends what the user started on the previous target's frames: Fetch Comps always
        // (ResetStars), a plate solve unless it is of the new folder (ResetWcs). A run keeps its own folders
        // and goes on. An archive lookup and the frame scan end too, but they take seconds and start again
        // by themselves for the new night, so they aren't asked about (#116).
        MObs.WouldStopFunc = folder =>
            new[] { (EquipmentTarget.IsCompQuerying, "Fetch Comps"), (EquipmentTarget.IsSolvingOutside(folder), "the plate solve") }
                .Where(t => t.Item1).Select(t => t.Item2).ToList();
        MObs.ShowConfirmFunc = (title, text) => ShowConfirmFunc?.Invoke(title, text) ?? Task.FromResult(true);

        // Propagate FitsDirNeedsHeaderRead changes to CanSaveAndRun / CanQuickLook
        Observation.FitsDirNeedsHeaderReadChanged = () =>
        {
            OnPropertyChanged(nameof(CanSaveAndRun));
            OnPropertyChanged(nameof(CanQuickLook));
        };

        // Disable Save & Run / Quick Look while a debayer is in progress
        Observation.IsDebayeringChanged = () =>
        {
            OnPropertyChanged(nameof(CanSaveAndRun));
            OnPropertyChanged(nameof(CanQuickLook));
        };

        // Clear all session fields when the user browses a new FITS directory
        Observation.ClearSessionFieldsCallback = () => ClearPreviousNight();
        ApplyConfig(_cfg);
        RefreshRecentSessions();

        // Probe EXOTIC version asynchronously so the Results tab shows it immediately.
        if (!string.IsNullOrWhiteSpace(_cfg.PythonExePath))
            _ = ProbeAndSetExoticVersionAsync();
        _ = RefreshPrereleaseGatingAsync();

        // Wire Results callbacks
        Results.ObscodeFunc          = () => Observation.AavsoCode;
        Results.RecordSubmissionFunc = RecordSubmissionFromFinalParams;
        Results.ImmediatelyClearPasswordFunc = () =>
        {
            _cfg.AavsoPassword = "";
            _cfg.SavePassword  = false;
            ConfigService.Save(_cfg);
        };

        // Load and wire history persistence
        foreach (var h in HistoryService.Load()) History.Entries.Add(h);
        History.SaveHistoryFunc = entries => HistoryService.Save(entries);

        // Wire Setup wizard — when EXOTIC is found/installed, store the runtime paths
        ExoticSetup.PythonFoundCallback = pythonExe =>
        {
            _cfg.PythonExePath        = pythonExe;
            Observation.PythonExePath = pythonExe;
            ConfigService.Save(_cfg);
        };
        ExoticSetup.ExoticExeFoundCallback = exe =>
        {
            _cfg.ExoticExePath        = exe;
            Observation.ExoticExePath = exe;
            ConfigService.Save(_cfg);
        };

        // Plate Solve must check the same active multi-environment install that Check
        // System and Save & Run use, not the legacy shared base Python — otherwise it can
        // report "EXOTIC not found" after that install is only in an isolated Stable/
        // Pre-release venv the base Python never had EXOTIC installed into.
        Observation.ResolveActivePythonPathFunc = () =>
        {
            var activeEnv = _cfg.ExoticEnvironments.FirstOrDefault(e => e.Name == _cfg.ActiveEnvironmentName);
            return !string.IsNullOrWhiteSpace(activeEnv?.PythonExePath) ? activeEnv.PythonExePath : _cfg.PythonExePath;
        };
        // The same for the solves that start without Plate Solve: Retry, and Fetch Comps solving its
        // clearest frame when the folder's first frames already had a WCS.
        EquipmentTarget.ResolveExoticRuntimeFunc = Observation.ResolveExoticRuntimeAsync;

        // Wire automation sequence callback
        Automation.RunSequenceFunc = RunAutomationSequenceAsync;
    }

    // ── Config round-trip ─────────────────────────────────────────────────────

    /// <summary>
    /// Updates plate solver settings in the live ViewModels and optionally persists to config.json.
    /// Called from ApplyConfig (save=false) and from the Plate Solve Setup dialog (save=true).
    /// </summary>
    public void ApplyPlateSolverSettings(
        string solver, string astapPath, string catalogDir, int searchRadius, int downsample,
        bool solveAllFrames = false, string starFixPath = "", string fallbackSolver = "None", bool save = true)
    {
        _cfg.PlateSolver        = solver;
        _cfg.AstapExePath       = astapPath;
        _cfg.AstapCatalogDir    = catalogDir;
        _cfg.AstapSearchRadius  = searchRadius;
        _cfg.AstapDownsample    = downsample;
        _cfg.AstapSolveAllFrames = solveAllFrames;
        _cfg.StarFixExePath     = starFixPath;
        _cfg.PlateSolverFallback = fallbackSolver;

        var config = new PlateSolveService.SolverConfig(solver, astapPath, catalogDir, searchRadius, downsample, solveAllFrames,
                                                        StarFixExePath: starFixPath, FallbackSolver: fallbackSolver);
        EquipmentTarget.PlateSolverConfig  = config;
        EquipmentTarget.ActiveSolverLabel  = solver switch
        {
            "ASTAP"     => "Solver: ASTAP",
            "NextAstro" => "Solver: NextAstro",
            "StarFix"   => "Solver: StarFix",
            StarFixOnlineService.Key => "Solver: " + StarFixOnlineService.Label,
            _           => "Solver: Astrometry.net",
        } + (PlateSolveService.EffectiveFallback(config) is { } fb ? $"  (fallback: {PlateSolveService.SolverLabel(fb)})" : "");

        if (save) ConfigService.Save(_cfg);
    }

    /// <summary>
    /// Issue #133: asks the StarFix Online Solver for access for this installation and keeps the token.
    /// The installation ID is made the first time and kept, so asking again replaces a lost token.
    /// </summary>
    public async Task<StarFixOnlineService.Registration> RequestStarFixOnlineAccessAsync()
    {
        if (string.IsNullOrWhiteSpace(_cfg.StarFixOnlineInstallId))
        {
            _cfg.StarFixOnlineInstallId = Guid.NewGuid().ToString("N");
            ConfigService.Save(_cfg);
        }
        var r = await StarFixOnlineService.RegisterAsync(_cfg.StarFixOnlineInstallId);
        if (r.Ok)
        {
            _cfg.StarFixOnlineToken      = r.Token;
            _cfg.StarFixOnlineDailyQuota = r.DailyQuota;
            ConfigService.Save(_cfg);
            StarFixOnlineService.Token      = r.Token;
            StarFixOnlineService.DailyQuota = r.DailyQuota;
            SessionLogService.Write($"[PlateSolve/{StarFixOnlineService.Label}] Access granted for this installation ({r.DailyQuota} solves a day).");
        }
        else SessionLogService.Write($"[PlateSolve/{StarFixOnlineService.Label}] Access request refused: {r.Message}");
        return r;
    }

    /// <summary>Exposes current solver config for the Plate Solve Setup dialog.</summary>
    public (string Solver, string AstapPath, string CatalogDir, int SearchRadius, int Downsample, bool SolveAllFrames, string StarFixPath, string FallbackSolver) GetPlateSolverConfig()
        => (_cfg.PlateSolver, _cfg.AstapExePath, _cfg.AstapCatalogDir, _cfg.AstapSearchRadius, _cfg.AstapDownsample, _cfg.AstapSolveAllFrames, _cfg.StarFixExePath, _cfg.PlateSolverFallback);

    /// <summary>
    /// The python.exe of whichever environment (Stable or Pre-release) is currently active in
    /// Setup — same resolution used when naming Results folders and launching EXOTIC itself, so
    /// callers like the NextAstro support check in Plate Solve Setup see the same environment the
    /// app would actually use, rather than whatever generic Python happens to be found on the system.
    /// </summary>
    public string GetActiveEnvironmentPythonExePath()
    {
        var activeEnv = _cfg.ExoticEnvironments.FirstOrDefault(e => e.Name == _cfg.ActiveEnvironmentName);
        return !string.IsNullOrWhiteSpace(activeEnv?.PythonExePath)
            ? activeEnv.PythonExePath
            : _cfg.PythonExePath;
    }

    /// <summary>Persists the live Automation settings to config.json. Called from the Settings Save callback.</summary>
    public void SaveAutomationConfig()
    {
        _cfg.AutoMonitorFolder    = Automation.MonitorFolder;
        _cfg.AutoStartTime        = Automation.StartTime;
        ConfigService.Save(_cfg);
    }

    // ── Automation sequence ───────────────────────────────────────────────────

    /// <summary>
    /// Full automation sequence triggered when the monitor folder reaches file stability:
    /// clear darks → disable dark subtract → scan frames → auto-exclude flagged →
    /// read FITS header (→ plate solve → NEA → AAVSO comps) → auto-select target →
    /// fetch comp stars → Save &amp; Run EXOTIC.
    /// </summary>
    public async Task RunAutomationSequenceAsync()
    {
        _isAutomationRunning = true;
        EquipmentTarget.IsAutomationRunning = true;
        try
        {
        await RunAutomationSequenceInternalAsync();
        }
        finally
        {
            _isAutomationRunning = false;
            EquipmentTarget.IsAutomationRunning = false;
        }
    }

    private async Task RunAutomationSequenceInternalAsync()
    {
        SessionLogService.Write("[Automation] ── Sequence start ──");

        // 1. Set FITS directory from the monitored folder
        Observation.SkipOpenQuestion();
        if (!string.IsNullOrEmpty(Automation.MonitorFolder))
        {
            Observation.UseAutomationLights(Automation.MonitorFolder);
            SessionLogService.Write($"[Automation] FitsDir set to monitor folder: {Automation.MonitorFolder}");
        }

        // 2. Clear darks directory (images are pre-calibrated by FITS Calibrator)
        Observation.DarksDir = "";
        FrameAnalysis.IsDarkSubtract = false;
        SessionLogService.Write("[Automation] Cleared DarksDir, disabled dark subtract");

        // Raw color frames are debayered before the scan: the frames to leave out are found
        // among those that EXOTIC gets.
        Observation.UseDebayeredFrames();
        if (Observation.HasUnhandledOscData())
        {
            Automation.AutomationStatus = "Running sequence: debayering the color frames…";
            if (!await Observation.EnsureOscResolvedForRunAsync(autoProceed: true))
            {
                AbortAutomation($"raw one-shot-color frames were not debayered. {Observation.WhyNotDebayered}".TrimEnd());
                return;
            }
        }

        // Wait for any scan triggered by the IsDarkSubtract toggle to start and finish
        // (HandleDarkSubtractToggledAsync fires fire-and-forget and calls ScanFiles when
        // Frames.Count > 0, setting IsScanRunning=true before the explicit scan below runs)
        await Task.Delay(200);
        while (FrameAnalysis.IsScanRunning)
            await Task.Delay(100);

        // 3. Scan frames
        Automation.AutomationStatus = "Running sequence: scanning frames…";
        SessionLogService.Write("[Automation] Scanning frames…");
        await FrameAnalysis.ScanFilesCommand.ExecuteAsync(null);

        // Wait for Dispatcher.Post (Frames.Add + IsScanRunning=false) to flush on the UI thread
        while (FrameAnalysis.IsScanRunning)
            await Task.Delay(100);

        SessionLogService.Write($"[Automation] Scan complete — {FrameAnalysis.Frames.Count} frames found");

        // 4. Auto-exclude flagged frames
        FrameAnalysis.AutoExcludeFlaggedCommand.Execute(null);
        SessionLogService.Write($"[Automation] Auto-excluded flagged frames — {FrameAnalysis.FlaggedStatus}");

        int nonExcluded = FrameAnalysis.Frames.Count(f => !f.IsExcluded);
        SessionLogService.Write($"[Automation] {nonExcluded} non-excluded frames available for reduction");
        if (nonExcluded == 0)
        {
            Automation.AutomationStatus = "⚠  Sequence aborted — no usable frames after exclusion (check Flag Sigma setting)";
            SessionLogService.Write("[Automation] Sequence aborted — no non-excluded frames");
            return;
        }

        // 5. Read FITS header — clear stale RA/Dec first so the wait loop below cannot pass until
        //    NEA fetches fresh coordinates for this target (WCS is re-set synchronously inside
        //    ReadFitsHeader when FITS already carry WCS, so _wcsReady alone is not sufficient).
        EquipmentTarget.TargetRa  = "";
        EquipmentTarget.TargetDec = "";
        Automation.AutomationStatus = "Running sequence: reading FITS header…";
        SessionLogService.Write("[Automation] Reading FITS header…");
        await Observation.ReadFitsHeaderCommand.ExecuteAsync(null);

        // 6. Wait for plate solve AND NEA to both complete — IsAutoTargetEnabled is the signal
        //    (only becomes true when _wcsReady AND TargetRa/Dec are populated)
        Automation.AutomationStatus = "Running sequence: waiting for plate solve + NEA…";
        SessionLogService.Write("[Automation] Waiting for plate solve and NEA to complete…");

        const int plateSolveTimeoutSec = 300;  // without any progress: solving all frames of a night can take longer than that
        var progress = "";
        var since    = DateTime.Now;
        while (!EquipmentTarget.IsAutoTargetEnabled && DateTime.Now < since.AddSeconds(plateSolveTimeoutSec))
        {
            if (EquipmentTarget.PlateSolveStatus != progress) { progress = EquipmentTarget.PlateSolveStatus; since = DateTime.Now; }
            SessionLogService.Write($"[Automation] … plate solve/NEA still running — PS: {EquipmentTarget.PlateSolveStatus}  |  target: {EquipmentTarget.AutoTargetStatus}");
            Automation.AutomationStatus = $"Running sequence: {EquipmentTarget.PlateSolveStatus}";
            await Task.Delay(2000);
        }

        if (!EquipmentTarget.IsAutoTargetEnabled)
        {
            Automation.AutomationStatus = $"⚠  Sequence aborted — plate solve or NEA made no progress for {plateSolveTimeoutSec / 60} min  ({EquipmentTarget.AutoTargetStatus})";
            SessionLogService.Write($"[Automation] Sequence aborted — timeout waiting for IsAutoTargetEnabled. PS: {EquipmentTarget.PlateSolveStatus}  NEA: {EquipmentTarget.AutoTargetStatus}");
            return;
        }

        SessionLogService.Write($"[Automation] Plate solve + NEA complete — {EquipmentTarget.AutoTargetStatus}");

        // 7. Auto-select target star using WCS
        Automation.AutomationStatus = "Running sequence: auto-selecting target star…";
        SessionLogService.Write("[Automation] Auto-selecting target star…");
        await EquipmentTarget.AutoSelectTargetCommand.ExecuteAsync(null);
        SessionLogService.Write($"[Automation] Target select result: {EquipmentTarget.AutoTargetStatus}");

        if (string.IsNullOrEmpty(EquipmentTarget.TargetXY))
        {
            Automation.AutomationStatus = $"⚠  Sequence aborted — could not auto-select target star ({EquipmentTarget.AutoTargetStatus})";
            SessionLogService.Write("[Automation] Sequence aborted — TargetXY empty after auto-select");
            return;
        }

        // 8. Fetch comp stars — no longer auto-triggered; call explicitly and await completion.
        Automation.AutomationStatus = $"Running sequence: fetching comp stars ({EquipmentTarget.SelectedCompMethod})…";
        SessionLogService.Write($"[Automation] Fetching comp stars ({EquipmentTarget.SelectedCompMethod})…");
        await EquipmentTarget.FetchCompsCommand.ExecuteAsync(null);
        SessionLogService.Write($"[Automation] Comp fetch result: {EquipmentTarget.AavsoCompStatus}");

        // 9. Save & Run EXOTIC. From here on a folder that is chosen is the user's choice, for another run.
        while (IsRunActive)
        {
            Automation.AutomationStatus = "Running sequence: waiting for the EXOTIC run that is still on…";
            await Task.Delay(500);
        }
        EquipmentTarget.IsAutomationRunning = false;
        Automation.AutomationStatus = "Running sequence: launching EXOTIC…";
        SessionLogService.Write("[Automation] Triggering Save & Run EXOTIC…");
        await SaveAndRunCommand.ExecuteAsync(null);

        SessionLogService.Write("[Automation] ── Sequence complete ──");
    }

    /// <summary>An unattended run isn't started: the log and the Automation window say why.</summary>
    private void AbortAutomation(string reason)
    {
        SessionLogService.Write($"[Automation] Aborted — {reason}");
        Automation.AutomationStatus = $"⚠  Sequence aborted — {reason}";
    }

    private void SaveObservationLists()
    {
        _cfg.AavsoCode      = [.. Observation.LiveAavsoCodes];
        _cfg.SecondaryCodes = [.. Observation.LiveSecondaryCodes];
        _cfg.Observatories  = [.. Observation.LiveObservatories];
        ConfigService.Save(_cfg);
    }

    private void SaveExoticSetupLists()
    {
        _cfg.BranchUrls           = [.. ExoticSetup.LiveBranchUrls];
        _cfg.ExoticEnvironments   = ExoticSetup.SnapshotEnvironments();
        _cfg.ActiveEnvironmentName = ExoticSetup.ActiveEnvironmentName;
        ConfigService.Save(_cfg);
    }

    private void ApplyConfig(AppConfig cfg)
    {
        // Observer code collections
        Observation.LoadFromConfig(cfg.AavsoCode, cfg.SecondaryCodes, cfg.Observatories);
        ExoticSetup.LoadFromConfig(cfg.BranchUrls);
        ExoticSetup.LoadEnvironments(cfg.ExoticEnvironments, cfg.ActiveEnvironmentName);
        ExoticSetup.SeedPythonExe(cfg.PythonExePath);

        // EXOTIC runtime paths (used by reduction launch and plate solve)
        Observation.PythonExePath = cfg.PythonExePath;
        Observation.ExoticExePath = cfg.ExoticExePath;

        // Plate solver config
        StarFixOnlineService.Token      = cfg.StarFixOnlineToken ?? "";
        StarFixOnlineService.DailyQuota = cfg.StarFixOnlineDailyQuota;
        ApplyPlateSolverSettings(cfg.PlateSolver, cfg.AstapExePath, cfg.AstapCatalogDir, cfg.AstapSearchRadius, cfg.AstapDownsample, cfg.AstapSolveAllFrames, cfg.StarFixExePath, cfg.PlateSolverFallback, save: false);

        // Directories
        // SaveDirUserSet intentionally not restored — always start fresh so Save Plots
        // auto-follows the FITS directory parent at the start of each session.
        Observation.FitsDir        = cfg.LastUi.FitsDir;
        Observation.SaveDir        = cfg.LastUi.SaveDir;
        Observation.DarksDir  = cfg.LastUi.DarksDir;
        Observation.FlatsDir  = cfg.LastUi.FlatsDir;
        Observation.BiasDir   = cfg.LastUi.BiasDir;

        // Observer identity
        Observation.AavsoCode = cfg.LastUi.AavsoCode;

        // Equipment defaults
        // CameraType/Binning/Filter/CompMethod are all non-editable ComboBox SelectedItem
        // bindings — if a saved value doesn't match any entry in the current dropdown list
        // (corrupted config, or a value from an older version whose list has since changed),
        // the ComboBox coerces the bound property to null and that null gets persisted on
        // the next save, crashing every future launch during config restore. Coalesce to a
        // known-good default here so a bad saved value self-heals instead of propagating.
        EquipmentTarget.CameraType = cfg.LastUi.CameraType ?? "CCD";
        EquipmentTarget.Binning    = cfg.LastUi.Binning ?? "1x1";
        EquipmentTarget.Filter     = cfg.LastUi.Filter ?? "CV";
        EquipmentTarget.SetFilter(EquipmentTarget.Filter, cfg.LastUi.FilterMin, cfg.LastUi.FilterMax);
        EquipmentTarget.PixelScale        = cfg.LastUi.PixelScale;
        EquipmentTarget.Notes             = cfg.LastUi.Notes;
        // "Stone + VSP" was renamed to "VSP + Stone" (v2.8.0) to reflect that VSP stars
        // always fill first — remap an older saved config so it doesn't silently fail to
        // match any entry in the current CompMethods dropdown.
        EquipmentTarget.SelectedCompMethod = cfg.LastUi.CompMethod == "Stone + VSP"
            ? "VSP + Stone"
            : cfg.LastUi.CompMethod ?? "AAVSO VSP";

        // Session fields (ObsDate, lat/lon/elev, planet params, star coords) are not
        // restored — the user must re-read the FITS header to populate them each session.

        // MObs
        if (!string.IsNullOrEmpty(cfg.MobsDownloadDir))
            MObs.DownloadFolder = cfg.MobsDownloadDir;
        MObs.IsDefaultFolder  = cfg.MobsIsDefaultFolder;
        MObs.LookbackDays     = cfg.MobsLookbackDays;

        // Frame Analysis
        FrameAnalysis.FlagSigma = (decimal)cfg.FlagSigma;

        // Automation
        Automation.MonitorFolder    = cfg.AutoMonitorFolder;
        Automation.StartTime        = cfg.AutoStartTime;

        // Results / AAVSO credentials
        Results.AavsoUsername     = cfg.AavsoUsername;
        Results.SavePassword      = cfg.SavePassword;
        Results.AavsoPassword     = cfg.SavePassword ? cfg.AavsoPassword : "";
        Results.AutoAnswerPrompts = cfg.AutoAnswerPrompts;

        // Restore output file paths from the last session's SaveDir so the
        // Upload button is available without needing to re-run EXOTIC.
        // The light curve comes back too: Field Scan opens once there is one (#123).
        if (!string.IsNullOrEmpty(cfg.LastUi.SaveDir) && Directory.Exists(cfg.LastUi.SaveDir))
            ShowSavedResults(ResultsViewModel.LatestReportRun(cfg.LastUi.SaveDir), cfg.LastUi.SaveDir);
    }

    /// <summary>Shows a finished run's light curve and files after a restart or on reopening a
    /// session, as at the end of the run itself.</summary>
    private void ShowSavedResults(string runDir, string? aidDir = null)
    {
        bool svo = RunWasStellarVariabilityOnly(runDir);
        Results.ClearOutputImages();
        Results.LoadOutputImages(runDir, svo);
        Results.ScanOutputFiles(runDir, svo, aidDir);
    }

    /// <summary>Whether the run in this folder was stellar-variability-only, from the inits file it
    /// was started with; its plots are found differently.</summary>
    private static bool RunWasStellarVariabilityOnly(string runDir)
    {
        try
        {
            var inits = Directory.GetFiles(runDir, "inits_*.json").OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
            if (inits is null) return false;
            var op = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(inits))?["optional_info"]?["stellar_variability_only"];
            return op is not null && (op.ToString().Trim().ToLowerInvariant() is "true" or "y" or "yes" or "1");
        }
        catch (Exception) { return false; }
    }

    public void SaveOnExit()
    {
        // A run that is still on doesn't get to its own clean-up once the window is gone.
        if (IsExoticRunning) SessionLogService.Write("[Run] TransitLab closed during an EXOTIC run, which stops it.");
        StopExoticProcess();
        PutBackAfterRun();
        SnapshotToConfig();
        ConfigService.Save(_cfg);
    }

    /// <summary>
    /// Runs once at startup (fire-and-forget) to populate the EXOTIC version
    /// label in the Results tab without blocking the UI.
    /// </summary>
    private async Task ProbeAndSetExoticVersionAsync()
    {
        try
        {
            var ver = await ExoticInstallService.GetExoticVersionAsync(_cfg.PythonExePath!);
            if (ver is not null)
            {
                _detectedExoticVersion = ver;
                Results.ExoticVersion  = $"EXOTIC {ver}";
            }
        }
        catch { /* best-effort — version label stays at default */ }
    }

    private void SnapshotToConfig()
    {
        // Directories and stable equipment defaults are preserved across sessions.
        // All session-specific fields (date, lat/lon, planet params, star coords) are
        // intentionally NOT saved so the user must re-read the FITS header each session.
        _cfg.LastUi = new LastUi
        {
            // Directories
            FitsDir        = Observation.FitsDir,
            SaveDir        = OwnSaveDir,
            SaveDirUserSet = Observation.SaveDirUserSet,
            DarksDir  = Observation.DarksDir,
            FlatsDir  = Observation.FlatsDir,
            BiasDir   = Observation.BiasDir,

            // Observer identity
            AavsoCode = Observation.AavsoCode,

            // Equipment defaults (stable between sessions)
            CameraType = EquipmentTarget.CameraType,
            Binning    = EquipmentTarget.Binning,
            Filter     = EquipmentTarget.Filter,
            FilterMin  = EquipmentTarget.FilterMin,
            FilterMax  = EquipmentTarget.FilterMax,
            PixelScale   = EquipmentTarget.PixelScale,
            Notes        = EquipmentTarget.Notes,
            CompMethod   = EquipmentTarget.SelectedCompMethod,
        };

        _cfg.AavsoCode      = [.. Observation.LiveAavsoCodes];
        _cfg.SecondaryCodes = [.. Observation.LiveSecondaryCodes];
        _cfg.Observatories  = [.. Observation.LiveObservatories];
        _cfg.MobsDownloadDir       = MObs.DownloadFolder;
        _cfg.MobsIsDefaultFolder   = MObs.IsDefaultFolder;
        _cfg.MobsLookbackDays      = (int)MObs.LookbackDays;
        _cfg.FlagSigma             = (double)FrameAnalysis.FlagSigma;
        _cfg.AutoMonitorFolder    = Automation.MonitorFolder;
        _cfg.AutoStartTime        = Automation.StartTime;
        _cfg.AavsoUsername         = Results.AavsoUsername;
        _cfg.SavePassword          = Results.SavePassword;
        _cfg.AavsoPassword         = Results.SavePassword ? Results.AavsoPassword : "";
        _cfg.AutoAnswerPrompts     = Results.AutoAnswerPrompts;
    }

    // ── inits.json builder ────────────────────────────────────────────────────

    /// <summary>Trims a reported EXOTIC version like "4.3.2.dev98+g7dd88b98f.d20260724" down to "4.3.2".</summary>
    private static string ExoticVersionTag(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "unknown";
        var parts = version.Split('.');
        return parts.Length >= 3 ? string.Join(".", parts[0], parts[1], parts[2]) : version;
    }

    /// <summary>
    /// "{Target Name}_{Obs Date}_Results{n}_{ExoticVersion}" — n is the count of existing subfolders
    /// for this exact target+date already in baseDir, plus one, so repeat runs never overwrite
    /// each other's output. The counter runs across all EXOTIC versions together.
    /// </summary>
    private string BuildRunResultsDirName(string baseDir)
    {
        var planet  = string.IsNullOrWhiteSpace(EquipmentTarget.PlanetName) ? "Target" : EquipmentTarget.PlanetName.Trim();
        var obsDate = string.IsNullOrWhiteSpace(Observation.ObsDate) ? DateTime.Now.ToString("dd-MMM-yyyy").ToUpperInvariant() : Observation.ObsDate.Trim();
        var version = ExoticVersionTag(_detectedExoticVersion);

        static string Sanitize(string s)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s;
        }

        var prefix = Sanitize($"{planet}_{obsDate}_Results");
        int n = 1;
        if (Directory.Exists(baseDir))
            n = Directory.GetDirectories(baseDir)
                    .Count(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) + 1;

        return $"{prefix}{n}_{version}";
    }

    /// <summary>Extra fields needed only for a -pre (--prereduced) EXOTIC run, built from an imported AAVSO report.</summary>
    public record PreReducedExtras(
        string PreredFilePath, string FileTimeFormat, string FileUnits, double? Exposure,
        string? CompStarRa, string? CompStarDec, string? CompStarX, string? CompStarY);

    private JsonObject BuildInits(PreReducedExtras? preReduced = null)
    {
        static JsonNode? N(string s)  => string.IsNullOrWhiteSpace(s) ? null : JsonValue.Create(s);
        // For the fields that may stay blank: EXOTIC stops to ask about a null, but takes "" as blank.
        static JsonNode? Blank(string s) => JsonValue.Create(s?.Trim() ?? "");
        // InvariantCulture matters here: without it, double.TryParse uses the OS's current
        // locale, so a normal period-decimal value (e.g. from NEA) can silently fail to parse
        // — or worse, get mis-parsed via the wrong decimal/thousands separator — on a non-US
        // Windows locale, writing JSON null into inits.json with no visible error anywhere.
        static JsonNode? NF(string s) => NumericParseService.TryParse(s, out var d) ? JsonValue.Create(d) : null;
        // Send latitude and signed longitude in decimal degrees. EXOTIC 4.3.1 can misread
        // degrees, minutes and seconds. Leave an unsigned longitude as typed so EXOTIC
        // can ask for its sign.
        static JsonNode? Signed(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var text = s.Replace('\u00A0', ' ').Replace('\u202F', ' ').Trim();
            double d;
            if (text.IndexOfAny([':', ' ']) >= 0)
            {
                if (InitsReader.Sexagesimal(text) is not double degrees) return N(s);
                d = degrees;
            }
            else if (text.Contains('\'') || !NumericParseService.TryParse(text, out d)) return N(s);
            if (!double.IsFinite(d)) return N(s);
            d = Math.Round(d, 9);
            return JsonValue.Create(d == 0 ? "+0" : d.ToString("+0.#########;-0.#########", System.Globalization.CultureInfo.InvariantCulture));
        }
        static JsonNode? IfSigned(string s) => InitsReader.HasSign(s) ? Signed(s) : N(s);

        // EXOTIC asks for another folder, over and over, when one it is given holds no FITS files.
        var prerelease = ExoticRuntimeService.HasPrereleaseFeatures(_detectedExoticVersion);
        // A report that is fitted again has no frames: the folders on the form are another night's.
        bool hasFrames = preReduced is null;
        JsonNode? Calibration(string dir) => hasFrames && DebayerService.HasCalibrationFrames(dir, prerelease) ? JsonValue.Create(dir) : null;

        var et = EquipmentTarget;
        var ob = Observation;

        var pp = new JsonObject
        {
            ["Target Star RA"]  = NF(et.TargetRa),
            ["Target Star Dec"] = NF(et.TargetDec),
            ["Planet Name"]     = N(et.PlanetName),
            ["Host Star Name"]  = N(et.HostStarName),
            ["Orbital Period (days)"]           = NF(et.OrbitalPeriod),
            ["Orbital Period Uncertainty"]      = NF(et.OrbitalPeriodUnc),
            [InitsReader.LegacyMidTransitTimeKey]          = NF(et.MidTransitTime),   // the one name every EXOTIC reads
            ["Mid-Transit Time Uncertainty"]    = NF(et.MidTransitTimeUnc),
            ["Ratio of Planet to Stellar Radius (Rp/Rs)"]             = NF(et.RpRs),
            ["Ratio of Planet to Stellar Radius (Rp/Rs) Uncertainty"] = NF(et.RpRsUnc),
            ["Ratio of Distance to Stellar Radius (a/Rs)"]            = NF(et.ARs),
            // 0.1 default only alongside a typed a/Rs: when a/Rs is blank for NextAstro to fill,
            // its uncertainty must be blank too or NextAstro keeps 0.1 instead of its own width.
            ["Ratio of Distance to Stellar Radius (a/Rs) Uncertainty"]= string.IsNullOrWhiteSpace(et.ARsUnc)
                ? (string.IsNullOrWhiteSpace(et.ARs) ? null : JsonValue.Create(0.1)) : NF(et.ARsUnc),
            ["Orbital Inclination (deg)"]                             = NF(et.Inclination),
            ["Orbital Inclination (deg) Uncertainty"]                 = NF(et.InclinationUnc),
            ["Orbital Eccentricity (0 if null)"]                      = NF(et.Eccentricity),
            ["Argument of Periastron (deg)"]  = NF(string.IsNullOrWhiteSpace(et.ArgPeriastron) ? "0" : et.ArgPeriastron),
            ["Star Effective Temperature (K)"]                        = NF(et.Teff),
            ["Star Effective Temperature (+) Uncertainty"]            = NF(et.TeffPlus),
            ["Star Effective Temperature (-) Uncertainty"]            = NF(et.TeffMinus),
            ["Star Metallicity ([FE/H])"]                             = NF(et.Metallicity),
            ["Star Metallicity (+) Uncertainty"]                      = NF(et.MetallicityPlus),
            ["Star Metallicity (-) Uncertainty"]                      = NF(et.MetallicityMinus),
            ["Star Surface Gravity (log(g))"]                         = NF(et.Logg),
            ["Star Surface Gravity (+) Uncertainty"]                  = NF(et.LoggPlus),
            ["Star Surface Gravity (-) Uncertainty"]                  = NF(et.LoggMinus),
            ["Star Distance (pc)"]                                    = NF(et.StarDistance),
            ["Star Proper Motion RA (mas/yr)"]                        = NF(et.PmRa),
            ["Star Proper Motion DEC (mas/yr)"]                       = NF(et.PmDec),
        };

        // A transit time loaded with its time standard goes out with it, whatever its key says:
        // EXOTIC 4.3.2 converts from a declared standard to BJD_TDB. Without one it looks the exact
        // value up in the archive. (4.3.1 reads neither key.)
        if (!string.IsNullOrEmpty(et.MidTransitTimeStandard))
        {
            pp["Published Mid-Transit Time Standard"]  = N(et.MidTransitTimeStandard);
            pp["Published Mid-Transit Time Reference"] = N(et.MidTransitTimeReference);
        }

        var ui = new JsonObject
        {
            ["Directory with FITS files"]  = hasFrames ? N(ob.FitsDir) : null,
            ["Directory to Save Plots"]    = N(ob.SaveDir),
            ["AAVSO Observer Code (blank if none)"]      = Blank(ob.AavsoCode),
            ["Secondary Observer Codes (blank if none)"] = Blank(ob.SecondaryCode),
            ["Observation date"]           = N(ob.ObsDate),
            ["Obs. Latitude"]              = Signed(ob.Latitude),
            ["Obs. Longitude"]             = IfSigned(ob.Longitude),
            ["Obs. Elevation (meters; Note: leave blank if unknown)"] = NF(ob.Elevation),
            ["Camera Type (CCD or DSLR)"]  = N(et.CameraType),
            ["Pixel Binning"]              = N(et.Binning),
            ["Filter Name (aavso.org/filters)"] = N(et.Filter),
            ["Observing Notes"]            = Blank(et.Notes),
            ["Plate Solution? (y/n)"]      = JsonValue.Create("n"),
            // Always "n" — matches EXOTIC's own GUI default (an unchecked checkbox). Enabling this
            // triggers EXOTIC's own internal AAVSO VSP/VSX lookup (vsp_query in exotic.py), which on
            // the stable 4.3.1 release still hardcodes www.aavso.org — a host that sits behind a
            // Cloudflare gate and intermittently serves a challenge page instead of JSON, crashing
            // EXOTIC with "can only concatenate str (not 'NoneType') to str". TransitLab already runs
            // its own AAVSO/Gaia/Stone comp-star pipeline (via the fixed apps.aavso.org/vsx.aavso.org
            // hosts) before this point, so EXOTIC's own internal comp-star addition is redundant
            // regardless. Trade-off: EXOTIC no longer writes the legacy AID_AAVSO_*.txt WebObs 2.0
            // extended-format file, since that file is only produced when this flag is "y".
            ["Add Comparison Stars from AAVSO? (y/n)"] = JsonValue.Create("n"),
            ["Target Star X & Y Pixel"]    = N(et.TargetXY),
            ["Comparison Star(s) X & Y Pixel"] = N(et.CompXY),
            ["Demosaic Format"]            = null,
            ["Demosaic Output"]            = null,
            ["Directory of Flats"]         = Calibration(ob.FlatsDir),
            ["Directory of Darks"]         = Calibration(ob.DarksDir),
            ["Directory of Biases"]        = Calibration(ob.BiasDir),
        };

        // "Debayer color-camera frames with: EXOTIC" — only when the run staged the raw lights
        // (see ExoticDebayerService). Same keys and behavior on Stable 4.3.1 and the pre-release.
        if (_exoticDebayerPlan is { } dp)
        {
            ui["Directory with FITS files"] = JsonValue.Create(dp.StagedLightsDir);
            ui["Demosaic Format"]           = JsonValue.Create(dp.Pattern);
            ui["Demosaic Output"]           = JsonValue.Create("green");
            ui["Directory of Darks"]        = dp.RawDarksDir is null ? null : JsonValue.Create(dp.RawDarksDir);
            ui["Directory of Flats"]        = dp.RawFlatsDir is null ? null : JsonValue.Create(dp.RawFlatsDir);
            ui["Directory of Biases"]       = dp.RawBiasDir  is null ? null : JsonValue.Create(dp.RawBiasDir);
        }

        var optional = new JsonObject
        {
            ["Filter Minimum Wavelength (nm)"] = NF(et.FilterMin),
            ["Filter Maximum Wavelength (nm)"] = NF(et.FilterMax),
            ["Pixel Scale (Ex: 5.21 arcsecs/pixel)"] = NumericParseService.TryParse(et.PixelScale, out var scale)
                ? JsonValue.Create(scale.ToString(System.Globalization.CultureInfo.InvariantCulture)) : N(et.PixelScale),
            ["stellar_variability_only"] = JsonValue.Create(et.StellarVariabilityOnly),
        };

        // Ensemble comparison-star options (Settings → Advanced) — unlike the four CLI
        // switches in LaunchExoticAsync, these are inits.json optional_info keys, read via
        // exotic_infoDict.get(...) rather than argparse. Both are dev-branch-only (confirmed
        // absent from the real Stable 4.3.1 wheel), but since an unrecognized inits.json key
        // is simply never read rather than causing an error the way an unrecognized CLI
        // argument does, writing them unconditionally would already be harmless on Stable —
        // still gated here for consistency with the CLI-flag features and clearer intent.
        if (prerelease)
        {
            optional["use_ensemble_photometry_rather_than_single_comp"] = JsonValue.Create(_cfg.UseEnsemblePhotometry);

            // Issue #64 fallback (kept alongside allow_partial_comparison_ensemble, issue #87):
            // when the last comp selection came back with NO star clearing the SNR bar (a
            // marginal field), don't force EXOTIC to use exactly those comps — let it re-rank
            // and cull. Still needed for pre-release installs older than EXOTIC 471c170
            // (2026-11-04), which ignore allow_partial_comparison_ensemble, and for users who
            // turn "Continue with available ensemble members" off.
            var exactComps = _cfg.UseExactlyTheCompsProvided;
            if (exactComps && et.LastCompSelectionAllLowSnr)
            {
                exactComps = false;
                SessionLogService.Write("[Inits] All selected comps are low-SNR (marginal field) — overriding use_exactly_the_comps_provided=false so EXOTIC can cull uncovered comps (issue #64).");
            }
            optional["use_exactly_the_comps_provided"] = JsonValue.Create(exactComps);
            optional["allow_partial_comparison_ensemble"] = JsonValue.Create(_cfg.AllowPartialComparisonEnsemble);

            // Issue #88 — options added to the pre-release Sep–Dec 2026. Always sent
            // explicitly (defaults mirror EXOTIC's) so a run's inits.json records exactly what
            // was used. Older pre-release builds simply don't read keys they don't know.
            optional["ultranest_cpu_gate"]                         = JsonValue.Create(_cfg.UltranestCpuGate);
            optional["ultranest_cpu_threshold"]                    = JsonValue.Create(_cfg.UltranestCpuThreshold);
            optional["restrict_baseline_to_an_hour"]               = JsonValue.Create(_cfg.RestrictBaselineToAnHour);
            optional["detect_bad_pixels_from_darks"]               = JsonValue.Create(_cfg.DetectBadPixelsFromDarks);
            optional["detect_low_pixels_before_photometry"]        = JsonValue.Create(_cfg.DetectLowPixelsBeforePhotometry);
            optional["do_heavy_final_ultranest_fit"]               = JsonValue.Create(_cfg.DoHeavyFinalUltranestFit);
            optional["inflate_uncertainties_to_unit_reduced_chi2"] = JsonValue.Create(_cfg.InflateUncertaintiesToUnitChi2);
            optional["force_fit_inclination"]                      = JsonValue.Create(_cfg.ForceFitInclination);
            if (!string.IsNullOrWhiteSpace(_cfg.BadPixelMapPath))
            {
                if (File.Exists(_cfg.BadPixelMapPath))
                    optional["bad_pixel_map"] = JsonValue.Create(_cfg.BadPixelMapPath);
                else
                    SessionLogService.Write($"[Inits] Bad pixel map not found, not sent: {_cfg.BadPixelMapPath}");
            }
            // "Ask" = leave the key out, so EXOTIC asks (TransitLab auto-answers "y" when
            // Auto prompts is on, or forwards the question to the user otherwise).
            if (_cfg.NextAstroCandidateEstimator == "On")
                optional["use_nextastro_candidate_estimator"] = JsonValue.Create(true);
            else if (_cfg.NextAstroCandidateEstimator == "Off")
                optional["use_nextastro_candidate_estimator"] = JsonValue.Create(false);
        }

        if (preReduced is not null)
        {
            optional["Pre-reduced File:"] = JsonValue.Create(preReduced.PreredFilePath);
            optional["Pre-reduced File Time Format (BJD_TDB, JD_UTC, MJD_UTC)"] = JsonValue.Create(preReduced.FileTimeFormat);
            optional["Pre-reduced File Units of Flux (flux, magnitude, millimagnitude)"] = JsonValue.Create(preReduced.FileUnits);
            if (preReduced.Exposure is double exp) optional["Exposure Time (s)"] = JsonValue.Create(exp);
            optional["Comparison Star used in Photometry (leave blank if none)"] = new JsonObject
            {
                ["ra"]  = N(preReduced.CompStarRa  ?? ""),
                ["dec"] = N(preReduced.CompStarDec ?? ""),
                ["x"]   = N(preReduced.CompStarX   ?? ""),
                ["y"]   = N(preReduced.CompStarY   ?? ""),
            };
        }

        return new JsonObject
        {
            ["user_info"]            = ui,
            ["planetary_parameters"] = pp,
            ["optional_info"]        = optional,
        };
    }

    private string InitsDefaultPath()
    {
        var saveDir = OwnSaveDir;
        if (!string.IsNullOrWhiteSpace(saveDir) && Directory.Exists(saveDir))
            return saveDir;
        if (!string.IsNullOrWhiteSpace(_cfg.LastInitsDir) && Directory.Exists(_cfg.LastInitsDir))
            return _cfg.LastInitsDir;
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    /// <param name="forLater">Not for the run that is on, whose results folder is in the Save
    /// Plots field for now.</param>
    private void WriteInits(string path, PreReducedExtras? preReduced = null, bool forLater = false)
    {
        var opts  = new JsonSerializerOptions { WriteIndented = true };
        var inits = BuildInits(preReduced);
        if (forLater && _saveDirs is not null) inits["user_info"]!["Directory to Save Plots"] = OwnSaveDir;
        File.WriteAllText(path, inits.ToJsonString(opts));
        _cfg.LastInitsDir = Path.GetDirectoryName(path) ?? _cfg.LastInitsDir;
        SnapshotToConfig();
        ConfigService.Save(_cfg);
    }

    private void ApplyInits(JsonObject d)
    {
        var ui = d["user_info"]            as JsonObject ?? new JsonObject();
        var pp = d["planetary_parameters"] as JsonObject ?? new JsonObject();
        var op = d["optional_info"]        as JsonObject ?? new JsonObject();

        static string S(JsonNode? n)  => InitsReader.Text(n);
        static string SF(JsonNode? n) => InitsReader.Number(n);
        static bool   B(JsonNode? n)  => InitsReader.Flag(n);
        // Another computer's folder stays blank, so that Save & Run asks for one instead of creating it
        // here. (Colab's "/content/…" looks like one of this computer's on a Mac or Linux.) "N/A" is how
        // the Colab notebooks write none.
        static string Folder(JsonNode? n) =>
            Path.IsPathFullyQualified(S(n)) && (!S(n).StartsWith("/content/") || Directory.Exists("/content")) ? S(n) : "";
        static string IfAny(JsonNode? n)  => S(n).Equals("N/A", StringComparison.OrdinalIgnoreCase) ? "" : S(n);
        string PP(params string[] names)  => SF(InitsReader.First(pp, names));

        // A run made with "Debayer with EXOTIC" recorded its temporary staged-lights folder,
        // which is deleted after the run — map it back to the folder the user works with.
        var lastFolder            = Observation.FitsDir;
        var folder                = ExoticDebayerService.MapStagedPathBack(Folder(ui["Directory with FITS files"]));
        // The file's values are about its folder's frames. When they aren't there (it is another computer's,
        // or they were moved), they are about the ones in the folder that is chosen next.
        bool isHere               = ObservationViewModel.HasFrames(folder);
        Observation.SetLights(folder, isHere ? folder : null, fileLacksFolder: !isHere && !string.IsNullOrEmpty(S(ui["Directory with FITS files"])));
        // Nothing of the previous target stays beside the file's: no status, no comparison stars, no
        // lookup that is still running.
        EquipmentTarget.ClearSessionStatuses();
        EquipmentTarget.ClearPlanet();
        if (Observation.FitsDir != lastFolder) EquipmentTarget.ResetFrameValues();
        Observation.SaveDir       = Folder(ui["Directory to Save Plots"]);
        Observation.UseCalibration(Folder(ui["Directory of Darks"]), Folder(ui["Directory of Flats"]), Folder(ui["Directory of Biases"]));
        Observation.RecordMobsNight();
        // Where a setting has several names, the later ones are from EXOTIC's own files and its
        // Colab notebooks.
        Observation.AavsoCode     = IfAny(InitsReader.First(ui,
            "AAVSO Observer Code (blank if none)", "AAVSO Observer Code (N/A if none)"));
        Observation.SecondaryCode = IfAny(InitsReader.First(ui,
            "Secondary Observer Codes (blank if none)", "Secondary Observer Codes (N/A if none)"));
        Observation.ObsDate       = S(ui["Observation date"]);
        Observation.ClearSite();
        Observation.Latitude      = InitsReader.SiteDegrees(ui["Obs. Latitude"]);
        Observation.Longitude     = InitsReader.SiteDegrees(ui["Obs. Longitude"]);
        Observation.Elevation     = SF(InitsReader.First(ui,
            "Obs. Elevation (meters; Note: leave blank if unknown)", "Obs. Elevation (meters)"));
        Observation.RecordGivenSite();

        EquipmentTarget.CameraType  = S(ui.FirstOrDefault(setting => setting.Key.StartsWith("Camera Type")).Value);
        EquipmentTarget.Binning     = S(ui["Pixel Binning"]);
        EquipmentTarget.SetFilter(S(ui["Filter Name (aavso.org/filters)"]),
            SF(op["Filter Minimum Wavelength (nm)"]), SF(op["Filter Maximum Wavelength (nm)"]));
        EquipmentTarget.Notes       = IfAny(ui["Observing Notes"]);
        EquipmentTarget.PixelScale  = S(InitsReader.First(op,
            "Pixel Scale (Ex: 5.21 arcsecs/pixel)",
            "Image Scale (Ex: 5.21 arcsecs/pixel)", "Pixel Scale (arsec/pixel)"));
        EquipmentTarget.StellarVariabilityOnly = B(op["stellar_variability_only"]);

        EquipmentTarget.PlanetName       = S(pp["Planet Name"]);
        EquipmentTarget.TargetRa         = InitsReader.RightAscension(pp["Target Star RA"]);
        EquipmentTarget.TargetDec        = InitsReader.Declination(pp["Target Star Dec"]);
        // After the RA: setting a new RA clears the pixel position as belonging to another target.
        EquipmentTarget.TargetXY         = S(ui["Target Star X & Y Pixel"]);
        EquipmentTarget.CompXY           = S(ui["Comparison Star(s) X & Y Pixel"]);
        EquipmentTarget.HostStarName     = S(pp["Host Star Name"]);
        EquipmentTarget.OrbitalPeriod    = SF(pp["Orbital Period (days)"]);
        EquipmentTarget.OrbitalPeriodUnc = SF(pp["Orbital Period Uncertainty"]);
        EquipmentTarget.SetMidTransitTime(InitsReader.MidTransitTime(pp));
        EquipmentTarget.MidTransitTimeUnc= SF(pp["Mid-Transit Time Uncertainty"]);
        EquipmentTarget.RpRs             = PP("Ratio of Planet to Stellar Radius (Rp/Rs)", "Rp/Rs", "Rp/R*");
        EquipmentTarget.RpRsUnc          = PP("Ratio of Planet to Stellar Radius (Rp/Rs) Uncertainty", "Rp/Rs Uncertainty", "Rp/R* Uncertainty");
        EquipmentTarget.ARs              = PP("Ratio of Distance to Stellar Radius (a/Rs)", "a/Rs", "a/R*");
        EquipmentTarget.ARsUnc           = PP("Ratio of Distance to Stellar Radius (a/Rs) Uncertainty", "a/Rs Uncertainty", "a/R* Uncertainty");
        EquipmentTarget.Inclination      = SF(pp["Orbital Inclination (deg)"]);
        EquipmentTarget.InclinationUnc   = PP("Orbital Inclination (deg) Uncertainty", "Orbital Inclination (deg) Uncertainity", "Orbital Inclination Uncertainty");
        EquipmentTarget.Eccentricity     = PP("Orbital Eccentricity (0 if null)", "Orbital Eccentricity");
        EquipmentTarget.ArgPeriastron    = SF(pp["Argument of Periastron (deg)"]);
        EquipmentTarget.Teff             = SF(pp["Star Effective Temperature (K)"]);
        EquipmentTarget.TeffPlus         = SF(pp["Star Effective Temperature (+) Uncertainty"]);
        EquipmentTarget.TeffMinus        = SF(pp["Star Effective Temperature (-) Uncertainty"]);
        EquipmentTarget.Metallicity      = PP("Star Metallicity ([FE/H])", "Star Metallicity [FE/H]");
        EquipmentTarget.MetallicityPlus  = SF(pp["Star Metallicity (+) Uncertainty"]);
        EquipmentTarget.MetallicityMinus = SF(pp["Star Metallicity (-) Uncertainty"]);
        EquipmentTarget.Logg             = SF(pp["Star Surface Gravity (log(g))"]);
        EquipmentTarget.LoggPlus         = SF(pp["Star Surface Gravity (+) Uncertainty"]);
        EquipmentTarget.LoggMinus        = SF(pp["Star Surface Gravity (-) Uncertainty"]);
        EquipmentTarget.StarDistance     = SF(pp["Star Distance (pc)"]);
        EquipmentTarget.PmRa             = SF(pp["Star Proper Motion RA (mas/yr)"]);
        EquipmentTarget.PmDec            = SF(pp["Star Proper Motion DEC (mas/yr)"]);
        EquipmentTarget.RecordLoadedPlanet();
    }

    // ── Toolbar commands ──────────────────────────────────────────────────────

    [RelayCommand]
    private async Task SaveAndRun() => await OneRunAsync(() => SaveAndRunAsync("-red"));

    /// <summary>
    /// Quick Look (-ql) — EXOTIC 4.3.2 pre-release only. Runs a fast least-squares fit instead
    /// of full ultranest posterior inference; no AAVSO report is produced. Reuses the exact
    /// same validation, inits.json build, and launch path as a normal Save &amp; Run — only the
    /// mode flag passed to EXOTIC differs.
    /// </summary>
    [RelayCommand]
    private async Task QuickLook()
    {
        if (!IsPrereleaseActive)
        {
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Quick Look Unavailable", QuickLookRequirementNote);
            return;
        }
        await OneRunAsync(() => SaveAndRunAsync("-ql"));
    }

    internal bool IsRunActive => IsExoticRunning || _runStarted;

    private string[] FormFolders() =>
        [Observation.FitsDir, Observation.DarksDir, Observation.FlatsDir, Observation.BiasDir, Observation.SaveDir];

    /// <summary>What is working with a folder, or with one in it or around it, by whatever path; null when
    /// nothing is. The Archive tab leaves such a folder alone.</summary>
    private string? FindFolderUser(string folder)
    {
        bool Uses(params string?[] dirs) => dirs.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => ArchiveService.FullPath(d!))
            .Any(d => ArchiveService.SamePlace(folder, d, orIn: true) || ArchiveService.SamePlace(d, folder, orIn: true));
        return IsRunActive && Uses(_runFolders ?? FormFolders()) ? "EXOTIC" : Uses(PlateSolveService.WorkingIn) ? "a plate solve" : null;
    }

    /// <summary>True, and the user is told why, when something can't be done because EXOTIC is running.</summary>
    private async Task<bool> MustWaitForRunAsync(string why)
    {
        if (!IsRunActive) return false;
        if (ShowInfoFunc is not null) await ShowInfoFunc("EXOTIC Is Running", why);
        return true;
    }

    /// <summary>Runs one thing that starts EXOTIC, unless another is on, and leaves the user's
    /// folders as they were.</summary>
    private async Task OneRunAsync(Func<Task> run)
    {
        if (IsRunActive) return;
        _runStarted = true;
        _runFolders = null;
        try { await run(); }
        finally { PutBackAfterRun(); _runStarted = false; }
    }

    private async Task SaveAndRunAsync(string mode)
    {
        if (Observation.FitsDirNeedsHeaderRead)
        {
            if (_isAutomationRunning)
            {
                AbortAutomation("FITS directory changed since last header read; Read FITS Header is required.");
                return;
            }
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Read FITS Header Required",
                    "The FITS Files Directory has changed since the last header read.\n\n" +
                    "Please click 'Read FITS Header' on the Parameters tab to update observation data and trigger a plate solve before running.");
            return;
        }

        // The user can choose another folder during the debayering, or while Python is asked.
        // The same holds while the archive is asked about a candidate.
        var clickedFolder = Observation.FitsDir;
        async Task<bool> IsAnotherNightAsync()
        {
            if (Observation.IsStillAbout(clickedFolder)) return false;
            await TellNotStartedAsync();
            return true;
        }

        // ── One-shot-color gate ──────────────────────────────────────────────────
        // If any loaded directory still holds raw Bayer data, debayer it now — BEFORE the run —
        // so the color prompt can never surface mid-run and EXOTIC never gets debayered Lights
        // mixed with raw calibration frames (which silently corrupts the calibration). Show the
        // Data tab first so the debayer progress bar is visible during any wait.
        Observation.UseDebayeredFrames();
        if (Observation.HasUnhandledOscData())
        {
            SelectTabFunc?.Invoke(0); // Data tab — debayer progress + status are shown here
            var oscOk = await Observation.EnsureOscResolvedForRunAsync(autoProceed: _isAutomationRunning);
            if (!oscOk)
            {
                var why = Observation.WhyNotDebayered;
                Observation.DebayerStatus =
                    $"⚠  Run cancelled — raw color frames were not debayered. {(string.IsNullOrEmpty(why) ? "Debayer them (or clear that directory) before running." : why)}";
                if (_isAutomationRunning)
                    AbortAutomation($"raw one-shot-color frames were not debayered. {why}".TrimEnd());
                return;
            }
        }
        if (Observation.FitsDir != clickedFolder && Observation.IsStillAbout(clickedFolder))
            await FrameAnalysis.ScanExcludeAndGetFirstAsync();   // the frames to exclude are now the debayered ones

        // Switch to Results tab immediately so the user lands there for validation messages and the live log
        SelectTabFunc?.Invoke(3);

        // Resolve the ACTIVE environment's EXOTIC runtime ONCE, here, fresh for every run —
        // and reuse this exact same resolution for the actual EXOTIC launch below. This used
        // to be two independent lookups (a quick direct check here for the version, versus
        // ExoticRuntimeService.ResolveAsync's own multi-tier fallback chain inside
        // LaunchExoticAsync) that could genuinely disagree — the fallback chain can land on a
        // different install than a plain direct check does, so the version used to name the
        // Results folder wasn't guaranteed to be the version that actually ran. Resolving once
        // and passing the result through removes that possibility entirely, and also fixes the
        // older bug where the version was only probed once per session and went stale after
        // switching between Stable and Pre-release environments.
        var activeEnvForVersion  = _cfg.ExoticEnvironments.FirstOrDefault(e => e.Name == _cfg.ActiveEnvironmentName);
        var pythonPathForVersion = !string.IsNullOrWhiteSpace(activeEnvForVersion?.PythonExePath)
            ? activeEnvForVersion.PythonExePath
            : _cfg.PythonExePath;
        var resolvedRuntime = await ExoticRuntimeService.ResolveAsync(
            pythonPathForVersion, _cfg.ExoticExePath, CancellationToken.None);
        if (resolvedRuntime?.Version is not null)
        {
            _detectedExoticVersion = resolvedRuntime.Version;
            Results.ExoticVersion  = $"EXOTIC {resolvedRuntime.Version}";
        }

        var prerelease = ExoticRuntimeService.HasPrereleaseFeatures(resolvedRuntime?.Version);

        if (await IsAnotherNightAsync()) return;

        // ── Validate all required fields before writing inits.json ───────────────
        // RequireNumeric catches a field that's non-blank but won't actually parse as a
        // number — e.g. a locale/typo issue — which previously passed this check silently,
        // then BuildInits()'s NF() helper wrote it into inits.json as JSON null, and the
        // failure only surfaced deep inside EXOTIC as a confusing "Warning: X is None."
        var missing = new System.Text.StringBuilder();
        void Require(string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                missing.AppendLine($"  • {label}");
        }
        void RequireNumeric(string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                missing.AppendLine($"  • {label}");
            else if (!NumericParseService.TryParse(value, out _))
                missing.AppendLine($"  • {label}  (\"{value}\" is not a valid number)");
        }
        void Wrong(string label, string why) => missing.AppendLine($"  • {label}  ({why})");

        // As in BuildInits: spaces can separate degrees, minutes and seconds. An apostrophe
        // isn't a thousands separator here, even though NumericParseService would drop it.
        static string SiteValue(string value) => value.Contains('\'') ? "" :
            InitsReader.SiteDegrees(value.Replace('\u00A0', ' ').Replace('\u202F', ' '));

        var ob = Observation;
        var et = EquipmentTarget;

        // Observation tab
        Require("FITS Files Directory",              ob.FitsDir);
        Require("Save Plots Directory",              ob.SaveDir);
        Require("Observation Date",                  ob.ObsDate);
        var latitude  = SiteValue(ob.Latitude);
        var longitude = SiteValue(ob.Longitude);
        if (NumericParseService.TryParse(latitude, out var lat))
        {
            if (Math.Abs(lat) > 90) Wrong("Observatory Latitude", $"{ob.Latitude.Trim()} is outside -90 to +90");
        }
        else if (string.IsNullOrWhiteSpace(ob.Latitude)) Require("Observatory Latitude", ob.Latitude);
        else Wrong("Observatory Latitude", $"\"{ob.Latitude}\" is not a valid number");
        if (NumericParseService.TryParse(longitude, out var lon))
        {
            if (!InitsReader.HasSign(ob.Longitude))
                Wrong("Observatory Longitude", $"{ob.Longitude.Trim()} needs its sign: + for east, - for west");
            if (Math.Abs(lon) > 180) Wrong("Observatory Longitude", $"{ob.Longitude.Trim()} is outside -180 to +180: west is negative");
        }
        else if (string.IsNullOrWhiteSpace(ob.Longitude)) Require("Observatory Longitude", ob.Longitude);
        else Wrong("Observatory Longitude", $"\"{ob.Longitude}\" is not a valid number");

        // Parameters tab
        Require("Camera Type",                       et.CameraType);
        Require("Pixel Binning",                     et.Binning);
        Require("Filter",                            et.Filter);
        RequireNumeric("Filter Min Wavelength (nm)",  et.FilterMin);
        RequireNumeric("Filter Max Wavelength (nm)",  et.FilterMax);
        RequireNumeric("Pixel Scale (arcsec/px)",     et.PixelScale);
        Require("Target Star X,Y  (select on Image Analysis tab)",        et.TargetXY);
        Require("Comparison Star(s) X,Y  (select on Image Analysis tab)", et.CompXY);

        // Planet / stellar parameters
        Require("Planet Name",                       et.PlanetName);
        RequireNumeric("Target Star RA",              et.TargetRa);
        RequireNumeric("Target Star Dec",             et.TargetDec);
        Require("Host Star Name",                    et.HostStarName);
        RequireNumeric("Orbital Period",              et.OrbitalPeriod);
        RequireNumeric("Mid-Transit Time",            et.MidTransitTime);
        if (!prerelease && !InitsReader.IsBjdTdb(et.MidTransitTimeStandard))
            Wrong("Mid-Transit Time", $"it is in {et.MidTransitTimeStandard}, and EXOTIC 4.3.1 takes every time for BJD_TDB: enter it in BJD_TDB, or use the pre-release");
        // EXOTIC's NextAstro candidate auto-fill (Advanced: Ask / On) supplies these for a
        // candidate when they're blank, so they may be left empty then; EXOTIC asks (Ask) or
        // fills them (On). With Off they're required as before. A value that IS typed must
        // still be a number. Period, mid-transit time, host name and RA/Dec stay required:
        // NextAstro can't supply them.
        // A blank metallicity becomes 0. For a confirmed planet
        // EXOTIC can supply Teff and log g only: without Rp/Rs it crashes, without a/Rs it stops,
        // and a blank inclination becomes 0.
        // EXOTIC 4.3.1 doesn't fill in anything.
        bool estimatorFills = prerelease && !string.Equals(_cfg.NextAstroCandidateEstimator, "Off", StringComparison.OrdinalIgnoreCase);
        bool planetFilled   = estimatorFills && new[] { et.RpRs, et.ARs, et.Inclination }.Any(string.IsNullOrWhiteSpace) &&
            await et.IsCandidateAsync(planet => AppendLog($"Asking the NASA Exoplanet Archive whether {planet} is a confirmed planet…\n"));
        var leftForNextAstro = new List<string>();
        void RequireNumericUnlessFilled(string label, string value, bool filled)
        {
            if (filled && string.IsNullOrWhiteSpace(value)) { leftForNextAstro.Add(label); return; }
            RequireNumeric(label, value);
        }
        RequireNumericUnlessFilled("Rp/Rs",                       et.RpRs,        planetFilled);
        RequireNumericUnlessFilled("a/Rs",                        et.ARs,         planetFilled);
        RequireNumericUnlessFilled("Orbital Inclination",         et.Inclination, planetFilled);
        RequireNumericUnlessFilled("Star Effective Temperature (Teff)", et.Teff,  estimatorFills);
        RequireNumericUnlessFilled("Star Metallicity",            et.Metallicity, estimatorFills);
        RequireNumericUnlessFilled("Star Surface Gravity (log g)", et.Logg,       estimatorFills);

        if (missing.Length == 0 && leftForNextAstro.Count > 0)
            SessionLogService.Write($"[Run] Left blank for EXOTIC's NextAstro candidate auto-fill " +
                $"({_cfg.NextAstroCandidateEstimator}): {string.Join(", ", leftForNextAstro)}");

        if (missing.Length > 0)
        {
            var missingFlat = missing.ToString().Trim().Replace(Environment.NewLine, ", ").TrimStart(',', ' ');
            SessionLogService.Write($"[Run] Validation failed — missing fields: {missingFlat}");
            if (_isAutomationRunning)
            {
                AbortAutomation($"required fields are empty or need a correction: {missingFlat}");
                return;
            }
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Cannot Run EXOTIC",
                    "These required fields are empty or need a correction:\n\n" + missing.ToString().TrimEnd() +
                    "\n\nTip: Read FITS Header (Parameters tab) populates observation data and triggers a plate solve. Fetch from NEA populates planet and stellar parameters; " +
                    "a value the archive doesn't have must come from the planet's discovery paper." +
                    (estimatorFills
                        ? "\n\nFor a candidate not in the archive, Rp/Rs, a/Rs, inclination, Teff, metallicity and log g may be left blank: EXOTIC's NextAstro candidate auto-fill supplies them. The period and mid-transit time must be entered."
                        : "\n\nFor a candidate not in the archive, the EXOTIC 4.3.2 pre-release can supply Rp/Rs, a/Rs, inclination, Teff, metallicity and log g: set NextAstro candidate auto-fill (Advanced settings) to Ask or On."));
            return;
        }

        // Rp/Rs sanity check — outside 0.01–0.35 almost certainly indicates a data error
        if (NumericParseService.TryParse(et.RpRs, out double rprsCheck) &&
            (rprsCheck < 0.01 || rprsCheck > 0.35))
        {
            SessionLogService.Write($"[Run] Validation failed — suspicious Rp/Rs = {rprsCheck:G6} (expected 0.01–0.35)");
            if (_isAutomationRunning)
            {
                AbortAutomation($"suspicious Rp/Rs value: {rprsCheck:G6}");
                return;
            }
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Suspicious Rp/Rs Value",
                    $"Rp/Rs = {rprsCheck:G6} is outside the expected range (0.01 – 0.35) for a transiting exoplanet.\n\n" +
                    "This value will likely produce an invalid result. Please verify and correct the Rp/Rs field before running.");
            return;
        }

        // ── Marginal-field heads-up: all comp stars were low-SNR backfills (issue #62) ──
        // The last Stone / VSP+Stone selection ended with no comp star clearing the SNR≥75 bar —
        // a marginal field. EXOTIC can often still extract a usable (if lower-significance) result
        // from it, so this is an advisory heads-up, not a predicted failure. Automation
        // auto-proceeds (logged), same policy as the excluded-frames confirmation below.
        if (et.LastCompSelectionAllLowSnr)
        {
            if (_isAutomationRunning)
            {
                SessionLogService.Write("[Automation] Proceeding despite marginal comp-star field — all selected comps were low-SNR backfills (SNR<75).");
            }
            else if (ShowConfirmFunc is not null)
            {
                var proceed = await ShowConfirmFunc("Marginal Comparison-Star Field",
                    "None of the selected comparison stars cleared the SNR quality bar — every one is a faint backfill.\n\n" +
                    "This is a marginal field (often a bright target in a small field of view with few good comparison stars). EXOTIC can usually still extract a usable light curve from it — the 4.3.2 build in particular handles faint comparison-star ensembles well — but expect a lower-significance result, and the older 4.3.1 build may do poorly here.\n\n" +
                    "You can proceed, or cancel and try a longer exposure, a different filter, or a wider field for a stronger detection.");
                if (!proceed)
                {
                    SessionLogService.Write("[Run] Cancelled by user at marginal comp-star field warning.");
                    return;
                }
            }
        }

        // ── Confirm excluded frames with the user ─────────────────────────────
        // (Asked before inits.json is written, so the EXOTIC-debayer staging below never
        // happens for a run the user then cancels here.)
        var excludedInfo = FrameAnalysis.GetExcludedFrameInfo();
        if (excludedInfo.Count > 0 && ShowConfirmFunc is not null && !_isAutomationRunning)
        {
            var list = string.Join("\n", excludedInfo.Select(x => $"  Frame {x.Number}:  {x.Filename}"));
            var proceed = await ShowConfirmFunc("Excluded Frames",
                $"{excludedInfo.Count} frame{(excludedInfo.Count == 1 ? "" : "s")} will be temporarily moved out of the FITS directory before EXOTIC runs:\n\n{list}");
            if (!proceed) return;
        }
        else if (excludedInfo.Count > 0 && _isAutomationRunning)
        {
            SessionLogService.Write($"[Automation] Auto-accepting excluded frames confirmation ({excludedInfo.Count} frames will be moved)");
        }

        var excludedPaths = FrameAnalysis.GetExcludedPaths();

        // ── Debayer with EXOTIC (Settings → Advanced) ─────────────────────────
        _exoticDebayerPlan = null;
        if (_cfg.DebayerWith == "EXOTIC" && ExoticDebayerService.RawSourceFor(ob.FitsDir, out _) is not null)
        {
            var settings   = BuildInits().ToJsonString();
            var scanStatus = FrameAnalysis.ScanStatus;
            FrameAnalysis.ScanStatus = "⟳  Preparing raw color frames for EXOTIC to debayer…";
            var (plan, reason) = await ExoticDebayerService.PrepareAsync(
                ob.FitsDir, ob.DarksDir, ob.FlatsDir, ob.BiasDir, excludedPaths);
            if (FrameAnalysis.ScanStatus.StartsWith("⟳  Preparing")) FrameAnalysis.ScanStatus = scanStatus;
            bool isChanged     = BuildInits().ToJsonString() != settings;   // copying the frames takes a while
            _exoticDebayerPlan = plan;   // for OneRunAsync, which removes the copies
            if (isChanged) { await TellNotStartedAsync(); return; }
            SessionLogService.Write(plan is not null
                ? $"[Debayer/EXOTIC] EXOTIC will calibrate the raw frames and debayer them (pattern {plan.Pattern}, green). Staged lights: {plan.StagedLightsDir}"
                : $"[Debayer/EXOTIC] Using TransitLab's debayered frames for this run instead — {reason}.");
        }

        if (await IsAnotherNightAsync()) return;
        var ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");

        // Each run writes into its own "{Target}_{ObsDate}_Results{n}_{ExoticVersion}" subfolder
        // of the configured Save Plots directory (inits.json included, so a run's full record stays
        // together), rather than overwriting the same output files on every run — ob.SaveDir itself
        // is restored to the user's base directory afterward.
        var baseSaveDir     = ob.SaveDir;
        var originalSaveDir = baseSaveDir;
        string? runSaveDir  = null;
        if (!string.IsNullOrWhiteSpace(baseSaveDir))
        {
            runSaveDir = Path.Combine(baseSaveDir, BuildRunResultsDirName(baseSaveDir));
            if (!await MakeResultsFolderAsync(runSaveDir, "Choose another Save Plots Directory on the Data tab.")) return;
            ob.SaveDir = runSaveDir;
            _saveDirs  = (originalSaveDir, runSaveDir);
        }

        var path = Path.Combine(runSaveDir ?? InitsDefaultPath(), $"inits_{ts}.json");
        WriteInits(path);
        RecordSession(path);
        ob.SetLights(ob.FitsDir, ob.FitsDir);   // typed by hand or not, the values are about this folder's frames from now on
        SessionLogService.Write($"[Run] Starting EXOTIC — planet: \"{et.PlanetName}\", FITS: {_exoticDebayerPlan?.StagedLightsDir ?? ob.FitsDir}, inits: {path}");

        // ── Move excluded files out before EXOTIC sees them ───────────────────
        var fitsDir       = Observation.FitsDir;
        _activeExclSession = null;
        if (excludedPaths.Count > 0 && Directory.Exists(fitsDir))
        {
            _activeExclSession = ExclusionService.MoveExcluded(excludedPaths, fitsDir);
            if (_activeExclSession is not null)
                FrameAnalysis.ScanStatus = $"⟳  {excludedPaths.Count} excluded file(s) moved aside — running EXOTIC…";
        }

        Results.IsQuickLookRun = mode == "-ql";
        var svOnly = et.StellarVariabilityOnly;   // the run's, for its results

        try
        {
            await LaunchExoticAsync(path, mode: mode, preResolvedRuntime: resolvedRuntime);
        }
        finally
        {
            if (PutBackAfterRun())
                FrameAnalysis.ScanStatus = $"✓  Excluded files restored to {Path.GetFileName(fitsDir)}";

            // ── Scan the run's own output subfolder after EXOTIC finishes ─────
            var saveDir = runSaveDir;
            if (!string.IsNullOrEmpty(saveDir))
            {
                FixAavsoSecondaryObscodes(saveDir);
                CreateWebObsCompatibleAidFile(saveDir);

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    Results.LoadOutputImages(saveDir, svOnly);
                    Results.ScanOutputFiles(saveDir, svOnly);
                });
            }
        }
    }

    /// <summary>The form was changed between the click and the start: EXOTIC would get another night's
    /// frames, or values nobody has checked.</summary>
    private async Task TellNotStartedAsync()
    {
        const string why = "the FITS directory or other values were changed while the run was being prepared.";
        if (_isAutomationRunning) { AbortAutomation(why); return; }
        SessionLogService.Write("[Run] Aborted — " + why);
        if (ShowErrorFunc is not null)
            await ShowErrorFunc("Run Not Started",
                "The FITS Files Directory or other values were changed while the run was being prepared, so EXOTIC wasn't started.\n\n" +
                "Check the form, then start the run again. If you have chosen another folder, click 'Read FITS Header' on the Parameters tab first.");
    }

    /// <summary>The user's own Save Plots folder, also while a run has its results folder in that field.</summary>
    private string OwnSaveDir => _saveDirs is { } dirs && Observation.SaveDir == dirs.Run ? dirs.Own : Observation.SaveDir;

    /// <summary>Makes the folder for a run's results. When that isn't possible (a drive that isn't
    /// connected, or a folder of another computer from an inits file), a message says so and the run
    /// isn't started.</summary>
    private async Task<bool> MakeResultsFolderAsync(string folder, string whatToDo)
    {
        try { Directory.CreateDirectory(folder); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            var why = $"the results folder {folder} can't be made: {ex.Message}";
            if (_isAutomationRunning) { AbortAutomation(why); return false; }
            SessionLogService.Write("[Run] Aborted — " + why);
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Cannot Run EXOTIC", $"The folder for the results can't be made:\n{folder}\n\n{ex.Message}\n\n{whatToDo}");
            return false;
        }
    }

    /// <summary>
    /// Undoes what a run changed for its own duration: the staged raw lights, the excluded frames
    /// moved aside, and the Save Plots folder. Returns true if excluded frames were put back.
    /// </summary>
    private bool PutBackAfterRun()
    {
        // ── Remove the staged raw lights (Debayer with EXOTIC) ────────────
        ExoticDebayerService.Cleanup(_exoticDebayerPlan);
        _exoticDebayerPlan = null;

        // ── Restore excluded files after EXOTIC finishes ──────────────────
        var hadExcluded = _activeExclSession is not null;
        if (_activeExclSession is not null) ExclusionService.RestoreSession(_activeExclSession);
        _activeExclSession = null;

        Observation.SaveDir = OwnSaveDir;
        _saveDirs = null;
        return hadExcluded;
    }

    // ── AAVSO output post-processing ──────────────────────────────────────────

    /// <summary>
    /// EXOTIC 4.x writes #SECONDARY_OBSCODES=1,MOBS (count prefix) which AAVSO rejects.
    /// Strip the leading count so it becomes #SECONDARY_OBSCODES=MOBS.
    /// </summary>
    private static void FixAavsoSecondaryObscodes(string saveDir)
    {
        try
        {
            // Recursive: EXOTIC has moved this file to a different subfolder more than once
            // (confirmed 2026-08-29) — search the whole run output tree rather than assuming
            // it's directly in saveDir.
            foreach (var file in Directory.GetFiles(saveDir, "AAVSO_*.txt", SearchOption.AllDirectories))
            {
                var lines   = File.ReadAllLines(file);
                bool changed = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(
                        lines[i], @"^#SECONDARY_OBSCODES=\d+,(.+)$");
                    if (m.Success)
                    {
                        lines[i] = $"#SECONDARY_OBSCODES={m.Groups[1].Value}";
                        changed   = true;
                    }
                }
                if (changed) File.WriteAllLines(file, lines);
            }
        }
        catch { }
    }

    /// <summary>
    /// Whether this run's output directory actually contains something a user could use —
    /// a report, a light curve, or fitted parameters. EXOTIC can exit with code 0 (e.g. when
    /// its own internal require_comp_star check aborts the fit gracefully rather than crashing)
    /// while producing none of these, which the plain exit-code check alone can't tell apart
    /// from a genuine successful run.
    /// </summary>
    private static bool HasRealExoticOutput(string dir)
    {
        try
        {
            return Directory.Exists(dir) && (
                Directory.GetFiles(dir, "AAVSO_*.txt", SearchOption.AllDirectories).Length > 0 ||
                ResultsViewModel.TargetFiles(dir, "FinalParams_*.json").Count > 0 ||
                ResultsViewModel.TargetFiles(dir, "FinalLightCurve_*.png").Count > 0);
        }
        catch { return false; }
    }

    /// <summary>
    /// Finds this run's own EXOTIC-side log, regardless of which environment ran it: exotic.log
    /// directly in the output directory (the Stable build's convention) or the newest
    /// Diagnostics\EXOTIC_RunLog_*.log (the Pre-release build's separate, distinct convention —
    /// Stable never writes here and Pre-release never writes exotic.log). Returns null if neither
    /// exists, e.g. the process never got far enough to create either.
    /// A Quick Look has its Diagnostics folder inside QuickLook\, hence the recursive search.
    /// </summary>
    private static string? FindExoticErrorLogPath(string dir)
    {
        try
        {
            var exoticLog = Path.Combine(dir, "exotic.log");
            if (File.Exists(exoticLog)) return exoticLog;

            return Directory.GetFiles(dir, "EXOTIC_RunLog_*.log", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTime)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>
    /// Reads the given EXOTIC log and returns the last real error line — either an explicit
    /// log_info(..., error=True) message (e.g. "Error: require_comp_star is enabled...", used
    /// when EXOTIC stops itself deliberately) or, for an unhandled Python exception, the
    /// traceback's own final "SomeException: message" line (matched separately since a raw
    /// traceback line has no "Error:"-prefixed log_info wrapper at all — it's Python's own
    /// unformatted output appended straight to the log).
    /// The message can be absent, as in "MemoryError". EXOTIC 4.3.1's log also holds what numba
    /// and others write, code with "ValueError:" in it included, so only a message that starts
    /// with "Error:" counts outside a traceback.
    /// </summary>
    private static string? TryReadLastErrorFromLog(string logPath)
    {
        const string entry = @"^(\d{4}-\d{2}-\d{2}T.*?\] +\w+ +\S+ - |[A-Z]+:[\w.]+:)";
        try
        {
            var lines = File.ReadAllLines(logPath);
            // The first line after a traceback's header that isn't indented names the exception.
            var traceback = Array.FindLastIndex(lines, l => l.StartsWith("Traceback (most recent call last)", StringComparison.Ordinal));
            var exception = traceback < 0 ? -1 : Array.FindIndex(lines, traceback + 1, l => l.Length > 0 && !char.IsWhiteSpace(l[0]));
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var msg = Regex.Replace(lines[i], entry, "").Trim();
                msg = Regex.Replace(msg, @"^\[\d\d:\d\d\] ", "");
                if (i != exception && !msg.StartsWith("Error:", StringComparison.Ordinal)) continue;

                // The message can continue as plain indented text on following lines
                // (no further "timestamp [thread] LEVEL" prefix) — fold those in too.
                for (int j = i + 1; j < lines.Length && !Regex.IsMatch(lines[j], entry); j++)
                    msg += " " + lines[j].Trim();
                return msg;
            }
            return null;
        }
        catch { return null; }
    }

    /// <summary>
    /// EXOTIC's own AID_AAVSO_*.txt writer (output_files.py) rounds MAG/MERR/CMAG to 5 decimal
    /// places. For a typical 2-digit-integer-part magnitude that's exactly 8 characters
    /// ("XX.XXXXX") — right at AAVSO's own field-width limit for those fields with zero margin
    /// for a sign or a 3-digit value — and implies unrealistic 0.00001-mag precision that
    /// WebObs 2.0's validator rejects with a decimal-places error. TransitLab doesn't generate
    /// this file (EXOTIC does), so rather than patch the installed EXOTIC package — not durable,
    /// wiped out on reinstall, doesn't help other users' installs — write a second, WebObs-safe
    /// copy alongside the original with MAG/MERR/CMAG re-rounded to a realistic 3 decimal
    /// places. The original AID_AAVSO_*.txt file is left completely untouched.
    /// </summary>
    private static void CreateWebObsCompatibleAidFile(string saveDir)
    {
        try
        {
            // Recursive for the same reason as FixAavsoSecondaryObscodes above — write the
            // WebObs-safe copy next to wherever the original actually was found (Path.GetDirectoryName
            // of the match), not into the hardcoded run root, so it lands alongside the original
            // regardless of which subfolder EXOTIC happened to put it in this version.
            foreach (var file in Directory.GetFiles(saveDir, "AID_AAVSO_*.txt", SearchOption.AllDirectories))
            {
                var fileName = Path.GetFileName(file);
                if (fileName.StartsWith("AID_AAVSO_WebObs2.0_", StringComparison.OrdinalIgnoreCase))
                    continue;   // already-generated output — don't reprocess on a re-scan

                var lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].Length == 0 || lines[i][0] == '#') continue;

                    // #NAME,DATE,MAG,MERR,FILT,TRANS,MTYPE,CNAME,CMAG,KNAME,KMAG,AMASS,GROUP,CHART,NOTES
                    var fields = lines[i].Split(',');
                    if (fields.Length < 9) continue;
                    RoundField(fields, 2);   // MAG
                    RoundField(fields, 3);   // MERR
                    RoundField(fields, 8);   // CMAG
                    lines[i] = string.Join(",", fields);
                }

                var newName = "AID_AAVSO_WebObs2.0_" + fileName["AID_AAVSO_".Length..];
                var fileDir = Path.GetDirectoryName(file) ?? saveDir;
                File.WriteAllLines(Path.Combine(fileDir, newName), lines);
            }
        }
        catch { }

        static void RoundField(string[] fields, int index)
        {
            if (NumericParseService.TryParse(fields[index], out var value))
                fields[index] = value.ToString("0.0##", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    // ── Recent Sessions ───────────────────────────────────────────────────────

    private void RefreshRecentSessions()
    {
        RecentSessions.Clear();
        foreach (var s in _cfg.SessionHistory)
            RecentSessions.Add(s);
    }

    [RelayCommand]
    private async Task LoadRecentSession(SessionRecord? record)
    {
        if (record is null || !await LoadInitsFileAsync(record.Path)) return;
        // The session's own run: the inits file a run was started with sits in that run's folder.
        // Only that run is shown, not a later run inside it nor another target's; an inits file
        // kept anywhere else leaves the Results tab as it is (#123).
        var dir = Path.GetDirectoryName(Path.GetFullPath(record.Path));
        if (IsExoticRunning || dir is null || !ResultsViewModel.IsRunFolder(dir)) return;
        ShowSavedResults(dir);
    }

    private async Task<bool> LoadInitsFileAsync(string path)
    {
        try { ApplyInits(InitsReader.Parse(File.ReadAllText(path))); return true; }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Inits] ERROR loading {Path.GetFileName(path)}: {ex.Message}");
            if (ShowErrorFunc is not null) await ShowErrorFunc("Can't Load This File", $"{path}\n\n{ex.Message}");
            return false;
        }
    }

    // ── EXOTIC run timer (#80) ────────────────────────────────────────────────
    // Elapsed time shown next to "Running…" on the Results tab while EXOTIC runs, and the
    // total written to the EXOTIC log and session log when the run ends.
    private readonly Stopwatch _runStopwatch = new();
    private Avalonia.Threading.DispatcherTimer? _runTimer;

    private void StartRunTimer()
    {
        _runStopwatch.Restart();
        _runTimer?.Stop();
        _runTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _runTimer.Tick += (_, _) =>
        {
            var text = $"Running…  {FormatElapsed(_runStopwatch.Elapsed)}";
            ExoticStatusText         = text;
            Results.ExoticStatusText = text;
        };
        _runTimer.Start();
    }

    private TimeSpan StopRunTimer()
    {
        _runTimer?.Stop();
        _runTimer = null;
        _runStopwatch.Stop();
        return _runStopwatch.Elapsed;
    }

    internal static string FormatElapsed(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    // ── EXOTIC launch + output streaming ──────────────────────────────────────

    // EXOTIC 4.3.2 writes MasterBias/MasterDark/MasterFlat.fits into the lights folder while it
    // calibrates. 4.3.2 skips them on its own next scan, but 4.3.1 does NOT — it reads one as a
    // science frame and crashes (a master has no time-of-observation header, so EXOTIC's time
    // lookup throws "Header indices must be either a string, a 2-tuple, or an integer"). Move any
    // such stray masters into a subfolder before every run so neither version can trip on them.
    // Both EXOTIC versions scan the lights folder non-recursively (Path.iterdir), so the subfolder
    // is invisible to them; the files are kept (not deleted) and EXOTIC regenerates them from the
    // raw darks as needed. Only the LIGHTS folder is touched — a MasterDark the user placed in the
    // Darks folder as a calibration input is left alone.
    // Also run when a run ends (2.10.4): EXOTIC writes a fresh master during each run, and a copy
    // left behind showed up in the Image Analysis frame list as if it were a light frame.
    private (FieldScanService.Options? Options, string? Error) BuildFieldScanOptions()
    {
        var ob = Observation;
        if (string.IsNullOrWhiteSpace(ob.FitsDir) || !Directory.Exists(ob.FitsDir))
            return (null, "Set the FITS Files Directory on the Parameters tab first.");
        if (ob.FitsDirNeedsHeaderRead)
            return (null, "The FITS Files Directory has changed. Click Read FITS Header on the Parameters tab first.");
        if (!NumericParseService.TryParse(EquipmentTarget.TargetRa, out var ra) ||
            !NumericParseService.TryParse(EquipmentTarget.TargetDec, out var dec))
            return (null, "Your target's RA/Dec are not set (Parameters tab), so Field Scan can't tell which star is your target.");
        return (new FieldScanService.Options(ob.FitsDir, ob.SaveDir, FrameAnalysis.GetExcludedPaths(), ra, dec), null);
    }

    // Only a pre-release run on these lights that finished with a result replaces the kept set.
    // Even an empty set counts. Until there is one, Field Scan can still use the masters
    // moved aside before a run or after a failed or cancelled one.
    private static void QuarantineCalibrationMasters(string fitsDir, bool keep, params string[] readyMade)
    {
        IEnumerable<string> Masters(string dir) => Directory.Exists(dir)
            ? Directory.GetFiles(dir).Where(f => FrameAnalysisViewModel.IsExoticMasterName(Path.GetFileName(f))) : [];
        void MoveMasters(string from, string to)
        {
            foreach (var file in Masters(from).Except(readyMade.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(file);
                Directory.CreateDirectory(to);
                File.Move(file, Path.Combine(to, name), overwrite: true);
                SessionLogService.Write($"[Run] Moved a calibration master: {file} -> {to}");
            }
        }
        try
        {
            if (string.IsNullOrWhiteSpace(fitsDir)) return;
            var quarantine = Path.GetFullPath(Path.Combine(fitsDir, "_exotic_masters"));
            var earlier    = quarantine + " - earlier runs";
            if (!keep) { MoveMasters(fitsDir, earlier); return; }

            Directory.CreateDirectory(quarantine);
            MoveMasters(quarantine, earlier);
            MoveMasters(fitsDir, quarantine);
            foreach (var file in readyMade)
            {
                var kept = Path.Combine(quarantine, Path.GetFileName(file));
                if (!File.Exists(kept)) File.Copy(file, kept);
            }
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Run] Could not move stray calibration masters out of the lights folder: {ex.Message}");
        }
    }

    private bool AbortUnattendedRun()
    {
        if (!_isAutomationRunning) return false;
        AbortAutomation("EXOTIC runtime could not be resolved automatically.");
        _exoticCts = null;
        return true;
    }

    private async Task LaunchExoticAsync(string initsPath, bool isRetry = false, string mode = "-red",
        ExoticRuntime? preResolvedRuntime = null)
    {
        _exoticCts = new CancellationTokenSource();

        // Taken before anything is awaited: the inits file was written from these values just now. The second
        // try keeps them, as the form may hold another target by then.
        if (!isRetry || _run is null) _run = FormValues();
        var run = _run;

        // Keep EXOTIC-written calibration masters from being re-read as science frames (see helper).
        // A re-fit of a report reads no frames and writes no masters.
        var fitsDir = mode == "-pre" ? "" : run.FitsDir;
        QuarantineCalibrationMasters(fitsDir, keep: false);

        // If the caller already resolved the runtime (e.g. SaveAndRunAsync, so the EXOTIC
        // version used for the Results-folder name is guaranteed to be the same one that
        // actually runs — see the comment there), reuse it instead of resolving again.
        // ResolveAsync has its own multi-tier fallback chain (saved path → ExoticFinder →
        // general PATH/conda search), so a second independent call here could in principle
        // land on a different install than the first one did.
        var runtime = preResolvedRuntime;
        if (runtime is null)
        {
            // Prefer the active EXOTIC environment (v2.8.0+ multi-install support) over the
            // legacy single global PythonExePath — falls back to it automatically when no
            // environments are configured yet (e.g. upgrading users who haven't visited Setup).
            var activeEnv = _cfg.ExoticEnvironments.FirstOrDefault(e => e.Name == _cfg.ActiveEnvironmentName);
            var savedPythonPath = !string.IsNullOrWhiteSpace(activeEnv?.PythonExePath)
                ? activeEnv.PythonExePath
                : _cfg.PythonExePath;

            runtime = await ExoticRuntimeService.ResolveAsync(
                savedPythonPath,
                _cfg.ExoticExePath,
                _exoticCts.Token);
        }

        if (runtime is null)
        {
            if (AbortUnattendedRun()) return;
            if (BrowseExoticFunc is not null)
            {
                var selectedPath = await BrowseExoticFunc("Locate python.exe or exotic.exe for the EXOTIC environment");
                if (selectedPath is null)
                {
                    _exoticCts = null;
                    return;
                }
                if (ExoticRuntimeService.LooksLikePython(selectedPath))
                    _cfg.PythonExePath = selectedPath;
                else
                    _cfg.ExoticExePath = selectedPath;
                ConfigService.Save(_cfg);

                runtime = await ExoticRuntimeService.ResolveAsync(
                    _cfg.PythonExePath,
                    _cfg.ExoticExePath,
                    _exoticCts.Token);
            }
            if (runtime is null)
            {
                if (ShowErrorFunc is not null)
                    await ShowErrorFunc(
                        "EXOTIC not found",
                        "TransitLab could not find a Python environment that can import EXOTIC. Open Tools → Python & EXOTIC Setup and run Check System.");
                _exoticCts = null;
                return;
            }
        }

        _cfg.PythonExePath        = runtime.PythonExePath;
        Observation.PythonExePath = runtime.PythonExePath;
        if (!string.IsNullOrWhiteSpace(runtime.ExoticExePath))
        {
            _cfg.ExoticExePath        = runtime.ExoticExePath;
            Observation.ExoticExePath = runtime.ExoticExePath;
        }
        ConfigService.Save(_cfg);

        // Cache the resolved EXOTIC version for future WriteInits() calls
        // and update the Results tab label.
        if (runtime.Version is not null)
        {
            _detectedExoticVersion = runtime.Version;
            Results.ExoticVersion  = $"EXOTIC {runtime.Version}";
        }

        // Switch to Results tab (index 3: Data=0, ImageAnalysis=1, Parameters=2, Results=3, Field Scan=4, Visualizer=5, History=6)
        SelectTabFunc?.Invoke(3);

        Results.ClearLog();
        Results.ClearOutputImages();
        IsExoticRunning          = true;
        Results.IsExoticRunning  = true;
        ExoticStatusText         = "Running…  0:00";
        Results.ExoticStatusText = "Running…  0:00";
        StartRunTimer();
        _ldtkCorruptionAlerted      = false;
        _sawLdtkTracebackFrame      = false;
        _exoticInputXY = _exoticCalculatedXY = null;
        _ldtkNetworkFailureDetected = false;
        _readyMasters               = [];
        var prerelease = ExoticRuntimeService.HasPrereleaseFeatures(runtime.Version);
        var producedRealOutput = false;
        var secondTry  = false;

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PYTHONIOENCODING"] = "utf-8",
            ["PYTHONUNBUFFERED"]  = "1",
        };
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            env[e.Key!.ToString()!] = e.Value?.ToString() ?? "";
        env["PYTHONIOENCODING"] = "utf-8";
        env["PYTHONUNBUFFERED"]  = "1";
        var log = new StringBuilder();

        AppendLog($"▶  {runtime.PythonExePath} -u -m exotic.exotic {mode} \"{initsPath}\"\n\n");
        if (mode != "-pre")
            foreach (var (kind, dir) in new[] { ("darks", run.DarksDir), ("flats", run.FlatsDir), ("bias frames", run.BiasDir) })
                if (!string.IsNullOrWhiteSpace(dir) && !DebayerService.HasCalibrationFrames(dir, prerelease))
                    AppendLog($"⚠  This run uses no {kind}: {(!prerelease && File.Exists(dir) ? "EXOTIC 4.3.1 takes a folder, not the file" : "there are no FITS files in")} {dir}\n\n");

        try
        {
            await ExoticInstallService.CompleteLdtkServerFileListAsync(
                runtime.PythonExePath, new Progress<string>(msg => AppendLog(msg + "\n")), _exoticCts.Token);

            var psi = new ProcessStartInfo
            {
                FileName               = runtime.PythonExePath,
                ArgumentList           = { "-u", "-m", "exotic.exotic", mode, initsPath },
                WorkingDirectory       = System.IO.Path.GetDirectoryName(initsPath) ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile),
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                RedirectStandardInput  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding  = Encoding.UTF8,
                StandardInputEncoding  = new UTF8Encoding(false),   // PYTHONIOENCODING below covers all three
            };

            // Advanced switches (Settings → Advanced) — all four only exist in the EXOTIC
            // 4.3.2 pre-release dev build; Stable errors on an unrecognized argument, so these
            // are only appended when the runtime actually resolved to that build, regardless
            // of whether the toggle happens to be on.
            if (prerelease)
            {
                if (_cfg.NonInteractiveRun)
                    psi.ArgumentList.Add("--non-interactive-run");
                if (_cfg.UseNextAstroVariabilityServer)
                    psi.ArgumentList.Add("--use-nextastro-variability-server");
                if (_cfg.MultiprocessTransformations is int mpt)
                {
                    psi.ArgumentList.Add("--multiprocess-transformations");
                    psi.ArgumentList.Add(mpt.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                if (_cfg.MultiprocessLightcurveFits is int mplf)
                {
                    psi.ArgumentList.Add("--multiprocess-lightcurve-fits");
                    psi.ArgumentList.Add(mplf.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            // The line above names only the inits file; these change how EXOTIC reduces (multiprocessing
            // takes another aperture search), so a log must show them to tell two runs apart.
            if (psi.ArgumentList.Count > 5)
                AppendLog($"   with Advanced switches: {string.Join(" ", psi.ArgumentList.Skip(5))}\n\n");

            foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

            // Delete stale exotic.log so EXOTIC's TimedRotatingFileHandler has nothing
            // to rotate on cross-day runs (avoids PermissionError: [WinError 32] spam).
            var exoticLogPath = Path.Combine(psi.WorkingDirectory, "exotic.log");
            if (File.Exists(exoticLogPath))
                try { File.Delete(exoticLogPath); } catch { }

            using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _exoticProcess = proc;
            proc.Start();

            // Stderr: simple background thread
            // EXOTIC 4.3.1 leaves an error that ends it to Python, which prints it here and
            // nowhere else: the first line after the traceback that isn't indented.
            string? crash = null;
            var stderrTask = Task.Run(() =>
            {
                string? line;
                bool inTraceback = false, ignored = false;
                while ((line = proc.StandardError.ReadLine()) is not null)
                {
                    if (line.StartsWith("Traceback (most recent call last)", StringComparison.Ordinal)) inTraceback = !ignored;
                    else if (inTraceback && line.Length > 0 && !char.IsWhiteSpace(line[0])) { crash = line.Trim(); inTraceback = false; }
                    ignored = line.StartsWith("Exception ignored", StringComparison.Ordinal);
                    CheckCoordinateMismatch(line);
                    CheckLdtkCorruption(line);
                    AppendLog(line + "\n");
                }
            });

            // Stdout: interactive — surfaces EXOTIC prompts to the user in the Results tab
            await ReadStdoutInteractiveAsync(proc, _exoticCts.Token);

            if (_exoticCts.IsCancellationRequested)
            {
                await Task.Run(() => proc.WaitForExit(15_000));   // CancelExotic is ending it
                throw new OperationCanceledException();
            }
            await stderrTask;
            await Task.Run(() => proc.WaitForExit());

            var rc              = proc.ExitCode;
            var succeeded       = rc == 0;
            secondTry           = !succeeded && _ldtkNetworkFailureDetected && !isRetry;
            producedRealOutput  = succeeded && HasRealExoticOutput(psi.WorkingDirectory);
            var errorLogPath    = FindExoticErrorLogPath(psi.WorkingDirectory);
            var logged          = errorLogPath is not null ? TryReadLastErrorFromLog(errorLogPath) : null;
            var reason          = succeeded || prerelease ? logged ?? crash : crash ?? logged;

            if (rc == 0 && !producedRealOutput)
            {
                AppendLog("\n⚠  EXOTIC exited normally, but produced no report, light curve, or fitted parameters.\n");
                AppendLog(reason is not null
                    ? $"   Likely cause (from EXOTIC's own run log): {reason}\n"
                    : "   Check that run's Diagnostics folder for EXOTIC's own run log — it may explain why nothing was produced.\n");
            }
            else
            {
                AppendLog(rc == 0
                    ? "\n✓  EXOTIC finished successfully.\n"
                    : $"\n✗  EXOTIC exited with code {rc}.\n");
            }
            if (rc != 0 && errorLogPath is not null)
                AppendLog($"   Detailed error log: {errorLogPath}\n");
            if (rc != 0 && reason is not null)
                AppendLog($"   Likely cause: {reason}\n");
        }
        catch (OperationCanceledException)
        {
            AppendLog("\n⏹  EXOTIC run cancelled.\n");
        }
        finally
        {
            var runTime = StopRunTimer();
            // (EXOTIC 4.3.1 writes no masters, and the ones of a run on staged raw frames don't fit the lights.)
            QuarantineCalibrationMasters(fitsDir, producedRealOutput && prerelease && _exoticDebayerPlan is null, [.. _readyMasters]);
            AppendLog($"\n⏱  Run time: {FormatElapsed(runTime)}\n");
            SessionLogService.Write($"[Run] Run time: {FormatElapsed(runTime)}");
            _exoticProcess   = null;
            if (!secondTry) SetExoticIdle();
        }

        // The second try is still this run: Cancel has to work while its files download, and nothing else may start.
        if (secondTry)
        {
            ExoticStatusText = Results.ExoticStatusText = "Fetching limb-darkening data…";
            if (await TryFetchLdtkFallbackForRunAsync(run, runtime.PythonExePath, _exoticCts.Token))
            {
                AppendLog("\n🔁  Retrying EXOTIC now that the required limb-darkening data has been fetched via HTTPS…\n");
                await LaunchExoticAsync(initsPath, isRetry: true, mode: mode, preResolvedRuntime: runtime);
            }
            else SetExoticIdle();
        }
    }

    private void SetExoticIdle()
    {
        IsExoticRunning  = Results.IsExoticRunning  = false;
        ExoticStatusText = Results.ExoticStatusText = "";
    }

    /// <summary>
    /// Fetches just the ldtk grid files the run's target needs (via the HTTPS PHOENIX
    /// mirrors) when EXOTIC's FTP connection to the limb-darkening server fails outright
    /// — e.g. a firewall blocking passive-mode FTP data connections. Used to automatically
    /// recover from that failure and retry the run once, without a full ~2 GB download.
    /// </summary>
    private async Task<bool> TryFetchLdtkFallbackForRunAsync(RunValues run, string pythonExe, CancellationToken ct)
    {
        try
        {
            NumericParseService.TryParse(run.Teff, out var teff);
            NumericParseService.TryParse(run.TeffPlus, out var teffPlus);
            NumericParseService.TryParse(run.TeffMinus, out var teffMinus);
            NumericParseService.TryParse(run.Logg, out var logg);
            NumericParseService.TryParse(run.LoggPlus, out var loggPlus);
            NumericParseService.TryParse(run.LoggMinus, out var loggMinus);
            NumericParseService.TryParse(run.Metallicity, out var z);
            NumericParseService.TryParse(run.MetallicityPlus, out var zPlus);
            NumericParseService.TryParse(run.MetallicityMinus, out var zMinus);

            if (teff <= 0)
            {
                AppendLog("⚠  Could not determine the target's Teff/logg/metallicity — skipping automatic ldtk fallback.\n");
                return false;
            }

            AppendLog("⟳  Fetching the required limb-darkening data via an HTTPS mirror…\n");
            var progress = new Progress<string>(msg => AppendLog(msg + "\n"));
            await ExoticInstallService.FetchLdtkFilesForTargetAsync(
                pythonExe,
                teff, Math.Max(teffPlus, teffMinus),
                logg, Math.Max(loggPlus, loggMinus),
                z, Math.Max(zPlus, zMinus),
                progress, ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            AppendLog("\n⏹  EXOTIC run cancelled.\n");
            return false;
        }
        catch (Exception ex)
        {
            AppendLog($"✗  ldtk HTTPS fallback failed: {ex.Message}\n");
            return false;
        }
    }

    [RelayCommand]
    private void CancelExotic()
    {
        SessionLogService.Write("[Run] User cancelled EXOTIC run.");
        _exoticCts?.Cancel();
        Results.CancelPrompt();
        Task.Run(StopExoticProcess);
    }

    /// <summary>Ends EXOTIC and every process it started.</summary>
    private void StopExoticProcess()
    {
        if (_exoticProcess is not { } proc) return;
        try
        {
            // A venv's python.exe only launches the real Python. Kill(entireProcessTree) ends that launcher
            // first, which takes the real Python with it, and then finds no children to end: EXOTIC's worker
            // processes would stay in memory. taskkill lists the whole tree before it ends anything.
            if (OperatingSystem.IsWindows())
            {
                using var taskkill = Process.Start(new ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "taskkill.exe"), $"/T /F /PID {proc.Id}")
                    { UseShellExecute = false, CreateNoWindow = true });
                taskkill?.WaitForExit(10_000);
            }
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { /* it ended by itself */ }
    }

    /// <summary>
    /// Reads EXOTIC's stdout char-by-char via a Channel. Lines are flushed to the log
    /// immediately. After a 250 ms silence, if the accumulated buffer looks like a prompt
    /// (ends with ": ") it is surfaced to the user via <see cref="ResultsViewModel.RequestPromptAsync"/>
    /// and the user's response is written to stdin.
    /// </summary>
    private async Task ReadStdoutInteractiveAsync(Process proc, CancellationToken outerCt)
    {
        var channel = Channel.CreateUnbounded<char>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var buf = new StringBuilder();

        // Background thread: push chars into the channel
        var readerThread = new Thread(() =>
        {
            try
            {
                int c;
                while ((c = proc.StandardOutput.Read()) != -1)
                    channel.Writer.TryWrite((char)c);
            }
            finally { channel.Writer.Complete(); }
        }) { IsBackground = true, Name = "exotic-stdout" };
        readerThread.Start();

        while (true)
        {
            char ch;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                cts.CancelAfter(250);
                ch = await channel.Reader.ReadAsync(cts.Token);
            }
            catch (ChannelClosedException)
            {
                break; // stdout EOF — process has finished writing
            }
            catch (OperationCanceledException) when (outerCt.IsCancellationRequested)
            {
                break; // user cancelled the run
            }
            catch (OperationCanceledException)
            {
                // 250 ms timeout — no chars arrived; check for a prompt
                FlushSpinnerFrame();
                if (buf.Length > 0)
                {
                    var text = buf.ToString();
                    AppendLog(text);
                    buf.Clear();

                    if (IsPromptLike(text))
                    {
                        string response;
                        var stripped = Regex.Replace(text, @"\x1B\[[^m]*m", "");
                        if (stripped.Contains("Secondary Observer"))
                        {
                            // Always auto-send secondary codes: the run's, which the form may no longer hold
                            response = _run?.SecondaryCode ?? Observation.SecondaryCode ?? "";
                        }
                        else if (Results.AutoAnswerPrompts && stripped.Contains("Enter 1 or 2"))
                        {
                            // Auto mode: use launcher's defined parameters, no prompt needed
                            response = "1";
                        }
                        else if (Results.AutoAnswerPrompts && stripped.Contains("re-enter the pixel coordinates")
                                 && !IsLargePixelMismatch(stripped))
                        {
                            // Keep TransitLab's Target X,Y: it is within what proper motion explains
                            // (issue #63; EXOTIC corrects for proper motion only when the inits file has
                            // the distance and both motions). A larger difference goes to the user.
                            response = "n";
                        }
                        else if (stripped.Contains("re-enter the pixel coordinates"))
                        {
                            // Manual mode, or a mismatch larger than proper motion explains: the
                            // stored Target X,Y is likely from other frames (an old inits.json, or
                            // frames solved again since). Ask the user.
                            response = await Results.RequestPromptAsync(text);
                        }
                        else if (Results.AutoAnswerPrompts && stripped.Contains("Auto-fill missing candidate parameters"))
                        {
                            // Settings → Advanced → "NextAstro candidate auto-fill" = Ask (issue #88).
                            // Auto mode answers yes, matching EXOTIC's own unattended behavior:
                            // it fills only parameters that are missing, never overwrites inputs.
                            response = "y";
                        }
                        else if (stripped.Contains("alternate image extension"))
                        {
                            // No alternate extension needed — avoids re-entering calibration loop
                            response = "n";
                        }
                        else
                        {
                            // This includes "Enter the directory path where Darks files are located":
                            // EXOTIC asks it only after turning down the folder it was given, so
                            // sending the same folder again would go round in circles.
                            response = await Results.RequestPromptAsync(text);
                        }

                        try { proc.StandardInput.WriteLine(response); } catch { }
                    }
                }
                // If the channel writer is done and the buffer is drained, we're finished
                if (channel.Reader.Completion.IsCompleted) break;
                continue;
            }

            if (ch != '\n') FlushSpinnerFrame();
            buf.Append(ch);
            if (ch == '\n')
            {
                var line = buf.ToString();
                CheckCoordinateMismatch(line);
                if (Regex.Match(line, @"Using existing master \w+ from (.+\.fits(?:\.fz)?); ", RegexOptions.IgnoreCase) is { Success: true } master)
                    _readyMasters.Add(master.Groups[1].Value);
                CheckLdtkCorruption(line);
                AppendLog(line);
                buf.Clear();
            }
        }

        // Carriage return on its own: EXOTIC spinner frame — update UI in place, no session log.
        // Followed by a line feed it is how every line ends on Windows.
        void FlushSpinnerFrame()
        {
            if (buf.Length == 0 || buf[^1] != '\r') return;
            var frame = buf.ToString().TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(frame))
                UpdateSpinnerLine(frame);
            buf.Clear();
        }

        // Flush any partial line that did not end with \n
        FlushSpinnerFrame();
        if (buf.Length > 0) AppendLog(buf.ToString());

        try { proc.StandardInput.Close(); } catch { }
    }

    /// <summary>True when the two positions EXOTIC printed before its "re-enter the pixel
    /// coordinates?" question are further apart than the target's proper motion can explain. Auto
    /// mode then asks the user instead of keeping the stored position.</summary>
    private bool IsLargePixelMismatch(string promptText)
    {
        ReadExoticPixelPositions(promptText);
        if (_exoticInputXY is not { } a || _exoticCalculatedXY is not { } b) return false;
        var (pmRa, pmDec, scale) = _run is { } run ? (run.PmRa, run.PmDec, run.PixelScale)
                                                   : (EquipmentTarget.PmRa, EquipmentTarget.PmDec, EquipmentTarget.PixelScale);
        var allowed = AllowedPixelShift(pmRa, pmDec, scale, DateTime.UtcNow.Year);
        var shift   = Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
        var large   = shift > allowed;
        SessionLogService.Write($"[EXOTIC] Pixel check: input [{a.X}, {a.Y}], EXOTIC's [{b.X}, {b.Y}], {shift:F1} px apart " +
            $"(allowed {allowed:F1} px): {(large ? "asking the user" : "kept the input")}");
        if (large)
            AppendLog($"\n⚠  The Target X,Y given to EXOTIC is {shift:F0} px from where EXOTIC finds the target, more than " +
                      "proper motion explains. It may come from other frames (an older inits.json, or frames solved again " +
                      "since). Answer y to enter EXOTIC's position, or n to keep yours.\n");
        return large;
    }

    /// <summary>The largest distance, in pixels, between TransitLab's Target X,Y and EXOTIC's
    /// calculated one that proper motion explains. EXOTIC corrects its position for proper motion
    /// when the inits file has the star's distance and both motions; without them it places the
    /// catalog position. Five pixels for centering, plus twice the motion since 2000, covers both.</summary>
    public static double AllowedPixelShift(string pmRa, string pmDec, string pixelScale, int year)
    {
        const double basePx = 5;
        if (!NumericParseService.TryParse(pixelScale, out var scale) || scale <= 0) scale = 1;   // unknown: 1"/px
        NumericParseService.TryParse(pmRa,  out var pra);
        NumericParseService.TryParse(pmDec, out var pdec);
        var arcsec = Math.Sqrt(pra * pra + pdec * pdec) / 1000.0 * Math.Max(0, year - 2000);
        return basePx + 2 * arcsec / scale;
    }

    private void ReadExoticPixelPositions(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            // EXOTIC 4.3.1 prints whole pixels; the pre-release prints floats ("[378.2266465838459, 229.79]")
            // after a time stamp.
            var m = Regex.Match(line, @"\[\s*(-?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)\s*,\s*(-?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)\s*\]");
            if (!m.Success) continue;
            var xy = ((int)Math.Round(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)),
                      (int)Math.Round(double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)));
            if (line.Contains("Your input pixel coordinates"))           _exoticInputXY      = xy;
            else if (line.Contains("calculated pixel coordinates"))      _exoticCalculatedXY = xy;
        }
    }

    private void CheckCoordinateMismatch(string line)
    {
        ReadExoticPixelPositions(line);
        if (!line.Contains("does not match the target") &&
            !line.Contains("pixel position of your target")) return;

        var m = Regex.Match(line, @"\[\s*(\d+)\s*,\s*(\d+)\s*\]");
        if (m.Success &&
            int.TryParse(m.Groups[1].Value, out var nx) &&
            int.TryParse(m.Groups[2].Value, out var ny))
        {
            // Onto the form only while it holds this run's target: another one may have been loaded since.
            var run = _run;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (run is null || FormHoldsRun(run)) EquipmentTarget.TargetXY = $"[{nx}, {ny}]";
                else SessionLogService.Write($"[Run] EXOTIC's target position [{nx}, {ny}] is not put on the form: it holds another target now.");
            });
        }
    }

    /// <summary>
    /// Detects the ldtk "Empty or corrupt FITS file" crash (a corrupted/incomplete
    /// limb-darkening model cache file, unrelated to the user's own FITS data) and
    /// points the user at Tools → Clear ldtk Cache instead of leaving them with a
    /// raw Python traceback.
    /// </summary>
    private void CheckLdtkCorruption(string line)
    {
        // Track whether we're currently inside an ldtk stack frame in a traceback, so a
        // generic network-error line a few lines later can be attributed to ldtk specifically
        // rather than an unrelated timeout (e.g. an NEA or AAVSO query).
        if (line.Contains("ldtk/client.py", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("ldtk\\client.py", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("ldtk/ldtk.py", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("ldtk\\ldtk.py", StringComparison.OrdinalIgnoreCase))
        {
            _sawLdtkTracebackFrame = true;
        }

        // Without an ldtk frame before it, this is about one of the user's own images.
        if (!_ldtkCorruptionAlerted && _sawLdtkTracebackFrame && line.Contains("Empty or corrupt FITS file"))
        {
            _ldtkCorruptionAlerted = true;
            if (ShowErrorFunc is not null)
                Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
                    await ShowErrorFunc("Limb-Darkening Cache Corrupted",
                        "EXOTIC hit a corrupted or incomplete cache file used for limb-darkening " +
                        "calculations. This is not a problem with your FITS data or with TransitLab " +
                        "— it's a local file left over from an interrupted download.\n\n" +
                        "Recommended fix: go to Tools → Clear ldtk Cache, then re-run this reduction."));
            return;
        }

        if (!_ldtkNetworkFailureDetected && _sawLdtkTracebackFrame &&
            (line.Contains("TimeoutError") ||
             line.Contains("ConnectionRefusedError") ||
             line.Contains("[Errno 60]") ||
             line.Contains("[Errno 61]") ||
             (line.Contains("OSError") && line.Contains("timed out"))))
        {
            _ldtkNetworkFailureDetected = true;
            AppendLog("\n⚠  ldtk could not reach its FTP server (likely a network/firewall issue) — " +
                       "TransitLab will fetch the required data via an HTTPS mirror and retry automatically.\n");
        }
    }

    private static bool IsPromptLike(string text)
    {
        // Strip ANSI colour codes before checking
        var stripped = Regex.Replace(text, @"\x1B\[[^m]*m", "");
        var t = stripped.TrimEnd('\r', '\n').TrimEnd();
        return t.EndsWith(": ") || t.EndsWith(":");
    }

    private void AppendLog(string text)
    {
        text = ResultsViewModel.StripAnsi(text);
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(trimmed))
                SessionLogService.Write($"[EXOTIC] {trimmed}");
        }
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            Results.AppendLog(text));
    }

    /// <summary>
    /// Called for each \r-terminated EXOTIC spinner frame.
    /// Updates the UI in place — no session log entry (spinner frames are transient).
    /// </summary>
    private void UpdateSpinnerLine(string text) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            Results.UpdateSpinnerLine(ResultsViewModel.StripAnsi(text)));

    private void RecordSession(string path)
    {
        var planet = EquipmentTarget.PlanetName.Trim();
        var label  = string.IsNullOrEmpty(planet)
            ? $"Session  {DateTime.Now:yyyy-MM-dd HH:mm}"
            : $"{planet}  {DateTime.Now:yyyy-MM-dd}";
        _cfg.SessionHistory.Insert(0, new SessionRecord { Label = label, Path = path });
        if (_cfg.SessionHistory.Count > 10) _cfg.SessionHistory.RemoveAt(10);
        ConfigService.Save(_cfg);
        RefreshRecentSessions();
    }

    [RelayCommand]
    private async Task SaveInitsOnly()
    {
        SessionLogService.Write("[Session] User clicked Save inits Only");
        if (SaveFilePickerFunc is null) return;
        if (Observation.HasPreviousFolderValues)
        {
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Read FITS Header Required",
                    "The values on the form are still those of the previous FITS Files Directory.\n\n" +
                    "Please click 'Read FITS Header' on the Parameters tab, then save the file.");
            return;
        }
        var ts  = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var dir = InitsDefaultPath();
        var path = await SaveFilePickerFunc($"inits_{ts}.json", dir);
        if (path is null) return;
        WriteInits(path, forLater: true);
    }

    [RelayCommand]
    private async Task LoadInits()
    {
        SessionLogService.Write("[Session] User clicked Load previous inits");
        if (OpenFilePickerFunc is null) return;
        var path = await OpenFilePickerFunc(
            string.IsNullOrEmpty(_cfg.LastInitsDir) ? InitsDefaultPath() : _cfg.LastInitsDir);
        if (path is null || !await LoadInitsFileAsync(path)) return;
        _cfg.LastInitsDir = Path.GetDirectoryName(path) ?? _cfg.LastInitsDir;
        ConfigService.Save(_cfg);
    }

    // ── Import AAVSO Report (-pre / --prereduced) ─────────────────────────────

    /// <summary>
    /// Re-fit an existing "AAVSO_&lt;planet&gt;_&lt;date&gt;.txt" Exoplanet Watch report via EXOTIC's
    /// -pre mode — no FITS files, comp star selection, or plate solve needed. The orbital solution
    /// (period, Rp/Rs, a/Rs, inc, ecc, Tc) is recovered exactly from the file's own #PRIORS-XC and
    /// #TIMING-XC metadata; only stellar parameters (Teff/logg/FeH, needed solely for EXOTIC's own
    /// limb-darkening recompute) come from a fresh NASA Exoplanet Archive query, and so does the
    /// published Tc for a report written before EXOTIC 4.3.2, which has only the night's own, for
    /// one whose Tc EXOTIC 4.3.1 can't use, or for one whose Tc is the archive's, rounded.
    /// </summary>
    [RelayCommand]
    private async Task ImportAavsoReport()
    {
        SessionLogService.Write("[Run] User clicked Import AAVSO Report");
        if (await MustWaitForRunAsync("Importing a report starts EXOTIC too. Let this run finish or cancel it, then import the report.")) return;
        await OneRunAsync(ImportAavsoReportAsync);
    }

    private async Task ImportAavsoReportAsync()
    {
        if (OpenAavsoFilePickerFunc is null) return;

        var path = await OpenAavsoFilePickerFunc(
            string.IsNullOrEmpty(_cfg.LastInitsDir) ? InitsDefaultPath() : _cfg.LastInitsDir);
        if (path is null) return;

        AavsoReportImportService.AavsoReportData data;
        try
        {
            data = AavsoReportImportService.Parse(path);
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Run] Import AAVSO Report — ERROR parsing {Path.GetFileName(path)}: {ex.Message}");
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Can't Import This File", ex.Message);
            return;
        }

        if (!await ApplyReportAsync(data)) return;
        var et = EquipmentTarget;
        var ob = Observation;

        var preReduced = new PreReducedExtras(
            PreredFilePath: path,
            FileTimeFormat: data.FileTimeFormat,
            FileUnits:      data.FileUnits,
            Exposure:       data.Exposure,
            CompStarRa:     data.CompStarRa, CompStarDec: data.CompStarDec,
            CompStarX:      data.CompStarX,  CompStarY:   data.CompStarY);

        // Output into a fresh subfolder next to the source file — never overwrite the
        // AAVSO report being imported (a rerun would reproduce an identically-named file).
        var originalSaveDir = ob.SaveDir;
        var reimportDir = Path.Combine(
            Path.GetDirectoryName(path) ?? InitsDefaultPath(),
            $"pre_import_{DateTime.Now:yyyyMMdd_HHmmss}");
        if (!await MakeResultsFolderAsync(reimportDir, "The results go next to the report: copy it to a folder you can write to, then import it again.")) return;
        ob.SaveDir = reimportDir;
        _saveDirs  = (originalSaveDir, reimportDir);

        var initsPath = Path.Combine(reimportDir, $"inits_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        WriteInits(initsPath, preReduced);
        RecordSession(initsPath);
        SessionLogService.Write($"[Run] Import AAVSO Report — starting EXOTIC -pre — planet: \"{et.PlanetName}\", source: {path}, output: {reimportDir}");

        Results.IsQuickLookRun = false;
        var svOnly = et.StellarVariabilityOnly;   // the run's, for its results

        try
        {
            await LaunchExoticAsync(initsPath, mode: "-pre");
        }
        finally
        {
            FixAavsoSecondaryObscodes(reimportDir);
            CreateWebObsCompatibleAidFile(reimportDir);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Results.LoadOutputImages(reimportDir, svOnly);
                Results.ScanOutputFiles(reimportDir, svOnly);
            });
        }
    }

    /// <summary>Fills the form from a report and the archive; false if the archive can't supply the
    /// star's values.</summary>
    private async Task<bool> ApplyReportAsync(AavsoReportImportService.AavsoReportData data)
    {
        var et = EquipmentTarget;
        var ob = Observation;

        // Nothing on the form is about the frames in the Lights folder from here on: neither the previous night's date and
        // site nor its planet, whose values would stay wherever the archive has none for this one.
        ob.SetLights(ob.FitsDir, "");
        ob.FitsHeaderStatus = "";
        // EXOTIC 4.3.1 asks for a site even where it doesn't use it, as here, and its reports have none.
        // (4.3.2 takes the report's own, and would write any other one into the new report.)
        ClearPreviousNight(keepSite: !IsPrereleaseActive);
        ob.ObsDate    = data.ObsDate;
        et.PlanetName = data.PlanetName;
        if (!await et.FetchFromNeaAsync())
        {
            SessionLogService.Write("[Run] Import AAVSO Report — stopped: another target was loaded during the NEA lookup");
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Import Stopped",
                    $"Another target was loaded while NASA's archive was asked about \"{data.PlanetName}\". To fit the report again, import it once more.");
            return false;
        }

        if (et.NeaStatus.StartsWith('✗'))
        {
            ob.RecordPreviousValues();
            SessionLogService.Write($"[Run] Import AAVSO Report — aborted, NEA lookup failed for stellar parameters: {et.NeaStatus}");
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Can't Import This File",
                    $"The orbital solution was recovered from the file, but a NASA Exoplanet Archive lookup for " +
                    $"\"{data.PlanetName}\" (needed for stellar Teff/logg/FeH, which drive limb-darkening, and for some reports' mid-transit time) failed:\n\n{et.NeaStatus}\n\n" +
                    "Correct the planet name in this file or try again once NEA is reachable.");
            return false;
        }

        static string S(double v)  => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        static string? SU(double? v) => v is double d ? S(d) : null;

        // Override the fit-driving parameters with the file's own exact original values —
        // NEA is only trusted above for stellar parameters, never for the orbital solution (but for
        // the published Tc, when the file has none, none EXOTIC 4.3.1 can use, or the archive's, rounded).
        et.OrbitalPeriod       = S(data.Period);
        et.OrbitalPeriodUnc    = SU(data.PeriodUnc) ?? "";
        et.RpRs                = S(data.RpRs);
        et.RpRsUnc             = SU(data.RpRsUnc) ?? "";
        et.ARs                 = S(data.ARs);
        et.ARsUnc              = SU(data.ARsUnc) ?? "";
        et.Inclination         = S(data.Inc);
        et.InclinationUnc      = SU(data.IncUnc) ?? "";
        et.Eccentricity        = S(data.Ecc);
        // TransitLab used to round the archive's time to ten significant digits. Where the report has such a time,
        // but not its standard or not its uncertainty, the archive's own stays. (Not for EXOTIC 4.3.1 when the
        // time isn't in BJD_TDB: it would take the archive's for that, and the report may have it converted.)
        if ((string.IsNullOrEmpty(data.TcStandard) || data.TcUnc is null) &&
            (IsPrereleaseActive || InitsReader.IsBjdTdb(data.TcStandard)) &&
            AavsoReportImportService.IsRounded(et.MidTransitTime, data.TcText))
        {
            if (string.IsNullOrWhiteSpace(et.MidTransitTimeUnc)) et.MidTransitTimeUnc = SU(data.TcUnc) ?? "";
        }
        // EXOTIC 4.3.1 doesn't know time standards, so it gets the time already converted. Without a
        // conversion the archive's time stays, as for a report without one.
        else if (data.Tc is double tc && (IsPrereleaseActive ? tc : data.TcBjdTdb) is double usable)
        {
            et.SetMidTransitTime(IsPrereleaseActive || InitsReader.IsBjdTdb(data.TcStandard)
                ? (S(tc), data.TcStandard, data.TcReference) : (S(usable), "", ""));
            et.MidTransitTimeUnc = SU(data.TcUnc) ?? "";
        }
        else if (string.IsNullOrWhiteSpace(et.MidTransitTime))
        {
            // Neither the report nor the archive has a published time to use. With the night's own, the
            // fit still runs, but its timing offset comes out as zero.
            et.MidTransitTime    = S(data.FittedTc);
            et.MidTransitTimeUnc = SU(data.FittedTcUnc) ?? "";
        }
        et.HostStarName        = string.IsNullOrWhiteSpace(et.HostStarName) ? data.HostStarName : et.HostStarName;

        et.SetFilter(data.Filter, SU(data.WlMin) ?? "", SU(data.WlMax) ?? "");
        et.CameraType  = data.Camera;
        et.Binning     = data.Binning;
        et.Notes       = data.Notes;
        ob.AavsoCode      = data.ObsCode;
        ob.SecondaryCode  = data.SecondaryObsCodes;
        et.RecordLoadedPlanet();
        ob.RecordPreviousValues();
        return true;
    }

    private void RecordSubmissionFromFinalParams()
    {
        // Observation.SaveDir has already been reset to the base Save Plots directory by the
        // time this runs (Submit is a separate, later click) — the actual FinalParams_*.json
        // lives in the run's own per-run output subfolder (v2.8.0+), which only Results'
        // last-scanned report path still knows. Using Observation.SaveDir here silently found
        // nothing and never added a History row. Fall back to it only if the report path is
        // somehow unavailable.
        var report    = Results.ReportFullPath;
        var reportDir = !string.IsNullOrEmpty(report) ? Path.GetDirectoryName(report) : Observation.SaveDir;
        if (string.IsNullOrEmpty(reportDir)) return;

        // EXOTIC's dev keeps moving FinalParams_*.json to different subfolders between versions
        // (confirmed twice now: a bare run root, then an "AAVSO_Files"-sibling layout) — rather
        // than chasing each new location by name, search the report's whole run folder: the
        // report's own folder, or the one its AAVSO_Files is in.
        var runDir = Path.GetFileName(reportDir) == "AAVSO_Files" ? Path.GetDirectoryName(reportDir)! : reportDir;
        var candidates = Directory.Exists(runDir) ? ResultsViewModel.TargetFiles(runDir, "FinalParams_*.json") : [];
        if (candidates.Count == 0) return;

        var latest = candidates.OrderByDescending(File.GetLastWriteTime).First();
        try
        {
            var json = File.ReadAllText(latest);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("FINAL PLANETARY PARAMETERS", out var pp)) return;

            // Since October 2026 EXOTIC 4.3.2 writes the posterior interval under a parameter's own name
            // ("0.1715 -0.0062/+0.0066") and the best fit with its adjusted uncertainty ("0.1730 +/- 0.0087")
            // under that name plus a suffix, so the suffixed one is looked for first. For Rp/R* its AAVSO
            // report has that uncertainty; for the mid-transit time and the inclination the report has the
            // model fit's, and this is the larger of the two, with the red noise.
            static (string Val, string Unc) ParseVU(JsonElement el, string key)
            {
                bool hasAdjusted = el.TryGetProperty(key + " best-fit with adjusted uncertainty", out var v) &&
                                   !string.IsNullOrWhiteSpace(v.ToString());
                if (!hasAdjusted && !el.TryGetProperty(key, out v)) return ("", "");
                var s   = v.ToString().Trim();
                var idx = s.IndexOf("+/-");
                if (idx < 0) return (s.Split(' ')[0], "");
                return (s[..idx].Trim(), s[(idx + 3)..].Trim().Split(' ')[0]);
            }

            // Try both key names for fields renamed in EXOTIC 4.3.2
            static (string Val, string Unc) ParseVUAny(JsonElement el, params string[] keys)
            {
                foreach (var k in keys) { var r = ParseVU(el, k); if (r.Val != "") return r; }
                return ("", "");
            }

            var (tmidV,  tmidU)  = ParseVU(pp, "Mid-Transit Time (Tmid)");
            var (depthV, depthU) = ParseVUAny(pp,
                "Radius-ratio area depth (Rp/R*)^2",   // EXOTIC 4.3.2+
                "Transit depth (Rp/Rs)^2");              // EXOTIC 4.3.1 and earlier
            var (incV,   _)      = ParseVU(pp, "Orbital Inclination (inc)");
            var (durV,   _)      = ParseVU(pp, "Transit Duration (day)");

            // Scatter key renamed in EXOTIC 4.3.2
            string scatter = "";
            foreach (var scatterKey in new[] {
                "Residual scatter around full model fit",       // EXOTIC 4.3.2+
                "Scatter in the residuals of the lightcurve fit is" }) // EXOTIC 4.3.1
            {
                if (pp.TryGetProperty(scatterKey, out var sv))
                { scatter = sv.ToString().Replace("%", "").Trim(); break; }
            }

            // Rp/Rs: read directly if available (EXOTIC 4.3.2+), otherwise derive from depth
            var (rpRsDirect, rpRsDirectUnc) = ParseVUAny(pp,
                "Ratio of Planet to Stellar Radius (Rp/R*)");  // EXOTIC 4.3.2+
            string rpRs, rpRsUnc;
            if (!string.IsNullOrEmpty(rpRsDirect))
            {
                rpRs    = rpRsDirect;
                rpRsUnc = rpRsDirectUnc;
            }
            else
            {
                // Derive from depth percentage: depth% = (Rp/Rs)^2 * 100
                rpRs = depthV; rpRsUnc = depthU;
                if (NumericParseService.TryParse(depthV, out var dv) &&
                    NumericParseService.TryParse(depthU, out var du) && dv > 0.1)
                {
                    rpRs    = (dv / 100.0).ToString("F6");
                    rpRsUnc = (du / 100.0).ToString("F6");
                }
            }

            string snr = "";
            if (NumericParseService.TryParse(rpRs, out var rv) &&
                NumericParseService.TryParse(rpRsUnc, out var ru) && ru > 0)
                snr = (rv / ru).ToString("F1");

            var planet  = EquipmentTarget.PlanetName.Trim();
            var obsDate = Observation.ObsDate;
            // The form can hold another target by now, or nothing after a restart; the report can't.
            if (File.Exists(report))
            {
                var header = AavsoReportImportService.ReadHeader(report);
                if (header.GetValueOrDefault("EXOPLANET_NAME")       is { Length: > 0 } p) planet  = p;
                if (AavsoReportImportService.NightOf(report, header) is { Length: > 0 } d) obsDate = d;
            }
            if (string.IsNullOrEmpty(obsDate) &&
                NumericParseService.TryParse(tmidV, out var jd))
            {
                try
                {
                    var dt = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)
                                 .AddDays(jd - 2451545.0);
                    obsDate = dt.ToString("dd-MMM-yyyy").ToUpper();
                }
                catch { }
            }

            var entry = new Models.HistoryEntry
            {
                Planet    = planet,
                Obs       = Observation.AavsoCode,
                ObsDate   = obsDate,
                Submitted = DateTime.Today,
                Tmid      = tmidV,
                TmidUnc   = tmidU,
                RpRs      = rpRs,
                RpRsUnc   = rpRsUnc,
                Snr       = snr,
                Depth     = depthV,
                Inc       = incV,
                Duration  = durV,
                Scatter   = scatter,
            };

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                History.Entries.Insert(0, entry);
                HistoryService.Save(History.Entries);
            });
        }
        catch (Exception ex) { SessionLogService.Write($"[History] ERROR recording submission from FinalParams: {ex.Message}"); }
    }

    [RelayCommand]
    private void ClearAllFields()
    {
        SessionLogService.Write("[Session] User clicked Clear All Fields");
        Observation.SetLights("", null);
        Observation.SaveDir        = "";
        Observation.SaveDirUserSet = false;
        Observation.DarksDir      = "";
        Observation.FlatsDir      = "";
        Observation.BiasDir       = "";
        Observation.ObsDate       = "";

        EquipmentTarget.ClearPlanet();
        EquipmentTarget.ResetFrameValues();
        EquipmentTarget.ClearSessionStatuses();
        EquipmentTarget.Notes         = "";
        EquipmentTarget.PixelScale    = "";
    }

    /// <summary>The user has gone on to another night's frames: the previous one's date, site, planet
    /// and results go.</summary>
    private void ClearPreviousNight(bool keepSite = false)
    {
        Observation.ObsDate   = "";
        if (!keepSite) Observation.ClearSite();
        EquipmentTarget.ClearPlanet();
        EquipmentTarget.ResetFrameValues();
        EquipmentTarget.ClearSessionStatuses();
    }

    [RelayCommand]
    private async Task ClearLdtkCache()
    {
        SessionLogService.Write("[Tools] User clicked Clear ldtk Cache");
        if (await MustWaitForRunAsync("This run may be using the cache. Let it finish or cancel it, then clear the cache.")) return;

        if (ShowConfirmFunc is not null)
        {
            var proceed = await ShowConfirmFunc("Clear ldtk Cache",
                "This deletes EXOTIC's limb-darkening model cache (~/.ldtk).\n\n" +
                "It's safe to clear — EXOTIC/ldtk automatically re-downloads any needed " +
                "files the next time you run a reduction. This can fix crashes such as " +
                "\"Empty or corrupt FITS file\" caused by a corrupted or incomplete cache file.");
            if (!proceed) return;
        }

        try
        {
            var cleared = await ExoticInstallService.ClearLdtkCacheAsync();
            if (ShowInfoFunc is not null)
                await ShowInfoFunc("Clear ldtk Cache",
                    cleared
                        ? "ldtk cache cleared successfully."
                        : "No ldtk cache was found — nothing to clear.");
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Tools] ERROR clearing ldtk cache: {ex.Message}");
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Clear ldtk Cache Failed", ex.Message);
        }
    }
}
