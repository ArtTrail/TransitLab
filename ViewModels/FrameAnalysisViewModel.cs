using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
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
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.ViewModels;

public partial class FrameAnalysisViewModel : ViewModelBase
{
    // ── Scan controls ─────────────────────────────────────────────────────────
    [ObservableProperty] private string  _scanStatus    = "No files scanned yet.";
    [ObservableProperty] private decimal _flagSigma     = 3.0m;
    [ObservableProperty] private bool    _isScanRunning = false;

    // ── Exclusion row ─────────────────────────────────────────────────────────
    [ObservableProperty] private string  _exclusionStatus      = "0 images excluded";
    [ObservableProperty] private string  _flaggedStatus        = "0 images flagged";
    [ObservableProperty] private bool    _isDarkSubtract       = false;
    // Issue #91: the dark-subtract box is only usable when the Darks folder exists and holds FITS files.
    [ObservableProperty] private bool    _hasDarksFolder       = false;

    // ── VSP controls ──────────────────────────────────────────────────────────
    [ObservableProperty] private decimal _vspFov        = 60m;
    [ObservableProperty] private decimal _vspMag        = 14.0m;
    [ObservableProperty] private string  _vspNorth      = "up";
    [ObservableProperty] private string  _vspEast       = "left";

    public string[] VspNorthOptions { get; } = ["up", "down"];
    public string[] VspEastOptions  { get; } = ["left", "right"];

    // ── Image viewer — stretch ────────────────────────────────────────────────
    [ObservableProperty] private double  _blackValue    = 0.0;
    [ObservableProperty] private double  _whiteValue    = 65535.0;
    // Per-slider ranges: centered on auto-stretch values so thumbs start at 50%
    [ObservableProperty] private double  _blackMin      = 0.0;
    [ObservableProperty] private double  _blackMax      = 65535.0;
    [ObservableProperty] private double  _whiteMin      = 0.0;
    [ObservableProperty] private double  _whiteMax      = 65535.0;
    private double _absoluteDataMin = 0.0;
    private double _absoluteDataMax = 65535.0;
    [ObservableProperty] private string  _blackLabel    = "0";
    [ObservableProperty] private string  _whiteLabel    = "65535";
    [ObservableProperty] private string  _cursorText    = "X: —  Y: —  ADU: —";
    [ObservableProperty] private double  _imageDisplayWidth  = 0;
    [ObservableProperty] private double  _imageDisplayHeight = 0;
    [ObservableProperty] private bool    _hasImage      = false;

    // Bitmaps managed manually — CommunityToolkit's SetProperty skips updates for the same reference
    private WriteableBitmap? _frameBitmapBacking;
    public WriteableBitmap? FrameBitmap
    {
        get => _frameBitmapBacking;
        private set { _frameBitmapBacking = value; OnPropertyChanged(); }
    }

    private WriteableBitmap? _histogramBitmapBacking;
    public WriteableBitmap? HistogramBitmap
    {
        get => _histogramBitmapBacking;
        private set { _histogramBitmapBacking = value; OnPropertyChanged(); }
    }

    // ── Data ──────────────────────────────────────────────────────────────────
    public ObservableCollection<FrameEntry> Frames { get; } = new();

    public FrameAnalysisViewModel()
    {
        Frames.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null)
                foreach (FrameEntry entry in e.NewItems)
                    entry.PropertyChanged += (_, pe) =>
                    {
                        if (pe.PropertyName == nameof(FrameEntry.IsExcluded))
                            RefreshExclusionCount();
                    };
        };
    }

    // ── Playback (#82, from VariLab 1.6.0) ────────────────────────────────────
    // The play loop itself lives in FrameAnalysisView (it steps the frame list's selection).
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PlayButtonText))] private bool _isPlaying;
    /// <summary>Frames per second (the real rate is capped by how fast a frame loads).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PlaySpeedText))] private double _playSpeed = 2.0;
    [ObservableProperty] private bool   _playSkipsExcluded = true;
    [ObservableProperty] private string _framePositionText = "";
    public string PlayButtonText => IsPlaying ? "Pause" : "Play";
    public string PlaySpeedText  => $"{PlaySpeed:0.#} frames/s";

    // Issue #128: the Speed is kept in the settings. Init is called once with the main window's config.
    private AppConfig? _cfg;
    public void Init(AppConfig cfg)
    {
        // The slider's range and steps (0.5 to 5 by 0.5); a hand-edited or damaged value falls back to 2.
        double saved = cfg.ImageAnalysisPlaySpeed;
        PlaySpeed = double.IsFinite(saved) ? Math.Clamp(Math.Round(saved * 2) / 2, 0.5, 5) : 2.0;
        _cfg = cfg;
    }
    partial void OnPlaySpeedChanged(double value)
    {
        if (_cfg is null || _cfg.ImageAnalysisPlaySpeed == value) return;
        _cfg.ImageAnalysisPlaySpeed = value;
        ConfigService.Save(_cfg);
    }

    // ── FOV display ───────────────────────────────────────────────────────────
    [ObservableProperty] private string _fovText = "";

    // ── VSP star name — editable on the Image Analysis tab ────────────────────
    [ObservableProperty] private string _vspStar = "";

    // ── Injected ──────────────────────────────────────────────────────────────
    public Func<string>?  FitsDirFunc    { get; set; }
    public Func<string>?  DarksDirFunc   { get; set; }
    public Func<string>?  TargetNameFunc { get; set; }
    /// <summary>Called by code-behind to display the VSP chart in a popup. Args: (url, title, ct).</summary>
    public Func<string, string, CancellationToken, Task>? ShowVspFunc { get; set; }

    // ── VSP loading state ─────────────────────────────────────────────────────
    [ObservableProperty] private bool _isVspLoading = false;
    private CancellationTokenSource? _vspCts;

    // ── Scan cancellation ─────────────────────────────────────────────────────
    // A scan enumerates a directory once and estimates the background of every frame;
    // on a large set that takes a while. If the FITS directory changes (or a new scan
    // starts) we must abandon the in-flight scan instead of letting it run to completion
    // over the now-stale set. _scanGeneration lets a superseded scan detect it is no
    // longer the current one and stop touching shared UI state.
    private CancellationTokenSource? _scanCts;
    private int _scanGeneration;

    /// <summary>Cancels any in-flight frame scan (e.g. when the FITS directory changes).</summary>
    public void CancelScan() => _scanCts?.Cancel();

    partial void OnIsVspLoadingChanged(bool value) => OnPropertyChanged(nameof(VspButtonLabel));
    public string VspButtonLabel => IsVspLoading ? "⟳  Fetching chart…" : "VSP Chart";

    [RelayCommand]
    private void CancelVsp()
    {
        _vspCts?.Cancel();
    }
    /// <summary>Called whenever pick markers or zoom change and the canvas overlay needs a redraw.</summary>
    public Action? RedrawMarkersAction { get; set; }

    // ── Pick coordinate accessors (for overlay rendering) ─────────────────────
    public (int X, int Y)? TargetPickCoords =>
        _targetPickX.HasValue && _targetPickY.HasValue
            ? (_targetPickX.Value, _targetPickY.Value) : null;
    public IReadOnlyList<(int X, int Y)> CompPickCoords => _compPicks;

    // ── Image / zoom state ────────────────────────────────────────────────────
    private FitsImageService.FitsImage? _currentImage;
    private string _currentImagePath = "";
    private double _zoomFactor    = 1.0;
    private double _fitZoomFactor = 0.05;   // minimum zoom = fit-to-viewer
    private bool   _suppressRender    = false;
    // _programmaticChange marks Black/White changes made by the app (sky-relative re-stretch),
    // so they don't overwrite the user's sky-noise setting below.
    private bool   _programmaticChange = false;

    // ── Sky-relative stretch (#82, from VariLab 1.6.0) ────────────────────────
    // The display levels are kept in sky-noise units around each frame's own sky level:
    // Black = sky − B·σ, White = sky + W·σ. One setting therefore looks the same on every frame
    // and follows the sky when it brightens (twilight, moon, cloud). Sky and σ are a 3σ-clipped
    // mean and standard deviation, which don't jump between quantization steps from frame to
    // frame the way the old 0.5/99.5 percentiles did on short or low-gain frames.
    // The sliders, ± buttons and histogram still show ADU; moving them updates B and W.
    public const double DefaultBlackSigma = 1.0;
    public const double DefaultWhiteSigma = 8.0;
    private double _blackSigma = DefaultBlackSigma;
    private double _whiteSigma = DefaultWhiteSigma;
    private double _sky   = 0.0;
    private double _sigma = 1.0;
    public double SkyLevel => _sky;
    public double SkySigma => _sigma;

    // ── Pick mode ─────────────────────────────────────────────────────────────
    private bool   _isTargetPickMode = false;
    private bool   _isCompPickMode   = false;
    private int?   _targetPickX;
    private int?   _targetPickY;
    private readonly List<(int X, int Y)> _compPicks = new();

    [ObservableProperty] private string _targetPickStatus = "";
    [ObservableProperty] private string _compPickStatus   = "";
    [ObservableProperty] private int    _compPickCount    = 0;
    [ObservableProperty] private string _pickTargetLabel  = "Pick Target Star";
    [ObservableProperty] private string _pickCompLabel    = "Pick Comp Stars";

    public bool IsTargetPickMode => _isTargetPickMode;
    public bool IsCompPickMode   => _isCompPickMode;

    // ── Master dark ───────────────────────────────────────────────────────────
    private float[]? _masterDark;
    private int      _masterDarkW, _masterDarkH;
    private float[]? _displayPixels;  // dark-subtracted pixels, or null → use raw

    private float[] GetDisplayPixels()
    {
        if (_displayPixels is not null) return _displayPixels;
        return _currentImage?.Pixels ?? Array.Empty<float>();
    }

    public string CompPickCountText => $"{CompPickCount} picked";
    partial void OnCompPickCountChanged(int value) => OnPropertyChanged(nameof(CompPickCountText));

    // ── Injected ──────────────────────────────────────────────────────────────
    public EquipmentTargetViewModel? EquipmentTarget { get; set; }
    /// <summary>Shows a modal error dialog. Args: (title, message). Wired by code-behind.</summary>
    public Func<string, string, Task>? ShowPickErrorFunc { get; set; }

    private double _histMin = 0.0;          // percentile-clipped range for histogram x-axis
    private double _histMax = 65535.0;

    public double ZoomFactor => _zoomFactor;

    /// <summary>Set zoom factor (clamped to fit-zoom minimum) and update display dimensions.</summary>
    public void SetZoomFactor(double factor)
    {
        _zoomFactor = Math.Clamp(factor, _fitZoomFactor, 16.0);
        ApplyZoom();
    }

    private double _sliderStep = 1.0;   // dynamic: recalculated per frame based on data range
    public  double SliderStep => _sliderStep;

    // ── Property callbacks ────────────────────────────────────────────────────
    partial void OnBlackValueChanged(double value)
    {
        if (!_programmaticChange && _sigma > 0) _blackSigma = (_sky - value) / _sigma;
        if (value > WhiteValue - _sliderStep)
        {
            _suppressRender = true;
            BlackValue = WhiteValue - _sliderStep;
            _suppressRender = false;
        }
        // Re-center slider so thumb stays visible after every value change
        BlackMax = Math.Min(_absoluteDataMax, Math.Max(2.0 * BlackValue - _absoluteDataMin, WhiteValue - _sliderStep));
        BlackLabel = ((int)BlackValue).ToString("N0");
        if (!_suppressRender) { RenderImage(); RenderHistogram(); }
    }

    partial void OnWhiteValueChanged(double value)
    {
        if (!_programmaticChange && _sigma > 0) _whiteSigma = (value - _sky) / _sigma;
        if (value < BlackValue + _sliderStep)
        {
            _suppressRender = true;
            WhiteValue = BlackValue + _sliderStep;
            _suppressRender = false;
        }
        // Re-center slider so thumb stays visible after every value change
        WhiteMin = Math.Max(_absoluteDataMin, 2.0 * WhiteValue - _absoluteDataMax);
        WhiteLabel = ((int)WhiteValue).ToString("N0");
        if (!_suppressRender) { RenderImage(); RenderHistogram(); }
    }

    partial void OnIsScanRunningChanged(bool value) => ScanFilesCommand.NotifyCanExecuteChanged();

    // ── Public methods (called by ObservationViewModel) ───────────────────────

    /// <summary>
    /// Auto-scans the FITS directory if not yet done, auto-excludes all flagged
    /// frames, then returns the path of the first non-excluded file (or null).
    /// </summary>
    public async Task<string?> ScanExcludeAndGetFirstAsync()
    {
        // Wait for the in-progress scan to finish rather than returning partial results
        while (IsScanRunning)
            await Task.Delay(100);

        var dir = FitsDirFunc?.Invoke() ?? "";
        if (!Directory.Exists(dir)) return null;

        // Re-scan only if frames list is empty or belongs to a different directory
        bool needsScan = Frames.Count == 0;
        if (!needsScan && Frames.Count > 0)
        {
            var fp    = Frames[0].Path;
            var taken = Frames[0].Taken;
            needsScan = !FitsHeaderService.IsIn(fp, dir)    // "WASP-4" is the beginning of "WASP-43"
                // another night's frames have come into the same folder
                || await Task.Run(() => FitsHeaderService.Taken(fp)) is { Length: > 0 } now && now != taken;
        }

        if (needsScan)
            await ScanAsync();
        // !needsScan: frames already loaded — preserve user's exclusion choices
        while (IsScanRunning)
            await Task.Delay(10);                           // the list is filled a moment after the scan

        return GetFirstNonExcludedPath();
    }

    // The last folder whose frames were listed, and which of them were excluded.
    private (string Folder, HashSet<string> Frames) _lastExcluded = ("", []);

    private static string Id(string name, string taken) => $"{name} {taken}";

    /// <summary>Marks all Flagged frames as excluded. User-initiated via button — not auto-applied on scan.</summary>
    [RelayCommand]
    private void AutoExcludeFlagged()
    {
        Services.SessionLogService.Write("[Scan] User clicked Exclude Flagged");
        foreach (var f in Frames)
            if (f.Status == "Flagged") f.IsExcluded = true;
        RefreshExclusionCount();
    }

    public string? GetFirstNonExcludedPath()
        => Frames.FirstOrDefault(f => !f.IsExcluded)?.Path;

    // ── Public methods (called from code-behind) ───────────────────────────────

    // Sequence counter: each new load request increments this; after the await we
    // check it hasn't moved on, so rapid clicks can't stale-write the histogram.
    private int _loadSeq;

    public async Task LoadFrameAsync(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        // Already displaying this file — preserve the user's stretch settings.
        if (path == _currentImagePath && _currentImage is not null)
        {
            // Always re-render on same-path: handles tab-switch where Avalonia may have
            // dropped the visual without firing a property change.
            RenderImage();
            RenderHistogram();
            if (!HasImage) HasImage = true;
            RedrawMarkersAction?.Invoke();
            return;
        }
        int mySeq = ++_loadSeq;
        _currentImagePath = path;

        // Only blank the display on first load; keep existing image visible while new one loads.
        bool isFirstLoad = _currentImage is null;
        if (isFirstLoad)
        {
            HasImage        = false;
            FrameBitmap     = null;
            HistogramBitmap = null;
        }
        CursorText = "X: —  Y: —  ADU: —";
        FovText    = "";

        try
        {
            var img = await Task.Run(() => FitsImageService.Load(path));
            // If the user clicked a different frame while this one was loading, discard.
            if (_loadSeq != mySeq) return;
            _currentImage = img;

            // Compute dark-subtracted display pixels
            _displayPixels = null;
            if (IsDarkSubtract && _masterDark is not null && _masterDark.Length == img.Pixels.Length)
            {
                var dp = img.Pixels.ToArray();
                for (int i = 0; i < dp.Length; i++) dp[i] -= _masterDark[i];
                _displayPixels = dp;
            }
            var displayPix = GetDisplayPixels();

            _absoluteDataMin = displayPix.Min();
            _absoluteDataMax = displayPix.Max();
            _sliderStep = Math.Max(1.0, (_absoluteDataMax - _absoluteDataMin) / 500.0);

            // Sky-relative stretch: the same B/W (in sky-noise units) on every frame (#82).
            (_sky, _sigma) = SkyStats(displayPix);
            ApplySkyStretch();

            // Slider bounds: centered on current Black/White so thumb starts at ~50%.
            // Full data range is always reachable by dragging; bounds re-center on each +/− click.
            BlackMin = Math.Min(_absoluteDataMin, BlackValue);
            BlackMax = Math.Min(Math.Max(_absoluteDataMax, WhiteValue), Math.Max(2.0 * BlackValue - BlackMin, WhiteValue - _sliderStep));
            WhiteMax = Math.Max(_absoluteDataMax, WhiteValue);
            WhiteMin = Math.Max(BlackMin, 2.0 * WhiteValue - WhiteMax);

            // Make panels visible BEFORE the final render so Avalonia assigns bitmaps
            // to live controls. Rendering while IsVisible=false can cause the histogram
            // to not appear when the border later becomes visible (rapid-click scenario).
            HasImage = true;

            // Final unconditional render: covers (a) same-stretch frames where the
            // MVVM property setters were no-ops so OnWhiteValueChanged never fired,
            // and (b) first-load where the histogram panel was invisible during any
            // earlier render calls from ApplySkyStretch.
            RenderImage();
            RenderHistogram();

            RedrawMarkersAction?.Invoke();
            ComputeFov(img);
        }
        catch (Exception ex)
        {
            ScanStatus = $"✗  {ex.Message}";
        }
    }

    public void FitToViewer(double viewerWidth, double viewerHeight)
    {
        if (_currentImage is null || viewerWidth <= 0 || viewerHeight <= 0) return;
        _fitZoomFactor     = Math.Min(viewerWidth  / _currentImage.Width,
                                      viewerHeight / _currentImage.Height);
        _zoomFactor        = _fitZoomFactor;
        ImageDisplayWidth  = _currentImage.Width  * _zoomFactor;
        ImageDisplayHeight = _currentImage.Height * _zoomFactor;
    }

    public void UpdateCursor(double imageX, double imageY)
    {
        if (_currentImage is null) { CursorText = "X: —  Y: —  ADU: —"; return; }
        int px = (int)imageX;
        int py = (int)imageY;
        if (px < 0 || px >= _currentImage.Width || py < 0 || py >= _currentImage.Height)
        { CursorText = "X: —  Y: —  ADU: —"; return; }
        CursorText = $"X: {px + 1}  Y: {py + 1}  ADU: {GetDisplayPixels()[py * _currentImage.Width + px]:N0}";
    }

    // ── Commands ─────────────────────────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(CanScanFiles))]
    private Task ScanFiles()
    {
        Services.SessionLogService.Write("[Scan] User clicked Scan Frames");
        return ScanAsync(keepsExcluded: false);
    }

    /// <summary>Lists the frames in the Lights folder. Those that were excluded stay so while the list is
    /// only made anew, or its frames debayered; Scan Frames starts afresh.</summary>
    public async Task ScanAsync(bool keepsExcluded = true)
    {
        var dir = FitsDirFunc?.Invoke() ?? "";
        if (!Directory.Exists(dir))
        {
            ScanStatus = "⚠  No FITS directory set. Configure one on the Data tab.";
            return;
        }

        // Supersede any in-flight scan (e.g. the auto-scan of the previous directory)
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts  = new CancellationTokenSource();
        var ct    = _scanCts.Token;
        int myGen = ++_scanGeneration;

        // (After a scan that was given up the list is empty: the one before it counts.)
        if (!keepsExcluded) _lastExcluded = ("", []);
        else if (Frames.Count > 0)
            _lastExcluded = (Path.GetDirectoryName(Frames[0].Path)!, Frames.Where(f => f.IsExcluded).Select(f => Id(f.Filename, f.Taken)).ToHashSet());
        static string Raw(string folder) =>             // debayered frames are the raw ones of the folder above
            Path.GetFileName(folder).Equals(ExoticDebayerService.DebayeredFolderName, StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(folder)! : folder;
        bool isSame  = FitsHeaderService.IsSameFolder(Raw(Path.TrimEndingDirectorySeparator(dir)), Raw(_lastExcluded.Folder));
        var excluded = isSame ? _lastExcluded.Frames : [];

        // Stars picked by hand on another folder's frames
        if (!FitsHeaderService.IsIn(_currentImagePath, dir)) { ClearTargetPick(); ClearCompPicks(); }

        IsScanRunning   = true;
        ScanStatus      = "⟳  Scanning…";
        Frames.Clear();
        ExclusionStatus = "0 images excluded";
        _currentImage   = null;
        _displayPixels  = null;
        HasImage        = false;
        FrameBitmap     = null;
        HistogramBitmap = null;

        RefreshDarksAvailability();   // darks may have been added to / removed from the folder since

        // Load master dark before scan if dark subtract is enabled
        if (IsDarkSubtract && _masterDark is null)
            await LoadMasterDarkAsync();

        await Task.Run(() =>
        {
            var files = Directory.GetFiles(dir, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f => f.EndsWith(".fits", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".fit",  StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".fts",  StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".fz",   StringComparison.OrdinalIgnoreCase))
                .Where(f => !IsExoticMasterName(Path.GetFileName(f)))   // EXOTIC's calibration masters aren't lights
                .OrderBy(f => f)
                .ToList();

            if (ct.IsCancellationRequested) return;

            if (files.Count == 0)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (myGen != _scanGeneration) return;
                    ScanStatus    = "No FITS files found in directory.";
                    IsScanRunning = false;
                });
                return;
            }

            var backgrounds = new double[files.Count];
            var taken       = new string[files.Count];
            // Issue #97: a .fz compressed with a type TransitLab doesn't read (HCOMPRESS, PLIO)
            // is shown as an Error row, and the reason is given in plain words in the status line.
            string? unsupportedMsg = null;
            int unsupportedCount = 0;
            for (int i = 0; i < files.Count; i++)
            {
                if (ct.IsCancellationRequested) return;
                taken[i] = FitsHeaderService.Taken(files[i]);
                try
                {
                    if (IsDarkSubtract && _masterDark is not null)
                    {
                        var img = FitsImageService.Load(files[i]);
                        var pix = img.Pixels.ToArray();
                        if (_masterDark.Length == pix.Length)
                            for (int j = 0; j < pix.Length; j++) pix[j] -= _masterDark[j];
                        backgrounds[i] = FitsImageService.EstimateBackgroundFromPixels(pix);
                    }
                    else
                    {
                        backgrounds[i] = FitsImageService.EstimateBackground(files[i]);
                    }
                }
                catch (FitsCompressionService.UnsupportedCompressionException ex)
                {
                    backgrounds[i] = double.NaN;
                    unsupportedMsg ??= ex.ShortMessage;
                    unsupportedCount++;
                    Services.SessionLogService.Write($"[Scan] ✗  {ex.Message}");
                }
                catch { backgrounds[i] = double.NaN; }
                int idx = i;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (myGen == _scanGeneration)
                        ScanStatus = $"⟳  Scanning {idx + 1} / {files.Count}…";
                });
            }

            // Read OBJECT keyword from the first file — used as VSP Star fallback when
            // no target has been loaded yet (e.g. new data loaded before Read FITS Header).
            string objectKeyword = "";
            try
            {
                var hdr = FitsHeaderService.Read(files[0]);
                objectKeyword = hdr.Get("OBJECT").Trim();
            }
            catch { }

            var valid = backgrounds.Where(b => !double.IsNaN(b)).OrderBy(b => b).ToArray();
            double median = 0, sigma = 1;
            if (valid.Length > 0)
            {
                median = valid[valid.Length / 2];
                var mads = valid.Select(b => Math.Abs(b - median)).OrderBy(x => x).ToArray();
                sigma = mads[mads.Length / 2] * 1.4826;
                if (sigma < 1) sigma = 1;
            }

            double threshold = (double)FlagSigma;

            if (ct.IsCancellationRequested) return;

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (myGen != _scanGeneration) return;  // a newer scan superseded this one
                int flagged = 0;
                for (int i = 0; i < files.Count; i++)
                {
                    bool isErr     = double.IsNaN(backgrounds[i]);
                    bool isFlagged = !isErr && Math.Abs(backgrounds[i] - median) > threshold * sigma;
                    Frames.Add(new FrameEntry
                    {
                        Filename   = Path.GetFileName(files[i]),
                        Background = isErr ? "Error" : backgrounds[i].ToString("N0"),
                        Status     = isErr ? "Error" : (isFlagged ? "Flagged" : "OK"),
                        Path       = files[i],
                        Taken      = taken[i],
                        IsExcluded = excluded.Contains(Id(Path.GetFileName(files[i]), taken[i])),
                    });
                    if (isFlagged) flagged++;
                }
                ScanStatus    = unsupportedMsg is null
                    ? $"✓  {files.Count} files"
                    : $"⚠  {files.Count} files — {unsupportedCount} can't be read: {unsupportedMsg}";
                FlaggedStatus = flagged == 0
                    ? "0 images flagged"
                    : $"⚠  {flagged} image{(flagged == 1 ? "" : "s")} flagged";
                RefreshExclusionCount();
                IsScanRunning = false;

                // Auto-fill VSP Star: prefer the loaded target name; fall back to the
                // OBJECT keyword read from the first FITS file (covers the case where the
                // user scans before reading the FITS header for a fresh target).
                var targetName = TargetNameFunc?.Invoke() ?? "";
                if (string.IsNullOrWhiteSpace(targetName))
                    targetName = objectKeyword;
                if (!string.IsNullOrWhiteSpace(targetName))
                    VspStar = _suggestedVspStar = targetName;
            });
        });

        // If this scan was cancelled (directory changed / superseded) and no newer scan
        // has taken over, clear the running flag so the next scan isn't blocked waiting on it.
        if (ct.IsCancellationRequested && myGen == _scanGeneration)
        {
            IsScanRunning = false;
            ScanStatus    = "";
        }
    }

    private string _suggestedVspStar = "";

    /// <summary>Another target is being looked up: its name replaces the previous one's in the VSP Star field,
    /// but not one the user has typed.</summary>
    public void SuggestVspStar(string name)
    {
        if (string.IsNullOrWhiteSpace(VspStar) || VspStar == _suggestedVspStar) VspStar = name;
        _suggestedVspStar = name;
    }

    private bool CanScanFiles() => !IsScanRunning;

    /// <summary>Returns 1-based frame number and filename for every excluded frame.</summary>
    public List<(int Number, string Filename)> GetExcludedFrameInfo()
        => Frames
            .Select((f, i) => (Number: i + 1, f.Filename, f.IsExcluded))
            .Where(x => x.IsExcluded && !string.IsNullOrEmpty(x.Filename))
            .Select(x => (x.Number, x.Filename))
            .ToList();

    /// <summary>Returns full paths of all currently-excluded frames.</summary>
    public List<string> GetExcludedPaths()
        => Frames.Where(f => f.IsExcluded && !string.IsNullOrEmpty(f.Path))
                 .Select(f => f.Path)
                 .ToList();

    /// <summary>Un-excludes all currently-excluded images in the frame list.</summary>
    [RelayCommand]
    private void RestoreExcluded()
    {
        Services.SessionLogService.Write("[Scan] User clicked Restore Excluded");
        var excluded = Frames.Where(f => f.IsExcluded).ToList();
        if (excluded.Count == 0) return;
        foreach (var f in excluded) f.IsExcluded = false;
        RefreshExclusionCount();
    }


    [RelayCommand]
    private async Task ShowVsp()
    {
        // Auto-fill from target name if the star field is still empty
        if (string.IsNullOrWhiteSpace(VspStar))
        {
            var auto = TargetNameFunc?.Invoke() ?? "";
            if (!string.IsNullOrWhiteSpace(auto))
                VspStar = auto;
        }

        if (string.IsNullOrWhiteSpace(VspStar))
        {
            // Briefly surface hint in ScanStatus without permanently replacing it
            var prev = ScanStatus;
            ScanStatus = "⚠  Enter a target star name in the Star field (top bar) to load the VSP chart.";
            _ = System.Threading.Tasks.Task.Delay(4000).ContinueWith(_ =>
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (ScanStatus.StartsWith("⚠  Enter a target star name"))
                        ScanStatus = prev;
                }));
            return;
        }

        var raw  = VspStar.Trim();
        var star = Regex.Replace(raw, @"\s+[a-z]$", "").Trim();
        int    fov   = (int)VspFov;
        double mag   = (double)VspMag;
        string north = VspNorth;   // "up" or "down"
        string east  = VspEast;    // "left" or "right"
        // apps.aavso.org, not www.aavso.org — the www host sits behind a Cloudflare bot
        // challenge that blocks any non-browser HTTP client outright (confirmed: even the
        // plain www.aavso.org homepage returns HTTP 403 to curl/.NET's HttpClient regardless
        // of headers). apps.aavso.org is a separate host with no such challenge.
        var pngUrl = "https://apps.aavso.org/vsp/chart/" +
                     $"?star={Uri.EscapeDataString(star)}" +
                     $"&fov={fov}&maglimit={mag:0.0}&orientation=ccd" +
                     $"&north={north}&east={east}&format=png";

        _vspCts    = new CancellationTokenSource();
        IsVspLoading = true;
        try
        {
            if (ShowVspFunc is not null)
            {
                await ShowVspFunc(pngUrl, $"VSP Chart — {star}", _vspCts.Token);
                return;
            }

            // Fallback: open browser (no &format=png)
            var webUrl = "https://apps.aavso.org/vsp/chart/" +
                         $"?star={Uri.EscapeDataString(star)}" +
                         $"&fov={fov}&maglimit={mag:0.0}&orientation=ccd" +
                         $"&north={north}&east={east}";
            try { Process.Start(new ProcessStartInfo(webUrl) { UseShellExecute = true }); }
            catch (Exception ex) { ScanStatus = $"✗  Could not open browser: {ex.Message}"; }
        }
        catch (OperationCanceledException) { /* user cancelled — no message needed */ }
        finally
        {
            IsVspLoading = false;
            _vspCts.Dispose();
            _vspCts = null;
        }
    }

    [RelayCommand]
    private void AutoStretch()
    {
        if (_currentImage is null) return;
        // Back to the default sky-relative levels (sky − 1σ … sky + 8σ), for this and later frames.
        _blackSigma = DefaultBlackSigma;
        _whiteSigma = DefaultWhiteSigma;
        ApplySkyStretch();
    }

    [RelayCommand]
    private void ZoomIn()  { _zoomFactor = Math.Min(_zoomFactor * 1.25, 16.0); ApplyZoom(); }

    [RelayCommand]
    private void ZoomOut() { _zoomFactor = Math.Max(_zoomFactor / 1.25, _fitZoomFactor); ApplyZoom(); }

    [RelayCommand]
    private void ZoomReset() { _zoomFactor = _fitZoomFactor; ApplyZoom(); }

    [RelayCommand]
    private void StepBlackMinus() => BlackValue = Math.Max(_absoluteDataMin, BlackValue - _sliderStep);
    [RelayCommand]
    private void StepBlackPlus()  => BlackValue = Math.Min(WhiteValue - _sliderStep, BlackValue + _sliderStep);
    [RelayCommand]
    private void StepWhiteMinus() => WhiteValue = Math.Max(BlackValue + _sliderStep, WhiteValue - _sliderStep);
    [RelayCommand]
    private void StepWhitePlus()  => WhiteValue = Math.Min(_absoluteDataMax, WhiteValue + _sliderStep);

    // ── Pick commands ─────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task PickTargetStar()
    {
        var firstPath = GetFirstNonExcludedPath();
        if (firstPath is not null &&
            !string.Equals(_currentImagePath, firstPath, StringComparison.OrdinalIgnoreCase))
        {
            _isTargetPickMode = false;
            PickTargetLabel   = "Pick Target Star";
            if (ShowPickErrorFunc is not null)
                await ShowPickErrorFunc("Wrong Frame",
                    "Star picks must be made on the first non-excluded image, because EXOTIC aligns all other frames to it.\n\nSelect the first image in the file list and then click Pick Target Star.");
            return;
        }
        _isTargetPickMode = !_isTargetPickMode;
        if (_isTargetPickMode)
        {
            _isCompPickMode = false;
            PickCompLabel   = "Pick Comp Stars";
            PickTargetLabel = "◉ Picking — click the target star";
            TargetPickStatus = "Click the target star in the image";
        }
        else
        {
            PickTargetLabel  = "Pick Target Star";
            TargetPickStatus = "";
        }
    }

    [RelayCommand]
    private void SendTargetPick()
    {
        if (_targetPickX is null || _targetPickY is null)
        {
            TargetPickStatus = "⚠  Enable Pick Target Star and click the target star first";
            return;
        }
        if (EquipmentTarget is not null)
            EquipmentTarget.TargetXY = $"[{_targetPickX}, {_targetPickY}]";
        TargetPickStatus  = $"✓  Target star sent: [{_targetPickX}, {_targetPickY}]";
        _isTargetPickMode = false;
        PickTargetLabel   = "Pick Target Star";
    }

    [RelayCommand]
    private void ClearTargetPick()
    {
        _targetPickX      = null;
        _targetPickY      = null;
        _isTargetPickMode = false;
        PickTargetLabel   = "Pick Target Star";
        TargetPickStatus  = "";
        RedrawMarkersAction?.Invoke();
    }

    [RelayCommand]
    private async Task PickCompStars()
    {
        var firstPath = GetFirstNonExcludedPath();
        if (firstPath is not null &&
            !string.Equals(_currentImagePath, firstPath, StringComparison.OrdinalIgnoreCase))
        {
            _isCompPickMode = false;
            PickCompLabel   = "Pick Comp Stars";
            if (ShowPickErrorFunc is not null)
                await ShowPickErrorFunc("Wrong Frame",
                    "Star picks must be made on the first non-excluded image, because EXOTIC aligns all other frames to it.\n\nSelect the first image in the file list and then click Pick Comp Stars.");
            return;
        }
        _isCompPickMode = !_isCompPickMode;
        if (_isCompPickMode)
        {
            _isTargetPickMode = false;
            PickTargetLabel   = "Pick Target Star";
            TargetPickStatus  = "";
            PickCompLabel     = "◉ Picking — click stars to add";
            CompPickStatus    = "Click a star in the image to add it as a comp";
        }
        else
        {
            PickCompLabel  = "Pick Comp Stars";
            CompPickStatus = "";
        }
    }

    [RelayCommand]
    private void ClearCompPicks()
    {
        _compPicks.Clear();
        CompPickCount  = 0;
        CompPickStatus = "";
        RedrawMarkersAction?.Invoke();
    }

    [RelayCommand]
    private void SendCompPicks()
    {
        if (_compPicks.Count == 0)
        {
            CompPickStatus = "⚠  No comp stars picked yet";
            return;
        }
        if (EquipmentTarget is not null)
        {
            EquipmentTarget.CompXY = "[" + string.Join(", ",
                _compPicks.Select(p => $"[{p.X}, {p.Y}]")) + "]";
        }
        int n = _compPicks.Count;
        CompPickStatus  = $"✓  {n} comp star(s) sent to the Parameters tab";
        _isCompPickMode = false;
        PickCompLabel   = "Pick Comp Stars";
    }

    /// <summary>Called from code-behind when user clicks the image in pick mode.</summary>
    public void HandleImageClick(int fitsX, int fitsY)
    {
        if (_isTargetPickMode)
        {
            _targetPickX     = fitsX;
            _targetPickY     = fitsY;
            TargetPickStatus = $"Target: pixel [{fitsX}, {fitsY}]   — click Send to Target Star";
            RedrawMarkersAction?.Invoke();
            return;
        }
        if (_isCompPickMode)
        {
            if (_compPicks.Count >= 10) { CompPickStatus = "Maximum 10 comp stars reached"; return; }
            foreach (var (px, py) in _compPicks)
                if (Math.Abs(px - fitsX) <= 5 && Math.Abs(py - fitsY) <= 5)
                { CompPickStatus = "Duplicate — already picked near that position"; return; }
            _compPicks.Add((fitsX, fitsY));
            CompPickCount = _compPicks.Count;
            CompPickStatus = $"#{_compPicks.Count}: pixel [{fitsX}, {fitsY}]   (max 10 — click Send when done)";
            RedrawMarkersAction?.Invoke();
        }
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    /// <summary>Sky level and noise as a 3σ-clipped mean and standard deviation (5 clipping
    /// passes) over a ~250k-pixel subsample. Ported from VariLab 1.6.0 (#82): percentiles jump
    /// between quantization steps on short, low-gain frames (a third of the pixels can be exactly
    /// 0 after calibration), while the clipped mean/σ stays within ~1% across a night.</summary>
    /// <summary>The calibration masters EXOTIC writes into the lights folder during a run
    /// (MasterBias/MasterDark/MasterFlat.fits, or .fits.fz).</summary>
    internal static bool IsExoticMasterName(string fileName) =>
        new[] { "masterbias.fits", "masterdark.fits", "masterflat.fits" }
            .Any(m => fileName.Equals(m, StringComparison.OrdinalIgnoreCase) ||
                      fileName.Equals(m + ".fz", StringComparison.OrdinalIgnoreCase));

    internal static (double Sky, double Sigma) SkyStats(float[] pixels)
    {
        if (pixels.Length == 0) return (0, 1);
        int step = Math.Max(1, pixels.Length / 250_000);
        var s = new List<float>(pixels.Length / step + 1);
        for (int i = 0; i < pixels.Length; i += step)
            if (float.IsFinite(pixels[i])) s.Add(pixels[i]);
        if (s.Count == 0) return (0, 1);

        double m = 0, sd = double.PositiveInfinity;
        for (int pass = 0; pass < 6; pass++)
        {
            double sum = 0, sum2 = 0; long n = 0;
            foreach (var v in s)
            {
                if (pass > 0 && Math.Abs(v - m) >= 3 * sd) continue;
                sum += v; sum2 += (double)v * v; n++;
            }
            if (n < 2) break;
            m  = sum / n;
            sd = Math.Sqrt(Math.Max(0, sum2 / n - m * m));
            if (!(sd > 0)) break;
        }
        if (!(sd > 0) || double.IsInfinity(sd))
        {
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (var v in s) { if (v < lo) lo = v; if (v > hi) hi = v; }
            sd = Math.Max(1.0, (hi - lo) / 100.0);
        }
        return (m, sd);
    }

    /// <summary>Sets Black/White from the current sky level and the user's sky-noise setting.</summary>
    private void ApplySkyStretch()
    {
        double lo = _sky - _blackSigma * _sigma;
        double hi = _sky + _whiteSigma * _sigma;
        if (hi <= lo + _sliderStep) hi = lo + _sliderStep;

        // Pre-compute histogram x-axis bounds so the RenderHistogram() that fires
        // inside the WhiteValue setter already has the correct range for this frame.
        double sr = Math.Max(1.0, hi - lo);
        _histMin = lo - 0.5 * sr;
        _histMax = hi + 1.5 * sr;

        // Widen the slider ranges first, so a level just outside the data range (e.g. sky − 1σ
        // below a calibrated frame's 0 floor) isn't clipped by the slider.
        BlackMin = Math.Min(BlackMin, lo);
        WhiteMax = Math.Max(WhiteMax, hi);

        _programmaticChange = true;
        _suppressRender = true;
        BlackValue = lo;
        _suppressRender = false;
        WhiteValue = hi;   // triggers RenderImage + RenderHistogram
        _programmaticChange = false;
        RenderImage();
        RenderHistogram();
    }

    private void ApplyZoom()
    {
        if (_currentImage is null) return;
        ImageDisplayWidth  = _currentImage.Width  * _zoomFactor;
        ImageDisplayHeight = _currentImage.Height * _zoomFactor;
        RedrawMarkersAction?.Invoke();
    }

    /// <summary>True when a FITS image has been loaded into memory (even if HasImage is false).</summary>
    public bool HasCurrentImage => _currentImage is not null;

    /// <summary>
    /// Re-render the current frame bitmap and histogram without reloading the file.
    /// Always creates fresh bitmaps so Avalonia is forced to repaint after tab re-attach.
    /// </summary>
    public void ForceRerender()
    {
        if (_currentImage is null) return;
        RenderImage();
        RenderHistogram();
        if (!HasImage) HasImage = true;
    }

    private void RenderImage()
    {
        if (_currentImage is null) return;
        int   w     = _currentImage.Width;
        int   h     = _currentImage.Height;
        float black = (float)BlackValue;
        float white = (float)WhiteValue;
        float range = Math.Max(1f, white - black);

        var bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96),
                                      PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = bmp.Lock())
        {
            unsafe
            {
                byte*  ptr      = (byte*)fb.Address;
                int    rowBytes = fb.RowBytes;
                float[] pixels  = GetDisplayPixels();
                for (int y = 0; y < h; y++)
                {
                    byte* row = ptr + y * rowBytes;
                    for (int x = 0; x < w; x++)
                    {
                        float v = (pixels[y * w + x] - black) / range;
                        byte  b = (byte)(Math.Clamp(v, 0f, 1f) * 255f + 0.5f);
                        int   p = x * 4;
                        row[p] = b; row[p+1] = b; row[p+2] = b; row[p+3] = 255;
                    }
                }
            }
        }
        FrameBitmap = bmp;
    }

    private void RenderHistogram()
    {
        if (_currentImage is null) return;

        const int W    = 1024;
        const int H    = 120;
        const int BINS = 512;

        // Fixed x-axis from percentile-clipped data range so bars stay stable during drag.
        double dMin  = _histMin;
        double dMax  = _histMax;
        double range = dMax - dMin;
        if (range < 1) range = 1;

        // Bin the pixel data
        var counts = new int[BINS];
        foreach (var p in GetDisplayPixels())
        {
            int bin = (int)((p - dMin) / range * BINS);
            counts[Math.Clamp(bin, 0, BINS - 1)]++;
        }

        // Sqrt-scale heights so sky peak doesn't dominate
        double maxSqrt = 0;
        for (int i = 0; i < BINS; i++)
        {
            double s = Math.Sqrt(counts[i]);
            if (s > maxSqrt) maxSqrt = s;
        }
        if (maxSqrt < 1) maxSqrt = 1;

        // Black / White marker x-positions mapped onto bitmap
        int bx = Math.Clamp((int)((BlackValue - dMin) / range * W), 0, W - 1);
        int wx = Math.Clamp((int)((WhiteValue - dMin) / range * W), 0, W - 1);

        var bmp = new WriteableBitmap(new PixelSize(W, H), new Vector(96, 96),
                                      PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = bmp.Lock())
        {
            unsafe
            {
                byte* ptr      = (byte*)fb.Address;
                int   rowBytes = fb.RowBytes;

                // Background — Nord BrushBg2 #3b4252 → BGRA: B=82 G=66 R=59
                for (int y = 0; y < H; y++)
                {
                    byte* row = ptr + y * rowBytes;
                    for (int x = 0; x < W; x++)
                    { int p = x * 4; row[p]=82; row[p+1]=66; row[p+2]=59; row[p+3]=255; }
                }

                // Bars — Nord BrushBtn #5e81ac → BGRA: B=172 G=129 R=94
                for (int bin = 0; bin < BINS; bin++)
                {
                    int xStart = bin * W / BINS;
                    int xEnd   = Math.Max(xStart + 1, (bin + 1) * W / BINS);
                    int barH   = (int)(Math.Sqrt(counts[bin]) / maxSqrt * (H - 8));
                    for (int x = xStart; x < xEnd && x < W; x++)
                        for (int y = H - barH - 1; y < H - 1; y++)
                        { byte* row = ptr + y * rowBytes; int p = x * 4; row[p]=172; row[p+1]=129; row[p+2]=94; row[p+3]=255; }
                }

                // Black point marker — bright red RGB(255,60,60), 3 px wide
                for (int dx = -1; dx <= 1; dx++)
                {
                    int mx = Math.Clamp(bx + dx, 0, W - 1);
                    for (int y = 0; y < H; y++)
                    { byte* row = ptr + y * rowBytes; int p = mx * 4; row[p]=60; row[p+1]=60; row[p+2]=255; row[p+3]=255; }
                }

                // White point marker — bright cyan RGB(60,220,255), 3 px wide
                for (int dx = -1; dx <= 1; dx++)
                {
                    int mx = Math.Clamp(wx + dx, 0, W - 1);
                    for (int y = 0; y < H; y++)
                    { byte* row = ptr + y * rowBytes; int p = mx * 4; row[p]=255; row[p+1]=220; row[p+2]=60; row[p+3]=255; }
                }
            }
        }
        HistogramBitmap = bmp;
    }

    private void RefreshExclusionCount()
    {
        int excluded = 0, flagged = 0;
        foreach (var f in Frames)
        {
            if (f.IsExcluded)  excluded++;
            if (f.Status == "Flagged") flagged++;
        }
        ExclusionStatus = $"{excluded} image{(excluded == 1 ? "" : "s")} excluded";
        FlaggedStatus   = flagged == 0
            ? "0 images flagged"
            : $"⚠  {flagged} image{(flagged == 1 ? "" : "s")} flagged";
    }

    // ── Dark subtract ─────────────────────────────────────────────────────────

    /// <summary>Re-checks the Darks folder (issue #91): enables the dark-subtract box only when it
    /// exists and contains FITS files, and unticks the box when the folder goes away so the frame
    /// list doesn't keep claiming a dark subtraction that can't happen.</summary>
    public void RefreshDarksAvailability()
    {
        var dir = DarksDirFunc?.Invoke() ?? "";
        bool ok = false;
        try
        {
            ok = !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) &&
                 Directory.EnumerateFiles(dir).Any(f =>
                     f.EndsWith(".fits", StringComparison.OrdinalIgnoreCase) ||
                     f.EndsWith(".fit",  StringComparison.OrdinalIgnoreCase) ||
                     f.EndsWith(".fts",  StringComparison.OrdinalIgnoreCase) ||
                     f.EndsWith(".fz",   StringComparison.OrdinalIgnoreCase));
        }
        catch { ok = false; }
        HasDarksFolder = ok;
        if (!ok && IsDarkSubtract) IsDarkSubtract = false;
    }

    partial void OnIsDarkSubtractChanged(bool value)
    {
        _ = HandleDarkSubtractToggledAsync(value);
    }

    private async Task HandleDarkSubtractToggledAsync(bool enabled)
    {
        if (enabled)
            await LoadMasterDarkAsync();
        else
        {
            _masterDark    = null;
            _displayPixels = null;
        }

        // Re-scan if we have frames
        if (Frames.Count > 0)
            await ScanAsync();

        // Reload current frame so display pixels are recomputed
        if (!string.IsNullOrEmpty(_currentImagePath))
        {
            var path = _currentImagePath;
            _currentImagePath = "";   // force reload even if path is the same
            await LoadFrameAsync(path);
        }
    }

    private async Task LoadMasterDarkAsync()
    {
        _masterDark = null;
        var dir = DarksDirFunc?.Invoke() ?? "";
        if (!Directory.Exists(dir)) return;

        var darkFiles = FitsHeaderService.ListFits(dir);
        if (darkFiles.Length == 0) return;

        ScanStatus = "⟳  Loading master dark…";
        string? darksUnsupported = null;
        await Task.Run(() =>
        {
            float[]? sum   = null;
            int      count = 0;
            string?  unsupported = null;
            int      w = 0, h = 0;
            foreach (var f in darkFiles)
            {
                try
                {
                    var img = FitsImageService.Load(f);
                    if (sum is null)
                    { sum = img.Pixels.ToArray(); w = img.Width; h = img.Height; }
                    else if (img.Width == w && img.Height == h)
                    { for (int i = 0; i < sum.Length; i++) sum[i] += img.Pixels[i]; }
                    count++;
                }
                catch (FitsCompressionService.UnsupportedCompressionException ex)
                {
                    unsupported ??= ex.ShortMessage; // issue #97: say why, don't just skip
                    Services.SessionLogService.Write($"[Darks] ✗  {ex.Message}");
                }
                catch { /* skip bad frames */ }
            }
            if (sum is not null && count > 0)
            {
                float scale = 1f / count;
                for (int i = 0; i < sum.Length; i++) sum[i] *= scale;
                _masterDark  = sum;
                _masterDarkW = w;
                _masterDarkH = h;
            }
            darksUnsupported = unsupported;
        });
        ScanStatus = _masterDark is null
            ? (darksUnsupported is null ? "⚠  No usable dark frames found" : $"⚠  No usable dark frames found: {darksUnsupported}")
            : darksUnsupported is null
                ? $"✓  Master dark loaded ({darkFiles.Length} frames)"
                : $"⚠  Master dark loaded, some darks skipped: {darksUnsupported}";
    }

    // ── FOV computation ───────────────────────────────────────────────────────

    private void ComputeFov(FitsImageService.FitsImage img)
    {
        try
        {
            if (string.IsNullOrEmpty(_currentImagePath)) return;
            var hdr = FitsHeaderService.Read(_currentImagePath);
            var wcs = WcsService.ReadWcs(hdr);
            if (wcs is not null)
            {
                // Pixel scale from CD matrix
                double scaleRa  = Math.Sqrt(wcs.Cd11 * wcs.Cd11 + wcs.Cd21 * wcs.Cd21) * 3600.0;
                double scaleDec = Math.Sqrt(wcs.Cd12 * wcs.Cd12 + wcs.Cd22 * wcs.Cd22) * 3600.0;
                double scale    = (scaleRa + scaleDec) / 2.0;
                double fovW     = scale * img.Width  / 60.0;
                double fovH     = scale * img.Height / 60.0;
                FovText = $"FOV: {fovW:F1}′ × {fovH:F1}′";
                return;
            }

            // Fallback: FOCALLEN + XPIXSZ
            var focal = hdr.GetDouble("FOCALLEN");
            var xpix  = hdr.GetDouble("XPIXSZ");
            if (focal.HasValue && xpix.HasValue && focal.Value > 0)
            {
                double scale2 = (206265.0 / focal.Value) * (xpix.Value / 1000.0);
                double fovW2  = scale2 * img.Width  / 3600.0 * 60.0;
                double fovH2  = scale2 * img.Height / 3600.0 * 60.0;
                FovText = $"FOV: {fovW2:F1}′ × {fovH2:F1}′";
            }
        }
        catch { FovText = ""; }
    }
}
