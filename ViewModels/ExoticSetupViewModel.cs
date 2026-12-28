using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TransitLab.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.ViewModels;

public partial class ExoticSetupViewModel : ViewModelBase
{
    // ── Status display ─────────────────────────────────────────────────────────
    // "Python" here is the shared base interpreter used only to create the isolated
    // environments below — it is not necessarily what actually runs a reduction.
    [ObservableProperty] private string  _pythonStatus     = "—";
    [ObservableProperty] private string  _pythonStatusIcon = "·";
    [ObservableProperty] private string  _headlineText     = "Detecting your Python and EXOTIC installation…";
    [ObservableProperty] private string  _logText          = "";

    // ── Pre-release's own base interpreter (Python 3.12–3.14) ───────────────────
    // Some EXOTIC branches now require Python >=3.12, which the shared Stable-oriented
    // interpreter above (searched/installed as 3.10) can't satisfy — so Pre-release gets
    // its own, entirely independent base-interpreter search/install below.
    [ObservableProperty] private string  _prereleasePythonStatus     = "—";
    [ObservableProperty] private string  _prereleasePythonStatusIcon = "·";
    [ObservableProperty] private bool    _prereleaseCanGetPython     = false;
    [ObservableProperty] private string  _prereleaseGetPythonLabel   = "Download & Install Python 3.12";

    // ── EXOTIC environments (v2.8.0+): Stable and Pre-release install side by side ──
    // Each is an isolated Python venv (see ExoticInstallService.CreateVenvAsync), so both
    // can stay installed simultaneously — switching is just picking which one runs next,
    // no uninstall/reinstall required.
    [ObservableProperty] private string _stableStatusIcon      = "·";
    [ObservableProperty] private string _stableStatusText      = "Not installed";
    [ObservableProperty] private bool   _stableCanInstall      = false;
    // Check System found only a Python outside 3.10–3.12, which stable EXOTIC can't be installed on.
    private bool _stablePythonOutOfRange;
    [ObservableProperty] private bool   _stableCanUninstall    = false;
    [ObservableProperty] private bool   _stableCanRemove       = false;
    [ObservableProperty] private bool   _stableHasVenv         = false;   // Delete Environment is shown only when a managed venv exists
    [ObservableProperty] private bool   _stableIsBasePython    = false;   // installed in the user's base Python (legacy) — no venv
    [ObservableProperty] private bool   _stableIsActive        = true;

    [ObservableProperty] private string _prereleaseStatusIcon   = "·";
    [ObservableProperty] private string _prereleaseStatusText   = "Not installed";
    [ObservableProperty] private bool   _prereleaseCanInstall   = false;
    [ObservableProperty] private bool   _prereleaseCanUninstall = false;
    [ObservableProperty] private bool   _prereleaseCanRemove    = false;
    [ObservableProperty] private bool   _prereleaseHasVenv      = false;
    [ObservableProperty] private bool   _prereleaseIsBasePython = false;
    [ObservableProperty] private bool   _prereleaseIsActive     = false;

    private const string StableName     = "Stable";
    private const string PrereleaseName = "Pre-release";

    // Cached per-slot state (mirrors ExoticEnvironment; kept as plain fields since there
    // are always exactly these two known slots — see ConfigService.ExoticEnvironment for
    // the persisted, generic-list form this gets flattened to/from).
    private string _stableVenvPath = "";
    private string _stablePythonExe = "";
    private string _prereleaseVenvPath = "";
    private string _prereleasePythonExe = "";
    private string? _prereleaseBranchUrlInstalled;

    // True only once the exotic package itself has actually been confirmed present in the
    // slot's venv — NOT merely once the venv's own Python interpreter exists. EnsureSlotVenvAsync
    // sets *PythonExe as soon as the (still-empty) venv is created, before the exotic package
    // install even runs; without this separate flag, a network failure partway through
    // installing EXOTIC (e.g. pip/git unable to reach the index) still left the slot showing
    // a green checkmark and "Installed" even though EXOTIC was never actually there.
    private bool _stableConfirmedInstalled;
    private bool _prereleaseConfirmedInstalled;

    partial void OnStableIsActiveChanged(bool value)
    {
        if (!value) return;
        PrereleaseIsActive = false;
        ActiveEnvironmentChanged?.Invoke(StableName);
        UpdateCanCheckPrereleaseVersion();
    }

    partial void OnPrereleaseIsActiveChanged(bool value)
    {
        if (!value) return;
        StableIsActive = false;
        ActiveEnvironmentChanged?.Invoke(PrereleaseName);
        UpdateCanCheckPrereleaseVersion();
    }

    /// <summary>Fired whenever the user picks a different active environment; argument is "Stable" or "Pre-release".</summary>
    public Action<string>? ActiveEnvironmentChanged { get; set; }

    // ── Progress bar ───────────────────────────────────────────────────────────
    [ObservableProperty] private bool    _isProgressVisible = false;
    [ObservableProperty] private double  _progressValue     = 0;
    [ObservableProperty] private double  _progressMax       = 1;
    [ObservableProperty] private bool    _isProgressIndeterminate = false;
    [ObservableProperty] private string  _progressText      = "";

    // ── Button enable flags ────────────────────────────────────────────────────
    [ObservableProperty] private bool   _canCheck             = true;
    [ObservableProperty] private bool   _canGetPython         = false;
    [ObservableProperty] private string _getPythonLabel       = "Download & Install Python 3.10.11";
    [ObservableProperty] private bool   _canInstallBranch     = false;
    [ObservableProperty] private bool   _canCancel            = false;

    // ── Pre-release branch URL ─────────────────────────────────────────────────
    [ObservableProperty] private string _branchUrl = WbomBranchUrl;   // pre-fill the pinned WBoM URL so the branch buttons are usable immediately
    [ObservableProperty] private bool   _canCheckPrereleaseVersion = false;
    [ObservableProperty] private string _prereleaseVersionCheckStatus = "";

    public ObservableCollection<string> BranchUrls { get; } = new();

    // The canonical EXOTIC pre-release dev branch ("Wonderful Branch of Magic"). Pinned as a
    // permanent, non-removable entry in BranchUrls (issue #61) so users always have a known-good
    // URL and can neither typo the branch name nor accidentally delete it. Stored WITH the git+
    // scheme prefix so it's install/update-ready as-is: the install path leaves an already-git+
    // URL untouched (never double-prefixes), and paths that don't normalise (e.g. the branch
    // version check) require the git+ form to reach the repo.
    public const string WbomBranchUrl = ExoticInstallService.DefaultPrereleaseUrl;

    private static bool IsWbom(string url) =>
        string.Equals(url?.Trim(), WbomBranchUrl, System.StringComparison.OrdinalIgnoreCase);

    partial void OnBranchUrlChanged(string value)
    {
        UpdateCanInstallBranch();
        UpdateCanCheckPrereleaseVersion();
        RemoveBranchUrlCommand.NotifyCanExecuteChanged();
    }

    // Installing the pre-release needs its OWN base Python (3.12–3.14) to be ready (to create its venv) —
    // independent of Stable's shared _pythonExe.
    private void UpdateCanInstallBranch() =>
        CanInstallBranch = !string.IsNullOrWhiteSpace(BranchUrl) && _prereleasePythonBaseExe is not null;

    // Checking the branch's latest commit only needs a URL — it's a Pre-release-scoped action
    // ("Check Dev Version") that's meaningful whenever a branch URL is present, regardless of
    // which environment is currently the active (●) one.
    private void UpdateCanCheckPrereleaseVersion() =>
        CanCheckPrereleaseVersion = !string.IsNullOrWhiteSpace(BranchUrl);

    // ── Population from config ────────────────────────────────────────────────
    public void LoadFromConfig(IEnumerable<string> branchUrlsFromCfg)
    {
        BranchUrls.Clear();
        // Pin the WBoM branch first, always — injected even if the persisted config never had it.
        BranchUrls.Add(WbomBranchUrl);
        foreach (var u in branchUrlsFromCfg)
        {
            if (string.IsNullOrWhiteSpace(u) || IsWbom(u) || BranchUrls.Contains(u)) continue; // de-dupe pinned + repeats
            BranchUrls.Add(u);
        }
    }

    // ── Expose live list for config snapshot ──────────────────────────────────
    public IReadOnlyList<string> LiveBranchUrls => BranchUrls;

    // ── Environment persistence (v2.8.0+) ──────────────────────────────────────
    private string? _stableCachedVersion;
    private string? _prereleaseCachedVersion;

    public void LoadEnvironments(IEnumerable<ExoticEnvironment> envs, string activeName)
    {
        var stable = envs.FirstOrDefault(e => e.Name == StableName);
        var pre    = envs.FirstOrDefault(e => e.Name == PrereleaseName);

        if (stable is not null)
        {
            _stableVenvPath          = stable.VenvPath;
            _stablePythonExe         = stable.PythonExePath;
            _stableCachedVersion     = stable.CachedVersion;
            _stableConfirmedInstalled = true;   // persisted from a prior session's confirmed state
            RefreshStableStatus();
        }
        if (pre is not null)
        {
            _prereleaseVenvPath           = pre.VenvPath;
            _prereleasePythonExe          = pre.PythonExePath;
            _prereleaseCachedVersion      = pre.CachedVersion;
            _prereleaseBranchUrlInstalled = pre.SourceBranchUrl;
            _prereleaseConfirmedInstalled = true;   // persisted from a prior session's confirmed state
            SeedPrereleasePythonBaseExe(pre.BasePythonExePath);
            // Show the branch that's actually installed (falls back to the pre-filled WBoM default otherwise).
            if (!string.IsNullOrWhiteSpace(pre.SourceBranchUrl)) BranchUrl = pre.SourceBranchUrl!;
            RefreshPrereleaseStatus();
        }

        PrereleaseIsActive = activeName == PrereleaseName;
        StableIsActive     = !PrereleaseIsActive;
    }

    /// <summary>
    /// Seeds the base Python path from a previous session's config, so Install Environment is
    /// usable immediately on load rather than staying disabled until Check System is run.
    /// _pythonExe (the base interpreter used to create a new venv) is a session-only field —
    /// unlike each environment's own PythonExePath, it was never persisted or restored here,
    /// so StableCanInstall/PrereleaseCanInstall/CanInstallBranch (all gated on _pythonExe being
    /// non-null) stayed at their false default after every restart, even when both environments
    /// already showed as fully installed. Only re-enables the buttons if the saved path still
    /// exists on disk; otherwise leaves them disabled until Check System re-detects Python.
    /// </summary>
    public void SeedPythonExe(string? pythonExePath)
    {
        if (string.IsNullOrWhiteSpace(pythonExePath) || !File.Exists(pythonExePath))
            return;

        _pythonExe           = pythonExePath;
        StableCanInstall     = true;
        // NOTE: PrereleaseCanInstall is seeded independently by SeedPrereleasePythonBaseExe —
        // Pre-release no longer depends on this shared interpreter.
        UpdateCanInstallBranch();
    }

    /// <summary>Same purpose as <see cref="SeedPythonExe"/>, for Pre-release's own separately-persisted
    /// base interpreter (see <see cref="ExoticEnvironment.BasePythonExePath"/>).</summary>
    public void SeedPrereleasePythonBaseExe(string? pythonExePath)
    {
        if (string.IsNullOrWhiteSpace(pythonExePath) || !File.Exists(pythonExePath))
            return;

        _prereleasePythonBaseExe = pythonExePath;
        PrereleaseCanInstall     = true;
        UpdateCanInstallBranch();
    }

    /// <summary>Snapshot of both environment slots for saving into AppConfig.ExoticEnvironments.</summary>
    public List<ExoticEnvironment> SnapshotEnvironments()
    {
        var list = new List<ExoticEnvironment>();
        if (!string.IsNullOrEmpty(_stablePythonExe))
            list.Add(new ExoticEnvironment
            {
                Name = StableName, VenvPath = _stableVenvPath,
                PythonExePath = _stablePythonExe, CachedVersion = _stableCachedVersion,
            });
        if (!string.IsNullOrEmpty(_prereleasePythonExe))
            list.Add(new ExoticEnvironment
            {
                Name = PrereleaseName, VenvPath = _prereleaseVenvPath,
                PythonExePath = _prereleasePythonExe, CachedVersion = _prereleaseCachedVersion,
                SourceBranchUrl = _prereleaseBranchUrlInstalled,
                BasePythonExePath = _prereleasePythonBaseExe,
            });
        return list;
    }

    public string ActiveEnvironmentName => PrereleaseIsActive ? PrereleaseName : StableName;

    private void RefreshStableStatus()
    {
        var installed = !string.IsNullOrEmpty(_stablePythonExe) && _stableConfirmedInstalled;
        StableStatusIcon   = installed ? "✓" : "·";
        StableStatusText   = installed
            ? (_stableCachedVersion is not null ? $"EXOTIC {_stableCachedVersion}" : "Installed")
            : "Not installed";
        var hasVenv = !string.IsNullOrEmpty(_stableVenvPath);
        StableHasVenv      = hasVenv;
        StableIsBasePython = installed && !hasVenv;          // legacy: EXOTIC in the user's base Python
        StableCanUninstall = installed;
        StableCanRemove    = hasVenv;                        // a venv can be deleted even if EXOTIC was uninstalled from it
    }

    private void RefreshPrereleaseStatus()
    {
        var installed = !string.IsNullOrEmpty(_prereleasePythonExe) && _prereleaseConfirmedInstalled;
        PrereleaseStatusIcon   = installed ? "✓" : "·";
        PrereleaseStatusText   = installed
            ? (_prereleaseCachedVersion is not null ? $"EXOTIC {_prereleaseCachedVersion}  [pre-release]" : "Installed  [pre-release]")
            : "Not installed";
        var hasVenv = !string.IsNullOrEmpty(_prereleaseVenvPath);
        PrereleaseHasVenv      = hasVenv;
        PrereleaseIsBasePython = installed && !hasVenv;
        PrereleaseCanUninstall = installed;
        PrereleaseCanRemove    = hasVenv;
    }

    /// <summary>
    /// Heads-up shown after installing one environment: if the OTHER one is installed but
    /// still using the shared, non-isolated system Python (only possible for a "Stable" entry
    /// migrated from a pre-2.8.0 config), let the user know they can separate it too.
    /// </summary>
    private string OtherSlotNotIsolatedNote(bool justInstalledStable)
    {
        var otherPythonExe = justInstalledStable ? _prereleasePythonExe : _stablePythonExe;
        var otherVenvPath  = justInstalledStable ? _prereleaseVenvPath  : _stableVenvPath;
        var otherName      = justInstalledStable ? PrereleaseName : StableName;

        return !string.IsNullOrEmpty(otherPythonExe) && string.IsNullOrEmpty(otherVenvPath)
            ? $"  Note: {otherName} is still using the shared system install — click Install on that card too if you want it fully separated."
            : "";
    }

    /// <summary>Re-queries a slot's own cached python exe (if any) for its EXOTIC version and refreshes its status.</summary>
    private async Task RefreshEnvironmentVersionAsync(bool isStable, CancellationToken ct)
    {
        var pythonExe = isStable ? _stablePythonExe : _prereleasePythonExe;
        if (string.IsNullOrEmpty(pythonExe) || !File.Exists(pythonExe))
        {
            if (isStable) RefreshStableStatus(); else RefreshPrereleaseStatus();
            return;
        }

        var confirmed = await ExoticInstallService.IsExoticInstalledAsync(pythonExe, ct);
        var ver       = confirmed ? await ExoticInstallService.GetExoticVersionAsync(pythonExe, ct) : null;
        Log($"  {(isStable ? StableName : PrereleaseName)}: " + confirmed switch
        {
            true  when ver is not null => $"EXOTIC {ver}",
            true                        => "installed, but version could not be read",
            false                       => "not installed",
        });

        if (isStable) { _stableCachedVersion = ver; _stableConfirmedInstalled = confirmed; RefreshStableStatus(); }
        else          { _prereleaseCachedVersion = ver; _prereleaseConfirmedInstalled = confirmed; RefreshPrereleaseStatus(); }
    }

    /// <summary>
    /// ConfigService.MigrateToExoticEnvironments (v2.8.0+) wraps whatever was in the old
    /// single-Python config into a "Stable" entry without knowing what's actually installed
    /// there. If that turns out to be a dev/pre-release branch build (version string contains
    /// ".dev"), it was never really "Stable" — move it into the Pre-release slot instead so
    /// the label matches reality. Only applies to the still-unmanaged migrated entry (no venv
    /// of its own) with the Pre-release slot not already occupied by something else.
    /// </summary>
    private void ReclassifyMigratedDevBuildIfNeeded()
    {
        if (string.IsNullOrEmpty(_stablePythonExe)) return;
        if (!string.IsNullOrEmpty(_stableVenvPath)) return;
        if (!string.IsNullOrEmpty(_prereleasePythonExe)) return;
        if (_stableCachedVersion is null || !_stableCachedVersion.Contains(".dev", StringComparison.OrdinalIgnoreCase)) return;

        Log($"  \"{StableName}\" was actually a pre-release build ({_stableCachedVersion}) carried over from before v2.8.0 — moving it to \"{PrereleaseName}\".");
        _prereleasePythonExe          = _stablePythonExe;
        _prereleaseVenvPath           = _stableVenvPath;
        _prereleaseCachedVersion      = _stableCachedVersion;
        _prereleaseConfirmedInstalled = _stableConfirmedInstalled;

        _stablePythonExe          = "";
        _stableVenvPath           = "";
        _stableCachedVersion      = null;
        _stableConfirmedInstalled = false;

        RefreshStableStatus();
        RefreshPrereleaseStatus();
        PrereleaseIsActive = true;
        ConfigSaveCallback?.Invoke();
    }

    private void RememberBranchUrl()
    {
        var url = BranchUrl.Trim();
        if (string.IsNullOrWhiteSpace(url) || IsWbom(url) || BranchUrls.Contains(url)) return;
        BranchUrls.Add(url);
        ConfigSaveCallback?.Invoke();
    }

    // The pinned WBoM entry is permanent — the Remove button is disabled while it (or nothing)
    // is selected, and the command itself no-ops as a second line of defence (issue #61).
    private bool CanRemoveBranchUrl() => !string.IsNullOrWhiteSpace(BranchUrl) && !IsWbom(BranchUrl);

    [RelayCommand(CanExecute = nameof(CanRemoveBranchUrl))]
    private void RemoveBranchUrl()
    {
        if (string.IsNullOrWhiteSpace(BranchUrl) || IsWbom(BranchUrl)) return;
        BranchUrls.Remove(BranchUrl);
        ConfigSaveCallback?.Invoke();
    }

    // ── Internal state ─────────────────────────────────────────────────────────
    private string? _pythonExe;
    private string? _prereleasePythonBaseExe;
    private CancellationTokenSource? _cts;

    // ── Platform ───────────────────────────────────────────────────────────────
    public bool IsLinux    { get; } = OperatingSystem.IsLinux();
    public bool IsNotLinux { get; } = !OperatingSystem.IsLinux();

    // ── Callbacks ──────────────────────────────────────────────────────────────
    public Action<string>?        PythonFoundCallback    { get; set; }
    public Action<string>?        ExoticExeFoundCallback { get; set; }
    public Func<string, Task>?    ShowWarningAsync       { get; set; }
    public Func<string, string, Task<bool>>? ShowConfirmAsync { get; set; }  // (title, message) → proceed?
    public Action?                ConfigSaveCallback     { get; set; }
    public Func<bool>?            IsExoticRunningFunc    { get; set; }
    // The search for a base Python, Stable's or the pre-release's: (lowest, highest minor version). The tests put a stand-in here.
    public Func<int, int, CancellationToken, Task<PythonInfo?>> FindPythonFunc { get; set; } =
        (minMinor, maxMinor, ct) => ExoticInstallService.FindPythonAsync(ct, minMinor, maxMinor);

    // ── Commands ───────────────────────────────────────────────────────────────

    // True while DetectAllAsync is chaining the two per-card checks — tells each check to skip
    // its own ClearLog() so the second check doesn't wipe the first's output.
    private bool _detectingAll;

    /// <summary>
    /// Detects both environments' base Python and installed EXOTIC status. Called once when the
    /// Setup window opens so the user sees current state without clicking anything. Runs the two
    /// per-card checks in sequence (each manages its own busy state); skips if a check is already
    /// running (e.g. the window was reopened mid-operation, which can't normally happen).
    /// </summary>
    public async Task DetectAllAsync()
    {
        if (!CanCheck) return;
        _detectingAll = true;
        ClearLog();
        try
        {
            await CheckSystem();            // Stable base Python (3.10–3.12) + Stable EXOTIC status
            await CheckPrereleasePython();  // Pre-release base Python (3.12–3.14) + Pre-release EXOTIC status
        }
        finally { _detectingAll = false; }

        // The two checks each set a card-specific headline; replace it with neutral overall guidance
        // so it doesn't read as though only Pre-release matters.
        HeadlineText = (_pythonExe is not null || _prereleasePythonBaseExe is not null)
            ? "Ready.  Install, reinstall, or manage either environment below, and pick which one runs next."
            : "No compatible Python found.  Use  Download & Install Python  on either card to set one up.";
    }

    [RelayCommand]
    private async Task CheckSystem()
    {
        SetBusy();
        if (!_detectingAll) ClearLog();
        HeadlineText        = "Scanning for Python and EXOTIC…";
        IsProgressVisible   = true;
        IsProgressIndeterminate = true;

        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            Log("Searching for Python (3.10–3.12 preferred)…");
            var py = await FindPythonFunc(10, 12, cts.Token);
            if (py is null)
            {
                PythonStatusIcon = "✗";
                PythonStatus     = "Not found";
                Log("  Python not found.");
                HeadlineText     = OperatingSystem.IsWindows()
                    ? "Python is not installed.  Download and install it below, then install EXOTIC."
                    : "Python 3.10 is not installed.  Install it manually, then click Check System.";
                GetPythonLabel   = OperatingSystem.IsWindows() ? "Download & Install Python 3.10.11" : "Python Setup Help";
                CanGetPython     = true;
                // Existing installed environments (if any) don't need the base Python to
                // still exist — only creating a NEW one does. Just disable new Stable installs;
                // Pre-release is gated independently by its own check.
                StableCanInstall     = false;
                UpdateCanInstallBranch();
            }
            else
            {
                Log($"  Found Python {py.Version} at {py.ExePath}");
                Log("  Verifying Python installation…");
                var isValid = await ExoticInstallService.ValidatePythonAsync(py.ExePath, cts.Token);
                if (!isValid)
                {
                    PythonStatusIcon = "✗";
                    PythonStatus     = $"Broken   {py.ExePath}";
                    Log("  Python installation is corrupt (cannot import core modules).");
                    Log("  Click  Get Python  to download and install a fresh copy.");
                    HeadlineText     = OperatingSystem.IsWindows()
                        ? "Python installation is corrupt.  Click  Reinstall Python  to reinstall."
                        : "Python installation is corrupt.  Reinstall Python manually, then click Check System.";
                    GetPythonLabel   = OperatingSystem.IsWindows() ? "Reinstall Python 3.10.11" : "Python Setup Help";
                    CanGetPython     = true;
                    StableCanInstall     = false;
                    UpdateCanInstallBranch();
                    return;
                }

                _pythonExe       = py.ExePath;
                PythonFoundCallback?.Invoke(py.ExePath);
                PythonStatusIcon = "✓";
                PythonStatus     = $"Python {py.Version}   {py.ExePath}";
                StableCanInstall     = true;
                UpdateCanInstallBranch();
                Log($"  Python {py.Version} verified.");

                // Stable EXOTIC can't be installed outside 3.10–3.12: on 3.13 pip ends in a long
                // traceback (numba). Install Environment stays off for it; an environment built
                // earlier is kept and still runs. The pre-release has its own Python (3.12–3.14).
                bool stableOutOfRange = _stablePythonOutOfRange = PythonInfo.IsOutOfSupportedRange(py.Version);
                if (stableOutOfRange)
                {
                    StableCanInstall = false;
                    UpdateCanInstallBranch();
                    Log($"  Python {py.Version} is outside 3.10–3.12, which stable EXOTIC needs: Install Environment is off for Stable.");
                    if (ShowWarningAsync is not null)
                        await ShowWarningAsync(
                            $"Stable EXOTIC needs Python 3.10–3.12, and only Python {py.Version} was found, so the Stable environment can't be installed with it. " +
                            (OperatingSystem.IsWindows() ? "Install Python 3.10.11 (Get Python), then click Check System. " : "Install Python 3.10–3.12, then click Check System. ") +
                            "The pre-release environment runs on Python 3.12–3.14.");
                }

                Log("Checking installed Stable environment…");
                await RefreshEnvironmentVersionAsync(isStable: true,  cts.Token);
                ReclassifyMigratedDevBuildIfNeeded();

                HeadlineText   = stableOutOfRange
                    ? $"Python {py.Version} is too new for stable EXOTIC (3.10–3.12).  Install Python 3.10–3.12 for Stable, or use the pre-release."
                    : "Stable ready.  Install, reinstall, or manage it below.";
                GetPythonLabel = OperatingSystem.IsWindows() ? "Reinstall Python 3.10.11" : "Python Setup Help";
                CanGetPython   = true;
            }
        }
        catch (OperationCanceledException) { HeadlineText = "Cancelled."; }
        catch (Exception ex)              { HeadlineText = $"Error: {ex.Message}"; Log($"ERROR: {ex.Message}"); }
        finally { ClearBusy(); _cts = null; }
    }

    [RelayCommand]
    private async Task GetPython()
    {
        if (OperatingSystem.IsLinux())
        {
            HeadlineText = "Python must be installed manually on Linux.";
            Log("Python 3.10 or higher is required. Open a terminal and run:");
            Log("");
            Log("  sudo add-apt-repository ppa:deadsnakes/ppa");
            Log("  sudo apt-get update");
            Log("  sudo apt-get install python3.10 python3.10-venv python3.10-distutils");
            Log("");
            Log("After installing, click Check System to verify.");
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            HeadlineText = "Download and install Python 3.10 or higher for macOS.";
            Log("Python 3.10 or higher is required. Download the latest 3.10.x installer from:");
            Log("");
            Log("  https://www.python.org/downloads/macos/");
            Log("");
            Log("Look for the latest Python 3.10.x release and download the");
            Log("'macOS 64-bit universal2 installer'. Run it, then click Check System.");
            return;
        }

        SetBusy();
        HeadlineText      = "Downloading Python installer…";
        IsProgressVisible = true;
        IsProgressIndeterminate = false;
        ProgressValue     = 0;
        ProgressMax       = 1;
        ProgressText      = "";

        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var dest = ExoticInstallService.PyInstallerPath;
            Log($"Downloading Python {ExoticInstallService.PyVersion} installer…");
            Log($"  URL  : {ExoticInstallService.PyUrl}");
            Log($"  Dest : {dest}");

            var progress = new Progress<(long done, long total)>(t =>
            {
                if (t.total > 0)
                {
                    ProgressMax   = t.total;
                    ProgressValue = t.done;
                    ProgressText  = $"{t.done / 1_048_576.0:F1} MB / {t.total / 1_048_576.0:F1} MB";
                }
            });
            await ExoticInstallService.DownloadFileAsync(ExoticInstallService.PyUrl, dest, progress, cts.Token);
            Log("Download complete.");

            HeadlineText            = "Installing Python (silent)…";
            IsProgressIndeterminate = true;
            ProgressText            = "";

            var logProgress = new Progress<string>(msg => { Log(msg); });
            var pythonExe = await ExoticInstallService.InstallPythonAsync(dest, logProgress, cts.Token);

            if (pythonExe is null)
            {
                HeadlineText     = "Installation finished — could not locate python.exe.  Try clicking Check System.";
                PythonStatusIcon = "?";
                PythonStatus     = "Installed, but exe not found";
                CanCheck         = true;
            }
            else
            {
                _pythonExe       = pythonExe;
                PythonFoundCallback?.Invoke(pythonExe);
                PythonStatusIcon = "✓";
                PythonStatus     = $"Python {ExoticInstallService.PyVersion}   {pythonExe}";
                HeadlineText     = "Python installed.  Install an environment below to continue.";
                _stablePythonOutOfRange = false;   // the Python just installed is 3.10.11
                StableCanInstall     = true;
                PrereleaseCanInstall = true;
                UpdateCanInstallBranch();
                Log($"Python exe: {pythonExe}");
            }
        }
        catch (OperationCanceledException) { HeadlineText = "Cancelled."; CanCheck = true; }
        catch (Exception ex)              { HeadlineText = $"Error: {ex.Message}"; Log($"ERROR: {ex.Message}"); CanCheck = true; }
        finally { ClearBusy(); _cts = null; }
    }

    /// <summary>Pre-release's own "Check System", scoped to finding a Python 3.12–3.14 independently of Stable's search.</summary>
    [RelayCommand]
    private async Task CheckPrereleasePython()
    {
        SetBusy();
        if (!_detectingAll) ClearLog();
        HeadlineText        = "Scanning for Python 3.12–3.14…";
        IsProgressVisible   = true;
        IsProgressIndeterminate = true;

        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            // Pre-release EXOTIC status is independent of the 3.12 base interpreter — an env may
            // already be installed even if the base Python isn't currently found. (On open this
            // runs after CheckSystem's dev-build reclassification, so a moved env is picked up.)
            Log("Checking installed Pre-release environment…");
            await RefreshEnvironmentVersionAsync(isStable: false, cts.Token);

            Log("Searching for Python 3.12–3.14 for Pre-release…");
            var py = await FindPythonFunc(PythonInfo.PrereleaseMinMinor, PythonInfo.PrereleaseMaxMinor, cts.Token);
            if (py is null || !PythonInfo.SupportsPrerelease(py.Version))
            {
                PrereleasePythonStatusIcon = "✗";
                PrereleasePythonStatus     = py is null ? "Not found" : $"Python {py.Version} is too new for EXOTIC   {py.ExePath}";
                Log(py is null ? "  Python 3.12–3.14 not found." : $"  Found only Python {py.Version} at {py.ExePath}; EXOTIC can't be installed on it.");
                if (py is not null) _prereleasePythonBaseExe = null;   // an earlier version may have saved it
                HeadlineText     = OperatingSystem.IsWindows()
                    ? "Python 3.12–3.14 is not installed.  Download and install 3.12 below, then install the pre-release branch."
                    : "Python 3.12–3.14 is not installed.  Install it manually, then click Check System again.";
                PrereleaseGetPythonLabel = OperatingSystem.IsWindows() ? "Download & Install Python 3.12" : "Python 3.12 Setup Help";
                PrereleaseCanGetPython   = true;
                PrereleaseCanInstall     = false;
                UpdateCanInstallBranch();
            }
            else
            {
                Log($"  Found Python {py.Version} at {py.ExePath}");
                Log("  Verifying Python installation…");
                var isValid = await ExoticInstallService.ValidatePythonAsync(py.ExePath, cts.Token);
                if (!isValid)
                {
                    PrereleasePythonStatusIcon = "✗";
                    PrereleasePythonStatus     = $"Broken   {py.ExePath}";
                    Log("  Python installation is corrupt (cannot import core modules).");
                    HeadlineText     = OperatingSystem.IsWindows()
                        ? "Python 3.12 installation is corrupt.  Click  Reinstall Python 3.12  to reinstall."
                        : "Python 3.12 installation is corrupt.  Reinstall it manually, then click Check System.";
                    PrereleaseGetPythonLabel = OperatingSystem.IsWindows() ? "Reinstall Python 3.12" : "Python 3.12 Setup Help";
                    PrereleaseCanGetPython   = true;
                    PrereleaseCanInstall     = false;
                    UpdateCanInstallBranch();
                    return;
                }

                _prereleasePythonBaseExe   = py.ExePath;
                PrereleasePythonStatusIcon = "✓";
                PrereleasePythonStatus     = $"Python {py.Version}   {py.ExePath}";
                PrereleaseCanInstall       = true;
                UpdateCanInstallBranch();
                Log($"  Python {py.Version} verified — ready for Pre-release.");

                HeadlineText              = "Pre-release ready.  Install Environment for the branch below.";
                PrereleaseGetPythonLabel  = OperatingSystem.IsWindows() ? "Reinstall Python 3.12" : "Python 3.12 Setup Help";
                PrereleaseCanGetPython    = true;
                ConfigSaveCallback?.Invoke();
            }
        }
        catch (OperationCanceledException) { HeadlineText = "Cancelled."; }
        catch (Exception ex)              { HeadlineText = $"Error: {ex.Message}"; Log($"ERROR: {ex.Message}"); }
        finally { ClearBusy(); _cts = null; }
    }

    /// <summary>Pre-release's own "Get Python", downloading/installing 3.12.10 independently of Stable's 3.10.11.</summary>
    [RelayCommand]
    private async Task GetPrereleasePython()
    {
        if (OperatingSystem.IsLinux())
        {
            HeadlineText = "Python must be installed manually on Linux.";
            Log("Python 3.12, 3.13 or 3.14 is required for the pre-release branch. Open a terminal and run:");
            Log("");
            Log("  sudo add-apt-repository ppa:deadsnakes/ppa");
            Log("  sudo apt-get update");
            Log("  sudo apt-get install python3.12 python3.12-venv python3.12-distutils");
            Log("");
            Log("After installing, click Check System to verify.");
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            HeadlineText = "Download and install Python 3.12 for macOS.";
            Log("Python 3.12, 3.13 or 3.14 is required for the pre-release branch. Download the latest 3.12.x installer from:");
            Log("");
            Log("  https://www.python.org/downloads/macos/");
            Log("");
            Log("Look for the latest Python 3.12.x release and download the");
            Log("'macOS 64-bit universal2 installer'. Run it, then click Check System.");
            return;
        }

        SetBusy();
        HeadlineText      = "Downloading Python 3.12 installer…";
        IsProgressVisible = true;
        IsProgressIndeterminate = false;
        ProgressValue     = 0;
        ProgressMax       = 1;
        ProgressText      = "";

        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var dest = ExoticInstallService.PyInstallerPath312;
            Log($"Downloading Python {ExoticInstallService.PyVersion312} installer…");
            Log($"  URL  : {ExoticInstallService.PyUrl312}");
            Log($"  Dest : {dest}");

            var progress = new Progress<(long done, long total)>(t =>
            {
                if (t.total > 0)
                {
                    ProgressMax   = t.total;
                    ProgressValue = t.done;
                    ProgressText  = $"{t.done / 1_048_576.0:F1} MB / {t.total / 1_048_576.0:F1} MB";
                }
            });
            await ExoticInstallService.DownloadFileAsync(ExoticInstallService.PyUrl312, dest, progress, cts.Token);
            Log("Download complete.");

            HeadlineText            = "Installing Python 3.12 (silent)…";
            IsProgressIndeterminate = true;
            ProgressText            = "";

            var logProgress = new Progress<string>(msg => { Log(msg); });
            var pythonExe = await ExoticInstallService.InstallPythonAsync(
                dest, ExoticInstallService.PyVersion312, "Python312", logProgress, cts.Token);

            if (pythonExe is null)
            {
                HeadlineText               = "Installation finished — could not locate python.exe.  Try clicking Check System.";
                PrereleasePythonStatusIcon = "?";
                PrereleasePythonStatus     = "Installed, but exe not found";
                CanCheck                   = true;
            }
            else
            {
                _prereleasePythonBaseExe   = pythonExe;
                PrereleasePythonStatusIcon = "✓";
                PrereleasePythonStatus     = $"Python {ExoticInstallService.PyVersion312}   {pythonExe}";
                HeadlineText               = "Python 3.12 installed.  Install the pre-release branch below to continue.";
                PrereleaseCanInstall       = true;
                UpdateCanInstallBranch();
                Log($"Python exe: {pythonExe}");
                ConfigSaveCallback?.Invoke();
            }
        }
        catch (OperationCanceledException) { HeadlineText = "Cancelled."; CanCheck = true; }
        catch (Exception ex)              { HeadlineText = $"Error: {ex.Message}"; Log($"ERROR: {ex.Message}"); CanCheck = true; }
        finally { ClearBusy(); _cts = null; }
    }

    [RelayCommand]
    private void OpenTerminal()
    {
        foreach (var term in new[] { "x-terminal-emulator", "gnome-terminal", "xterm" })
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(term)
                    { UseShellExecute = true });
                return;
            }
            catch { }
        }
        Log("Could not open a terminal automatically. Please open one manually.");
    }

    /// <summary>Creates the slot's venv if it doesn't exist yet, returning its python exe path.</summary>
    private async Task<string> EnsureSlotVenvAsync(bool isStable, CancellationToken ct)
    {
        var venvPath = isStable ? _stableVenvPath : _prereleaseVenvPath;
        if (string.IsNullOrEmpty(venvPath))
            venvPath = Path.Combine(ConfigService.AppDataDir, "python_envs", isStable ? "stable" : "prerelease");

        var venvPython = ExoticInstallService.GetVenvPythonExe(venvPath);

        // Pre-release requires Python 3.12–3.14. A venv created before that requirement existed
        // (or from another base interpreter) would silently keep running its own unusable Python
        // forever otherwise — EXISTS is not the same as COMPATIBLE. Rebuild it fresh in that case.
        if (!isStable && File.Exists(venvPython))
        {
            var existingVer = await ExoticInstallService.GetVersionAsync(venvPython, ct);
            if (!PythonInfo.SupportsPrerelease(existingVer))
            {
                Log($"Existing Pre-release environment uses Python {existingVer ?? "?"}, which doesn't meet the 3.12–3.14 requirement — rebuilding it fresh…");
                try { Directory.Delete(venvPath, recursive: true); } catch (Exception ex) { Log($"  (could not remove old environment: {ex.Message})"); }
            }
        }

        if (!File.Exists(venvPython))
        {
            Log($"Creating isolated environment for {(isStable ? StableName : PrereleaseName)}…");
            var baseExe = isStable ? _pythonExe! : _prereleasePythonBaseExe!;
            await ExoticInstallService.CreateVenvAsync(baseExe, venvPath, new Progress<string>(msg => Log(msg)), ct);
        }

        // Not confirmed yet — the exotic package install itself hasn't run at this point;
        // the caller sets *ConfirmedInstalled = true only once that actually succeeds.
        if (isStable) { _stableVenvPath = venvPath; _stablePythonExe = venvPython; _stableConfirmedInstalled = false; }
        else          { _prereleaseVenvPath = venvPath; _prereleasePythonExe = venvPython; _prereleaseConfirmedInstalled = false; }
        return venvPython;
    }

    [RelayCommand]
    private async Task InstallStable()
    {
        if (BlockedByRun()) return;
        if (_pythonExe is null) { HeadlineText = "Python is not detected.  Run  Check System  first."; return; }

        // The Python saved by an earlier Check System is used at the next launch without one, so
        // its version is checked here too: stable EXOTIC can't be installed outside 3.10–3.12.
        if (await ExoticInstallService.GetVersionAsync(_pythonExe, CancellationToken.None) is { } savedVersion
            && PythonInfo.IsOutOfSupportedRange(savedVersion))
        {
            _stablePythonOutOfRange = true;
            StableCanInstall = false;
            HeadlineText = $"Python {savedVersion} is too new for stable EXOTIC (3.10–3.12).  Install Python 3.10–3.12 for Stable, then click Check System, or use the pre-release.";
            Log($"Stable not installed: Python {savedVersion} at {_pythonExe} is outside 3.10–3.12.");
            return;
        }

        if (ShowConfirmAsync is not null)
        {
            var msg = StableHasVenv
                ? "Reinstall EXOTIC into the Stable environment?\n\nThis overwrites the current EXOTIC install (it repairs a corrupted one). Your Python environment and system Python are left as-is. This can take a few minutes."
                : "Set up the Stable environment?\n\nThis creates an isolated Python environment for Stable EXOTIC and installs EXOTIC into it — your system Python is not modified. This can take a few minutes.";
            if (!await ShowConfirmAsync("Install Environment — Stable", msg)) return;
        }

        SetBusy();
        HeadlineText = "Installing Stable EXOTIC…";
        IsProgressVisible = true; IsProgressIndeterminate = true; ProgressText = "";

        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var venvPython = await EnsureSlotVenvAsync(isStable: true, cts.Token);
            var log = new Progress<string>(msg => Log(msg));
            await ExoticInstallService.InstallExoticAsync(venvPython, log, cts.Token, targetVenv: true);

            // Reaching here means pip reported success (RunStreamAsync throws on a nonzero
            // exit code), so the install is genuinely confirmed regardless of whether the
            // version string itself can be read afterward.
            _stableCachedVersion      = await ExoticInstallService.GetExoticVersionAsync(venvPython, cts.Token);
            _stableConfirmedInstalled = true;
            RefreshStableStatus();
            HeadlineText = "Stable EXOTIC installation complete!" + OtherSlotNotIsolatedNote(justInstalledStable: true);
            ConfigSaveCallback?.Invoke();
        }
        catch (OperationCanceledException) { HeadlineText = "Cancelled."; }
        catch (Exception ex)              { HeadlineText = $"Error: {ex.Message}"; Log($"ERROR: {ex.Message}"); }
        finally { ClearBusy(); _cts = null; }
    }

    [RelayCommand]
    private async Task UninstallStable()
    {
        if (BlockedByRun()) return;
        if (string.IsNullOrEmpty(_stablePythonExe)) return;

        SetBusy();
        HeadlineText = "Uninstalling Stable EXOTIC…";
        IsProgressVisible = true; IsProgressIndeterminate = true; ProgressText = "";

        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var log = new Progress<string>(msg => Log(msg));
            await ExoticInstallService.UninstallExoticAsync(_stablePythonExe, log, cts.Token);
            _stableCachedVersion      = null;
            _stableConfirmedInstalled = false;
            RefreshStableStatus();
            HeadlineText = "Stable EXOTIC uninstalled.  Click  Install Environment  to reinstall.";
            ConfigSaveCallback?.Invoke();
        }
        catch (OperationCanceledException) { HeadlineText = "Cancelled."; }
        catch (Exception ex)              { HeadlineText = $"Error: {ex.Message}"; Log($"ERROR: {ex.Message}"); }
        finally { ClearBusy(); _cts = null; }
    }

    [RelayCommand]
    private void RemoveStable()
    {
        if (BlockedByRun()) return;
        if (string.IsNullOrEmpty(_stableVenvPath)) return;
        try
        {
            if (Directory.Exists(_stableVenvPath)) Directory.Delete(_stableVenvPath, recursive: true);
            Log($"Removed environment: {_stableVenvPath}");
        }
        catch (Exception ex) { Log($"ERROR removing environment: {ex.Message}"); }

        _stableVenvPath = ""; _stablePythonExe = ""; _stableCachedVersion = null;
        RefreshStableStatus();
        if (StableIsActive) PrereleaseIsActive = true;
        HeadlineText = "Stable environment removed.";
        ConfigSaveCallback?.Invoke();
    }

    /// <summary>Raised after a successful pre-release install from a branch (issue #96 hides its notice).</summary>
    public Action? PrereleaseInstalled { get; set; }

    [RelayCommand]
    private async Task CheckPrereleaseVersion()
    {
        if (string.IsNullOrWhiteSpace(BranchUrl)) return;

        // Issue #96: for the pinned pre-release branch, compare the installed commit with the
        // branch HEAD on GitHub — a few seconds, and says how far behind. Anything it can't
        // answer falls through to the pip check below.
        if (IsWbom(BranchUrl) && ExoticPrereleaseCheckService.InstalledHash(_prereleaseCachedVersion) is not null)
        {
            PrereleaseVersionCheckStatus = "⟳  Checking GitHub…";
            var gh = await ExoticPrereleaseCheckService.CheckAsync(_prereleaseCachedVersion);
            SessionLogService.Write($"[EXOTIC pre-release] Manual check: installed {_prereleaseCachedVersion}, branch HEAD {gh.HeadShort}: {gh.State}" +
                                    (gh.Message.Length > 0 ? $" ({gh.Message})" : ""));
            if (gh.State != ExoticPrereleaseCheckService.State.CouldNotCheck)
            {
                PrereleaseVersionCheckStatus = gh.State switch
                {
                    ExoticPrereleaseCheckService.State.UpToDate => ExoticPrereleaseCheckService.Describe(gh),
                    ExoticPrereleaseCheckService.State.Behind   => "⚠  " + ExoticPrereleaseCheckService.Describe(gh) + " Click Install Environment to update.",
                    _                                           => "⚠  " + ExoticPrereleaseCheckService.Describe(gh),
                };
                return;
            }
        }
        var pythonForCheck = !string.IsNullOrEmpty(_prereleasePythonExe) ? _prereleasePythonExe : _prereleasePythonBaseExe;
        if (pythonForCheck is null) { PrereleaseVersionCheckStatus = "✗  Python 3.12–3.14 is not detected. Run Check System on the Pre-release card first."; return; }

        SetBusy();
        PrereleaseVersionCheckStatus = "⟳  Checking… (resolves the branch's real version — can take up to a minute)";

        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var result = await ExoticInstallService.CheckBranchVersionAsync(pythonForCheck, BranchUrl, cts.Token);
            if (result.RemoteVersion is null)
            {
                PrereleaseVersionCheckStatus = $"✗  Could not check: {result.Error}";
                return;
            }

            if (string.IsNullOrEmpty(_prereleaseCachedVersion))
            {
                PrereleaseVersionCheckStatus = $"ℹ  Not installed yet — latest on this branch: {result.RemoteVersion}";
            }
            else if (ExoticRuntimeService.IsSameBuild(result.RemoteVersion, _prereleaseCachedVersion))
            {
                PrereleaseVersionCheckStatus = $"✓  Up to date  ({result.RemoteVersion})";
            }
            else
            {
                PrereleaseVersionCheckStatus =
                    $"⚠  New version available — installed: {_prereleaseCachedVersion}, latest: {result.RemoteVersion}. " +
                    "Click Install Environment to update.";
            }
        }
        catch (OperationCanceledException) { PrereleaseVersionCheckStatus = "Cancelled."; }
        catch (Exception ex)              { PrereleaseVersionCheckStatus = $"✗  {ex.Message}"; }
        finally { ClearBusy(); _cts = null; }
    }

    [RelayCommand]
    private async Task InstallBranch()
    {
        if (BlockedByRun()) return;
        if (_prereleasePythonBaseExe is null) { HeadlineText = "Python 3.12–3.14 is not detected.  Run  Check System  on the Pre-release card first."; return; }
        if (string.IsNullOrWhiteSpace(BranchUrl)) { HeadlineText = "Paste a GitHub repository URL above before installing."; return; }

        if (ShowConfirmAsync is not null)
        {
            var msg = PrereleaseHasVenv
                ? "Reinstall EXOTIC into the Pre-release environment?\n\nThis pulls the branch's latest commit and overwrites the current install (it also repairs a corrupted one). Your system Python is left as-is. This can take a few minutes."
                : "Set up the Pre-release environment?\n\nThis creates an isolated Python environment for the pre-release build and installs EXOTIC from the branch URL above — your system Python is not modified. This can take a few minutes.";
            if (!await ShowConfirmAsync("Install Environment — Pre-release", msg)) return;
        }

        RememberBranchUrl();

        SetBusy();
        HeadlineText = "Installing EXOTIC pre-release from branch…";
        IsProgressVisible = true; IsProgressIndeterminate = true; ProgressText = "";

        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var venvPython = await EnsureSlotVenvAsync(isStable: false, cts.Token);
            var log = new Progress<string>(msg => Log(msg));
            await ExoticInstallService.InstallExoticFromBranchAsync(venvPython, BranchUrl, log, cts.Token, targetVenv: true);

            // Reaching here means pip reported success (RunStreamAsync throws on a nonzero
            // exit code), so the install is genuinely confirmed regardless of whether the
            // version string itself can be read afterward.
            _prereleaseCachedVersion      = await ExoticInstallService.GetExoticVersionAsync(venvPython, cts.Token);
            _prereleaseConfirmedInstalled = true;
            _prereleaseBranchUrlInstalled = BranchUrl;
            RefreshPrereleaseStatus();

            var verText = string.IsNullOrEmpty(_prereleaseCachedVersion) ? "" : $" {_prereleaseCachedVersion}";
            HeadlineText = $"Pre-release EXOTIC{verText} installed successfully.";
            // Replace any earlier "new version available" warning with a clear success line.
            PrereleaseVersionCheckStatus = string.IsNullOrEmpty(_prereleaseCachedVersion)
                ? "✓  Installed from this branch — up to date."
                : $"✓  Installed — EXOTIC {_prereleaseCachedVersion} (this branch's latest).";
            // The "other slot still on the shared system Python" heads-up is a long aside — log it
            // rather than crowd the headline (keeps the success message short and unambiguous).
            var note = OtherSlotNotIsolatedNote(justInstalledStable: false);
            if (!string.IsNullOrWhiteSpace(note)) Log(note.Trim());

            ConfigSaveCallback?.Invoke();
            PrereleaseInstalled?.Invoke();
        }
        catch (OperationCanceledException) { HeadlineText = "Cancelled."; }
        catch (Exception ex)              { HeadlineText = $"Error: {ex.Message}"; Log($"ERROR: {ex.Message}"); }
        finally { ClearBusy(); _cts = null; }
    }

    [RelayCommand]
    private async Task UninstallPrerelease()
    {
        if (BlockedByRun()) return;
        if (string.IsNullOrEmpty(_prereleasePythonExe)) return;

        SetBusy();
        HeadlineText = "Uninstalling pre-release EXOTIC…";
        IsProgressVisible = true; IsProgressIndeterminate = true; ProgressText = "";

        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var log = new Progress<string>(msg => Log(msg));
            await ExoticInstallService.UninstallExoticAsync(_prereleasePythonExe, log, cts.Token);
            _prereleaseCachedVersion      = null;
            _prereleaseConfirmedInstalled = false;
            RefreshPrereleaseStatus();
            HeadlineText = "Pre-release EXOTIC uninstalled.";
            ConfigSaveCallback?.Invoke();
        }
        catch (OperationCanceledException) { HeadlineText = "Cancelled."; }
        catch (Exception ex)              { HeadlineText = $"Error: {ex.Message}"; Log($"ERROR: {ex.Message}"); }
        finally { ClearBusy(); _cts = null; }
    }

    [RelayCommand]
    private void RemovePrerelease()
    {
        if (BlockedByRun()) return;
        if (string.IsNullOrEmpty(_prereleaseVenvPath)) return;
        try
        {
            if (Directory.Exists(_prereleaseVenvPath)) Directory.Delete(_prereleaseVenvPath, recursive: true);
            Log($"Removed environment: {_prereleaseVenvPath}");
        }
        catch (Exception ex) { Log($"ERROR removing environment: {ex.Message}"); }

        _prereleaseVenvPath = ""; _prereleasePythonExe = ""; _prereleaseCachedVersion = null;
        _prereleaseBranchUrlInstalled = null;
        RefreshPrereleaseStatus();
        if (PrereleaseIsActive) StableIsActive = true;
        HeadlineText = "Pre-release environment removed.";
        ConfigSaveCallback?.Invoke();
    }

    [RelayCommand]
    private void Cancel()
    {
        _cts?.Cancel();
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    /// <summary>Installing, uninstalling or removing would take away the files a run is using.</summary>
    private bool BlockedByRun()
    {
        if (IsExoticRunningFunc?.Invoke() != true) return false;
        HeadlineText = "EXOTIC is running.  Let the run finish or cancel it, then try again.";
        return true;
    }

    private void SetBusy()
    {
        CanCheck               = false;
        CanGetPython           = false;
        PrereleaseCanGetPython = false;
        StableCanInstall       = false;
        StableCanUninstall     = false;
        StableCanRemove        = false;
        PrereleaseCanInstall   = false;
        PrereleaseCanUninstall = false;
        PrereleaseCanRemove    = false;
        CanInstallBranch       = false;
        CanCheckPrereleaseVersion = false;
        CanCancel              = true;
    }

    private void ClearBusy()
    {
        CanCancel               = false;
        IsProgressVisible       = false;
        IsProgressIndeterminate = false;
        ProgressText            = "";
        CanCheck                = true;
        CanGetPython            = true;   // you can always (re)install Stable's Python when idle — mirror PrereleaseCanGetPython
        PrereleaseCanGetPython  = true;
        StableCanInstall        = _pythonExe is not null && !_stablePythonOutOfRange;
        PrereleaseCanInstall    = _prereleasePythonBaseExe is not null;
        RefreshStableStatus();
        RefreshPrereleaseStatus();
        UpdateCanInstallBranch();
        UpdateCanCheckPrereleaseVersion();
    }

    private void ClearLog() => LogText = "";

    private void Log(string msg)
    {
        LogText += msg + "\n";
        Services.SessionLogService.Write($"[Setup] {msg}");
    }
}
