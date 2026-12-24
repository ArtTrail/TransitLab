using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TransitLab.Models;
using TransitLab.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.ViewModels;

public partial class ResultsViewModel : ViewModelBase
{
    // ── EXOTIC version (populated asynchronously at startup and after each run) ─
    [ObservableProperty] private string _exoticVersion = "EXOTIC —";

    // True for the duration of, and after, a Quick Look (-ql) run — set by MainWindowViewModel
    // right before launch. Quick Look produces no AAVSO report, so Submit Results stays
    // explainably disabled instead of just greyed out with no reason given.
    [ObservableProperty] private bool _isQuickLookRun = false;

    // ── EXOTIC log ───────────────────────────────────────────────────────────
    public ObservableCollection<LogLine> LogLines { get; } = new();

    [ObservableProperty] private bool _isLogFrozen = false;

    // True when the last line in LogLines was written by UpdateSpinnerLine;
    // the next spinner frame should replace it rather than append a new entry.
    private bool _lastLineIsSpinner = false;

    public void AppendLog(string text)
    {
        _lastLineIsSpinner = false;
        if (text.EndsWith('\n')) text = text[..^1];   // it ends the last line, it doesn't start another
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            LogLines.Add(new LogLine { Text = line, Color = LineColor(line) });
        }
    }

    /// <summary>
    /// Called for each \r-terminated spinner frame from EXOTIC.
    /// Replaces the last log line in place so the spinner animates rather than spams.
    /// Not written to the session log.
    /// </summary>
    public void UpdateSpinnerLine(string text)
    {
        var entry = new LogLine { Text = text, Color = LineColor(text) };
        if (_lastLineIsSpinner && LogLines.Count > 0)
            LogLines[^1] = entry;
        else
            LogLines.Add(entry);
        _lastLineIsSpinner = true;
    }

    private static IBrush LineColor(string line)
    {
        var lower = line.ToLowerInvariant();
        if (lower.Contains("error")     || lower.Contains("traceback") ||
            lower.Contains("exception") || lower.Contains("failed")    ||
            lower.StartsWith("✗"))
            return new SolidColorBrush(Color.FromRgb(0xBF, 0x61, 0x6A));
        if (lower.Contains("warning") || lower.Contains("warn"))
            return new SolidColorBrush(Color.FromRgb(0xEB, 0xCB, 0x8B));
        if (lower.Contains("success") || lower.Contains("complete") ||
            lower.Contains("done")    || lower.StartsWith("✓"))
            return new SolidColorBrush(Color.FromRgb(0xA3, 0xBE, 0x8C));
        if (line.TrimStart().StartsWith("▶"))
            return new SolidColorBrush(Color.FromRgb(0x88, 0x92, 0xA0));
        return new SolidColorBrush(Color.FromRgb(0xEC, 0xEF, 0xF4));
    }

    public void ClearLog()
    {
        LogLines.Clear();
        IsPromptActive = false;
        PromptInput    = "";
    }

    public string GetLogText() =>
        string.Join("\n", LogLines.Select(l => l.Text));

    // ── Prompt mode ───────────────────────────────────────────────────────────
    /// <summary>
    /// When true, known EXOTIC prompts (secondary codes, "Enter 1 or 2") are answered
    /// automatically. When false, every prompt is surfaced to the user.
    /// </summary>
    [ObservableProperty] private bool _autoAnswerPrompts = true;

    // ── Interactive EXOTIC prompt ─────────────────────────────────────────────
    [ObservableProperty] private bool   _isPromptActive;
    [ObservableProperty] private string _promptLabel = "";
    [ObservableProperty] private string _promptInput = "";

    private TaskCompletionSource<string>? _promptTcs;

    /// <summary>
    /// Called from the EXOTIC launch loop when a prompt is detected on stdout.
    /// Activates the input row in the Results tab and awaits the user's response.
    /// </summary>
    public async Task<string> RequestPromptAsync(string rawPromptText)
    {
        var label = StripAnsi(rawPromptText).Trim();

        _promptTcs = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            PromptLabel    = label;
            PromptInput    = "";
            IsPromptActive = true;
        });

        var response = await _promptTcs.Task;

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            IsPromptActive = false;
            PromptInput    = "";
        });

        return response;
    }

    [RelayCommand]
    private void SendPrompt()
    {
        _promptTcs?.TrySetResult(PromptInput ?? "");
    }

    /// <summary>
    /// Called by CancelExotic to unblock any pending RequestPromptAsync when the process is killed.
    /// </summary>
    public void CancelPrompt()
    {
        _promptTcs?.TrySetResult("");
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            IsPromptActive = false;
            PromptInput    = "";
            PromptLabel    = "";
        });
    }

    internal static string StripAnsi(string s) =>
        Regex.Replace(s, @"\x1B\[[^m]*m", "");

    // ── Light curve images ────────────────────────────────────────────────────
    [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _lightCurveBitmap;
    [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _stellarVarBitmap;
    [ObservableProperty] private bool _hasLightCurve;
    [ObservableProperty] private bool _hasStellarVar;
    [ObservableProperty] private bool _isExoticRunning;
    [ObservableProperty] private string _exoticStatusText = "";

    /// <summary>Invoked on the UI thread when a light curve is first loaded. Wire to sound playback.</summary>
    public Action? LightCurveReadySound { get; set; }

    /// <summary>Wired by MainWindowViewModel to its own CancelExotic — Cancel is shown here since
    /// Save &amp; Run switches to this tab the moment a run starts.</summary>
    public Action? CancelExoticAction { get; set; }

    [RelayCommand]
    private void CancelExotic() => CancelExoticAction?.Invoke();

    partial void OnHasLightCurveChanged(bool value)
    {
        if (value) LightCurveReadySound?.Invoke();
    }

    public void ClearOutputImages()
    {
        EnsembleWarning = "";
        LightCurveBitmap = null;
        StellarVarBitmap = null;
        HasLightCurve    = false;
        HasStellarVar    = false;
        ReportFile       = "Report file:  —";
        ImageFile        = "Image file:  —";
        AidFile          = "AID file:  —";
        _reportFullPath  = "";
        _reportVerified  = false;
        _lcFullPath      = "";
        _svFullPath      = "";
        UpdateUploadEnabled();
    }

    public void LoadOutputImages(string saveDir, bool stellarVariabilityOnly = false)
    {
        if (!Directory.Exists(saveDir)) return;

        if (LightCurveImage(saveDir, stellarVariabilityOnly) is { } image)
        {
            try { LightCurveBitmap = new Avalonia.Media.Imaging.Bitmap(image); HasLightCurve = true; }
            catch { }
        }

        // In Stellar-Variability-Only mode, FinalLightCurve_*.png IS the stellar-variability
        // plot (transit fitting is skipped) — EXOTIC also saves an identical copy as
        // working_artifacts/Stellar_Variability.png, so skip it here to avoid showing the same plot twice.
        if (stellarVariabilityOnly) return;

        // The target's own plot only: EXOTIC also writes one per field variable under
        // variables\, and showing one of those (a different, brighter star) next to the target's
        // light curve was misleading. When EXOTIC couldn't calibrate the target's magnitudes
        // (no target AID file) there is no target plot, and none is shown.
        var svFiles = TargetFiles(saveDir, "Stellar_Variability.png");
        if (svFiles.Count > 0)
        {
            try
            {
                _svFullPath      = svFiles[0];
                StellarVarBitmap = new Avalonia.Media.Imaging.Bitmap(_svFullPath);
                HasStellarVar    = true;
            }
            catch { }
        }
    }

    // ── Output file paths (display + full path for upload) ────────────────────
    [ObservableProperty] private string reportFile = "Report file:  —";
    [ObservableProperty] private string imageFile  = "Image file:  —";
    [ObservableProperty] private string aidFile    = "AID file:  —";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEnsembleWarning))]
    private string ensembleWarning = "";
    public bool HasEnsembleWarning => !string.IsNullOrWhiteSpace(EnsembleWarning);

    private string _reportFullPath = "";
    private bool   _reportVerified = false;   // set True when ScanOutputFiles confirms the file exists

    /// <summary>
    /// The AAVSO report's actual full path from the last ScanOutputFiles call — i.e. inside the
    /// run's own per-run output subfolder (v2.8.0+), not necessarily the same directory as the
    /// live Observation.SaveDir, which gets reset back to the base Save Plots directory once the
    /// run finishes. Callers that need "where did this run's output actually land" (e.g. History
    /// tab recording after a submission) should derive from this, not from Observation.SaveDir.
    /// </summary>
    public string ReportFullPath => _reportFullPath;
    private string _lcFullPath     = "";
    private string _svFullPath     = "";

    /// <summary>Files matching <paramref name="pattern"/> anywhere in the folder except below
    /// variables\, where EXOTIC writes per-field-variable outputs (not the target's), and
    /// Diagnostics\, where it puts its trial fit of each comparison star under the final names. In
    /// one run's folder, also without another run's folder inside it (made when this run's settings
    /// were loaded again).</summary>
    public static List<string> TargetFiles(string saveDir, string pattern)
    {
        var top    = FullPath(saveDir);
        var oneRun = IsRunFolder(top);
        return Outputs(top, pattern)
            .Where(f => !oneRun || RunFolderOf(f, top) == top)
            .OrderBy(f => f.Count(c => c == Path.DirectorySeparatorChar || c == '/'))   // run root first
            .ToList();
    }

    private static IEnumerable<string> Outputs(string dir, string pattern) =>
        Directory.GetFiles(dir, pattern, SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(dir, f)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[..^1]
                .Any(folder => folder.Equals("variables",   StringComparison.OrdinalIgnoreCase) ||
                               folder.Equals("Diagnostics", StringComparison.OrdinalIgnoreCase)));

    private static string FullPath(string dir) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));

    /// <summary>The folders TransitLab makes for a run, "…_Results1_4.3.2", and for a report's re-fit,
    /// "pre_import_20261226_093000". (A settings file in a folder says nothing: Save inits.json Only
    /// puts one into the Save Plots folder.)</summary>
    private static bool IsRunFolder(string dir) => RunFolderName.IsMatch(Path.GetFileName(dir));
    private static readonly Regex RunFolderName = new(@"_Results\d+|pre_import_", RegexOptions.Compiled);

    /// <summary>The folder of the run that wrote this file: the innermost run folder it lies in, no
    /// higher than <paramref name="top"/>; null if there is none.</summary>
    private static string? RunFolderOf(string file, string top)
    {
        for (var dir = Path.GetDirectoryName(file); dir?.Length >= top.Length; dir = Path.GetDirectoryName(dir))
            if (IsRunFolder(dir)) return dir;
        return null;
    }

    /// <summary>The run's light curve. A stellar-variability-only run has none when EXOTIC finds no
    /// catalog magnitude for a comparison star; its differential-magnitude plot takes the place.</summary>
    private static string? LightCurveImage(string saveDir, bool stellarVariabilityOnly) =>
        TargetFiles(saveDir, "FinalLightCurve_*.png").OrderByDescending(File.GetLastWriteTime).FirstOrDefault() ??
        (stellarVariabilityOnly ? TargetFiles(saveDir, "Stellar_Variability_DifferentialMagnitude.png").FirstOrDefault() : null);

    /// <summary>
    /// The folder of the run that wrote the newest AAVSO report under <paramref name="saveDir"/>, or,
    /// without any report, the newest picture; saveDir itself when that file isn't in a run folder.
    /// After a restart saveDir is the folder that holds every run, and the newest picture can be
    /// another night's than the report's (a later Quick Look writes a picture but no report). A run
    /// made from another run's settings lies inside that run's folder.
    /// </summary>
    public static string LatestReportRun(string saveDir)
    {
        var top    = FullPath(saveDir);
        var newest = Outputs(top, "AAVSO_*.txt").MaxBy(File.GetLastWriteTime) ??
                     Outputs(top, "FinalLightCurve_*.png").MaxBy(File.GetLastWriteTime);
        return newest is null ? saveDir : RunFolderOf(newest, top) ?? saveDir;
    }

    /// <summary>Shows a run's files. The AID file is the newest one below <paramref name="aidDir"/>, if
    /// given: a stellar-variability-only run writes one but no report, so after a restart it can be
    /// from a later run than the report.</summary>
    public void ScanOutputFiles(string saveDir, bool stellarVariabilityOnly = false, string? aidDir = null)
    {
        EnsembleWarning = "";
        _reportFullPath = "";
        _reportVerified = false;
        _lcFullPath     = "";

        SessionLogService.Write($"[Results] ScanOutputFiles: saveDir=\"{saveDir}\" exists={Directory.Exists(saveDir)}");
        if (!Directory.Exists(saveDir)) return;

        // A Quick Look writes into a QuickLook\ subfolder. Only these two places: other
        // runs' folders can lie below saveDir, and another run's omission isn't this one's.
        var membershipPath = new[] { saveDir, Path.Combine(saveDir, "QuickLook") }
            .Select(folder => Path.Combine(folder, "ComparisonEnsemble.json")).FirstOrDefault(File.Exists);
        if (membershipPath is not null)
        {
            try
            {
                using var membership = JsonDocument.Parse(File.ReadAllText(membershipPath));
                if (membership.RootElement.TryGetProperty("warning", out var warning))
                    EnsembleWarning = warning.GetString() ?? "";
                if (EnsembleWarning.Length > 0)
                    SessionLogService.Write("[Results] " + EnsembleWarning);
            }
            catch (Exception ex)
            {
                EnsembleWarning = "Could not read comparison ensemble details: " + ex.Message;
            }
        }

        var reports = TargetFiles(saveDir, "AAVSO_*.txt");
        SessionLogService.Write($"[Results] ScanOutputFiles: found {reports.Count} AAVSO_*.txt report(s)");
        if (reports.Count > 0)
        {
            var newest = reports.OrderByDescending(File.GetLastWriteTime).First();
            ReportFile      = "Report:  " + Path.GetFileName(newest);
            _reportFullPath = newest;
            _reportVerified = File.Exists(_reportFullPath);
            SessionLogService.Write($"[Results] ScanOutputFiles: reportFullPath=\"{_reportFullPath}\" exists={_reportVerified}");
        }

        if (LightCurveImage(saveDir, stellarVariabilityOnly) is { } image)
        {
            ImageFile   = "Image:  " + Path.GetFileName(image);
            _lcFullPath = image;
        }

        // The target's AID report only (prefer the WebObs 2.0 copy, which is the one to upload).
        // Field-variable reports live under variables\ and are not the target's.
        var aids = Outputs(aidDir ?? saveDir, "AID_AAVSO_*.txt").ToList();
        if (aids.Count > 0)
            AidFile = "AID:  " + Path.GetFileName(
                aids.OrderByDescending(f => Path.GetFileName(f).StartsWith("AID_AAVSO_WebObs2.0_", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(File.GetLastWriteTime).First());
        else if (Directory.Exists(Path.Combine(saveDir, "variables")))
            AidFile = "AID:  none for the target this run. EXOTIC found no comparison star with a catalog magnitude in this band, so it couldn't write the target's magnitudes (see the EXOTIC log). Field-variable AID files are in variables\\AAVSO_Files.";

        UpdateUploadEnabled();
    }

    // ── AAVSO credentials ────────────────────────────────────────────────────
    [ObservableProperty] private string aavsoUsername = "";
    [ObservableProperty] private string aavsoPassword = "";
    [ObservableProperty] private bool   savePassword  = false;
    [ObservableProperty] private string loginStatus   = "";

    // ── Exoplanet Watch ──────────────────────────────────────────────────────
    [ObservableProperty] private string ewSite       = "";
    [ObservableProperty] private string ewEquipment  = "";
    [ObservableProperty] private bool   gdprAccepted = false;
    [ObservableProperty] private bool   isUploadEnabled = false;
    [ObservableProperty] private string ewStatus     = "";

    public ObservableCollection<string> EwSites      { get; } = ["— select —"];
    public ObservableCollection<string> EwEquipments { get; } = ["— select —"];

    // ── AAVSO session state ───────────────────────────────────────────────────
    private AavsoExositeService?      _aavsoService;
    private List<AavsoSiteEquip>      _ewSiteItems  = [];
    private List<AavsoSiteEquip>      _ewEquipItems = [];
    private bool                       _isLoggedIn   = false;
    private CancellationTokenSource?  _loginCts;

    // ── Injected callbacks ────────────────────────────────────────────────────
    public Func<string>? ObscodeFunc               { get; set; }
    public Action?        RecordSubmissionFunc      { get; set; }
    public Func<Task>?    ShowPasswordWarningFunc   { get; set; }
    public Action?        ImmediatelyClearPasswordFunc { get; set; }

    // ── Partial method hooks ─────────────────────────────────────────────────
    partial void OnSavePasswordChanged(bool value)
    {
        if (value)
        {
            ShowPasswordWarningFunc?.Invoke();
        }
        else
        {
            AavsoPassword = "";
            ImmediatelyClearPasswordFunc?.Invoke();
        }
    }

    partial void OnGdprAcceptedChanged(bool value)   => UpdateUploadEnabled();
    partial void OnEwSiteChanged(string value)       => UpdateUploadEnabled();
    partial void OnEwEquipmentChanged(string value)  => UpdateUploadEnabled();

    private void UpdateUploadEnabled()
    {
        // Use _reportVerified (set at scan time) rather than a live File.Exists call.
        // File.Exists can spuriously return False for a path that was confirmed just
        // minutes earlier — possibly due to AV scanning, OS caching, or EXOTIC
        // post-processing moving files.  The actual upload still re-checks existence
        // and surfaces a proper error if the file is gone (see UploadExoplanet).
        if (_reportVerified && !string.IsNullOrEmpty(_reportFullPath) && !File.Exists(_reportFullPath))
        {
            SessionLogService.Write(
                $"[Results] WARNING: report verified at scan time but File.Exists now False — " +
                $"\"{_reportFullPath}\" — keeping button enabled; upload will validate.");
        }

        bool ok = _isLoggedIn && GdprAccepted &&
                  !string.IsNullOrWhiteSpace(EwSite)      && EwSite      != "— select —" &&
                  !string.IsNullOrWhiteSpace(EwEquipment) && EwEquipment != "— select —" &&
                  !string.IsNullOrEmpty(_reportFullPath)  && _reportVerified;
        if (ok != IsUploadEnabled || !ok)
            SessionLogService.Write(
                $"[Results] UpdateUploadEnabled: loggedIn={_isLoggedIn} gdpr={GdprAccepted} " +
                $"site=\"{EwSite}\" equip=\"{EwEquipment}\" " +
                $"report=\"{_reportFullPath}\" reportVerified={_reportVerified} " +
                $"→ enabled={ok}");
        IsUploadEnabled = ok;
    }

    // ── Login command ─────────────────────────────────────────────────────────
    [RelayCommand]
    private async Task Login()
    {
        var username = AavsoUsername.Trim();
        var password = AavsoPassword;
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            LoginStatus = "Enter your AAVSO email address and password first.";
            return;
        }

        _loginCts?.Cancel();
        _loginCts = new CancellationTokenSource();
        _aavsoService?.Dispose();
        _aavsoService = new AavsoExositeService();
        _isLoggedIn   = false;

        LoginStatus = "⟳  Connecting…";

        try
        {
            var (ok, msg, sites, equips) = await _aavsoService.LoginAsync(
                username, password, s => LoginStatus = s, _loginCts.Token);

            LoginStatus = msg;
            _isLoggedIn = ok;

            if (ok)
            {
                _ewSiteItems  = sites;
                _ewEquipItems = equips;

                EwSites.Clear();
                EwEquipments.Clear();

                if (sites.Count > 0)
                {
                    foreach (var s in sites) EwSites.Add(s.Name);
                    EwSite = sites[0].Name;
                }
                else
                {
                    EwSites.Add("— select —");
                }

                if (equips.Count > 0)
                {
                    foreach (var e in equips) EwEquipments.Add(e.Name);
                    EwEquipment = equips[0].Name;
                }
                else
                {
                    EwEquipments.Add("— select —");
                }
            }

            UpdateUploadEnabled();
        }
        catch (OperationCanceledException) { LoginStatus = "Login cancelled."; }
    }

    // ── Upload command ────────────────────────────────────────────────────────
    [RelayCommand]
    private async Task UploadExoplanet()
    {
        if (_aavsoService is null || !_isLoggedIn) { EwStatus = "Not logged in."; return; }
        if (!GdprAccepted)                         { EwStatus = "Accept GDPR terms first."; return; }
        if (string.IsNullOrEmpty(_reportFullPath) || !File.Exists(_reportFullPath))
            { EwStatus = "No report file found."; return; }

        var siteName  = EwSite.Trim();
        var equipName = EwEquipment.Trim();
        var siteId  = _ewSiteItems.FirstOrDefault(s => s.Name == siteName)?.Id ?? siteName;
        var equipId = _ewEquipItems.FirstOrDefault(e => e.Name == equipName)?.Id ?? equipName;

        IsUploadEnabled = false;
        EwStatus = "⟳  Uploading…";

        try
        {
            var obscode = ObscodeFunc?.Invoke() ?? "";
            var (ok, msg) = await _aavsoService.UploadAsync(
                _reportFullPath, string.IsNullOrEmpty(_lcFullPath) ? null : _lcFullPath,
                siteId, equipId, obscode, CancellationToken.None);

            EwStatus = msg;
            SessionLogService.Write($"[AAVSO Upload] {msg}");   // msg carries its own ✓/⚠/✗ mark
            if (ok) RecordSubmissionFunc?.Invoke();
        }
        finally
        {
            UpdateUploadEnabled();
        }
    }

    // ── Open plots in default viewer ─────────────────────────────────────────
    [RelayCommand]
    private void OpenLightCurve()
    {
        if (string.IsNullOrEmpty(_lcFullPath) || !File.Exists(_lcFullPath)) return;
        try { Process.Start(new ProcessStartInfo(_lcFullPath) { UseShellExecute = true }); }
        catch { }
    }

    [RelayCommand]
    private void OpenStellarVar()
    {
        if (string.IsNullOrEmpty(_svFullPath) || !File.Exists(_svFullPath)) return;
        try { Process.Start(new ProcessStartInfo(_svFullPath) { UseShellExecute = true }); }
        catch { }
    }

    // ── External links ────────────────────────────────────────────────────────
    [RelayCommand]
    private void OpenWebObs()
    {
        try { Process.Start(new ProcessStartInfo("https://www.aavso.org/webobs/file") { UseShellExecute = true }); }
        catch { }
    }

    [RelayCommand]
    private void OpenTransitPostGenerator()
    {
        try { Process.Start(new ProcessStartInfo("https://drloot.github.io/exoplanet-slacker/transitgen.html") { UseShellExecute = true }); }
        catch { }
    }
}
