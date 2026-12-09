using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Globalization;
using System.Threading.Tasks;
using TransitLab.Services;

namespace TransitLab.ViewModels;

public partial class AdvancedSettingsViewModel : ViewModelBase
{
    // Comparison stars
    [ObservableProperty] private bool    _useEnsemblePhotometry;
    [ObservableProperty] private bool    _useExactlyTheCompsProvided;
    [ObservableProperty] private bool    _allowPartialComparisonEnsemble;
    [ObservableProperty] private bool    _useNextAstroVariabilityServer;

    // Calibration
    [ObservableProperty] private bool    _detectBadPixelsFromDarks;
    [ObservableProperty] private bool    _detectLowPixelsBeforePhotometry;
    [ObservableProperty] private string  _badPixelMapPath = "";
    [ObservableProperty] private int     _debayerWithIndex;          // 0 TransitLab, 1 EXOTIC

    // Fitting
    [ObservableProperty] private bool    _restrictBaselineToAnHour;
    [ObservableProperty] private bool    _doHeavyFinalUltranestFit;
    [ObservableProperty] private bool    _inflateUncertaintiesToUnitChi2;
    [ObservableProperty] private bool    _forceFitInclination;

    // Performance
    [ObservableProperty] private string  _multiprocessTransformationsText = "";
    [ObservableProperty] private string  _multiprocessLightcurveFitsText  = "";
    [ObservableProperty] private bool    _ultranestCpuGate;
    [ObservableProperty] private string  _ultranestCpuThresholdText = "";

    // Other
    [ObservableProperty] private bool    _nonInteractiveRun;
    [ObservableProperty] private int     _candidateEstimatorIndex;   // 0 Ask, 1 On, 2 Off

    public string[] CandidateEstimatorChoices { get; } = ["Ask", "On", "Off"];
    public string[] DebayerWithChoices        { get; } = ["TransitLab", "EXOTIC"];

    public string PrereleaseOnlyNote { get; } =
        "These options are unique to the EXOTIC 4.3.2 pre-release dev build. " +
        "They can be turned on regardless of which environment is currently active — TransitLab " +
        "only sends them to EXOTIC when the pre-release build is actually running a reduction, " +
        "so they're silently ignored otherwise. Options EXOTIC added after your pre-release was " +
        "installed are also ignored until you update it (Setup tab).";

    public Func<Task<string?>>?           BrowseBadPixelMapFunc { get; set; }
    public Action<AdvancedSettingsViewModel>? SaveCallback  { get; set; }
    public Action?                        CloseCallback { get; set; }

    public void LoadFrom(AppConfig c)
    {
        UseEnsemblePhotometry           = c.UseEnsemblePhotometry;
        UseExactlyTheCompsProvided      = c.UseExactlyTheCompsProvided;
        AllowPartialComparisonEnsemble  = c.AllowPartialComparisonEnsemble;
        UseNextAstroVariabilityServer   = c.UseNextAstroVariabilityServer;
        DetectBadPixelsFromDarks        = c.DetectBadPixelsFromDarks;
        DetectLowPixelsBeforePhotometry = c.DetectLowPixelsBeforePhotometry;
        BadPixelMapPath                 = c.BadPixelMapPath ?? "";
        DebayerWithIndex                = Math.Max(0, Array.IndexOf(DebayerWithChoices, c.DebayerWith));
        RestrictBaselineToAnHour        = c.RestrictBaselineToAnHour;
        DoHeavyFinalUltranestFit        = c.DoHeavyFinalUltranestFit;
        InflateUncertaintiesToUnitChi2  = c.InflateUncertaintiesToUnitChi2;
        ForceFitInclination             = c.ForceFitInclination;
        MultiprocessTransformationsText = c.MultiprocessTransformations?.ToString(CultureInfo.InvariantCulture) ?? "";
        MultiprocessLightcurveFitsText  = c.MultiprocessLightcurveFits?.ToString(CultureInfo.InvariantCulture) ?? "";
        UltranestCpuGate                = c.UltranestCpuGate;
        UltranestCpuThresholdText       = c.UltranestCpuThreshold.ToString("0.##", CultureInfo.InvariantCulture);
        NonInteractiveRun               = c.NonInteractiveRun;
        CandidateEstimatorIndex         = Math.Max(0, Array.IndexOf(CandidateEstimatorChoices, c.NextAstroCandidateEstimator));
    }

    public void ApplyTo(AppConfig c)
    {
        c.UseEnsemblePhotometry           = UseEnsemblePhotometry;
        c.UseExactlyTheCompsProvided      = UseExactlyTheCompsProvided;
        c.AllowPartialComparisonEnsemble  = AllowPartialComparisonEnsemble;
        c.UseNextAstroVariabilityServer   = UseNextAstroVariabilityServer;
        c.DetectBadPixelsFromDarks        = DetectBadPixelsFromDarks;
        c.DetectLowPixelsBeforePhotometry = DetectLowPixelsBeforePhotometry;
        c.BadPixelMapPath                 = (BadPixelMapPath ?? "").Trim();
        c.DebayerWith                     = DebayerWithChoices[Math.Clamp(DebayerWithIndex, 0, 1)];
        c.RestrictBaselineToAnHour        = RestrictBaselineToAnHour;
        c.DoHeavyFinalUltranestFit        = DoHeavyFinalUltranestFit;
        c.InflateUncertaintiesToUnitChi2  = InflateUncertaintiesToUnitChi2;
        c.ForceFitInclination             = ForceFitInclination;
        c.MultiprocessTransformations     = ParsePositiveInt(MultiprocessTransformationsText);
        c.MultiprocessLightcurveFits      = ParsePositiveInt(MultiprocessLightcurveFitsText);
        c.UltranestCpuGate                = UltranestCpuGate;
        c.UltranestCpuThreshold           = ParseThreshold(UltranestCpuThresholdText, c.UltranestCpuThreshold);
        c.NonInteractiveRun               = NonInteractiveRun;
        c.NextAstroCandidateEstimator     = CandidateEstimatorChoices[Math.Clamp(CandidateEstimatorIndex, 0, 2)];
    }

    private static int? ParsePositiveInt(string? s) =>
        int.TryParse((s ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    // EXOTIC accepts any finite percentage 0–100; anything else keeps the previous value.
    private static double ParseThreshold(string? s, double previous) =>
        double.TryParse((s ?? "").Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
        && double.IsFinite(v) && v is >= 0 and <= 100 ? v : previous;

    [RelayCommand]
    private async Task BrowseBadPixelMap()
    {
        if (BrowseBadPixelMapFunc is null) return;
        var path = await BrowseBadPixelMapFunc();
        if (!string.IsNullOrWhiteSpace(path)) BadPixelMapPath = path;
    }

    [RelayCommand]
    private void ClearBadPixelMap() => BadPixelMapPath = "";

    [RelayCommand]
    private void Save()
    {
        SaveCallback?.Invoke(this);
        CloseCallback?.Invoke();
    }

    [RelayCommand]
    private void Cancel() => CloseCallback?.Invoke();
}
