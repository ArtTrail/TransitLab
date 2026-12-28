using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TransitLab.Models;
using TransitLab.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace TransitLab.ViewModels;

public partial class ObservationViewModel : ViewModelBase
{
    // Set by MainWindowViewModel so ReadFitsHeader can populate equipment fields too
    public EquipmentTargetViewModel? EquipmentTarget { get; set; }

    // Set by MainWindowViewModel from config
    public string PythonExePath { get; set; } = "";
    public string ExoticExePath { get; set; } = "";

    // Set by MainWindowViewModel to resolve the currently-ACTIVE multi-environment
    // Python path (Setup tab's Stable/Pre-release slot), so Plate Solve checks the same
    // install that Check System and Save & Run use — falling back to PythonExePath above
    // (the legacy shared base Python) only if no active environment is configured.
    public Func<string>? ResolveActivePythonPathFunc { get; set; }

    // ── Directories ───────────────────────────────────────────────────────────
    [ObservableProperty] private string _fitsDir          = "";
    [ObservableProperty] private string _saveDir          = "";
    // True once the user has manually browsed for a Save Plots directory.
    // Persisted via config so a deliberate choice is honoured across sessions.
    public bool SaveDirUserSet { get; set; } = false;
    [ObservableProperty] private string _darksDir         = "";
    [ObservableProperty] private string _flatsDir         = "";
    [ObservableProperty] private string _biasDir          = "";
    [ObservableProperty] private string _fitsHeaderStatus = "";
    private bool _darksAuto = true;
    private bool _flatsAuto = true;
    private bool _biasAuto  = true;
    private bool _sameNight;            // the Lights folder changes to the same frames, debayered: the calibration folders stay
    // as the user or an inits file gave them, not found beside the Lights
    private (string Darks, string Flats, string Bias) _given = ("", "", "");

    // ── OSC (one-shot-color) detection + debayer ──────────────────────────────
    public Func<string, string, Task<bool>>? ShowConfirmFunc     { get; set; }
    public Func<Task>?                       TriggerScanFramesFunc { get; set; }
    /// <summary>Whether a run is reading frames in this folder, or in one in it (wired by
    /// MainWindowViewModel).</summary>
    public Func<string, bool>?               IsReadByRunFunc     { get; set; }
    /// <summary>What went wrong with the last debayering; "" when nothing did, or when the user
    /// didn't want it.</summary>
    public string                            WhyNotDebayered     { get; private set; } = "";
    private TaskCompletionSource<bool>?      _openQuestion;
    [ObservableProperty] private bool   _isDebayering       = false;
    [ObservableProperty] private string _debayerStatus      = "";
    [ObservableProperty] private int    _debayerProgress    = 0;
    [ObservableProperty] private int    _debayerProgressMax = 1;
    // The raw color folders that were debayered in this session: where their frames went, and what the raw ones were.
    private readonly Dictionary<string, (string Folder, string Raw)> _debayered = new(ArchiveService.PathNames);
    // Suppresses the per-directory OSC check while OnFitsDirChanged's own auto-cascade
    // (Darks/Flats/Bias auto-derivation) is in progress, so the cascade produces exactly
    // one combined check/prompt instead of one per cascaded directory.
    private bool _suppressOscCheck = false;
    // Reentrancy guard for the OSC check/debayer pass. The pass has awaits (confirm dialog,
    // per-directory debayer) during which another directory-changed trigger can fire; without
    // this, each overlapping pass builds its own toPrompt list before any directory is marked
    // handled and re-debayers the same files (issue #59). Only one pass runs at a time; a
    // trigger arriving mid-flight sets _oscCheckPending so exactly one more pass runs after,
    // covering any directory that genuinely changed during the run.
    private bool _oscCheckInFlight = false;
    private bool _oscCheckPending  = false;

    // ── Observer Information ──────────────────────────────────────────────────
    [ObservableProperty] private string _aavsoCode      = "";
    [ObservableProperty] private string _secondaryCode  = "";
    [ObservableProperty] private string _obsDate        = "";
    public ObservableCollection<string> AavsoCodes     { get; } = new();
    public ObservableCollection<string> SecondaryCodes { get; } = new();

    // ── Observatory / Location ────────────────────────────────────────────────
    [ObservableProperty] private string _selectedObservatory = "— custom —";
    [ObservableProperty] private string _latitude   = "";
    [ObservableProperty] private string _longitude  = "";
    [ObservableProperty] private string _elevation  = "";
    private readonly List<Observatory> _observatories = new();
    public ObservableCollection<string> ObservatoryNames { get; } = new() { "— custom —" };

    [ObservableProperty] private string _observatoryStatus = "";

    // Injected by the View. Args: (dialog title, suggested starting directory).
    public Func<string, string, Task<string?>>? FolderPickerFunc  { get; set; }
    public Func<string, Task<string?>>? NameDialogFunc    { get; set; }  // shows input dialog, returns typed name or null
    public Func<Task<string?>>?         ZipFilePickerFunc { get; set; }  // picks a NASA Exoplanet Watch (DCS) .zip

    // ── NASA Exoplanet Watch (DCS) import ──────────────────────────────────────
    [ObservableProperty] private bool   _unpackInSameDir = true;
    [ObservableProperty] private string _dcsOutputDir    = "";
    [ObservableProperty] private string _dcsImportStatus = "";
    [ObservableProperty] private bool   _isDcsImporting  = false;

    // ── FITS dir / header-read tracking (item 9) ──────────────────────────────
    // The folder whose frames the values on the form are about: the last header's or an inits file's. "" after another
    // one was chosen, until its header is read; null while nothing says which folder they are about.
    private string? _valuesFolder;
    // an inits file is loaded whose frames aren't here: those in the next folder picked are taken for them
    private bool    _fileLacksFolder;
    private bool    _settingLights;     // SetLights says itself what the values are about
    // The date and site that were on the form when its folder was left by typing another path;
    // EquipmentTarget keeps the target. What is still the same when the next header is read isn't about the
    // next frames. Null when there is nothing like that.
    private (string Date, string Latitude, string Longitude, string Elevation)? _previousValues;
    // the site as the last header or inits file gave it; any other is the user's choice
    private (string Latitude, string Longitude)? _givenSite;
    // the path on the form has been there for a moment: it isn't one on the way to a longer one that is being typed
    private bool _isSettled;
    private bool _wasMobs;     // the last header read, or the inits file, was of a MicroObservatory night

    /// <summary>True while the values on the form aren't about the frames in the Lights folder, however it was changed:
    /// a run has to wait until their header is read.</summary>
    public bool FitsDirNeedsHeaderRead => _valuesFolder is not null && !string.IsNullOrWhiteSpace(FitsDir) && !IsAtValuesFolder;
    private bool IsAtValuesFolder => IsLights(_valuesFolder);

    private bool IsLights(string? folder) => FitsHeaderService.IsSameFolder(FitsDir, folder);

    /// <summary>True when a run has to wait because a path was typed or pasted: the previous folder's
    /// values are still on the form.</summary>
    public bool HasPreviousFolderValues => FitsDirNeedsHeaderRead && !string.IsNullOrEmpty(_valuesFolder);

    /// <summary>True while the form is about this folder's frames, or about the same ones debayered.</summary>
    public bool IsStillAbout(string folder) =>
        !FitsDirNeedsHeaderRead && (FitsDir == folder || IsLights(folder) || IsLights(Path.Combine(folder, ExoticDebayerService.DebayeredFolderName)));

    /// <summary>True when EXOTIC finds frames in this folder, even .fits.gz, which this app can't read.</summary>
    public static bool HasFrames(string folder) => DebayerService.HasCalibrationFrames(folder, prerelease: false);

    // Wired by MainWindowViewModel to propagate to CanSaveAndRun
    public Action? FitsDirNeedsHeaderReadChanged   { get; set; }
    // Wired by MainWindowViewModel to clear all session-specific fields on new FITS dir
    public Action? ClearSessionFieldsCallback      { get; set; }

    // Injected by MainWindowViewModel — called whenever a list or observatory changes
    public Action? ConfigSaveCallback { get; set; }

    // Injected by MainWindowViewModel — auto-scan + exclude flagged, return first non-excluded path
    public Func<Task<string?>>? AutoScanAndGetFitsFunc { get; set; }

    /// <summary>Cancels any in-flight frame scan (wired to FrameAnalysis.CancelScan) so a
    /// directory change abandons the scan of the previous set instead of waiting it out.</summary>
    public Action? CancelScanFunc { get; set; }

    /// <summary>Switches the main tab (wired to MainWindowViewModel) so a debayer triggered from
    /// this VM can show the Data tab, where the debayer progress bar lives.</summary>
    public Action<int>? SelectTabFunc { get; set; }

    /// <summary>Opens the live session-log popup over the GUI when debayering starts, so the
    /// user can see work is happening. Wired (via MainWindowViewModel) to the view layer.</summary>
    public Action? ShowDebayerProgressAction { get; set; }

    /// <summary>Signals the debayer popup that the pass has finished (message = final status),
    /// which enables its OK button. Wired (via MainWindowViewModel) to the view layer.</summary>
    public Action<string>? DebayerCompleteAction { get; set; }

    private System.Threading.Timer? _fitsDirScanTimer;

    // ── Population from config ────────────────────────────────────────────────
    public void LoadFromConfig(
        IEnumerable<string> aavsoCodesFromCfg,
        IEnumerable<string> secondaryCodesFromCfg,
        IEnumerable<Models.Observatory> observatoriesFromCfg)
    {
        AavsoCodes.Clear();
        foreach (var c in aavsoCodesFromCfg) AavsoCodes.Add(c);

        SecondaryCodes.Clear();
        foreach (var c in secondaryCodesFromCfg) SecondaryCodes.Add(c);

        _observatories.Clear();
        ObservatoryNames.Clear();
        ObservatoryNames.Add("— custom —");
        foreach (var obs in observatoriesFromCfg)
        {
            _observatories.Add(obs);
            ObservatoryNames.Add(obs.Name);
        }
    }

    // ── Expose live lists for config snapshot ─────────────────────────────────
    public IReadOnlyList<string>             LiveAavsoCodes     => AavsoCodes;
    public IReadOnlyList<string>             LiveSecondaryCodes => SecondaryCodes;
    public IReadOnlyList<Models.Observatory> LiveObservatories  => _observatories;

    // ── Reactive helpers ──────────────────────────────────────────────────────
    partial void OnFitsDirChanging(string value)
    {
        // A path is typed over a folder whose header nobody has read. If an inits file was waiting for its
        // frames, they were here, and a date or stars on the form are of this folder, not of the next one.
        if (_settingLights || _valuesFolder is not null || !_isSettled || !HasFrames(FitsDir)) return;
        _fileLacksFolder = false;
        if (!string.IsNullOrEmpty(ObsDate) || EquipmentTarget?.HasFrameValues == true) _valuesFolder = FitsDir;
    }

    partial void OnFitsDirChanged(string value)
    {
        _isSettled = false;
        // The line is about the previous folder's frame. The values stay while a path is typed: it can be a typing error.
        FitsHeaderStatus = HasPreviousFolderValues ? "⚠  Click Read FITS Header: the values are still those of the previous folder." : "";
        UpdatePreviousValues();
        FitsDirNeedsHeaderReadChanged?.Invoke();
        if (string.IsNullOrWhiteSpace(value)) return;
        var fitsDir = value.TrimEnd('/', '\\');
        var parent  = Path.GetDirectoryName(fitsDir) ?? "";

        // Auto-fill SaveDir whenever FitsDir changes, unless the user has
        // deliberately browsed to a different Save Plots location.
        if (!SaveDirUserSet)
            SaveDir = string.IsNullOrEmpty(parent) ? fitsDir : parent;
        if (!_sameNight) FindCalibration();         // the same frames debayered keep theirs

        // Abandon any in-flight scan of the previous directory immediately (its file list
        // is now stale) — otherwise it would run to completion before the new scan starts.
        CancelScanFunc?.Invoke();

        // Debounced auto-scan: cancel any pending scan and schedule a new one 600ms out
        _fitsDirScanTimer?.Dispose();
        _fitsDirScanTimer = new System.Threading.Timer(_ =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _isSettled |= FitsDir == value;
                AutoScanAndGetFitsFunc?.Invoke();
            });
        }, null, 600, System.Threading.Timeout.Infinite);

        _ = CheckForOscAndPromptAsync();
    }

    /// <summary>Takes the calibration folders that lie beside the Lights, where the user hasn't chosen one.</summary>
    private void FindCalibration()
    {
        // They lie beside the raw frames, and debayered lights go with debayered ones.
        const string debayered = ExoticDebayerService.DebayeredFolderName;
        var lights = FitsDir.TrimEnd('/', '\\');
        bool isDebayered = Path.GetFileName(lights).Equals(debayered, StringComparison.OrdinalIgnoreCase);
        var raw = isDebayered ? Path.GetDirectoryName(lights) ?? "" : lights;
        string Beside(string given, params string[] names)
        {
            var found = FindCalibDir(raw, Path.GetDirectoryName(raw) ?? "", names);
            // An inits file whose frames were moved brings its own, for a folder without any.
            if (found is null) return _fileLacksFolder && DebayerService.HasCalibrationFrames(given, prerelease: true) ? given : "";
            return isDebayered && HasFrames(Path.Combine(found, debayered)) ? Path.Combine(found, debayered) : found;
        }
        _suppressOscCheck = true;
        if (_darksAuto) DarksDir = Beside(_given.Darks, "dark", "darks");
        if (_flatsAuto) FlatsDir = Beside(_given.Flats, "flat", "flats");
        if (_biasAuto)  BiasDir  = Beside(_given.Bias,  "bias", "biases", "biasd", "bias frames");
        _suppressOscCheck = false;
    }

    partial void OnDarksDirChanged(string value) { if (_suppressOscCheck) return; _given.Darks = value; _ = CheckForOscAndPromptAsync(); }
    partial void OnFlatsDirChanged(string value) { if (_suppressOscCheck) return; _given.Flats = value; _ = CheckForOscAndPromptAsync(); }
    partial void OnBiasDirChanged(string value)  { if (_suppressOscCheck) return; _given.Bias  = value; _ = CheckForOscAndPromptAsync(); }

    /// <summary>
    /// Reentrancy-guarded entry point for the OSC check. Serializes overlapping triggers so a
    /// single debayer pass can never run twice on the same directory (issue #59). If a trigger
    /// arrives while a pass is in flight, one more pass runs after the current one finishes.
    /// </summary>
    private async Task CheckForOscAndPromptAsync()
    {
        if (_oscCheckInFlight) { _oscCheckPending = true; return; }
        _oscCheckInFlight = true;
        try
        {
            do
            {
                _oscCheckPending = false;
                await RunOscCheckOnceAsync();
            }
            while (_oscCheckPending);
        }
        finally
        {
            _oscCheckInFlight = false;
        }
    }

    /// <summary>Fires when IsDebayering changes — lets the host refresh Save &amp; Run availability.</summary>
    public Action? IsDebayeringChanged { get; set; }
    partial void OnIsDebayeringChanged(bool value) => IsDebayeringChanged?.Invoke();

    private (string Label, string Dir)[] FrameFolders => [("Lights", FitsDir), ("Darks", DarksDir), ("Flats", FlatsDir), ("Biases", BiasDir)];

    /// <summary>True if any loaded directory still holds raw one-shot-color (Bayer) data.</summary>
    public bool HasUnhandledOscData() => FrameFolders.Any(f => !string.IsNullOrWhiteSpace(f.Dir) && DebayerService.Detect(f.Dir).IsOsc);

    /// <summary>Where a raw color folder's frames are that were debayered in this session; null when
    /// they weren't, or when the raw ones have changed since: some capture programs write every night
    /// into the same folder.</summary>
    private string? DebayeredOf(string folder) =>
        Directory.Exists(folder) && _debayered.TryGetValue(ArchiveService.FullPath(folder), out var made)
        && HasFrames(made.Folder) && FitsHeaderService.Contents(folder) == made.Raw ? made.Folder : null;

    /// <summary>When a color folder is chosen again that was debayered in this session, its debayered frames
    /// are used again.</summary>
    public void UseDebayeredFrames()
    {
        foreach (var (label, dir) in FrameFolders)
            if (DebayeredOf(dir) is { } made) UseDebayered(label, dir, made);
    }

    /// <summary>Puts a folder's debayered frames in the raw ones' place, unless the user has chosen another
    /// folder meanwhile.</summary>
    private void UseDebayered(string label, string raw, string made)
    {
        _suppressOscCheck = _sameNight = true;
        switch (label)
        {
            // The same frames: what is known about them holds.
            case "Lights" when FitsDir  == raw: SetLights(made, FitsDirNeedsHeaderRead ? _valuesFolder : made); break;
            case "Darks"  when DarksDir == raw: DarksDir = made; break;
            case "Flats"  when FlatsDir == raw: FlatsDir = made; break;
            case "Biases" when BiasDir  == raw: BiasDir  = made; break;
        }
        _suppressOscCheck = _sameNight = false;
    }

    /// <summary>An unattended run begins: nobody answers a question that is still open, so it counts as
    /// answered with no. The run debayers its own folder.</summary>
    public void SkipOpenQuestion() => _openQuestion?.TrySetResult(false);

    /// <summary>Called by Save &amp; Run BEFORE launching EXOTIC: waits out any OSC prompt/debayer
    /// already in flight, then runs a definitive detect+prompt+debayer pass — so the color prompt
    /// can never appear mid-run and EXOTIC never receives a mix of debayered lights and raw
    /// calibration frames. Returns true when it is safe to run (nothing raw remains). When
    /// <paramref name="autoProceed"/> is true (Automation), it debayers without prompting.</summary>
    public async Task<bool> EnsureOscResolvedForRunAsync(bool autoProceed = false)
    {
        // Wait out any in-flight OSC prompt or debayer (e.g. one triggered by a directory change).
        while (_oscCheckInFlight || IsDebayering) await Task.Delay(100);

        _oscCheckInFlight = true;
        try { await RunOscCheckOnceAsync(autoProceed); }
        finally { _oscCheckInFlight = false; }

        // If anything is still raw, the user declined (or a debayer failed) — not safe to run.
        return !HasUnhandledOscData();
    }

    /// <summary>
    /// Checks Lights/Darks/Flats/Biases for raw one-shot-color (Bayer) data and, if found,
    /// offers to debayer them in-app before Image Analysis, Plate Solve, or the Stone comp
    /// method ever touch the mosaic pixels. Shows one combined prompt covering whichever
    /// directories are affected, rather than one prompt per directory.
    /// </summary>
    private async Task RunOscCheckOnceAsync(bool autoProceed = false)
    {
        WhyNotDebayered = "";
        // the first question comes when the folder is set, long before the run
        autoProceed |= EquipmentTarget?.IsAutomationRunning == true;
        var toPrompt = new List<(string Label, string Dir, DebayerService.DetectResult Detect)>();
        foreach (var (label, dir) in FrameFolders)
        {
            if (string.IsNullOrWhiteSpace(dir) || DebayeredOf(dir) is not null) continue;
            var det = DebayerService.Detect(dir);
            if (det.IsOsc) toPrompt.Add((label, dir, det));
        }
        if (toPrompt.Count == 0) return;

        // The frames that were debayered before are replaced, and a run can still be reading them: the next
        // night's have come into the same raw folder.
        if (toPrompt.FirstOrDefault(t => IsReadByRunFunc?.Invoke(Path.Combine(t.Dir, ExoticDebayerService.DebayeredFolderName)) == true) is { Dir: not null } busy)
        {
            WhyNotDebayered = $"EXOTIC is still reading the frames that were debayered before in the {busy.Label} folder. Read the header again when the run has ended.";
            DebayerStatus   = $"✗  {WhyNotDebayered}";
            return;
        }

        // Issue #95: decide each folder's Bayer pattern now (header keywords, then the pixels of
        // its first frame), Lights first — calibration folders whose own check is unclear
        // (darks always are) follow the Lights' correction.
        var decisions = new Dictionary<string, BayerPatternService.Decision?>();
        BayerPatternService.Decision? lightsDecision = null;
        foreach (var (label, dir, _) in toPrompt.OrderBy(t => t.Label == "Lights" ? 0 : 1))
        {
            BayerPatternService.Decision? d = null;
            try { d = await Task.Run(() => BayerPatternService.ResolveFolder(dir, lightsDecision)); }
            catch (Exception ex) { SessionLogService.Write($"[Debayer] Bayer pattern check failed for {label}: {ex.Message}"); }
            if (label == "Lights") lightsDecision = d;
            decisions[dir] = d;
            if (d is not null)
            {
                SessionLogService.Write($"[Debayer] {label}: Bayer pattern {d.Pattern} — {d.Source}");
                if (d.Warning is not null) SessionLogService.Write($"[Debayer] ⚠  {label}: {d.Warning}");
            }
        }
        var patternWarnings = toPrompt.Where(t => decisions[t.Dir]?.Warning is not null)
                                      .Select(t => $"{t.Label}: {decisions[t.Dir]!.Warning}").ToList();

        bool proceed;
        if (autoProceed)
        {
            // Unattended (Automation): debayer without prompting, so a scheduled run isn't
            // left hanging on a dialog nobody is present to answer.
            proceed = true;
        }
        else
        {
            if (ShowConfirmFunc is null) return;

            var camera  = toPrompt[0].Detect.CameraName;
            var pattern = decisions[toPrompt[0].Dir]?.Pattern ?? toPrompt[0].Detect.BayerPattern;
            var dirList = string.Join(", ", toPrompt.Select(t => t.Label));
            var cameraNote = string.IsNullOrEmpty(camera) ? $"Bayer pattern {pattern}" : $"{camera}, Bayer pattern {pattern}";

            _openQuestion = new TaskCompletionSource<bool>();
            var skipped  = _openQuestion.Task;
            var question = ShowConfirmFunc("One-Shot-Color Data Detected",
                $"The {dirList} director{(toPrompt.Count == 1 ? "y appears" : "ies appear")} to contain " +
                $"raw color camera data ({cameraNote}).\n\n" +
                "Debayering should happen before Image Analysis, Plate Solve, or comp star selection — " +
                "running these on raw mosaic data distorts star detection and photometry.\n\n" +
                (patternWarnings.Count > 0 ? "⚠  Bayer pattern check — " + string.Join("\n\n⚠  ", patternWarnings) + "\n\n" : "") +
                "Debayer these frames now with TransitLab?");
            var answered = await Task.WhenAny(skipped, question);
            proceed = await answered;
            _openQuestion = null;
        }

        // Declining marks nothing as handled — the same directory (or the same folder
        // re-selected later) is checked fresh again next time. "Skip" shouldn't
        // permanently suppress the prompt for the rest of the session.
        if (!proceed) return;

        IsDebayering = true;
        // Attended run: pop the live session-log window over the GUI so the user can see
        // debayering is happening (it can take a while and otherwise looks frozen). Skipped
        // for unattended Automation, which must not wait on an OK click.
        if (!autoProceed) ShowDebayerProgressAction?.Invoke();

        bool debayerFailed = false;
        try
        {
            foreach (var (label, dir, _) in toPrompt)
            {
                DebayerProgress    = 0;
                DebayerProgressMax = 1;
                DebayerStatus      = $"⟳  Debayering {label}…";
                var raw = FitsHeaderService.Contents(dir);
                var result = await DebayerService.DebayerDirectoryAsync(dir, ExoticExePath, PythonExePath,
                    new Progress<DebayerService.Progress>(p =>
                    {
                        DebayerProgress    = p.Done;
                        DebayerProgressMax = Math.Max(p.Total, 1);
                        DebayerStatus      = $"⟳  Debayering {label}: {p.LastMessage}";
                    }), default, decisions.GetValueOrDefault(dir));
                if (!result.Success)
                {
                    DebayerStatus = $"✗  {label}: {result.Message}";
                    debayerFailed = true;
                    continue; // not marked handled — a failed directory can be retried later
                }

                _debayered[ArchiveService.FullPath(dir)] = (result.OutputDir, raw);
                UseDebayered(label, dir, result.OutputDir);
            }
        }
        catch (Exception ex)
        {
            // Never leave the popup hanging with OK disabled (DebayerDirectoryAsync has no
            // catch of its own — e.g. a bad Python path throws on process start).
            debayerFailed = true;
            DebayerStatus = $"✗  Debayering error: {ex.Message}";
            SessionLogService.Write($"[Debayer] ✗  {ex.Message}");
        }
        finally
        {
            _suppressOscCheck = false;
            IsDebayering      = false;
            if (debayerFailed) WhyNotDebayered = DebayerStatus[1..].Trim();
            else               DebayerStatus   = "✓  Debayering complete.";
            // Enable the popup's OK button so the user knows the pass has ended (either way).
            if (!autoProceed) DebayerCompleteAction?.Invoke(DebayerStatus);
        }

        // Only refresh the frame scan when debayering actually produced usable output.
        if (!debayerFailed && TriggerScanFramesFunc is not null)
            await TriggerScanFramesFunc();
    }

    partial void OnSelectedObservatoryChanged(string value)
    {
        var obs = _observatories.FirstOrDefault(o => o.Name == value);
        if (obs is null) return;
        Latitude  = obs.Lat;
        Longitude = obs.Lon;
        Elevation = obs.Elev;
        _givenSite = null;                          // the user's choice; a header that names this site notes it as its own afterwards
    }

    partial void OnObsDateChanged(string value)       => DebounceLog("Obs date",       value);
    partial void OnLatitudeChanged(string value)      => DebounceLog("Latitude",        value);
    partial void OnLongitudeChanged(string value)     => DebounceLog("Longitude",       value);
    partial void OnElevationChanged(string value)     => DebounceLog("Elevation",       value);
    partial void OnAavsoCodeChanged(string value)     => DebounceLog("AAVSO code",      value);
    partial void OnSecondaryCodeChanged(string value) => DebounceLog("Secondary code",  value);

    // ── Commands — Directories ────────────────────────────────────────────────
    // Darks/Flats/Bias/Save default their picker to the Lights directory when they don't
    // already have a directory of their own — the Data tab's fields no longer share a
    // "last folder" default with unrelated pickers elsewhere in the app (e.g. log export).
    private string StartDirFor(string current) => string.IsNullOrEmpty(current) ? FitsDir : current;

    [RelayCommand] private async Task BrowseFitsDir()
        => await BrowseFolder("Select FITS Files Directory", FitsDir, v =>
        {
            if (_fileLacksFolder && !HasFrames(FitsDir))
            {
                SetLights(v, v, fileLacksFolder: true);
                _fileLacksFolder = false;
                FitsHeaderStatus = "The inits file's values are kept for this folder. If it is another night's, choose it once more.";
            }
            else UseLights(v);
            Services.SessionLogService.Write($"[FITS] FITS dir: {v}");
        });

    // ── Going on to another night's frames ────────────────────────────────────

    /// <summary>Goes on to another night's frames: what is known about the previous ones goes, and the header has
    /// to be read again.</summary>
    public void UseLights(string folder)
    {
        var last   = FitsDir;
        var lights = DebayeredOf(folder) ?? folder;
        SetLights(lights, "");
        // the same path, so nothing has noticed it, but another night's frames can have come there
        if (lights == last)
        {
            FindCalibration();
            _ = TriggerScanFramesFunc?.Invoke();
        }
        FitsHeaderStatus = "";
        ClearSessionFieldsCallback?.Invoke();
        _previousValues = null;
    }

    /// <summary>Goes on to frames that come with their darks. They can be from another telescope: no
    /// other calibration folder is theirs, and these darks are nobody else's, so the next night's are
    /// looked for again.</summary>
    public void UseLights(string folder, string darks)
    {
        _darksAuto = _flatsAuto = _biasAuto = false;
        UseLights(folder);
        DarksDir = darks;
        FlatsDir = "";
        BiasDir  = "";
        _darksAuto = _flatsAuto = _biasAuto = true;
    }

    /// <summary>Goes on to an unattended run's folder. It is tonight's: an inits file that still waits for
    /// its frames isn't about it.</summary>
    public void UseAutomationLights(string folder)
    {
        bool isFiles = _fileLacksFolder;
        _fileLacksFolder = false;
        if (isFiles && FitsDir == folder) FindCalibration();
        FitsDir = folder;
        if (isFiles) RecordPreviousValues();
    }

    /// <summary>Takes an inits file's calibration folders. When its frames aren't here, they stay for the
    /// folder that is chosen next.</summary>
    public void UseCalibration(string darks, string flats, string bias)
    {
        DarksDir = darks;
        FlatsDir = flats;
        BiasDir  = bias;
        _given = (darks, flats, bias);              // also those that were found already
    }

    /// <summary>Sets the Lights folder together with the one the values on the form are about: "" for none,
    /// null when that isn't known.</summary>
    public void SetLights(string folder, string? valuesAreFor, bool fileLacksFolder = false)
    {
        _valuesFolder    = valuesAreFor;
        _fileLacksFolder = fileLacksFolder;
        _settingLights   = true;
        FitsDir          = folder;
        _settingLights   = false;
        UpdatePreviousValues();
        FitsDirNeedsHeaderReadChanged?.Invoke();
    }

    /// <summary>When another path is typed over the folder the values are about, what is on the form then is
    /// kept in mind: it isn't about the new one, but what the user types from now on is.</summary>
    private void UpdatePreviousValues()
    {
        if (_valuesFolder is null || IsAtValuesFolder) _previousValues = null;
        else if (!string.IsNullOrEmpty(_valuesFolder) && _previousValues is null) RecordPreviousValues();
    }

    /// <summary>What is on the form now isn't about the frames in the Lights folder.</summary>
    public void RecordPreviousValues()
    {
        _previousValues = (ObsDate, Latitude, Longitude, Elevation);
        EquipmentTarget?.RecordPreviousTarget();
    }

    /// <summary>The next frames' header is read, or can't be: what is still on the form from the previous folder
    /// goes, as it does when a folder is browsed to.</summary>
    private void ClearPreviousValues(string nextPlanet)
    {
        if (_previousValues is not { } previous) return;
        if (ObsDate == previous.Date) ObsDate = "";
        // The user's own observatory stays, and the header line says that it is used: nobody could choose it
        // again in an unattended run.
        bool isGivenSite = _givenSite is { } given && Latitude == given.Latitude && Longitude == given.Longitude;
        if (isGivenSite && Latitude == previous.Latitude && Longitude == previous.Longitude && Elevation == previous.Elevation) ClearSite();
        EquipmentTarget?.ClearPreviousTarget(nextPlanet);
    }

    /// <summary>An inits file is loaded: its MOBS code goes with its night, like the one that comes
    /// from a header.</summary>
    public void RecordMobsNight()
    {
        try { _wasMobs = FitsHeaderService.FindFirstFits(FitsDir) is { } first && EquipmentTargetViewModel.LooksLikeMobsHeader(FitsHeaderService.Read(first)); }
        catch { _wasMobs = false; }
    }

    /// <summary>The site on the form comes from a header or an inits file, not from the user.</summary>
    public void RecordGivenSite() => _givenSite = (Latitude, Longitude);

    /// <summary>Empties the site, and the list of observatories with it: choosing the same one again would do
    /// nothing otherwise.</summary>
    public void ClearSite()
    {
        Latitude = Longitude = Elevation = "";
        SelectedObservatory = "— custom —";
        _givenSite = null;                          // the next one is chosen, even if it is the same
    }

    // ── NASA Exoplanet Watch (DCS) import ──────────────────────────────────────
    [RelayCommand] private async Task BrowseDcsOutput()
    {
        if (FolderPickerFunc is null) return;
        var start = !string.IsNullOrEmpty(DcsOutputDir) ? DcsOutputDir : FitsDir;
        var path = await FolderPickerFunc("Select folder to unpack into", start);
        if (!string.IsNullOrEmpty(path)) DcsOutputDir = path;
    }

    [RelayCommand] private async Task ImportDcs()
    {
        if (IsDcsImporting || ZipFilePickerFunc is null) return;

        var zipPath = await ZipFilePickerFunc();
        if (string.IsNullOrEmpty(zipPath)) return;

        string baseDir;
        if (UnpackInSameDir)
        {
            baseDir = Path.GetDirectoryName(zipPath) ?? "";
        }
        else
        {
            if (string.IsNullOrWhiteSpace(DcsOutputDir))
            {
                DcsImportStatus = "⚠  Choose a folder to unpack into, or check \"Unpack in the same folder\".";
                return;
            }
            baseDir = DcsOutputDir;
        }

        // Unpack into a per-download subfolder so multiple checkouts never mix.
        var target = Path.Combine(baseDir, Path.GetFileNameWithoutExtension(zipPath));

        IsDcsImporting  = true;
        DcsImportStatus = "⟳  Unpacking…";
        try
        {
            var progress = new Progress<string>(s => DcsImportStatus = "⟳  " + s);
            var result = await Services.DcsImportService.ImportAsync(zipPath, target, progress);

            if (!result.Ok)
            {
                DcsImportStatus = "✗  " + result.Message;
                Services.SessionLogService.Write($"[DCS] Import failed for {Path.GetFileName(zipPath)}: {result.Message}");
                return;
            }

            // Point TransitLab at the unpacked frames, same as browsing to them.
            UseLights(result.ScienceDir, result.DarksDir ?? "");

            Services.SessionLogService.Write(
                $"[DCS] Imported {result.ScienceCount} science + {result.DarkCount} dark frame(s) from " +
                $"{Path.GetFileName(zipPath)} → {result.ScienceDir}");
            DcsImportStatus = $"✓  {result.Message}  Lights set to the unpacked folder"
                            + (result.DarksDir is not null ? " (darks auto-set)." : ".");
            ConfigSaveCallback?.Invoke();
        }
        catch (Exception ex)
        {
            DcsImportStatus = "✗  " + ex.Message;
            Services.SessionLogService.Write($"[DCS] Import error: {ex.Message}");
        }
        finally
        {
            IsDcsImporting = false;
        }
    }

    [RelayCommand] private async Task BrowseSaveDir()
        => await BrowseFolder("Select Save Plots Directory", StartDirFor(SaveDir), v =>
        {
            SaveDir = v;
            SaveDirUserSet = true;
            Services.SessionLogService.Write($"[Field] Save dir: {v}");
        });

    [RelayCommand] private async Task BrowseDarksDir()
    {
        await BrowseFolder("Select Darks Directory", StartDirFor(DarksDir), v =>
        {
            _darksAuto = false;
            DarksDir = v;
            Services.SessionLogService.Write($"[Field] Darks dir: {v}");
        });
    }

    [RelayCommand] private void ClearDarksDir()  { DarksDir  = ""; _darksAuto = true; }

    [RelayCommand] private async Task BrowseFlatsDir()
    {
        await BrowseFolder("Select Flats Directory", StartDirFor(FlatsDir), v =>
        {
            _flatsAuto = false;
            FlatsDir = v;
            Services.SessionLogService.Write($"[Field] Flats dir: {v}");
        });
    }

    [RelayCommand] private void ClearFlatsDir()  { FlatsDir = ""; _flatsAuto = true; }

    [RelayCommand] private async Task BrowseBiasDir()
    {
        await BrowseFolder("Select Biases Directory", StartDirFor(BiasDir), v =>
        {
            _biasAuto = false;
            BiasDir = v;
            Services.SessionLogService.Write($"[Field] Bias dir: {v}");
        });
    }

    [RelayCommand] private void ClearBiasDir()   { BiasDir  = ""; _biasAuto = true; }

    // ── Read FITS Header ──────────────────────────────────────────────────────
    [RelayCommand]
    private async Task ReadFitsHeader()
    {
        Services.SessionLogService.Write("[FITS] User clicked Read FITS Header");
        if (string.IsNullOrWhiteSpace(FitsDir))
        {
            FitsHeaderStatus = "⚠  Set the FITS Files Directory first.";
            return;
        }

        // EXOTIC reads .fits.gz frames and this app doesn't: there is no header here that a run would have to wait for.
        if (HasFrames(FitsDir) && FitsHeaderService.FindFirstFits(FitsDir) is null)
        {
            ClearPreviousValues("");
            SetLights(FitsDir, FitsDir);
            FitsHeaderStatus = "⚠  EXOTIC can read these .gz frames, but TransitLab can't: unpack them, or fill in the date, site, target and stars yourself.";
            Services.SessionLogService.Write($"[FITS] Only .gz frames in: {FitsDir}");
            return;
        }

        // OSC gate: if any loaded directory still holds raw Bayer data, debayer it now — BEFORE
        // the plate solve and comp-star selection this triggers, which must not run on raw mosaic
        // data (it distorts star detection/photometry). Shows the Data tab so the progress bar is
        // visible while debayering.
        UseDebayeredFrames();
        if (HasUnhandledOscData())
        {
            SelectTabFunc?.Invoke(0);
            if (!await EnsureOscResolvedForRunAsync())
            {
                FitsHeaderStatus = $"⚠  Read FITS Header cancelled — raw color frames were not debayered. {WhyNotDebayered}".TrimEnd();
                return;
            }
        }

        // When the user chooses another folder meanwhile, this header isn't wanted any more.
        var folder = FitsDir;

        // Clear pixel coordinates and stale WCS — both are image-specific and must come from the new plate solve
        EquipmentTarget?.ResetFrameValues();

        // Auto-scan frames, exclude flagged, get first non-excluded file
        string? fitsPath;
        if (AutoScanAndGetFitsFunc is not null)
        {
            FitsHeaderStatus = "⟳  Scanning frames…";
            fitsPath = await AutoScanAndGetFitsFunc();
        }
        else
        {
            fitsPath = FitsHeaderService.FindFirstFits(FitsDir);
        }
        if (FitsDir != folder) return;

        if (fitsPath is null)
        {
            FitsHeaderStatus = "⚠  No non-excluded FITS files found in the selected directory.";
            Services.SessionLogService.Write($"[FITS] No FITS files found in: {FitsDir}");
            return;
        }

        FitsHeaderStatus = $"Reading {Path.GetFileName(fitsPath)}…";

        FitsHeaderService.FitsHeader hdr;
        try
        {
            hdr = await Task.Run(() => FitsHeaderService.Read(fitsPath));
        }
        catch (Exception ex)
        {
            if (FitsDir == folder) FitsHeaderStatus = $"✗  FITS read error: {ex.Message}";
            Services.SessionLogService.Write($"[FITS] ERROR reading {Path.GetFileName(fitsPath)}: {ex.Message}");
            return;
        }
        if (FitsDir != folder) return;
        if (string.IsNullOrEmpty(hdr.Get("NAXIS")))
        {
            FitsHeaderStatus = $"✗  {Path.GetFileName(fitsPath)} is damaged or isn't a FITS file. Exclude it on the Image Analysis tab, then read the header again.";
            Services.SessionLogService.Write($"[FITS] No FITS header in {Path.GetFileName(fitsPath)}");
            return;
        }

        // Where this header has nothing, the previous folder's value would count as these frames'.
        var obj = hdr.Get("OBJECT");
        ClearPreviousValues(string.IsNullOrEmpty(obj) ? "" : NormalizePlanetName(obj));

        var populated = new System.Text.StringBuilder();

        // DATE-OBS → Observation Date (DD-MON-YYYY)
        var dateObs = hdr.Get("DATE-OBS");
        if (dateObs.Length >= 10)
        {
            var months = new[] { "", "JAN","FEB","MAR","APR","MAY","JUN",
                                      "JUL","AUG","SEP","OCT","NOV","DEC" };
            var year  = dateObs[..4];
            var month = int.TryParse(dateObs[5..7], out var m) ? m : 0;
            var day   = dateObs[8..10];
            var mon   = month is >= 1 and <= 12 ? months[month] : dateObs[5..7];
            ObsDate = $"{day}-{mon}-{year}";
            populated.Append($"Date: {ObsDate}  ");
        }
        else populated.Append("Date: not found  ");

        // Site lat / lon / elev
        var siteLat  = FirstOf(hdr, "SITELAT",  "LATITUDE",  "LAT",     "OBSLAT");
        var siteLon  = FirstOf(hdr, "SITELONG", "SITELON",   "LONGITUD", "LONGITUDE", "LON", "OBSLONG");
        var siteElev = FirstOf(hdr, "SITEELEV", "SITEEL",    "HEIGHT",   "ELEVAT",    "ELEV","ALTITUDE");

        if (!string.IsNullOrEmpty(siteLat))
        {
            var parsedLat = ParseLatLonToDecimal(siteLat);
            Latitude = parsedLat ?? (siteLat.StartsWith('+') || siteLat.StartsWith('-') ? siteLat : "+" + siteLat);
            populated.Append($"Lat: {Latitude}  ");
        }
        if (!string.IsNullOrEmpty(siteLon))
        {
            var parsedLon = ParseLatLonToDecimal(siteLon);
            Longitude = parsedLon ?? (siteLon.StartsWith('+') || siteLon.StartsWith('-') ? siteLon : "+" + siteLon);
            populated.Append($"Lon: {Longitude}  ");
        }
        if (!string.IsNullOrEmpty(siteElev)) { Elevation = siteElev; populated.Append($"Elev: {siteElev}m  "); }

        // Auto-match saved observatory by lat/lon
        if (!string.IsNullOrEmpty(Latitude) && !string.IsNullOrEmpty(Longitude))
        {
            var matched = _observatories.FirstOrDefault(o =>
                CoordApproxEqual(o.Lat, Latitude) && CoordApproxEqual(o.Lon, Longitude));
            if (matched is not null)
            {
                SelectedObservatory = matched.Name;
                populated.Append($"Obs: {matched.Name}  ");
            }
        }
        bool hasSite = !string.IsNullOrEmpty(siteLat) && !string.IsNullOrEmpty(siteLon);
        if (hasSite) RecordGivenSite();

        // Populate equipment fields if EquipmentTarget is wired up
        if (EquipmentTarget is not null)
        {
            // FILTER
            var filt = hdr.Get("FILTER");
            if (!string.IsNullOrEmpty(filt))
            {
                if (filt.Equals("C", StringComparison.OrdinalIgnoreCase) ||
                    filt.Equals("Clear", StringComparison.OrdinalIgnoreCase))
                    filt = "CV";

                // Populate filter wavelength range. For a filter EXOTIC knows, EXOTIC uses its own
                // range whatever the inits file says, so show that one; the list below covers the rest.
                string code = filt.ToUpperInvariant().TrimEnd('\'');
                var (fMin, fMax) = EquipmentTarget.TryGetExoticRange(code, out var exMin, out var exMax)
                    ? (exMin.ToString("G"), exMax.ToString("G"))   // same form as choosing the filter by hand
                    : filt.ToUpperInvariant() switch
                {
                    "B"                    => ("380", "520"),
                    "V"                    => ("505", "695"),
                    "R"                    => ("560", "730"),
                    "I"                    => ("710", "920"),
                    "CV" or "CG"           => ("350", "850"),
                    "CBB"                  => ("500", "1000"),
                    "G" or "LP400"         => ("400", "700"),
                    "SG" or "SG'"          => ("400", "550"),
                    "SR" or "SR'"          => ("559", "695"),
                    "SI" or "SI'"          => ("695", "845"),
                    "SZ" or "SZ'"          => ("820", "920"),
                    "TG"                   => ("490", "600"),
                    "HA" or "H-ALPHA"      => ("645", "660"),
                    "OIII"                 => ("493", "503"),
                    _                      => ("", ""),
                };

                // A raw FITS FILTER value isn't always a real filter name — e.g. a filter-wheel
                // slot number like "1" from some capture software on an unfiltered/OSC camera,
                // confirmed from a real user's header. Only accept it if it resolves a wavelength
                // range above, or matches one of the band codes TransitLab's own Filter dropdown
                // offers; otherwise leave the Filter field as-is rather than copying in a value
                // that plainly isn't a filter code at all.
                bool isKnownBand = !string.IsNullOrEmpty(fMin) ||
                    EquipmentTarget.FilterCodes.Any(f => f.Equals(filt, StringComparison.OrdinalIgnoreCase));

                if (isKnownBand)
                {
                    EquipmentTarget.Filter = filt;
                    populated.Append($"Filter: {filt}  ");
                    if (!string.IsNullOrEmpty(fMin))
                    {
                        EquipmentTarget.FilterMin = fMin;
                        EquipmentTarget.FilterMax = fMax;
                    }
                }
                else
                {
                    populated.Append($"Filter: '{filt}' not a recognized AAVSO band — left unchanged  ");
                    Services.SessionLogService.Write($"[FITS] FITS FILTER='{filt}' is not a recognized AAVSO filter code (e.g. a filter-wheel slot number rather than a band name) — Filter field left unchanged rather than copied in. Select a real AAVSO band before running (e.g. CV for an unfiltered/clear camera).");
                }
            }

            // XBINNING + YBINNING
            var xbin = hdr.GetInt("XBINNING");
            var ybin = hdr.GetInt("YBINNING");
            if (xbin.HasValue && ybin.HasValue)
            {
                EquipmentTarget.Binning = $"{xbin}x{ybin}";
                populated.Append($"Bin: {xbin}x{ybin}  ");
            }

            // INSTRUME → Notes
            var instrume = hdr.Get("INSTRUME");
            if (!string.IsNullOrEmpty(instrume))
            {
                EquipmentTarget.Notes = instrume;
                populated.Append($"Instr: {instrume}  ");
            }

            // Pixel scale = (206265 / FOCALLEN) × (XPIXSZ / 1000)
            var focal = hdr.GetDouble("FOCALLEN");
            var xpix  = hdr.GetDouble("XPIXSZ");
            var ypix  = hdr.GetDouble("YPIXSZ");
            if (focal.HasValue && xpix.HasValue && ypix.HasValue && xpix == ypix && focal > 0)
            {
                var scale = (206265.0 / focal.Value) * (xpix.Value / 1000.0);
                EquipmentTarget.PixelScale = scale.ToString("0.##",
                    System.Globalization.CultureInfo.InvariantCulture);
                populated.Append($"Scale: {EquipmentTarget.PixelScale} arcsec/px  ");
            }

            // OBJECT → Planet Name, then trigger NEA fetch
            if (!string.IsNullOrEmpty(obj))
            {
                EquipmentTarget.SetPlanetFromHeader(NormalizePlanetName(obj));
                populated.Append($"Planet: {EquipmentTarget.PlanetName}");
                // Fire-and-forget NEA fetch
                _ = EquipmentTarget.FetchFromNeaAsync();
            }
        }

        // Auto-tag MicroObservatory data: add "MOBS" to Secondary Observer Codes so AAVSO
        // submissions credit the network, without clobbering any collaborator code already there.
        if (EquipmentTargetViewModel.LooksLikeMobsHeader(hdr))
        {
            var codes = (SecondaryCode ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (!codes.Contains("MOBS", StringComparer.OrdinalIgnoreCase))
            {
                codes.Add("MOBS");
                SecondaryCode = string.Join(", ", codes);
                Services.SessionLogService.Write("[FITS] Detected MicroObservatory header (OBSERVAT/TELESCOP) — added \"MOBS\" to Secondary Observer Codes.");
            }
            _wasMobs = true;
        }
        else if (_wasMobs)
        {
            // The previous night was MicroObservatory's; it doesn't get the credit for this one.
            _wasMobs = false;
            SecondaryCode = string.Join(", ", (SecondaryCode ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(c => !c.Equals("MOBS", StringComparison.OrdinalIgnoreCase)));
            Services.SessionLogService.Write($"[FITS] Not a MicroObservatory header — \"MOBS\" isn't a Secondary Observer Code of this night: \"{SecondaryCode}\"");
        }

        FitsHeaderStatus = $"✓  {Path.GetFileName(fitsPath)}";
        if (!hasSite && !string.IsNullOrEmpty(Latitude))
        {
            var chosen = _observatories.FirstOrDefault(o => o.Name == SelectedObservatory && o.Lat == Latitude && o.Lon == Longitude);
            FitsHeaderStatus += $"  —  no site in its header: {chosen?.Name ?? $"{Latitude}, {Longitude}"} is used";
        }
        SetLights(folder, folder);

        // Always update plate solve status based on WCS + config state.
        _lastFitsPath = fitsPath;
        var hasCtype1  = !string.IsNullOrEmpty(hdr.Get("CTYPE1"));
        // The first non-excluded file may be a bad/dark frame that was never solvable
        // and therefore never received a plate solution.  If CTYPE1 is absent in that
        // file, scan up to 5 additional files in the directory — if any already carry
        // a WCS we can skip re-solving and call NotifyWcsReady with a solved file path.
        string wcsReadyPath = fitsPath;
        if (!hasCtype1)
        {
            var fitsDir = Path.GetDirectoryName(fitsPath) ?? "";
            if (!string.IsNullOrEmpty(fitsDir))
            {
                var candidates = FitsHeaderService.ListFits(fitsDir)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .Where(f => !f.Equals(fitsPath, StringComparison.OrdinalIgnoreCase))
                    .Take(5);
                foreach (var candidate in candidates)
                {
                    try
                    {
                        var cHdr = await Task.Run(() => FitsHeaderService.Read(candidate));
                        if (!string.IsNullOrEmpty(cHdr.Get("CTYPE1")))
                        {
                            hasCtype1    = true;
                            wcsReadyPath = candidate;
                            Services.SessionLogService.Write(
                                $"[FITS] WCS found in {Path.GetFileName(candidate)} — skipping plate solve");
                            break;
                        }
                    }
                    catch { /* unreadable — skip */ }
                }
            }
        }
        if (FitsDir != folder) return;

        if (EquipmentTarget is not null)
        {
            if (hasCtype1)
            {
                EquipmentTarget.PlateSolveStatus = "✓  WCS already present — no plate solve needed";
                EquipmentTarget.IsPsRetryEnabled = false;
                EquipmentTarget.NotifyWcsReady(wcsReadyPath, SaveDir, ExoticExePath);
            }
            else
            {
                // ASTAP and StarFix don't need EXOTIC; Astrometry.net and NextAstro do (#94).
                bool canSolve = await RuntimeReadyForPlateSolveAsync();
                if (FitsDir != folder) return;   // or this solve would end among the new folder's values
                if (!canSolve)
                {
                    EquipmentTarget.PlateSolveStatus = "⚠  EXOTIC not found — install EXOTIC and retry";
                    EquipmentTarget.IsPsRetryEnabled = true;
                    return;
                }

                var headerRead = FitsHeaderStatus;
                var starting   = FitsHeaderStatus = headerRead + "  |  Starting plate solve…";
                _ = EquipmentTarget.StartPlateSolveAsync(fitsPath, SaveDir, ExoticExePath, PythonExePath)
                    .ContinueWith(solve => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (FitsDir != folder) return;   // the line is about the typed path now
                        // Lead with the plate solve's own ✓/⚠/✗ prefix (not a hardcoded ✓) so the
                        // status color reflects the real outcome — a partial or failed solve
                        // previously still rendered green here regardless of what actually happened.
                        if (solve is not { IsCompletedSuccessfully: true, Result: false })
                            FitsHeaderStatus = $"{EquipmentTarget.PlateSolveStatus}  |  {headerRead[3..]}";
                        // A newer solve has replaced this one, and the plate solve status tells about that one.
                        else if (FitsHeaderStatus == starting)
                            FitsHeaderStatus = headerRead;
                    }));
            }
        }
    }

    // ── Plate Solve command (manual trigger) ──────────────────────────────────
    private string _lastFitsPath = "";

    [RelayCommand]
    private async Task StartPlateSolve()
    {
        if (EquipmentTarget is null) return;

        // The solver would start at the previous target's position; reading the header starts a solve too.
        if (HasPreviousFolderValues) { await ReadFitsHeader(); return; }

        var folder = FitsDir;
        // Prefer the live, exclusion-aware lookup over the cached path from the last Read
        // FITS Header — a frame excluded afterward in Image Analysis would otherwise keep
        // getting solved anyway, since _lastFitsPath is only stale-checked for emptiness.
        string path;
        if (AutoScanAndGetFitsFunc is not null)
            path = await AutoScanAndGetFitsFunc() ?? _lastFitsPath;
        else
        {
            path = _lastFitsPath;
            if (string.IsNullOrEmpty(path))
                path = FitsHeaderService.FindFirstFits(FitsDir) ?? "";
        }
        if (FitsDir != folder) return;
        if (!FitsHeaderService.IsIn(path, folder))   // none, or only the previous folder's
        {
            EquipmentTarget.PlateSolveStatus = "⚠  No FITS file found — set FITS Files Directory first";
            return;
        }
        bool canSolve = await RuntimeReadyForPlateSolveAsync();
        if (FitsDir != folder) return;
        if (!canSolve)
        {
            EquipmentTarget.PlateSolveStatus = "⚠  EXOTIC not found — install EXOTIC and retry";
            return;
        }

        await EquipmentTarget.StartPlateSolveAsync(path, SaveDir, ExoticExePath, PythonExePath);
    }

    /// <summary>The EXOTIC install that Plate Solve uses (the active environment's); null when there is none.
    /// Unlike the Plate Solve button it changes none of the saved paths.</summary>
    public Task<Services.ExoticRuntime?> ResolveExoticRuntimeAsync()
    {
        var pythonPath = ResolveActivePythonPathFunc?.Invoke();
        return Services.ExoticRuntimeService.ResolveAsync(string.IsNullOrWhiteSpace(pythonPath) ? PythonExePath : pythonPath, ExoticExePath);
    }

    /// <summary>Whether a plate solve can start: Astrometry.net and NextAstro need EXOTIC, ASTAP and StarFix
    /// don't. With an online fallback EXOTIC is looked for too, but without it the active solver still runs
    /// and only the fallback is given up (#94).</summary>
    private async Task<bool> RuntimeReadyForPlateSolveAsync()
    {
        var config = EquipmentTarget.PlateSolverConfig;
        if (PlateSolveService.NeedsExotic(config)) return await ResolveExoticRuntimeForPlateSolveAsync();
        if (PlateSolveService.FallbackNeedsExotic(config)) await ResolveExoticRuntimeForPlateSolveAsync();
        return true;
    }

    private async Task<bool> ResolveExoticRuntimeForPlateSolveAsync()
    {
        var pythonPath = ResolveActivePythonPathFunc?.Invoke();
        if (string.IsNullOrWhiteSpace(pythonPath)) pythonPath = PythonExePath;

        var runtime = await ExoticRuntimeService.ResolveAsync(pythonPath, ExoticExePath);
        if (runtime is null) return false;

        PythonExePath = runtime.PythonExePath;
        if (!string.IsNullOrWhiteSpace(runtime.ExoticExePath))
            ExoticExePath = runtime.ExoticExePath;
        return true;
    }

    // ── Commands — Observer Info ──────────────────────────────────────────────
    [RelayCommand] private void SaveAavso()
    {
        if (string.IsNullOrWhiteSpace(AavsoCode) || AavsoCodes.Contains(AavsoCode)) return;
        var saved = AavsoCode;
        AavsoCodes.Add(saved);
        ConfigSaveCallback?.Invoke();
        // Re-assign so the ComboBox field reflects the newly saved entry
        AavsoCode = "";
        AavsoCode = saved;
    }

    [RelayCommand] private void RemoveAavso()
    {
        AavsoCodes.Remove(AavsoCode);
        ConfigSaveCallback?.Invoke();
    }

    [RelayCommand] private void SaveSecondary()
    {
        if (string.IsNullOrWhiteSpace(SecondaryCode) || SecondaryCodes.Contains(SecondaryCode)) return;
        var saved = SecondaryCode;
        SecondaryCodes.Add(saved);
        ConfigSaveCallback?.Invoke();
        // Re-assign so the ComboBox field reflects the newly saved entry
        SecondaryCode = "";
        SecondaryCode = saved;
    }

    [RelayCommand] private void RemoveSecondary()
    {
        SecondaryCodes.Remove(SecondaryCode);
        ConfigSaveCallback?.Invoke();
    }

    // ── Commands — Observatory ────────────────────────────────────────────────
    [RelayCommand] private async Task SaveObservatory()
    {
        // Determine default name: currently selected (if not custom) or empty
        var defaultName = SelectedObservatory == "— custom —" ? "" : SelectedObservatory.Trim();

        // Prompt for name
        var name = NameDialogFunc is not null
            ? await NameDialogFunc(defaultName)
            : defaultName;

        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();

        var existing = _observatories.FirstOrDefault(o => o.Name == name);
        if (existing is not null)
        {
            existing.Lat  = Latitude;
            existing.Lon  = Longitude;
            existing.Elev = Elevation;
            ObservatoryStatus = $"✓  Updated \"{name}\"";
        }
        else
        {
            var obs = new Models.Observatory { Name = name, Lat = Latitude, Lon = Longitude, Elev = Elevation };
            _observatories.Add(obs);
            ObservatoryNames.Add(name);
            SelectedObservatory = name;
            ObservatoryStatus = $"✓  Saved \"{name}\"";
        }
        ConfigSaveCallback?.Invoke();
    }

    [RelayCommand] private void RemoveObservatory()
    {
        var name = SelectedObservatory.Trim();
        if (string.IsNullOrEmpty(name) || name == "— custom —") return;

        var obs = _observatories.FirstOrDefault(o => o.Name == name);
        if (obs is not null) _observatories.Remove(obs);
        ObservatoryNames.Remove(name);
        SelectedObservatory = "— custom —";
        ConfigSaveCallback?.Invoke();
    }

    // ── Private helpers ───────────────────────────────────────────────────────
    private async Task BrowseFolder(string title, string startDir, Action<string> setter)
    {
        if (FolderPickerFunc is null) return;
        var path = await FolderPickerFunc(title, startDir);
        if (path is not null) setter(path);
    }

    /// <summary>
    /// Converts a FITS-header latitude/longitude value to a plain decimal-degree string.
    /// Handles three conventions seen in the wild: plain decimal ("31.68", "-110.88" — what
    /// MObs and most amateur setups write, already correct as-is), sexagesimal DMS with a
    /// leading sign ("+28 17 58.8", "-16 30 39.7"), and sexagesimal DMS with a trailing
    /// hemisphere letter instead of a sign ("28 17 58.8 S", "16 30 39.7 W" — e.g. Teide
    /// Observatory's convention). The previous code only ever checked for a leading sign, so
    /// a trailing-letter value was never converted from DMS to decimal AND got the wrong sign
    /// (an unsigned "S"/"W" value was blindly treated as positive). A hemisphere letter, when
    /// present, is treated as authoritative over any leading sign on the same value.
    /// Returns null if the value doesn't match any of these shapes.
    /// </summary>
    private static string? ParseLatLonToDecimal(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0) return null;

        char? hemisphere = null;
        var last = char.ToUpperInvariant(s[^1]);
        if (last is 'N' or 'S' or 'E' or 'W')
        {
            hemisphere = last;
            s = s[..^1].TrimEnd();
        }

        bool negative = false;
        if (s.StartsWith('-'))      { negative = true; s = s[1..].TrimStart(); }
        else if (s.StartsWith('+')) { s = s[1..].TrimStart(); }

        var parts = s.Split([' ', ':'], StringSplitOptions.RemoveEmptyEntries);
        double value;
        switch (parts.Length)
        {
            case 1:
                if (!NumericParseService.TryParse(parts[0], out value)) return null;
                break;
            case 2 or 3:
                if (!NumericParseService.TryParse(parts[0], out var deg)) return null;
                if (!NumericParseService.TryParse(parts[1], out var min)) return null;
                double sec = 0;
                if (parts.Length == 3 && !NumericParseService.TryParse(parts[2], out sec)) return null;
                value = deg + min / 60.0 + sec / 3600.0;
                break;
            default:
                return null;
        }

        if (hemisphere is 'S' or 'W') negative = true;
        else if (hemisphere is 'N' or 'E') negative = false;

        value = negative ? -Math.Abs(value) : Math.Abs(value);
        var formatted = value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

        // EXOTIC's own input validation (inputs.py: latitude()/longitude()) requires an
        // explicit leading '+' or '-' on both fields — a bare unsigned positive value like
        // "31.68" is rejected outright ("You forgot the sign for the latitude!  North is '+'
        // and South is '-'.") — so a sign must always be emitted, not only for negatives.
        return formatted.StartsWith('-') ? formatted : "+" + formatted;
    }

    private static bool CoordApproxEqual(string a, string b)
    {
        if (!NumericParseService.TryParse(a.TrimStart('+'), out var da)) return false;
        if (!NumericParseService.TryParse(b.TrimStart('+'), out var db)) return false;
        return Math.Abs(da - db) < 0.01;   // ~1 km tolerance
    }

    private static string FirstOf(FitsHeaderService.FitsHeader hdr, params string[] keys)
    {
        foreach (var k in keys)
        {
            var v = hdr.Get(k);
            if (!string.IsNullOrEmpty(v)) return v;
        }
        return "";
    }

    /// Searches fitsDir then its parent for a subdirectory matching any of the given names
    /// (case-insensitive). Returns the full path if found, null otherwise.
    private static string? FindCalibDir(string fitsDir, string parent, params string[] names)
    {
        foreach (var baseDir in new[] { fitsDir, parent })
        {
            if (!Directory.Exists(baseDir)) continue;
            foreach (var subdir in Directory.GetDirectories(baseDir))
            {
                var dirName = Path.GetFileName(subdir);
                if (names.Any(n => dirName.Equals(n, StringComparison.OrdinalIgnoreCase)))
                    return subdir;
            }
        }
        return null;
    }

    internal static string NormalizePlanetName(string name)
    {
        // HATP- → HAT-P-
        name = Regex.Replace(name, @"\bHATP-", "HAT-P-", RegexOptions.IgnoreCase);
        // TOI1234 → TOI-1234
        name = Regex.Replace(name, @"\bTOI[\s-]*(\d)", "TOI-$1", RegexOptions.IgnoreCase);
        // Insert space before a trailing letter stuck to the previous char — covers both a stellar
        // component designator (WASP-160B → WASP-160 B) and a planet letter with no separating
        // space (XO-3b → XO-3 b). Previously only matched uppercase, so a lowercase planet letter
        // already present (e.g. FITS OBJECT="XO-3b") wasn't recognized as already having one and
        // got a second " b" appended below, producing "XO-3b b" — which then fails NEA lookup.
        name = Regex.Replace(name, @"([^\s])([A-Za-z])$", "$1 $2");
        // Append ' b' if no trailing lowercase planet letter. "TOI-2046.01" is a candidate's whole name:
        // EXOTIC knows it by its end.
        if (!Regex.IsMatch(name, @"\s+[a-z]$|\.\d{2}$"))
            name += " b";
        return name;
    }
}
