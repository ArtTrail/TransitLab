using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// "Debayer color-camera frames with: EXOTIC" (Settings → Advanced). TransitLab still debayers
/// its own working copies (Debayered\ folders) for frame scan, plate solve, comp-star selection
/// and image display. For the EXOTIC run only, this points EXOTIC at the original raw frames and
/// sets Demosaic Format / Demosaic Output = green, so EXOTIC calibrates on the raw sensor grid and
/// then debayers. Full-resolution green keeps the same pixel grid as TransitLab's own debayered
/// copies, so the target/comp pixel coordinates still apply.
///
/// Both EXOTIC 4.3.1 and the 4.3.2 pre-release read the same "Demosaic Format"/"Demosaic Output"
/// inits keys and apply darks/bias/flats before demosaicing (checked in both sources), so this
/// needs no version gate. The default (TransitLab) leaves inits.json exactly as before.
///
/// The raw lights carry no plate solution (TransitLab wrote it into the debayered copies), so the
/// lights EXOTIC sees are staged per run in a temporary folder beside the raw files: each staged
/// file is the raw frame plus the WCS cards from its debayered twin. Originals are never modified,
/// and the staged folder is deleted when the run ends.
/// </summary>
public static class ExoticDebayerService
{
    public const string StagingFolderName = "TransitLab_RawForExotic";
    private const string DebayeredFolderName = "Debayered";
    private static readonly string[] ValidPatterns = ["RGGB", "BGGR", "GRBG", "GBRG"];
    private static readonly string[] FitsExtensions = [".fits", ".fit", ".fts", ".fz"];

    public record Plan(string StagedLightsDir, string RawLightsDir,
                       string? RawDarksDir, string? RawFlatsDir, string? RawBiasDir, string Pattern);

    /// <summary>The raw folder a TransitLab "Debayered" folder was made from, or null when
    /// <paramref name="dir"/> isn't one (or its parent no longer holds raw color frames).</summary>
    public static string? RawSourceFor(string? dir, out string pattern)
    {
        pattern = "";
        if (string.IsNullOrWhiteSpace(dir)) return null;
        var trimmed = dir.TrimEnd('\\', '/');
        if (!string.Equals(Path.GetFileName(trimmed), DebayeredFolderName, StringComparison.OrdinalIgnoreCase))
            return null;
        var parent = Path.GetDirectoryName(trimmed);
        if (parent is null) return null;
        var det = DebayerService.Detect(parent);
        if (!det.IsOsc) return null;
        pattern = det.BayerPattern.Trim().ToUpperInvariant();
        return parent;
    }

    /// <summary>
    /// Builds the plan and stages the lights. Returns (null, reason) when this run can't use
    /// EXOTIC debayering — the caller then runs with TransitLab's debayered frames as usual.
    /// <paramref name="excludedPaths"/> are lights the user excluded; they are not staged.
    /// </summary>
    public static async Task<(Plan? Plan, string Reason)> PrepareAsync(
        string fitsDir, string darksDir, string flatsDir, string biasDir,
        IEnumerable<string> excludedPaths)
    {
        var rawLights = RawSourceFor(fitsDir, out var pattern);
        if (rawLights is null)
            return (null, "the Lights folder isn't a TransitLab-debayered color-camera folder");
        if (!ValidPatterns.Contains(pattern))
            return (null, $"unsupported Bayer pattern '{pattern}'");

        // Issue #95: EXOTIC applies inits "Demosaic Format" straight to the array as stored (it
        // reads no BAYERPAT/ROWORDER — checked in 4.3.1 and the pre-release), so it gets the same
        // pattern TransitLab's own debayer used: header keywords applied, checked on the pixels.
        var lightsDecision = BayerPatternService.ResolveFolder(rawLights);
        if (lightsDecision is not null)
        {
            pattern = lightsDecision.Pattern;
            SessionLogService.Write($"[Debayer/EXOTIC] Bayer pattern {pattern} — {lightsDecision.Source}");
        }

        // Calibration frames must be raw color frames on the same Bayer grid; mixing a raw
        // light grid with already-debayered (or mono) calibration frames would be wrong.
        string? Cal(string dir, string label, out string? why)
        {
            why = null;
            if (string.IsNullOrWhiteSpace(dir)) return null;
            var raw = RawSourceFor(dir, out var p);
            if (raw is null) { why = $"the {label} folder isn't a TransitLab-debayered color-camera folder"; return null; }
            if (BayerPatternService.ResolveFolder(raw, lightsDecision) is { } d) p = d.Pattern;
            if (p != pattern) { why = $"the {label} Bayer pattern ({p}) differs from the Lights ({pattern})"; return null; }
            return raw;
        }
        var rawDarks = Cal(darksDir, "Darks", out var w1); if (w1 is not null) return (null, w1);
        var rawFlats = Cal(flatsDir, "Flats", out var w2); if (w2 is not null) return (null, w2);
        var rawBias  = Cal(biasDir,  "Biases", out var w3); if (w3 is not null) return (null, w3);

        // The pre-release EXOTIC saves its calibration masters into the lights folder
        // (CALIBRATION_MASTER_FILENAMES in exotic/inputs.py) and skips them when reading lights;
        // they're not light frames and have no raw twin, so they're never staged.
        var excluded = new HashSet<string>(excludedPaths.Select(Path.GetFileName).OfType<string>(),
                                           StringComparer.OrdinalIgnoreCase);
        foreach (var m in new[] { "MasterBias.fits", "MasterDark.fits", "MasterFlat.fits" })
        {
            excluded.Add(m);
            excluded.Add(m + ".fz");
        }
        var lights = Directory.GetFiles(fitsDir, "*.*", SearchOption.TopDirectoryOnly)
            .Where(f => FitsExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Where(f => !excluded.Contains(Path.GetFileName(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (lights.Count == 0) return (null, "no light frames to stage");

        var missing = lights.FirstOrDefault(f => !File.Exists(Path.Combine(rawLights, Path.GetFileName(f))));
        if (missing is not null)
            return (null, $"the raw original of {Path.GetFileName(missing)} is no longer in {rawLights}");

        var staging = Path.Combine(rawLights, StagingFolderName);
        try
        {
            await Task.Run(() =>
            {
                DeleteStaging(staging);   // leftover from an interrupted run
                Directory.CreateDirectory(staging);
                foreach (var deb in lights)
                {
                    var name = Path.GetFileName(deb);
                    PlateSolveService.CopyWithWcsFrom(deb, Path.Combine(rawLights, name), Path.Combine(staging, name));
                }
            });
        }
        catch (Exception ex)
        {
            DeleteStaging(staging);
            return (null, $"couldn't stage the raw lights: {ex.Message}");
        }

        return (new Plan(staging, rawLights, rawDarks, rawFlats, rawBias, pattern), "");
    }

    public static void Cleanup(Plan? plan)
    {
        if (plan is not null) DeleteStaging(plan.StagedLightsDir);
    }

    // Only ever deletes a folder carrying TransitLab's own staging name.
    private static void DeleteStaging(string dir)
    {
        try
        {
            if (string.Equals(Path.GetFileName(dir.TrimEnd('\\', '/')), StagingFolderName, StringComparison.Ordinal)
                && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Debayer/EXOTIC] Could not remove staging folder {dir}: {ex.Message}");
        }
    }

    /// <summary>Maps a staged-lights path (e.g. from an old run's inits.json) back to the
    /// folder the user works with: the sibling Debayered folder if present, else the raw folder.</summary>
    public static string MapStagedPathBack(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return dir;
        var trimmed = dir.TrimEnd('\\', '/');
        if (!string.Equals(Path.GetFileName(trimmed), StagingFolderName, StringComparison.Ordinal)) return dir;
        var raw = Path.GetDirectoryName(trimmed) ?? dir;
        var deb = Path.Combine(raw, DebayeredFolderName);
        return Directory.Exists(deb) ? deb : raw;
    }
}
