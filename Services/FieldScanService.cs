using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Field Scan (issue #11): after EXOTIC has produced the main target's light curve, measure every
/// Gaia DR3 star down to G 15 in the same night's frames and search each one for a single
/// transit-like dip.
///
/// Pipeline:
///   1. Frames: the lights folder minus excluded frames and EXOTIC's calibration masters. Every
///      frame must carry its own plate solution (Solve ALL images).
///   2. Calibration: EXOTIC's own master frames from that run (MasterBias/Dark/Flat.fits, applied
///      exactly as EXOTIC's apply_cals does), or frames that are already calibrated. TransitLab
///      never builds masters itself.
///   3. Photometry: aperture photometry at each star's position from that frame's WCS (shifted by
///      the frame's median centroid offset), aperture 1.5 × the frame's median FWHM, clipped-mean
///      sky annulus, photon + sky + sky-level error model (the Stone error model).
///   4. Ensemble: each star is divided by a weighted ensemble of the brightest well-behaved stars
///      (leave-one-out), then SysRem removes two field-wide trends.
///   5. Search: single-event box search (0.5–5 h) scored against white + red noise.
///   6. Vetting: field-wide dips, poor frames, frame edge, Gaia neighbours inside the aperture,
///      VSX/Gaia variables, implied radius, and NASA Exoplanet Archive / ExoFOP TOI matches.
/// </summary>
public static class FieldScanService
{
    // ── Public types ──────────────────────────────────────────────────────────

    public sealed record Options(
        string LightsDir,
        string SaveDir,
        IReadOnlyCollection<string> ExcludedPaths,
        double TargetRa,
        double TargetDec,
        double MagLimit = 15.0,
        double MinSnr = 7.0,
        bool AssumeCalibrated = false,
        string? OutputDirOverride = null,
        // Testing only: called once per star after photometry with (Gaia id, G, frame JDs, fluxes);
        // may scale fluxes in place to inject a synthetic dip. Not exposed in the UI.
        Action<string, double, double[], double[]>? InjectForTest = null,
        int MaxCandidates = 60,
        double? ApertureFwhmFactor = null);   // null = automatic (see MeasureFrame)

    public sealed class Candidate
    {
        public int     Rank          { get; set; }
        public string  GaiaId        { get; init; } = "";
        public double  Ra            { get; init; }
        public double  Dec           { get; init; }
        public double  G             { get; init; }
        public double? BpRp          { get; init; }
        public double  DepthFrac     { get; init; }
        public double  DurationH     { get; init; }
        public double  StartJd       { get; init; }
        public double  EndJd         { get; init; }
        public double  MidJd         => (StartJd + EndJd) / 2;
        public bool    StartsAtFirstFrame { get; init; }
        public bool    EndsAtLastFrame    { get; init; }
        public double  Snr           { get; init; }
        public double  NoisePpt      { get; init; }   // robust point-to-point scatter, ppt
        public double? StarRadiusRsun { get; set; }
        public double? PlanetRadiusEarth => StarRadiusRsun is { } r ? Math.Sqrt(Math.Max(DepthFrac, 0)) * r * 109.08 : null;
        public string  Status        { get; set; } = "Candidate";
        public List<string> Flags    { get; } = new();
        public string? VsxName       { get; set; }
        public string? KnownPlanet   { get; set; }
        public string? Toi           { get; set; }
        public string? Tic           { get; set; }
        public bool    IsTarget      { get; init; }
        // Light curve (detrended relative flux) for plotting / export
        public double[] Jd           { get; init; } = [];
        public double[] Flux         { get; init; } = [];
        public double[] RawFlux      { get; init; } = [];   // ensemble-divided, before SysRem
        public double   PixelX       { get; init; }   // 1-based, in the reference frame
        public double   PixelY       { get; init; }
        public List<(double Dx, double Dy, double G)> Neighbours { get; } = new();
        /// <summary>Shift of the star's light centre during the dip (in-dip minus out-of-dip), arcsec
        /// east and north, and its significance (σ, two axes combined). Null if not measurable.</summary>
        public double? CentroidEastArcsec  { get; set; }
        public double? CentroidNorthArcsec { get; set; }
        public double? CentroidSigma       { get; set; }
        public double? CentroidShiftArcsec => CentroidEastArcsec is { } e && CentroidNorthArcsec is { } n ? Math.Sqrt(e * e + n * n) : null;
    }

    public sealed class Result
    {
        public bool    Success        { get; init; }
        public string  Message        { get; init; } = "";
        public List<Candidate> Candidates { get; init; } = new();
        public int     FramesFound    { get; init; }
        public int     FramesUsed     { get; init; }
        public int     StarsInField   { get; init; }
        public int     StarsSearched  { get; init; }
        public int     ReferenceStars { get; init; }
        public string  Calibration    { get; init; } = "";
        public string  OutputDir      { get; init; } = "";
        public float[,]? ReferenceImage { get; init; }   // calibrated reference frame [row, col], row 0 = FITS bottom
        public double  ApertureRadiusPx { get; init; }
        public double  PixelScaleArcsec { get; init; }
        public double  NoiseFloorPpt  { get; init; }
        public List<(double Jd, string Why)> Breaks { get; init; } = new();

        public static Result Fail(string msg) => new() { Success = false, Message = msg };
    }

    // ── Internal per-star state ───────────────────────────────────────────────

    private sealed class Star
    {
        public string  Id = "";
        public double  Ra, Dec, G;
        public double? BpRp, Ruwe;
        public bool    GaiaVariable;
        public string? Vsx;
        public bool    IsTarget;
        public double  RaObs, DecObs;       // proper-motion corrected
        public double? PmRa, PmDec, PmEpoch;
        public double[] F = [], E = [];     // flux, error per frame (NaN = not measured)
        public bool[]  Sat = [];
        public double[] Cx = [], Cy = [];   // light-centre offset from the predicted position, px (NaN = not measured)
        public double  MinEdgePx = double.MaxValue;
        public double  RefX, RefY;          // 1-based pixel in the reference frame
        // Light curves
        public double[] Rel = [];           // ensemble-divided, normalised
        public double[] Seg = [];           // Rel with each segment (between breaks) normalised
        public double[] Det = [];           // after SysRem
        public double  SigmaW;              // robust white scatter
        public double  SigmaR1h;            // red-noise term at 1 h
        public bool    Searchable;
        public string  SkipReason = "";
    }

    private sealed class Frame
    {
        public string Path = "";
        public double Jd;
        public double ExpTime;
        public WcsService.WcsInfo? Wcs;
        public double Fwhm;
        public double Transparency = 1;
        public string PierSide = "";
        public double? Focus;
        public int    Segment;
        public bool   Good;
        public string Why = "";
    }

    private static readonly HttpClient Http = CreateHttp();
    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"TransitLab/{AppInfo.Version}");
        return h;
    }

    private static readonly string[] FitsExt = [".fits", ".fit", ".fts", ".fz"];
    private static readonly double[] DurationsH = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 2.5, 3.0, 4.0, 5.0];

    // ── Entry point ───────────────────────────────────────────────────────────

    public static async Task<Result> RunAsync(Options opt, IProgress<string>? log = null,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        try { return await RunCoreAsync(opt, log, progress, ct); }
        catch (OperationCanceledException) { return Result.Fail("Field Scan was cancelled."); }
        catch (Exception ex)
        {
            Log(log, $"✗  Field Scan failed: {ex.Message}");
            SessionLogService.Write($"[FieldScan] Exception: {ex}");
            return Result.Fail($"Field Scan failed: {ex.Message}");
        }
    }

    private static async Task<Result> RunCoreAsync(Options opt, IProgress<string>? log,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Log(log, "═══ Field Scan ═══════════════════════════════════════════");

        // ── 1. Frames ─────────────────────────────────────────────────────────
        if (string.IsNullOrWhiteSpace(opt.LightsDir) || !Directory.Exists(opt.LightsDir))
            return Result.Fail("The FITS Files Directory (lights) is not set or no longer exists.");

        var excluded = new HashSet<string>(opt.ExcludedPaths.Select(Norm), StringComparer.OrdinalIgnoreCase);
        var paths = Directory.GetFiles(opt.LightsDir)
            .Where(f => FitsExt.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Where(f => !IsMasterName(Path.GetFileName(f)))
            .Where(f => !excluded.Contains(Norm(f)))
            .ToList();
        int framesFound = paths.Count;
        if (paths.Count < 20)
            return Result.Fail($"Only {paths.Count} usable frames in the lights folder. Field Scan needs at least 20.");

        var frames = new List<Frame>();
        FitsHeaderService.FitsHeader? firstHdr = null;
        int noWcs = 0, noTime = 0;
        foreach (var p in paths)
        {
            ct.ThrowIfCancellationRequested();
            FitsHeaderService.FitsHeader hdr;
            try { hdr = FitsHeaderService.Read(p); } catch { continue; }
            firstHdr ??= hdr;
            var fr = new Frame { Path = p, ExpTime = hdr.GetDouble("EXPTIME") ?? hdr.GetDouble("EXPOSURE") ?? 0 };
            var frJd = FrameMidJd(hdr, fr.ExpTime);
            if (frJd is null) { noTime++; continue; }
            fr.Jd  = frJd.Value;
            fr.Wcs = HasCelestialWcs(hdr) ? WcsService.ReadWcs(hdr) : null;
            fr.PierSide = hdr.Get("PIERSIDE").Trim();
            fr.Focus = hdr.GetDouble("FOCPOS") ?? hdr.GetDouble("FOCUSPOS");
            if (fr.Wcs is null) { noWcs++; continue; }
            frames.Add(fr);
        }
        if (firstHdr is null) return Result.Fail("Could not read any FITS header in the lights folder.");
        if (noWcs > framesFound / 2)
            return Result.Fail($"{noWcs} of {framesFound} frames have no plate solution. Field Scan places every star from each frame's own " +
                "plate solution, so every frame must be solved: open the Plate Solve setup, tick \"Solve ALL images\", " +
                "then click Plate Solve on the Parameters tab.");
        if (frames.Count < 20)
            return Result.Fail($"Only {frames.Count} frames have both a plate solution and a readable observation time (DATE-OBS). Field Scan needs at least 20.");
        frames.Sort((a, b) => a.Jd.CompareTo(b.Jd));
        Log(log, $"Frames: {framesFound} in the lights folder (excluded frames left out), {frames.Count} usable" +
                 (noWcs > 0 ? $", {noWcs} without a plate solution skipped" : "") +
                 (noTime > 0 ? $", {noTime} without an observation time skipped" : ""));

        // Raw (Bayer) colour frames: EXOTIC debayers them internally; Field Scan can't reproduce that.
        if (!string.IsNullOrWhiteSpace(firstHdr.Get("BAYERPAT")))
            return Result.Fail("These are raw one-shot-colour (Bayer) frames. Field Scan needs frames debayered with TransitLab " +
                "(Data tab), or calibrated and debayered frames from another program.");

        // ── 2. Calibration ────────────────────────────────────────────────────
        int width  = firstHdr.GetInt("NAXIS1") ?? 0;
        int height = firstHdr.GetInt("NAXIS2") ?? 0;
        if (width < 100 || height < 100) return Result.Fail("Could not read the image size from the FITS header.");

        var cal = LoadCalibration(opt, firstHdr, frames[0].Path, width, height, out string calText, out string? calError);
        if (calError is not null) return Result.Fail(calError);
        Log(log, $"Calibration: {calText}");
        if (cal is { Dark: not null, Bias: not null } && frames.Any(f => f.ExpTime <= 0))
            return Result.Fail("EXOTIC's masters include a bias, so the dark is scaled by exposure time, but some frames have no EXPTIME.");

        double satAdu = PsfService.EstimateSaturation(firstHdr);
        double gain   = PsfService.GetGain(firstHdr);
        // Calibrated frames saved as 32/64-bit floats lose the camera's saturation level (the
        // float range is effectively unlimited). If the header doesn't give one, infer it: data
        // whose brightest pixel is within the 16-bit range came from a 16-bit camera, so it
        // saturates at 65535. A flat-topped (clipped) star core is caught as well, either way.
        bool satUnknown = PsfService.SaturationUnknownFloat(firstHdr);
        if (satUnknown)
        {
            var px = FitsImageService.Load(frames[frames.Count / 2].Path).Pixels;
            double maxPx = 0;
            foreach (var v in px) if (v > maxPx && float.IsFinite(v)) maxPx = v;
            satAdu = PsfService.EstimateSaturation(firstHdr, px);
            if (satAdu == 65535)
            {
                Log(log, $"Saturation: the frames are floating-point with no SATURATE keyword; their values fit a 16-bit camera (brightest pixel {maxPx:F0}), so stars above 90% of 65535 are left out. Flat-topped (clipped) stars are also left out.");
            }
            else
                Log(log, $"Saturation: the frames are floating-point with no SATURATE keyword (brightest pixel {maxPx:F0}); stars with flat-topped (clipped) cores are left out.");
        }

        // ── 3. Gaia field ─────────────────────────────────────────────────────
        var refFrame = frames[frames.Count / 2];
        var wcs0 = refFrame.Wcs!;
        var (cRa, cDec) = WcsService.PixelToSky(wcs0, (width + 1) / 2.0, (height + 1) / 2.0);
        double radiusDeg = 0;
        foreach (var (px, py) in new[] { (1.0, 1.0), (width, 1.0), (1.0, (double)height), ((double)width, (double)height) })
        {
            var (r, d) = WcsService.PixelToSky(wcs0, px, py);
            radiusDeg = Math.Max(radiusDeg, SepDeg(cRa, cDec, r, d));
        }
        double scaleArcsec = Math.Sqrt(Math.Abs(wcs0.Cd11 * wcs0.Cd22 - wcs0.Cd12 * wcs0.Cd21)) * 3600.0;
        radiusDeg = Math.Ceiling(radiusDeg * 1.02 * 100) / 100;
        cRa  = Math.Round(cRa, 2);  cDec = Math.Round(cDec, 2);
        radiusDeg += 0.01;   // rounding the centre moves it by up to ~0.007°

        Log(log, $"Field: centre {cRa:F2}, {cDec:F2}  radius {radiusDeg * 60:F1}′  scale {scaleArcsec:F2}″/px  |  Gaia DR3 stars to G {opt.MagLimit:F1}");
        progress?.Report((0, frames.Count));
        var stars = await QueryFieldAsync(cRa, cDec, radiusDeg, opt.MagLimit, log, ct);
        if (stars.Count == 0) return Result.Fail("Gaia returned no stars for this field.");

        // Proper motion to the observation epoch; target flag
        double epoch = JdToYear(frames[0].Jd);
        foreach (var s in stars)
        {
            (s.RaObs, s.DecObs) = GaiaCompService.ApplyPm(s.Ra, s.Dec, s.PmRa, s.PmDec, s.PmEpoch, epoch);
            s.IsTarget = SepDeg(s.Ra, s.Dec, opt.TargetRa, opt.TargetDec) * 3600 < 6;
        }

        // Keep stars that fall inside the reference frame with a margin
        foreach (var s in stars)
        {
            var p = SkyToPix(wcs0, s.RaObs, s.DecObs);
            s.RefX = p.X; s.RefY = p.Y;
        }
        stars = stars.Where(s => s.RefX > 5 && s.RefY > 5 && s.RefX < width - 4 && s.RefY < height - 4).ToList();
        Log(log, $"Gaia: {stars.Count} stars to G {opt.MagLimit:F1} inside the frame" +
                 (stars.Any(s => s.IsTarget) ? " (includes your target)" : ""));

        // Known variables (VSX) — before photometry, so they never become reference stars
        try
        {
            var vsx = await GaiaCompService.QueryVsxAsync(cRa, cDec, radiusDeg, 18.0, ct);
            foreach (var s in stars)
            {
                var hit = vsx.Where(v => SepDeg(v.Ra, v.Dec, s.Ra, s.Dec) * 3600 < 6)
                             .OrderBy(v => SepDeg(v.Ra, v.Dec, s.Ra, s.Dec)).FirstOrDefault();
                if (hit.Name is not null) s.Vsx = hit.Name;
            }
            Log(log, $"VSX: {vsx.Count} known variables in the field, {stars.Count(s => s.Vsx is not null)} match measured stars");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log(log, $"⚠  VSX query failed ({ex.Message}); known variables won't be marked."); }

        // ── 4. Photometry ─────────────────────────────────────────────────────
        int nS = stars.Count, nF = frames.Count;
        foreach (var s in stars)
        {
            s.F = Enumerable.Repeat(double.NaN, nF).ToArray();
            s.E = Enumerable.Repeat(double.NaN, nF).ToArray();
            s.Sat = new bool[nF];
            s.Cx = Enumerable.Repeat(double.NaN, nF).ToArray();
            s.Cy = Enumerable.Repeat(double.NaN, nF).ToArray();
        }
        // Bright, isolated-ish stars for FWHM and centroid offset per frame
        var guide = stars.Where(s => !s.IsTarget).OrderBy(s => s.G).Take(60).ToList();

        // Aperture size, decided once from the reference frame: undersampled stars (FWHM under
        // 5 px, e.g. MicroObservatory) get a tight 1.5×FWHM aperture (crowding and sky noise
        // dominate); well-sampled stars (e.g. a C11 with a reducer) get 2.5×FWHM, which tolerates
        // star shapes that change across the field and with refocusing. Tested on both 2026-12-13.
        double apFactor = opt.ApertureFwhmFactor ?? 1.5;
        if (opt.ApertureFwhmFactor is null)
        {
            var refImg = FitsImageService.Load(refFrame.Path);
            var refCal = ApplyCalibration(refImg.Pixels, cal, refFrame.ExpTime);
            var ref2d = new float[height, width];
            Buffer.BlockCopy(refCal, 0, ref2d, 0, refCal.Length * sizeof(float));
            var (refFwhm, _, _, nRef) = GuideStats(ref2d, refFrame.Wcs!, width, height, guide, satAdu, gain);
            if (nRef >= 3 && refFwhm >= 5) apFactor = 2.5;
            Log(log, $"Aperture: {apFactor:0.0} × FWHM (reference frame FWHM {refFwhm:F1} px — {(apFactor > 1.5 ? "well-sampled stars" : "small, undersampled stars")})");
        }

        long frameBytes = (long)width * height * 4L * 3L;   // raw + calibrated + 2-D copy
        int dop = (int)Math.Clamp(1_200_000_000L / Math.Max(frameBytes, 1), 1, Math.Max(1, Environment.ProcessorCount / 2));
        dop = Math.Min(dop, 6);
        int done = 0;
        float[,]? refImage = null;
        var refLock = new object();
        var apRadii = new double[nF];

        await Task.Run(() =>
        {
            Parallel.For(0, nF, new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = ct }, f =>
            {
                var fr = frames[f];
                try
                {
                    var img = FitsImageService.Load(fr.Path);
                    if (img.Width != width || img.Height != height) { fr.Why = "image size differs"; return; }
                    var raw = img.Pixels;
                    var calPix = ApplyCalibration(raw, cal, fr.ExpTime);
                    var image2d = new float[height, width];
                    Buffer.BlockCopy(calPix, 0, image2d, 0, calPix.Length * sizeof(float));

                    MeasureFrame(fr, f, image2d, raw, width, height, stars, guide, satAdu, gain, apFactor, satUnknown, out double apR);
                    apRadii[f] = apR;
                    if (ReferenceEquals(fr, refFrame))
                        lock (refLock) refImage = image2d;
                }
                catch (Exception ex) { fr.Good = false; fr.Why = ex.Message; }
                int d = Interlocked.Increment(ref done);
                if (d % 5 == 0 || d == nF) progress?.Report((d, nF));
            });
        }, ct);

        var goodFrames = Enumerable.Range(0, nF).Where(f => frames[f].Good).ToList();
        if (goodFrames.Count < 20)
            return Result.Fail($"Only {goodFrames.Count} frames could be measured (for example: {frames.FirstOrDefault(f => !f.Good)?.Why}).");
        Log(log, $"Photometry: {nS} stars × {goodFrames.Count} frames  |  median FWHM {Median(goodFrames.Select(f => frames[f].Fwhm)):F2} px  " +
                 $"|  aperture {Median(goodFrames.Select(f => apRadii[f])):F1} px  ({sw.Elapsed.TotalSeconds:F0} s)");

        if (opt.InjectForTest is not null)
        {
            var jds = frames.Select(f => f.Jd).ToArray();
            foreach (var s in stars) opt.InjectForTest(s.Id, s.G, jds, s.F);
        }

        // ── 5. Ensemble ───────────────────────────────────────────────────────
        // Drop frames that could not be measured from every star's light curve
        foreach (var s in stars)
            for (int f = 0; f < nF; f++)
                if (!frames[f].Good) { s.F[f] = double.NaN; s.E[f] = double.NaN; }

        int minValid = (int)Math.Ceiling(goodFrames.Count * 0.6);
        foreach (var s in stars)
        {
            int valid = goodFrames.Count(f => !double.IsNaN(s.F[f]));
            int sat   = goodFrames.Count(f => s.Sat[f]);
            if (sat > 0)              { s.SkipReason = "saturated"; continue; }
            if (valid < minValid)     { s.SkipReason = "measured in too few frames (edge or too faint)"; continue; }
            s.Searchable = true;
        }

        var refCands = stars.Where(s => s.Searchable && !s.IsTarget && s.Vsx is null && !s.GaiaVariable
                                        && goodFrames.Count(f => !double.IsNaN(s.F[f])) >= goodFrames.Count * 0.95)
                            .OrderByDescending(s => MedianFinite(s.F))
                            .Take(40).ToList();
        if (refCands.Count < 3)
            return Result.Fail("Fewer than 3 stars are bright, unsaturated and measured in nearly every frame, so no reference ensemble could be built.");

        var refs = BuildEnsemble(refCands, nF, out var transparency);
        for (int f = 0; f < nF; f++) frames[f].Transparency = transparency[f];
        // Thick cloud: drop the frame for everyone
        double medT = Median(goodFrames.Select(f => transparency[f]).Where(double.IsFinite));
        int clouded = 0;
        foreach (var f in goodFrames.ToList())
        {
            if (!(transparency[f] >= 0.4 * medT))
            {
                frames[f].Good = false; frames[f].Why = "thick cloud"; clouded++;
                goodFrames.Remove(f);
                foreach (var s in stars) { s.F[f] = double.NaN; s.E[f] = double.NaN; }
            }
        }
        if (clouded > 0) Log(log, $"Dropped {clouded} frame(s) with under 40% of the normal starlight (thick cloud).");
        if (goodFrames.Count < 20) return Result.Fail("Too few clear frames remain after dropping clouded frames.");
        Log(log, $"Reference ensemble: {refs.Count} stars (brightest well-behaved, leave-one-out)");

        foreach (var s in stars.Where(s => s.Searchable))
            s.Rel = RelativeLightCurve(s, refs, nF);

        // ── 6. Breaks + SysRem ───────────────────────────────────────────────
        var breaks = FindBreaks(frames, goodFrames, width, height);
        foreach (var b in breaks) Log(log, $"Break at {FromJd(b.Jd):HH:mm} UT: {b.Why} — each star gets its own level on either side");
        var searchable = stars.Where(s => s.Searchable && s.Rel.Length == nF).ToList();
        foreach (var s in searchable) NormalizeSegments(s, frames, goodFrames);
        foreach (var s in searchable) s.SigmaW = PointToPointSigma(s.Seg);
        double medSig = Median(searchable.Select(s => s.SigmaW));
        var clean = searchable.Where(s => !s.IsTarget && s.Vsx is null && !s.GaiaVariable && s.SigmaW < 3 * medSig).ToList();
        SysRem(searchable, clean, nF, components: 2);
        foreach (var s in searchable)
        {
            ClipIsolatedOutliers(s.Det);
            s.SigmaW = PointToPointSigma(s.Det);
        }
        double noiseFloor = searchable.Count > 0 ? searchable.Min(s => s.SigmaW) * 1000 : 0;
        Log(log, $"Detrending: SysRem (2 field-wide trends, fitted on {clean.Count} quiet stars)  |  best scatter {noiseFloor:F2} ppt per frame");

        // ── 7. Box search ─────────────────────────────────────────────────────
        var jd = frames.Select(f => f.Jd).ToArray();
        var segOf = frames.Select(f => f.Segment).ToArray();
        double spanH = (jd[goodFrames[^1]] - jd[goodFrames[0]]) * 24;
        var durations = DurationsH.Where(d => d <= Math.Max(0.5, spanH * 0.75)).ToArray();
        Log(log, $"Search: single dips of {durations.First():0.##}–{durations.Last():0.##} h over {spanH:F1} h of data, {searchable.Count} stars, threshold SNR {opt.MinSnr:F1}");

        var hits = new List<(Star S, Box B)>();
        foreach (var s in searchable)
        {
            ct.ThrowIfCancellationRequested();
            var b = BestBox(s, jd, segOf, durations);
            if (b is null) continue;
            if (b.Value.Snr >= opt.MinSnr || s.IsTarget) hits.Add((s, b.Value));
        }
        hits = hits.OrderByDescending(h => h.S.IsTarget).ThenByDescending(h => h.B.Snr).Take(opt.MaxCandidates).ToList();

        // ── 8. Vetting ────────────────────────────────────────────────────────
        double medFwhm = Median(goodFrames.Select(f => frames[f].Fwhm));
        double medApR  = Median(goodFrames.Select(f => apRadii[f]));
        // Field-wide light-centre motion per frame (seeing, guiding, refraction), removed before
        // each star's own in-dip vs out-of-dip comparison
        var fieldCx = new double[nF]; var fieldCy = new double[nF];
        var cenStars = searchable.Where(o => !o.IsTarget).ToList();
        foreach (int f in goodFrames)
        {
            fieldCx[f] = Median(cenStars.Select(o => o.Cx[f]).Where(double.IsFinite));
            fieldCy[f] = Median(cenStars.Select(o => o.Cy[f]).Where(double.IsFinite));
        }
        var candidates = new List<Candidate>();
        foreach (var (s, b) in hits)
        {
            var c = new Candidate
            {
                GaiaId = s.Id, Ra = s.Ra, Dec = s.Dec, G = s.G, BpRp = s.BpRp,
                DepthFrac = b.Depth, DurationH = b.DurH, StartJd = b.T0, EndJd = b.T1,
                StartsAtFirstFrame = b.T0 <= jd[goodFrames[0]] + 1e-9,
                EndsAtLastFrame    = b.T1 >= jd[goodFrames[^1]] - 1e-9,
                Snr = b.Snr, NoisePpt = s.SigmaW * 1000, IsTarget = s.IsTarget,
                Jd = goodFrames.Select(f => jd[f]).ToArray(),
                Flux = goodFrames.Select(f => 1 + s.Det[f]).ToArray(),
                RawFlux = goodFrames.Select(f => s.Rel[f]).ToArray(),
                PixelX = s.RefX, PixelY = s.RefY, VsxName = s.Vsx,
            };
            VetSystematics(c, s, b, searchable, frames, goodFrames, medFwhm, medT);
            if (CentroidShift(s, b, jd, goodFrames, fieldCx, fieldCy, cenStars) is { } cs)
            {
                // pixel shift → arcsec east / north through the reference frame's CD matrix
                c.CentroidEastArcsec  =  (wcs0.Cd11 * cs.Dx + wcs0.Cd12 * cs.Dy) * 3600;   // ξ increases toward east
                c.CentroidNorthArcsec =  (wcs0.Cd21 * cs.Dx + wcs0.Cd22 * cs.Dy) * 3600;
                c.CentroidSigma = cs.Sigma;
            }
            var brk = breaks.FirstOrDefault(k => k.Jd >= b.T0 - 0.25 / 24 && k.Jd <= b.T1 + 0.25 / 24);
            if (brk.Why is not null)
                c.Flags.Add($"Dip starts or ends at a setup change ({brk.Why}, {FromJd(brk.Jd):HH:mm} UT) — may be a step, not a dip");
            if (s.MinEdgePx < medApR + 25) c.Flags.Add("Close to the frame edge in some frames");
            if (s.GaiaVariable) c.Flags.Add("Gaia flags this star as variable");
            if (s.Vsx is not null) c.Flags.Add($"Known variable: {s.Vsx}");
            double outVar = OutOfDipRedNoise(s, jd, b);
            double typical = Median(searchable.Where(o => Math.Abs(o.G - s.G) < 0.5).Select(o => o.SigmaR1h));
            if (outVar > 3 * Math.Max(double.IsFinite(typical) ? typical : 0, 0.0005))
                c.Flags.Add("Varies outside the dip too (hour-scale wander) — may be a variable star");
            if (c.StartsAtFirstFrame || c.EndsAtLastFrame) c.Flags.Add("Dip runs off the start or end of the night (partial)");
            if (s.IsTarget) c.Flags.Insert(0, "Your target");
            candidates.Add(c);
        }

        await VetCatalogsAsync(candidates, cRa, cDec, radiusDeg, medApR * scaleArcsec, log, ct);
        foreach (var c in candidates) FlagCentroidShift(c);

        foreach (var c in candidates) c.Status = StatusFor(c);
        candidates = candidates.OrderBy(c => c.IsTarget ? 0 : 1)
                               .ThenBy(c => StatusOrder(c.Status))
                               .ThenByDescending(c => c.Snr).ToList();
        for (int i = 0; i < candidates.Count; i++) candidates[i].Rank = i + 1;

        int nClean = candidates.Count(c => c.Status == "Candidate");
        Log(log, $"Result: {candidates.Count(c => !c.IsTarget)} dip(s) at SNR ≥ {opt.MinSnr:F1}, {nClean} with no warning flags  ({sw.Elapsed.TotalSeconds:F0} s)");
        var tgt = candidates.FirstOrDefault(c => c.IsTarget);
        if (tgt is not null)
            Log(log, $"Sanity check — your target: depth {tgt.DepthFrac * 100:F2}%  duration {tgt.DurationH:F2} h  SNR {tgt.Snr:F1}");

        // ── 9. Output ─────────────────────────────────────────────────────────
        string outDir = opt.OutputDirOverride ?? Path.Combine(
            string.IsNullOrWhiteSpace(opt.SaveDir) ? opt.LightsDir : opt.SaveDir, "FieldScan");
        try
        {
            Directory.CreateDirectory(outDir);
            WriteCandidatesCsv(Path.Combine(outDir, "field_scan_candidates.csv"), candidates);
            WriteLightCurvesCsv(Path.Combine(outDir, "field_scan_lightcurves.csv"), candidates);
            WriteStarsCsv(Path.Combine(outDir, "field_scan_all_stars.csv"), stars, jd, goodFrames);
            Log(log, $"Saved: {outDir}");
        }
        catch (Exception ex) { Log(log, $"⚠  Could not write the Field Scan files: {ex.Message}"); }

        SessionLogService.Write($"[FieldScan] Done in {sw.Elapsed.TotalSeconds:F1}s: {goodFrames.Count} frames, {searchable.Count} stars searched, {candidates.Count} rows");
        return new Result
        {
            Success = true,
            Message = $"{candidates.Count(c => !c.IsTarget)} dip(s) found, {nClean} with no warning flags.",
            Candidates = candidates,
            FramesFound = framesFound, FramesUsed = goodFrames.Count,
            StarsInField = nS, StarsSearched = searchable.Count, ReferenceStars = refs.Count,
            Calibration = calText, OutputDir = outDir,
            ReferenceImage = refImage, ApertureRadiusPx = medApR, PixelScaleArcsec = scaleArcsec,
            NoiseFloorPpt = noiseFloor,
            Breaks = breaks.Select(b => (b.Jd, b.Why)).ToList(),
        };
    }

    // ── Calibration ───────────────────────────────────────────────────────────

    private sealed record Masters(float[]? Bias, float[]? Dark, float[]? Flat);

    /// <summary>EXOTIC's master frames (pre-release writes them into the save folder and the
    /// lights folder; TransitLab moves the lights-folder copies to _exotic_masters before the
    /// next run), or none when the frames are already calibrated.</summary>
    private static Masters? LoadCalibration(Options opt, FitsHeaderService.FitsHeader firstHdr, string firstPath,
        int w, int h, out string text, out string? error)
    {
        error = null;
        var dirs = new[] { opt.SaveDir, opt.LightsDir, Path.Combine(opt.LightsDir, "_exotic_masters") }
            .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)).ToList();
        foreach (var dir in dirs)
        {
            string? Find(string name) => Directory.GetFiles(dir)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
            var bias = Find("MasterBias.fits"); var dark = Find("MasterDark.fits"); var flat = Find("MasterFlat.fits");
            if (bias is null && dark is null && flat is null) continue;

            float[]? Load(string? p, string kind)
            {
                if (p is null) return null;
                var img = FitsImageService.Load(p);
                if (img.Width != w || img.Height != h)
                    throw new InvalidDataException($"EXOTIC's {kind} ({img.Width}×{img.Height}) doesn't match the lights ({w}×{h}).");
                return img.Pixels;
            }
            try
            {
                var m = new Masters(Load(bias, "MasterBias"), Load(dark, "MasterDark"), Load(flat, "MasterFlat"));
                var parts = new List<string>();
                if (m.Bias is not null) parts.Add("bias");
                if (m.Dark is not null) parts.Add(m.Bias is not null ? "dark (scaled by exposure, as EXOTIC does)" : "dark");
                if (m.Flat is not null) parts.Add("flat");
                text = $"EXOTIC's master {string.Join(" + ", parts)} from {Path.GetFileName(dir.TrimEnd('\\', '/'))}";
                return m;
            }
            catch (Exception ex) { error = ex.Message; text = ""; return null; }
        }

        if (opt.AssumeCalibrated || LooksCalibrated(firstHdr, firstPath))
        {
            text = opt.AssumeCalibrated ? "none — frames marked as already calibrated" : "none — frames are already calibrated (header/file name)";
            return null;
        }
        text = "";
        error = "No calibration found. Field Scan uses the master frames EXOTIC wrote during your run (MasterDark/Flat/Bias.fits — the " +
                "pre-release EXOTIC writes these; the Stable 4.3.1 build does not), or frames that are already calibrated. " +
                "Run EXOTIC (pre-release) with your calibration folders first, or tick \"Frames are already calibrated\" if they are.";
        return null;
    }

    internal static bool LooksCalibrated(FitsHeaderService.FitsHeader hdr, string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (Regex.IsMatch(name, @"(^|[_\-\s])cal(ibrated)?($|[_\-\s])", RegexOptions.IgnoreCase)) return true;
        foreach (var k in new[] { "SUBDARK", "CALSTAT", "DARKFILE", "FLATFILE", "FLATCOR", "DARKCOR", "BIASCOR", "CALIBRAT", "DARKSUB", "FLATFLD" })
            if (!string.IsNullOrWhiteSpace(hdr.Get(k))) return true;
        return false;
    }

    /// <summary>Same arithmetic as EXOTIC's apply_cals.</summary>
    private static float[] ApplyCalibration(float[] raw, Masters? m, double expTime)
    {
        var o = new float[raw.Length];
        if (m is null) { Array.Copy(raw, o, raw.Length); return o; }
        bool hasD = m.Dark is not null, hasB = m.Bias is not null, hasF = m.Flat is not null;
        float exp = (float)expTime;
        for (int i = 0; i < raw.Length; i++)
        {
            float v = raw[i];
            if (hasD && hasB) v = v - m.Bias![i] - m.Dark![i] * exp;
            else if (hasD)    v -= m.Dark![i];
            else if (hasB)    v -= m.Bias![i];
            if (hasF) { float fl = m.Flat![i]; v /= fl == 0 ? 1f : fl; }
            o[i] = v;
        }
        return o;
    }

    // ── Photometry ────────────────────────────────────────────────────────────

    private static void MeasureFrame(Frame fr, int f, float[,] img, float[] raw, int w, int h,
        List<Star> stars, List<Star> guide, double satAdu, double gain, double? apFactor, bool checkFlatTop, out double apR)
    {
        apR = 0;
        var wcs = fr.Wcs!;
        // a) Centroid offset (catalogue → image) and FWHM from bright stars
        var (fwhm, offX, offY, nPsf) = GuideStats(img, wcs, w, h, guide, satAdu, gain);
        if (fwhm <= 0 || nPsf < 3) { fr.Good = false; fr.Why = "no measurable stars"; return; }
        fr.Fwhm = fwhm;
        // Undersampled stars (FWHM under 5 px, e.g. MicroObservatory) are measured in a tight
        // 1.5×FWHM aperture: crowding and sky noise dominate. Well-sampled stars (e.g. a C11 with
        // a reducer) get 2.5×FWHM, which tolerates star shapes that change across the field and
        // with refocusing (tested on both: 2026-12-13).
        double factor = apFactor ?? 1.5;
        apR = Math.Clamp(factor * fwhm, 2.5, 40.0);
        double rIn = apR + 4, rOut = rIn + 6;

        var buf = new float[(int)(Math.PI * (rOut + 2) * (rOut + 2)) + 64];
        foreach (var s in stars)
        {
            var (x, y) = SkyToPix(wcs, s.RaObs, s.DecObs);
            double xc = x - 1 + offX, yc = y - 1 + offY;   // 0-based array coordinates
            double edge = Math.Min(Math.Min(xc, yc), Math.Min(w - 1 - xc, h - 1 - yc));
            lock (s) s.MinEdgePx = Math.Min(s.MinEdgePx, edge);
            if (edge < rOut + 2) continue;
            var ph = Aperture(img, raw, w, xc, yc, apR, rIn, rOut, gain, buf, fwhm, checkFlatTop);
            if (ph is null) continue;
            s.F[f] = ph.Value.Flux;
            s.E[f] = ph.Value.Err;
            s.Cx[f] = ph.Value.Dx;
            s.Cy[f] = ph.Value.Dy;
            if (ph.Value.RawPeak > 0.9 * satAdu || ph.Value.FlatTop) s.Sat[f] = true;
        }
        fr.Good = true;
    }

    /// <summary>Median FWHM and catalogue→image centroid offset from the bright guide stars.</summary>
    private static (double Fwhm, double OffX, double OffY, int N) GuideStats(float[,] img, WcsService.WcsInfo wcs,
        int w, int h, List<Star> guide, double satAdu, double gain)
    {
        var dxs = new List<double>(); var dys = new List<double>(); var psfs = new List<PsfService.PsfResult>();
        foreach (var s in guide)
        {
            var (x, y) = SkyToPix(wcs, s.RaObs, s.DecObs);
            if (x < 25 || y < 25 || x > w - 25 || y > h - 25) continue;
            var c = Centroid(img, x - 1, y - 1, 6);
            if (c is null) continue;
            dxs.Add(c.Value.X - (x - 1)); dys.Add(c.Value.Y - (y - 1));
            var psf = PsfService.Measure(img, (int)Math.Round(c.Value.X), (int)Math.Round(c.Value.Y), satAdu, gain);
            if (psf.Success) psfs.Add(psf);
        }
        return (PsfService.MedianFwhm(psfs), dxs.Count >= 3 ? Median(dxs) : 0, dys.Count >= 3 ? Median(dys) : 0, psfs.Count);
    }

    private static (double X, double Y)? Centroid(float[,] img, double x0, double y0, int rad)
    {
        int rows = img.GetLength(0), cols = img.GetLength(1);
        int ix = (int)Math.Round(x0), iy = (int)Math.Round(y0);
        if (ix < rad + 12 || iy < rad + 12 || ix >= cols - rad - 12 || iy >= rows - rad - 12) return null;
        // local sky from a ring 10–14 px
        var ring = new List<float>();
        for (int dy = -14; dy <= 14; dy++)
            for (int dx = -14; dx <= 14; dx++)
            {
                int r2 = dx * dx + dy * dy;
                if (r2 >= 100 && r2 <= 196) ring.Add(img[iy + dy, ix + dx]);
            }
        ring.Sort();
        double sky = ring[ring.Count / 2];
        double sd = 1.4826 * ring.Select(v => Math.Abs(v - sky)).OrderBy(v => v).ElementAt(ring.Count / 2);
        double xc = x0, yc = y0;
        for (int it = 0; it < 3; it++)
        {
            double sw = 0, sx = 0, sy = 0;
            int jx = (int)Math.Round(xc), jy = (int)Math.Round(yc);
            for (int dy = -rad; dy <= rad; dy++)
                for (int dx = -rad; dx <= rad; dx++)
                {
                    if (dx * dx + dy * dy > rad * rad) continue;
                    double v = img[jy + dy, jx + dx] - sky;
                    if (v <= 3 * sd) continue;
                    sw += v; sx += v * (jx + dx); sy += v * (jy + dy);
                }
            if (sw <= 0) return null;
            xc = sx / sw; yc = sy / sw;
            if (Math.Abs(xc - x0) > rad || Math.Abs(yc - y0) > rad) return null;
        }
        return (xc, yc);
    }

    /// <summary>Aperture flux with a 3σ-clipped-mean sky annulus and the Stone error model
    /// (photon + per-pixel sky + sky-level error). Returns null on non-positive flux.</summary>
    /// <param name="checkFlatTop">Also test for a flat-topped (clipped) core: an unclipped star of
    /// this FWHM has only ~0.32σ²+1 pixels within 5% of its peak; a clipped one has many more
    /// (WASP-12 field, ASI183 float frames: clipped G 8–9.4 stars 20–160 pixels, unclipped stars ≤ 5).</param>
    /// <returns>Also the light centre (sky-subtracted, within 1.5 × FWHM) relative to (xc, yc), px.</returns>
    private static (double Flux, double Err, double RawPeak, bool FlatTop, double Dx, double Dy)? Aperture(float[,] img, float[] raw, int w,
        double xc, double yc, double apR, double rIn, double rOut, double gain, float[] buf, double fwhm, bool checkFlatTop)
    {
        int n = 0;
        int ext = (int)Math.Ceiling(rOut) + 1;
        int ix = (int)Math.Round(xc), iy = (int)Math.Round(yc);
        double rIn2 = rIn * rIn, rOut2 = rOut * rOut, ap2 = apR * apR;
        for (int dy = -ext; dy <= ext; dy++)
        {
            int ry = iy + dy;
            double ddy = ry - yc;
            for (int dx = -ext; dx <= ext; dx++)
            {
                int rx = ix + dx;
                double ddx = rx - xc, r2 = ddx * ddx + ddy * ddy;
                if (r2 >= rIn2 && r2 <= rOut2 && n < buf.Length) buf[n++] = img[ry, rx];
            }
        }
        if (n < 12) return null;
        Array.Sort(buf, 0, n);
        double med = buf[n / 2];
        var dev = new double[n];
        for (int i = 0; i < n; i++) dev[i] = Math.Abs(buf[i] - med);
        Array.Sort(dev);
        double sig = 1.4826 * dev[n / 2];
        double lim = Math.Max(3 * sig, 1.0);
        double sum = 0; int kept = 0;
        for (int i = 0; i < n; i++) if (Math.Abs(buf[i] - med) <= lim) { sum += buf[i]; kept++; }
        double sky = kept > 0 ? sum / kept : med;
        if (sig <= 0 && kept > 1)
        {
            double ss = 0;
            for (int i = 0; i < n; i++) if (Math.Abs(buf[i] - med) <= lim) ss += (buf[i] - sky) * (buf[i] - sky);
            sig = Math.Sqrt(ss / kept);
        }

        // Aperture with fractional edge pixels (linear in radius over ±0.5 px)
        double flux = 0, area = 0, rawPeak = 0;
        int e2 = (int)Math.Ceiling(apR) + 1;
        for (int dy = -e2; dy <= e2; dy++)
        {
            int ry = iy + dy;
            double ddy = ry - yc;
            for (int dx = -e2; dx <= e2; dx++)
            {
                int rx = ix + dx;
                double ddx = rx - xc, r = Math.Sqrt(ddx * ddx + ddy * ddy);
                double wgt = Math.Clamp(apR + 0.5 - r, 0, 1);
                if (wgt <= 0) continue;
                flux += wgt * (img[ry, rx] - sky);
                area += wgt;
                if (r <= apR) rawPeak = Math.Max(rawPeak, raw[ry * w + rx]);
            }
        }
        if (!(flux > 0)) return null;
        // Light centre: sky-subtracted first moment inside 1.5 × FWHM (at most the aperture)
        double rc = Math.Min(apR, Math.Max(2.0, 1.5 * fwhm)), rc2 = rc * rc;
        double sw = 0, sx = 0, sy = 0;
        int ec = (int)Math.Ceiling(rc) + 1;
        for (int dy = -ec; dy <= ec; dy++)
            for (int dx = -ec; dx <= ec; dx++)
            {
                double ddx = ix + dx - xc, ddy = iy + dy - yc;
                if (ddx * ddx + ddy * ddy > rc2) continue;
                double v = img[iy + dy, ix + dx] - sky;
                if (v <= 0) continue;
                sw += v; sx += v * ddx; sy += v * ddy;
            }
        double cdx = sw > 0 ? sx / sw : double.NaN, cdy = sw > 0 ? sy / sw : double.NaN;

        bool flatTop = false;
        if (checkFlatTop && fwhm > 0)
        {
            double pk = double.MinValue;
            for (int dy = -e2; dy <= e2; dy++)
                for (int dx = -e2; dx <= e2; dx++)
                {
                    double ddx = ix + dx - xc, ddy = iy + dy - yc;
                    if (ddx * ddx + ddy * ddy <= apR * apR) pk = Math.Max(pk, img[iy + dy, ix + dx]);
                }
            if (pk - sky > 50 * Math.Max(sig, 1e-6))
            {
                double cut = sky + 0.95 * (pk - sky);
                int nTop = 0;
                for (int dy = -e2; dy <= e2; dy++)
                    for (int dx = -e2; dx <= e2; dx++)
                    {
                        double ddx = ix + dx - xc, ddy = iy + dy - yc;
                        if (ddx * ddx + ddy * ddy <= apR * apR && img[iy + dy, ix + dx] >= cut) nTop++;
                    }
                double sgm = fwhm / 2.3548;
                flatTop = nTop >= Math.Max(10, 3 * (0.32 * sgm * sgm + 1));
            }
        }
        double g = Math.Max(0.1, gain);
        double var = flux / g + area * sig * sig + area * area * sig * sig / Math.Max(kept, 1);
        return (flux, Math.Sqrt(Math.Max(var, 1e-12)), rawPeak, flatTop, cdx, cdy);
    }

    // ── Light-centre shift ────────────────────────────────────────────────────

    // A dip on an isolated star leaves its light centre where it was. If other stars share the
    // centroid window, the centre moves away from whichever star dims, so a clear shift during the
    // dip means part of the light is changing more than the rest: often a fainter neighbour that
    // is the real source. Threshold (σ and minimum size) set from real nights.
    internal const double CentroidFlagSigma = 4.0, CentroidFlagMinArcsec = 0.05;

    /// <summary>In-dip minus out-of-dip median light-centre offset (px), with the field-wide
    /// motion removed, and its significance (σ, both axes combined). The σ is measured, not
    /// assumed: the same shift is measured over the same time window for the other stars of
    /// similar brightness, which share the night's flips, refocusing and refraction, and their
    /// spread is the yardstick. (A frame-to-frame error called WASP-12 b's own transit an 8.6σ
    /// shift on a night with a refocus and a meridian flip; tested 2026-12-13.)</summary>
    private static (double Dx, double Dy, double Sigma)? CentroidShift(Star s, Box b, double[] jd, List<int> goodFrames,
        double[] fieldCx, double[] fieldCy, List<Star> others)
    {
        (double, double)? Shift(Star o)
        {
            var ix = new List<double>(); var iy = new List<double>(); var ox = new List<double>(); var oy = new List<double>();
            foreach (int f in goodFrames)
            {
                double cx = o.Cx[f] - fieldCx[f], cy = o.Cy[f] - fieldCy[f];
                if (!double.IsFinite(cx) || !double.IsFinite(cy)) continue;
                if (jd[f] >= b.T0 && jd[f] <= b.T1) { ix.Add(cx); iy.Add(cy); } else { ox.Add(cx); oy.Add(cy); }
            }
            if (ix.Count < 5 || ox.Count < 10) return null;
            return (Median(ix) - Median(ox), Median(iy) - Median(oy));
        }
        var real = Shift(s);
        if (real is null) return null;
        var pool = new List<(double, double)>();
        foreach (double dg in new[] { 1.0, 1.5, 2.5 })
        {
            pool = others.Where(o => !ReferenceEquals(o, s) && Math.Abs(o.G - s.G) <= dg)
                         .Select(Shift).Where(v => v is not null).Select(v => v!.Value).ToList();
            if (pool.Count >= 15) break;
        }
        return CentroidShiftCore(real.Value, pool);
    }

    internal static (double Dx, double Dy, double Sigma)? CentroidShiftCore((double Dx, double Dy) real, List<(double Dx, double Dy)> pool)
    {
        if (pool.Count < 10) return null;
        double mx = Median(pool.Select(p => p.Dx)), my = Median(pool.Select(p => p.Dy));
        double sx = 1.4826 * Median(pool.Select(p => Math.Abs(p.Dx - mx)));
        double sy = 1.4826 * Median(pool.Select(p => Math.Abs(p.Dy - my)));
        if (!(sx > 0) || !(sy > 0)) return null;
        double dx = real.Dx - mx, dy = real.Dy - my;
        return (dx, dy, Math.Sqrt(dx * dx / (sx * sx) + dy * dy / (sy * sy)));
    }

    private static void FlagCentroidShift(Candidate c)
    {
        if (c.CentroidSigma is not { } sig || c.CentroidShiftArcsec is not { } shift) return;
        if (sig < CentroidFlagSigma || shift < CentroidFlagMinArcsec) return;
        double e = c.CentroidEastArcsec!.Value, n = c.CentroidNorthArcsec!.Value;
        // When a neighbour dims, the light centre moves away from it: look for a Gaia neighbour
        // in the opposite direction
        string who = "";
        var nb = c.Neighbours
            .Select(k => (k.Dx, k.Dy, k.G, Sep: Math.Sqrt(k.Dx * k.Dx + k.Dy * k.Dy)))
            .Where(k => k.Sep > 0 && (k.Dx * e + k.Dy * n) / (k.Sep * shift) < -0.7)
            .OrderBy(k => k.G).FirstOrDefault();
        if (nb.Sep > 0) who = $"; the shift points away from a G {nb.G:F1} star {nb.Sep:F0}″ {Compass(nb.Dx, nb.Dy)}, which may be the one dimming";
        c.Flags.Add($"The star's light centre moves {shift:F2}″ {Compass(e, n)} during the dip ({sig:F1}σ) — a nearby star may be the real source{who}");
    }

    private static string Compass(double east, double north)
    {
        double a = (Math.Atan2(east, north) * 180 / Math.PI + 360) % 360;   // 0 = N, 90 = E
        string[] dirs = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];
        return dirs[(int)Math.Round(a / 45) % 8];
    }

    // ── Ensemble ──────────────────────────────────────────────────────────────

    private sealed class RefStar { public Star S = null!; public double[] N = []; public double W; }

    private static List<RefStar> BuildEnsemble(List<Star> cands, int nF, out double[] transparency)
    {
        var refs = cands.Select(s =>
        {
            double m = MedianFinite(s.F);
            double relErr = MedianFinite(s.E.Zip(s.F, (e, f) => e / f).ToArray());
            return new RefStar { S = s, N = s.F.Select(v => v / m).ToArray(), W = 1.0 / Math.Max(relErr * relErr, 1e-8) };
        }).ToList();

        for (int iter = 0; iter < 3 && refs.Count > 3; iter++)
        {
            var rms = refs.Select(r =>
            {
                var rel = Divide(r.N, EnsembleExcluding(refs, r, nF));
                double mm = MedianFinite(rel);
                return RobustSigma(rel.Where(double.IsFinite).Select(v => v / mm - 1));
            }).ToArray();
            double med = Median(rms);
            var keep = new List<RefStar>();
            for (int i = 0; i < refs.Count; i++)
            {
                if (rms[i] > 3 * med) continue;
                refs[i].W = 1.0 / Math.Max(rms[i] * rms[i], 1e-8);
                keep.Add(refs[i]);
            }
            if (keep.Count == refs.Count) { refs = keep; break; }
            refs = keep.Count >= 3 ? keep : refs;
        }

        transparency = new double[nF];
        for (int f = 0; f < nF; f++)
        {
            double sum = 0; int n = 0;
            foreach (var r in refs) if (double.IsFinite(r.N[f])) { sum += r.N[f]; n++; }
            transparency[f] = n >= Math.Max(2, refs.Count / 2) ? sum / n : double.NaN;
        }
        return refs;
    }

    private static double[] EnsembleExcluding(List<RefStar> refs, RefStar? skip, int nF)
    {
        var e = new double[nF];
        int need = Math.Max(2, (refs.Count - 1) / 2);
        for (int f = 0; f < nF; f++)
        {
            double sw = 0, sv = 0; int n = 0;
            foreach (var r in refs)
            {
                if (ReferenceEquals(r, skip)) continue;
                double v = r.N[f];
                if (!double.IsFinite(v)) continue;
                sw += r.W; sv += r.W * v; n++;
            }
            e[f] = n >= need && sw > 0 ? sv / sw : double.NaN;
        }
        return e;
    }

    private static double[] RelativeLightCurve(Star s, List<RefStar> refs, int nF)
    {
        var self = refs.FirstOrDefault(r => ReferenceEquals(r.S, s));
        var ens = EnsembleExcluding(refs, self, nF);
        var rel = Divide(s.F, ens);
        double m = MedianFinite(rel);
        return rel.Select(v => v / m).ToArray();
    }

    private static double[] Divide(double[] a, double[] b)
    {
        var o = new double[a.Length];
        for (int i = 0; i < a.Length; i++) o[i] = double.IsFinite(a[i]) && double.IsFinite(b[i]) && b[i] > 0 ? a[i] / b[i] : double.NaN;
        return o;
    }

    // ── Breaks (meridian flip, re-centring, refocus, long gaps) ──────────────

    private readonly record struct Break(double Jd, string Why);

    /// <summary>Points in the night where the optical setup changed, so each star's level may
    /// step (flat-field and PSF differences): a pier-side change, a pointing jump over 60″ and 50 px, an
    /// autofocus-sized focuser move, or a gap over 30 min.</summary>
    private static List<Break> FindBreaks(List<Frame> frames, List<int> good, int w, int h)
    {
        var o = new List<Break>();
        var dFocus = new List<double>();
        for (int k = 1; k < good.Count; k++)
            if (frames[good[k]].Focus is { } f1 && frames[good[k - 1]].Focus is { } f0 && f1 != f0) dFocus.Add(Math.Abs(f1 - f0));
        double focusStep = dFocus.Count > 0 ? Math.Max(40, 10 * Median(dFocus)) : double.MaxValue;
        for (int k = 1; k < good.Count; k++)
        {
            var a = frames[good[k - 1]]; var b = frames[good[k]];
            var why = new List<string>();
            if (a.PierSide.Length > 0 && b.PierSide.Length > 0 && !a.PierSide.Equals(b.PierSide, StringComparison.OrdinalIgnoreCase))
                why.Add("meridian flip");
            var (ra0, de0) = WcsService.PixelToSky(a.Wcs!, (w + 1) / 2.0, (h + 1) / 2.0);
            var (ra1, de1) = WcsService.PixelToSky(b.Wcs!, (w + 1) / 2.0, (h + 1) / 2.0);
            double jump = SepDeg(ra0, de0, ra1, de1) * 3600;
            double scale = Math.Sqrt(Math.Abs(b.Wcs!.Cd11 * b.Wcs.Cd22 - b.Wcs.Cd12 * b.Wcs.Cd21)) * 3600;
            // A re-centre moves stars to other pixels (other flat-field and PSF): over 60″ AND over
            // 50 px. MicroObservatory re-points ~1′ between frames, but that's only ~13 px there.
            if (jump > 60 && jump / scale > 50) why.Add($"field moved {jump:F0}″");
            if (a.Focus is { } fa && b.Focus is { } fb && Math.Abs(fb - fa) >= focusStep) why.Add("refocus");
            if ((b.Jd - a.Jd) * 24 > 0.5) why.Add($"{(b.Jd - a.Jd) * 24 * 60:F0} min gap");
            if (why.Count > 0) o.Add(new Break(b.Jd, string.Join(", ", why)));
        }
        // Segment index per frame
        int seg = 0, bi = 0;
        foreach (var f in good)
        {
            while (bi < o.Count && frames[f].Jd >= o[bi].Jd) { seg++; bi++; }
            frames[f].Segment = seg;
        }
        return o;
    }

    /// <summary>Divide each segment of a star's light curve by its own median. Segments with fewer
    /// than 15 points are left as they are (too short to set a level).</summary>
    private static void NormalizeSegments(Star s, List<Frame> frames, List<int> good)
    {
        s.Seg = (double[])s.Rel.Clone();
        foreach (var grp in good.GroupBy(f => frames[f].Segment))
        {
            var idx = grp.Where(f => double.IsFinite(s.Rel[f])).ToList();
            if (idx.Count < 15) continue;
            double m = Median(idx.Select(f => s.Rel[f]));
            if (!(m > 0)) continue;
            foreach (var f in idx) s.Seg[f] = s.Rel[f] / m;
        }
    }

    // ── SysRem (Tamuz, Mazeh & Zucker 2005) ──────────────────────────────────

    private static void SysRem(List<Star> all, List<Star> clean, int nF, int components)
    {
        foreach (var s in all) s.Det = (s.Seg.Length > 0 ? s.Seg : s.Rel).Select(v => double.IsFinite(v) ? v - 1 : double.NaN).ToArray();
        if (clean.Count < 8) return;   // too few stars to separate a field trend from a star's own signal

        for (int k = 0; k < components; k++)
        {
            var a = Enumerable.Repeat(1.0, nF).ToArray();
            var c = new Dictionary<Star, double>();
            for (int it = 0; it < 20; it++)
            {
                foreach (var s in clean) c[s] = FitC(s, a);
                for (int f = 0; f < nF; f++)
                {
                    double num = 0, den = 0;
                    foreach (var s in clean)
                    {
                        double r = s.Det[f];
                        if (!double.IsFinite(r)) continue;
                        double wgt = 1.0 / Math.Max(s.SigmaW * s.SigmaW, 1e-10);
                        num += r * c[s] * wgt; den += c[s] * c[s] * wgt;
                    }
                    a[f] = den > 0 ? num / den : 0;
                }
            }
            foreach (var s in all)
            {
                double cs = FitC(s, a);
                for (int f = 0; f < nF; f++) if (double.IsFinite(s.Det[f])) s.Det[f] -= cs * a[f];
            }
        }

        static double FitC(Star s, double[] a)
        {
            double num = 0, den = 0;
            for (int f = 0; f < a.Length; f++)
            {
                double r = s.Det[f];
                if (!double.IsFinite(r)) continue;
                num += r * a[f]; den += a[f] * a[f];
            }
            return den > 0 ? num / den : 0;
        }
    }

    /// <summary>Remove single-frame spikes (cosmic rays, satellites): a point > 5σ from both
    /// neighbours while the neighbours agree with each other. Runs of low points (a real dip) stay.</summary>
    private static void ClipIsolatedOutliers(double[] d)
    {
        var fin = d.Where(double.IsFinite).ToArray();
        if (fin.Length < 10) return;
        double sig = PointToPointSigma(d);
        var idx = Enumerable.Range(0, d.Length).Where(i => double.IsFinite(d[i])).ToList();
        var drop = new List<int>();
        for (int k = 1; k < idx.Count - 1; k++)
        {
            double p = d[idx[k - 1]], v = d[idx[k]], n = d[idx[k + 1]];
            if (Math.Abs(v - (p + n) / 2) > 5 * sig && Math.Abs(p - n) < 2 * sig) drop.Add(idx[k]);
        }
        foreach (var i in drop) d[i] = double.NaN;
    }

    // ── Box search ────────────────────────────────────────────────────────────

    private readonly record struct Box(double T0, double T1, double DurH, double Depth, double Snr, int NIn);

    /// <summary>Best single box dip. Depth and per-segment levels (one per stretch between setup
    /// changes) are fitted together by least squares, so a transit that spans a meridian flip or a
    /// re-centre is still measured against its own baseline on each side:
    ///   δ = (Σₖ nbₖ·meanₖ − Σₖ sbₖ) / Σₖ nbₖ(1 − nbₖ/nₖ),  white variance σ² / Σₖ nbₖ(1 − nbₖ/nₖ)
    /// where nₖ, meanₖ are segment k's point count and mean and nbₖ, sbₖ the count and sum of its
    /// points inside the box.</summary>
    private static Box? BestBox(Star s, double[] jdAll, int[] segAll, double[] durations)
    {
        var idx = Enumerable.Range(0, jdAll.Length).Where(i => double.IsFinite(s.Det[i])).ToArray();
        int n = idx.Length;
        if (n < 20) return null;
        var t = idx.Select(i => jdAll[i]).ToArray();
        var d = idx.Select(i => s.Det[i]).ToArray();
        var g = idx.Select(i => segAll[i]).ToArray();
        int K = g.Max() + 1;
        double sw = s.SigmaW > 0 ? s.SigmaW : PointToPointSigma(d);
        if (!(sw > 0)) return null;

        // Per-segment prefix sums and counts
        var cs = new double[K][]; var cc = new int[K][];
        for (int k = 0; k < K; k++) { cs[k] = new double[n + 1]; cc[k] = new int[n + 1]; }
        for (int i = 0; i < n; i++)
            for (int k = 0; k < K; k++)
            {
                cs[k][i + 1] = cs[k][i] + (g[i] == k ? d[i] : 0);
                cc[k][i + 1] = cc[k][i] + (g[i] == k ? 1 : 0);
            }

        Box? best = null;
        foreach (var durH in durations)
        {
            double dur = durH / 24.0;
            double sr = RedNoise(t, d, sw, dur);
            if (durH == 1.0 || (s.SigmaR1h == 0 && durH > 1.0)) s.SigmaR1h = sr;
            int j = 0;
            for (int i = 0; i < n; i++)
            {
                if (j < i) j = i;
                while (j + 1 < n && t[j + 1] - t[i] <= dur) j++;
                int nIn = j - i + 1;
                if (nIn < 4) continue;
                double num = 0, info = 0; int outSame = 0;
                for (int k = 0; k < K; k++)
                {
                    int nk = cc[k][n]; if (nk == 0) continue;
                    int nb = cc[k][j + 1] - cc[k][i]; if (nb == 0) continue;
                    double sb = cs[k][j + 1] - cs[k][i];
                    num  += nb * (cs[k][n] / nk) - sb;
                    info += nb * (1.0 - (double)nb / nk);
                    outSame += nk - nb;
                }
                if (outSame < Math.Max(8, nIn / 3) || info <= 0) continue;
                double depth = num / info;
                if (depth <= 0) continue;
                double err = Math.Sqrt(sw * sw / info + sr * sr);
                double snr = depth / err;
                if (best is null || snr > best.Value.Snr)
                    best = new Box(t[i], t[j], durH, depth, snr, nIn);
            }
        }
        return best;
    }

    /// <summary>The same segment-aware depth fit for one fixed box (used for vetting).</summary>
    private static (double Depth, double Info) FitFixedBox(double[] det, int[] segAll, IEnumerable<int> frameIdx, Func<int, bool> inBox)
    {
        var bySeg = new Dictionary<int, (int N, double S, int Nb, double Sb)>();
        foreach (var f in frameIdx)
        {
            double v = det[f]; if (!double.IsFinite(v)) continue;
            var e = bySeg.GetValueOrDefault(segAll[f]);
            bool ib = inBox(f);
            bySeg[segAll[f]] = (e.N + 1, e.S + v, e.Nb + (ib ? 1 : 0), e.Sb + (ib ? v : 0));
        }
        double num = 0, info = 0;
        foreach (var e in bySeg.Values)
        {
            if (e.Nb == 0) continue;
            num  += e.Nb * (e.S / e.N) - e.Sb;
            info += e.Nb * (1.0 - (double)e.Nb / e.N);
        }
        return info > 0 ? (num / info, info) : (double.NaN, 0);
    }

    /// <summary>Hour-scale wander of a star's light curve with the dip left out.</summary>
    private static double OutOfDipRedNoise(Star s, double[] jdAll, Box b)
    {
        var idx = Enumerable.Range(0, jdAll.Length)
            .Where(i => double.IsFinite(s.Det[i]) && (jdAll[i] < b.T0 || jdAll[i] > b.T1)).ToArray();
        if (idx.Length < 20) return 0;
        var t = idx.Select(i => jdAll[i]).ToArray();
        var d = idx.Select(i => s.Det[i]).ToArray();
        return RedNoise(t, d, PointToPointSigma(d), 1.0 / 24);
    }

    /// <summary>Red noise at a time-scale: robust scatter of bin means (bins of that width)
    /// minus the white-noise expectation. Robust (MAD) so one bin holding a real dip doesn't
    /// inflate the noise and hide that dip.</summary>
    private static double RedNoise(double[] t, double[] d, double sw, double width)
    {
        var means = new List<double>(); var counts = new List<int>();
        int i = 0;
        while (i < t.Length)
        {
            int j = i; double sum = 0;
            while (j < t.Length && t[j] - t[i] < width) { sum += d[j]; j++; }
            if (j - i >= 2) { means.Add(sum / (j - i)); counts.Add(j - i); }
            i = j;
        }
        if (means.Count < 4) return 0;
        double nBar = counts.Average();
        double rms = RobustSigma(means);
        return Math.Sqrt(Math.Max(0, rms * rms - sw * sw / nBar));
    }

    // ── Vetting ───────────────────────────────────────────────────────────────

    private static void VetSystematics(Candidate c, Star s, Box b, List<Star> searchable, List<Frame> frames,
        List<int> goodFrames, double medFwhm, double medT)
    {
        var inBox = goodFrames.Where(f => frames[f].Jd >= b.T0 && frames[f].Jd <= b.T1).ToList();
        if (inBox.Count == 0) return;
        // Other stars at the same time (same segment-aware fit as the search)
        int nDip = 0, nAll = 0;
        var snrs = new List<double>();
        var segAll = frames.Select(f => f.Segment).ToArray();
        var boxSet = new HashSet<int>(inBox);
        foreach (var o in searchable)
        {
            if (ReferenceEquals(o, s) || o.IsTarget || o.Vsx is not null || !(o.SigmaW > 0)) continue;
            var (dep, info) = FitFixedBox(o.Det, segAll, goodFrames, boxSet.Contains);
            if (!(info > 2) || !double.IsFinite(dep)) continue;
            double snr = dep / (o.SigmaW / Math.Sqrt(info));
            snrs.Add(snr); nAll++;
            if (snr > 3) nDip++;
        }
        if (nAll >= 10)
        {
            double frac = (double)nDip / nAll, med = Median(snrs);
            if (frac >= 0.15 || med >= 1.5)
                c.Flags.Add($"Many stars dim at the same time ({frac * 100:F0}% of field stars) — likely cloud or a bad stretch of frames");
        }
        // Poor frames during the dip
        int poor = inBox.Count(f => frames[f].Transparency < 0.8 * medT || frames[f].Fwhm > 1.4 * medFwhm);
        if (poor >= 0.7 * inBox.Count)
            c.Flags.Add($"{poor} of {inBox.Count} frames in the dip are hazy or blurred — the dip is probably the sky, not the star");
        else if (poor > 0.3 * inBox.Count)
            c.Flags.Add($"{poor} of {inBox.Count} frames in the dip are hazy or blurred");
    }

    private static async Task VetCatalogsAsync(List<Candidate> cands, double cRa, double cDec, double radiusDeg,
        double apertureArcsec, IProgress<string>? log, CancellationToken ct)
    {
        if (cands.Count == 0) return;

        // Gaia neighbours (to G 19) inside or next to the aperture
        double nbRadius = Math.Clamp(apertureArcsec * 2, 10, 60);
        try
        {
            var circles = string.Join(" OR ", cands.Select(c => FormattableString.Invariant(
                $"CONTAINS(POINT('ICRS', ra, dec), CIRCLE('ICRS', {c.Ra:F6}, {c.Dec:F6}, {nbRadius / 3600.0:F6})) = 1")));
            string adql = FormattableString.Invariant($"""
                SELECT source_id, ra, dec, phot_g_mean_mag FROM gaiadr3.gaia_source
                WHERE ({circles}) AND phot_g_mean_mag < 19
                """);
            var csv = await GaiaTapService.QueryAsync(adql, 5000, "Field Scan neighbours", ct);
            var rows = ParseCsv(csv);
            foreach (var c in cands)
            {
                foreach (var r in rows)
                {
                    if (r.Get("source_id") == c.GaiaId) continue;
                    double ra = r.D("ra"), dec = r.D("dec"), g = r.D("phot_g_mean_mag");
                    if (!double.IsFinite(ra) || !double.IsFinite(g)) continue;
                    double sep = SepDeg(ra, dec, c.Ra, c.Dec) * 3600;
                    if (sep > nbRadius) continue;
                    double dx = (ra - c.Ra) * Math.Cos(c.Dec * Math.PI / 180) * 3600, dy = (dec - c.Dec) * 3600;
                    c.Neighbours.Add((dx, dy, g));
                    // Could the neighbour alone produce the dip? It must dim by depth·(F_star+F_nb)/F_nb.
                    double ratio = Math.Pow(10, -0.4 * (g - c.G));
                    double need = c.DepthFrac * (1 + ratio) / ratio;
                    bool inside = sep <= apertureArcsec;
                    bool near   = sep <= apertureArcsec + 8;
                    if ((inside || near) && need <= 0.9)
                        c.Flags.Add(inside
                            ? $"Gaia neighbour G {g:F1} {sep:F0}″ away is inside the aperture — it could be the real source if it dims by {need * 100:F0}%"
                            : $"Gaia neighbour G {g:F1} {sep:F0}″ away, just outside the aperture — could leak in");
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log(log, $"⚠  Gaia neighbour check failed ({ex.Message})."); foreach (var c in cands) c.Flags.Add("Neighbour check unavailable"); }

        // Stellar radius (Gaia GSP-Phot) for the implied planet radius
        try
        {
            var ids = string.Join(",", cands.Select(c => c.GaiaId).Where(id => Regex.IsMatch(id, @"^\d+$")));
            if (ids.Length > 0)
            {
                var csv = await GaiaTapService.QueryAsync(
                    $"SELECT source_id, radius_gspphot FROM gaiadr3.astrophysical_parameters WHERE source_id IN ({ids})",
                    500, "Field Scan stellar radii", ct);
                var byId = ParseCsv(csv).ToDictionary(r => r.Get("source_id"), r => r.D("radius_gspphot"));
                foreach (var c in cands)
                    if (byId.TryGetValue(c.GaiaId, out var r) && r > 0) c.StarRadiusRsun = r;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log(log, $"⚠  Gaia stellar radii unavailable ({ex.Message}); implied radius not shown."); }

        foreach (var c in cands)
        {
            if (c.PlanetRadiusEarth is { } rp && rp > 25)
                c.Flags.Add($"Implied companion radius {rp:F0} R⊕ is too large for a planet — likely an eclipsing binary");
            else if (c.StarRadiusRsun is null && c.DepthFrac > 0.05)
                c.Flags.Add($"Very deep ({c.DepthFrac * 100:F0}%) — likely an eclipsing binary");
        }

        // NASA Exoplanet Archive (box query; the archive refuses CONTAINS)
        try
        {
            double dRa = radiusDeg / Math.Max(Math.Cos(cDec * Math.PI / 180), 0.05);
            double ra0 = cRa - dRa, ra1 = cRa + dRa;
            string raCond = ra0 < 0 ? FormattableString.Invariant($"(ra >= {ra0 + 360:F5} or ra <= {ra1:F5})")
                          : ra1 >= 360 ? FormattableString.Invariant($"(ra >= {ra0:F5} or ra <= {ra1 - 360:F5})")
                          : FormattableString.Invariant($"ra between {ra0:F5} and {ra1:F5}");
            string q = FormattableString.Invariant($"select pl_name,ra,dec from pscomppars where {raCond} and dec between {cDec - radiusDeg:F5} and {cDec + radiusDeg:F5}");
            var json = await Http.GetStringAsync($"https://exoplanetarchive.ipac.caltech.edu/TAP/sync?query={Uri.EscapeDataString(q)}&format=json", ct);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var planets = doc.RootElement.EnumerateArray()
                .Select(e => (Name: e.GetProperty("pl_name").GetString() ?? "", Ra: e.GetProperty("ra").GetDouble(), Dec: e.GetProperty("dec").GetDouble()))
                .ToList();
            foreach (var c in cands)
            {
                var names = planets.Where(p => SepDeg(p.Ra, p.Dec, c.Ra, c.Dec) * 3600 < 10).Select(p => p.Name).ToList();
                if (names.Count > 0) { c.KnownPlanet = string.Join(", ", names); c.Flags.Add($"Known planet host: {c.KnownPlanet}"); }
            }
            Log(log, $"NASA Exoplanet Archive: {planets.Count} known planet(s) in the field");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log(log, $"⚠  NASA Exoplanet Archive check failed ({ex.Message})."); }

        // ExoFOP TOI list (cached for a day)
        try
        {
            var tois = await LoadToiListAsync(ct);
            foreach (var c in cands)
            {
                var hit = tois.Where(t => Math.Abs(t.Dec - c.Dec) < 0.01 && SepDeg(t.Ra, t.Dec, c.Ra, c.Dec) * 3600 < 10).ToList();
                if (hit.Count == 0) continue;
                c.Toi = string.Join(", ", hit.Select(h => $"TOI-{h.Toi}" + (string.IsNullOrWhiteSpace(h.Disp) ? "" : $" ({h.Disp})")));
                c.Tic = hit[0].Tic;
                c.Flags.Add($"ExoFOP: {c.Toi}");
            }
            Log(log, $"ExoFOP: TOI list checked ({tois.Count} TOIs)");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log(log, $"⚠  ExoFOP TOI check failed ({ex.Message})."); }

        // TESS Input Catalog number for every row (MAST cone search, ~0.4 s each), so each star
        // can be opened on ExoFOP to see its TESS coverage
        var noTic = cands.Where(c => string.IsNullOrEmpty(c.Tic)).ToList();
        if (noTic.Count > 0)
        {
            int found = 0, failed = 0;
            using var gate = new SemaphoreSlim(4);
            await Task.WhenAll(noTic.Select(async c =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var tic = await LookupTicAsync(c.Ra, c.Dec, c.GaiaId, c.G, ct);
                    if (tic is not null) { c.Tic = tic; Interlocked.Increment(ref found); }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { Interlocked.Increment(ref failed); }
                finally { gate.Release(); }
            }));
            Log(log, failed == noTic.Count
                ? "⚠  TESS Input Catalog (MAST) did not answer; TIC numbers not shown."
                : $"TESS Input Catalog: {found} of {noTic.Count} star(s) matched" + (failed > 0 ? $" ({failed} lookups failed)" : ""));
        }
    }

    /// <summary>TIC ID of a Gaia star: the TIC entry within 3.6″ whose Gaia ID matches (TIC 8.2
    /// stores Gaia DR2 IDs, which equal DR3 IDs for most stars), else the nearest within 2″ whose
    /// Gaia G agrees within 0.5 mag.</summary>
    internal static async Task<string?> LookupTicAsync(double ra, double dec, string gaiaId, double g, CancellationToken ct)
    {
        string req = FormattableString.Invariant(
            $$"""{"service":"Mast.Catalogs.Tic.Cone","params":{"ra":{{ra:F6}},"dec":{{dec:F6}},"radius":0.001},"format":"json","pagesize":20,"page":1}""");
        using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("request", req)]);
        using var resp = await Http.PostAsync("https://mast.stsci.edu/api/v0/invoke", content, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("data", out var data)) return null;
        string? best = null; double bestSep = double.MaxValue;
        foreach (var r in data.EnumerateArray())
        {
            string id = r.GetProperty("ID").ToString();
            if (r.TryGetProperty("GAIA", out var ga) && ga.ValueKind == System.Text.Json.JsonValueKind.String && ga.GetString() == gaiaId)
                return id;
            double sep = r.TryGetProperty("dstArcSec", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.Number ? d.GetDouble() : double.MaxValue;
            double gm  = r.TryGetProperty("GAIAmag", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Number ? m.GetDouble() : double.NaN;
            if (sep < 2 && double.IsFinite(gm) && Math.Abs(gm - g) < 0.5 && sep < bestSep) { best = id; bestSep = sep; }
        }
        return best;
    }

    private static async Task<List<(string Toi, string Tic, string Disp, double Ra, double Dec)>> LoadToiListAsync(CancellationToken ct)
    {
        var dir = Path.Combine(ConfigService.AppDataDir, "FieldScan");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "exofop_toi.txt");
        if (!File.Exists(file) || DateTime.Now - File.GetLastWriteTime(file) > TimeSpan.FromDays(1))
        {
            try
            {
                var txt = await Http.GetStringAsync("https://exofop.ipac.caltech.edu/tess/download_toi.php?sort=toi&output=pipe", ct);
                if (txt.StartsWith("TIC ID|", StringComparison.Ordinal)) await File.WriteAllTextAsync(file, txt, ct);
            }
            catch when (File.Exists(file)) { /* use the older copy */ }
        }
        var lines = await File.ReadAllLinesAsync(file, ct);
        var hdr = lines[0].Split('|').ToList();
        int iTic = hdr.IndexOf("TIC ID"), iToi = hdr.IndexOf("TOI"), iDisp = hdr.IndexOf("TFOPWG Disposition"),
            iRa = hdr.IndexOf("RA"), iDec = hdr.IndexOf("Dec");
        var o = new List<(string, string, string, double, double)>();
        foreach (var l in lines.Skip(1))
        {
            var c = l.Split('|');
            if (c.Length <= Math.Max(iRa, iDec)) continue;
            if (!TryHms(c[iRa], 15, out double ra) || !TryHms(c[iDec], 1, out double dec)) continue;
            o.Add((c[iToi], c[iTic], iDisp >= 0 ? c[iDisp] : "", ra, dec));
        }
        return o;
    }

    private static string StatusFor(Candidate c)
    {
        bool Has(string s) => c.Flags.Any(f => f.Contains(s, StringComparison.OrdinalIgnoreCase));
        if (c.IsTarget) return "Your target";
        if (c.KnownPlanet is not null) return "Known planet";
        if (c.Toi is not null) return "TOI";
        if (c.VsxName is not null) return "Known variable";
        if (Has("Many stars dim") || Has("probably the sky")) return "Likely systematics";
        if (Has("setup change")) return "Check (setup change)";
        if (Has("hazy or blurred")) return "Check (poor frames)";
        if (Has("eclipsing binary")) return "Likely eclipsing binary";
        if (Has("inside the aperture") || Has("could leak in") || Has("light centre moves")) return "Possible blend";
        if (Has("Gaia flags this star") || Has("Varies outside the dip")) return "Variable star?";
        if (Has("frame edge")) return "Check (edge)";
        return "Candidate";
    }

    private static int StatusOrder(string s) => s switch
    {
        "Candidate" => 0, "TOI" => 1, "Known planet" => 2, "Likely eclipsing binary" => 3, "Possible blend" => 4,
        "Check (edge)" => 5, "Check (poor frames)" => 5, "Check (setup change)" => 5, "Variable star?" => 6, "Known variable" => 7, "Likely systematics" => 8, _ => 9,
    };

    // ── Output files ──────────────────────────────────────────────────────────

    private static void WriteCandidatesCsv(string path, List<Candidate> cands)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("rank,status,gaia_dr3_id,tic_id,ra_deg,dec_deg,g_mag,bp_rp,depth_ppt,duration_h,start_jd_utc,mid_jd_utc,end_jd_utc,snr,scatter_ppt,centroid_shift_east_arcsec,centroid_shift_north_arcsec,centroid_shift_sigma,star_radius_rsun,implied_radius_rearth,vsx,known_planet,toi,flags");
        foreach (var c in cands)
            sb.AppendLine(string.Join(",",
                c.Rank.ToString(inv), Q(c.Status), c.GaiaId, c.Tic ?? "", c.Ra.ToString("F6", inv), c.Dec.ToString("F6", inv),
                c.G.ToString("F3", inv), c.BpRp?.ToString("F3", inv) ?? "", (c.DepthFrac * 1000).ToString("F2", inv),
                c.DurationH.ToString("F2", inv), c.StartJd.ToString("F5", inv), c.MidJd.ToString("F5", inv), c.EndJd.ToString("F5", inv),
                c.Snr.ToString("F1", inv), c.NoisePpt.ToString("F2", inv),
                c.CentroidEastArcsec?.ToString("F3", inv) ?? "", c.CentroidNorthArcsec?.ToString("F3", inv) ?? "", c.CentroidSigma?.ToString("F1", inv) ?? "",
                c.StarRadiusRsun?.ToString("F2", inv) ?? "",
                c.PlanetRadiusEarth?.ToString("F1", inv) ?? "", Q(c.VsxName ?? ""), Q(c.KnownPlanet ?? ""), Q(c.Toi ?? ""),
                Q(string.Join("; ", c.Flags))));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteLightCurvesCsv(string path, List<Candidate> cands)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("rank,gaia_dr3_id,jd_utc_mid,rel_flux_detrended,rel_flux_ensemble");
        foreach (var c in cands)
            for (int i = 0; i < c.Jd.Length; i++)
                sb.AppendLine(FormattableString.Invariant($"{c.Rank},{c.GaiaId},{c.Jd[i]:F6},{Fmt(c.Flux[i])},{Fmt(c.RawFlux[i])}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        static string Fmt(double v) => double.IsFinite(v) ? v.ToString("F6", CultureInfo.InvariantCulture) : "";
    }

    private static void WriteStarsCsv(string path, List<Star> stars, double[] jd, List<int> good)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("gaia_dr3_id,ra_deg,dec_deg,g_mag,searched,skip_reason,scatter_ppt,red_noise_1h_ppt,vsx");
        foreach (var s in stars.OrderBy(s => s.G))
            sb.AppendLine(string.Join(",", s.Id, s.Ra.ToString("F6", inv), s.Dec.ToString("F6", inv), s.G.ToString("F3", inv),
                s.Searchable ? "yes" : "no", Q(s.SkipReason), s.Searchable ? (s.SigmaW * 1000).ToString("F2", inv) : "",
                s.Searchable ? (s.SigmaR1h * 1000).ToString("F2", inv) : "", Q(s.Vsx ?? "")));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static string Q(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    // ── Gaia field query ──────────────────────────────────────────────────────

    private static async Task<List<Star>> QueryFieldAsync(double ra, double dec, double radiusDeg, double magLimit,
        IProgress<string>? log, CancellationToken ct)
    {
        string adql = FormattableString.Invariant($"""
            SELECT source_id, ra, dec, phot_g_mean_mag, bp_rp, ruwe, phot_variable_flag, pmra, pmdec, ref_epoch
            FROM gaiadr3.gaia_source
            WHERE CONTAINS(POINT('ICRS', ra, dec), CIRCLE('ICRS', {ra:F2}, {dec:F2}, {radiusDeg:F3})) = 1
            AND phot_g_mean_mag < {magLimit:F1}
            ORDER BY phot_g_mean_mag ASC
            """);
        var csv = await GaiaTapService.QueryAsync(adql, 20000, "Field Scan field", ct,
            new Progress<string>(m => Log(log, m)));
        var o = new List<Star>();
        foreach (var r in ParseCsv(csv))
        {
            double sRa = r.D("ra"), sDec = r.D("dec"), g = r.D("phot_g_mean_mag");
            if (!double.IsFinite(sRa) || !double.IsFinite(sDec) || !double.IsFinite(g)) continue;
            string vf = r.Get("phot_variable_flag");
            var s = new Star
            {
                Id = r.Get("source_id"), Ra = sRa, Dec = sDec, G = g,
                BpRp = NullIfNaN(r.D("bp_rp")), Ruwe = NullIfNaN(r.D("ruwe")),
                GaiaVariable = vf.Contains("VARIABLE", StringComparison.OrdinalIgnoreCase) && !vf.Contains("NOT_AVAILABLE", StringComparison.OrdinalIgnoreCase),
            };
            s.PmRa = NullIfNaN(r.D("pmra")); s.PmDec = NullIfNaN(r.D("pmdec")); s.PmEpoch = NullIfNaN(r.D("ref_epoch"));
            o.Add(s);
        }
        return o;
    }

    private sealed class Row
    {
        private readonly Dictionary<string, string> _v;
        public Row(Dictionary<string, string> v) => _v = v;
        public string Get(string k) => _v.TryGetValue(k, out var s) ? s : "";
        public double D(string k) => double.TryParse(Get(k), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN;
    }

    private static List<Row> ParseCsv(string csv)
    {
        var lines = csv.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        var o = new List<Row>();
        if (lines.Count < 2) return o;
        var hdr = SplitCsv(lines[0]).Select(h => h.Trim().ToLowerInvariant()).ToList();
        foreach (var l in lines.Skip(1))
        {
            var c = SplitCsv(l);
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < hdr.Count && i < c.Count; i++) d[hdr[i]] = c[i].Trim();
            o.Add(new Row(d));
        }
        return o;
    }

    private static List<string> SplitCsv(string line)
    {
        var o = new List<string>(); var sb = new StringBuilder(); bool q = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (q) { if (ch == '"') { if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else q = false; } else sb.Append(ch); }
            else if (ch == '"') q = true;
            else if (ch == ',') { o.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        o.Add(sb.ToString());
        return o;
    }

    // ── Time ──────────────────────────────────────────────────────────────────

    /// <summary>Mid-exposure JD (UTC). Prefers DATE-OBS (+ EXPTIME/2), honouring a time-zone offset
    /// such as MicroObservatory's "…-0700"; falls back to MJD-OBS, then JD.</summary>
    internal static double? FrameMidJd(FitsHeaderService.FitsHeader hdr, double exp)
    {
        string s = hdr.Get("DATE-OBS").Trim();
        if (s.Length == 10)
        {
            string tm = hdr.Get("TIME-OBS").Trim();
            if (tm.Length == 0) tm = hdr.Get("UT").Trim();
            if (tm.Length > 0) s = s + "T" + tm;
        }
        if (s.Length >= 10)
        {
            s = Regex.Replace(s, @"([+-]\d{2})(\d{2})$", "$1:$2");
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
                return ToJd(dto.UtcDateTime) + exp / 2.0 / 86400.0;
        }
        if (hdr.GetDouble("MJD-OBS") is { } mjd) return mjd + 2400000.5 + exp / 2.0 / 86400.0;
        if (hdr.GetDouble("JD") is { } j && j > 2400000) return j + exp / 2.0 / 86400.0;
        return null;
    }

    internal static double ToJd(DateTime utc) => utc.ToOADate() + 2415018.5;
    internal static DateTime FromJd(double jd) => DateTime.FromOADate(jd - 2415018.5);
    private static double JdToYear(double jd) => 2000.0 + (jd - 2451545.0) / 365.25;

    // ── Small helpers ─────────────────────────────────────────────────────────

    private static bool HasCelestialWcs(FitsHeaderService.FitsHeader hdr) =>
        hdr.Get("CTYPE1").StartsWith("RA", StringComparison.OrdinalIgnoreCase);

    private static (double X, double Y) SkyToPix(WcsService.WcsInfo wcs, double ra, double dec)
    {
        double a0 = wcs.Crval1 * Math.PI / 180, d0 = wcs.Crval2 * Math.PI / 180;
        double a = ra * Math.PI / 180, d = dec * Math.PI / 180;
        double den = Math.Sin(d0) * Math.Sin(d) + Math.Cos(d0) * Math.Cos(d) * Math.Cos(a - a0);
        if (Math.Abs(den) < 1e-10) return (double.NaN, double.NaN);
        double xi  = 180 / Math.PI * Math.Cos(d) * Math.Sin(a - a0) / den;
        double eta = 180 / Math.PI * (Math.Cos(d0) * Math.Sin(d) - Math.Sin(d0) * Math.Cos(d) * Math.Cos(a - a0)) / den;
        double det = wcs.Cd11 * wcs.Cd22 - wcs.Cd12 * wcs.Cd21;
        if (Math.Abs(det) < 1e-20) return (double.NaN, double.NaN);
        double dx = (wcs.Cd22 * xi - wcs.Cd12 * eta) / det;
        double dy = (-wcs.Cd21 * xi + wcs.Cd11 * eta) / det;
        return (dx + wcs.Crpix1, dy + wcs.Crpix2);
    }

    internal static double SepDeg(double ra1, double dec1, double ra2, double dec2)
    {
        double r = Math.PI / 180;
        double a = Math.Sin((dec2 - dec1) * r / 2), b = Math.Sin((ra2 - ra1) * r / 2);
        double h = a * a + Math.Cos(dec1 * r) * Math.Cos(dec2 * r) * b * b;
        return 2 * Math.Asin(Math.Min(1, Math.Sqrt(h))) / r;
    }

    private static bool TryHms(string s, double unit, out double deg)
    {
        deg = double.NaN;
        var p = s.Trim().Split(':');
        if (p.Length != 3) return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out deg);
        bool neg = p[0].TrimStart().StartsWith('-');
        if (!double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ||
            !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ||
            !double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var c)) return false;
        deg = (Math.Abs(a) + b / 60 + c / 3600) * unit * (neg ? -1 : 1);
        return true;
    }

    private static bool IsMasterName(string name) =>
        name.Equals("MasterBias.fits", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("MasterDark.fits", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("MasterFlat.fits", StringComparison.OrdinalIgnoreCase);

    private static string Norm(string p) { try { return Path.GetFullPath(p); } catch { return p; } }

    private static double? NullIfNaN(double v) => double.IsFinite(v) ? v : null;

    internal static double Median(IEnumerable<double> v)
    {
        var a = v.Where(double.IsFinite).OrderBy(x => x).ToArray();
        if (a.Length == 0) return double.NaN;
        return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
    }

    private static double MedianFinite(double[] v) => Median(v);

    /// <summary>White scatter from successive differences (1.4826·MAD(Δ)/√2): unlike the scatter
    /// about the median, a dip lasting a large part of the night doesn't inflate it.</summary>
    internal static double PointToPointSigma(double[] v)
    {
        var fin = v.Where(double.IsFinite).ToArray();
        if (fin.Length < 4) return double.NaN;
        var diffs = new double[fin.Length - 1];
        for (int i = 1; i < fin.Length; i++) diffs[i - 1] = fin[i] - fin[i - 1];
        return 1.4826 * Median(diffs.Select(Math.Abs)) / Math.Sqrt(2);
    }

    internal static double RobustSigma(IEnumerable<double> v)
    {
        var a = v.Where(double.IsFinite).ToArray();
        if (a.Length < 3) return double.NaN;
        double m = Median(a);
        return 1.4826 * Median(a.Select(x => Math.Abs(x - m)));
    }

    private static void Log(IProgress<string>? log, string msg)
    {
        log?.Report(msg);
        SessionLogService.Write($"[FieldScan] {msg}");
    }
}
