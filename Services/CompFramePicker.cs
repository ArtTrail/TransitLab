using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TransitLab.ViewModels;

namespace TransitLab.Services;

/// <summary>
/// Picks the frame the comp-star selection measures on. Previously the first plate-solved,
/// non-excluded frame was always used; when that frame was soft or hazy every comp failed the
/// SNR bar and Fetch Comps returned nothing even though most of the night was good.
///
/// Each candidate (same folder, plate-solved, not excluded, target inside the frame) is scored
/// by how many unsaturated stars stand ≥ 10σ above its sky. That count drops with haze, cloud,
/// poor focus and bright sky (twilight, frames clipped at full scale score 0), so the highest
/// count is the clearest, sharpest frame.
/// </summary>
public static class CompFramePicker
{
    private const int    MaxFramesScored = 40;   // larger sets are sampled evenly across the night
    private const double DetectSigma     = 10.0;
    private const int    EdgeMarginPx    = 20;

    private static bool IsSolved(string path)
    {
        try { return !string.IsNullOrEmpty(FitsHeaderService.Read(path).Get("CTYPE1")); }
        catch { return false; }
    }

    private static string Norm(string p)
    {
        try { return Path.GetFullPath(p); } catch { return p; }
    }

    public sealed record Pick(string Path, int Stars, string FirstPath, int FirstStars, int Scored);

    public static Pick? PickBest(string firstPath, IEnumerable<string>? excluded,
                                 double ra, double dec, CancellationToken ct)
    {
        firstPath = Norm(firstPath);
        var dir = Path.GetDirectoryName(firstPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

        var skip = new HashSet<string>((excluded ?? []).Select(Norm), StringComparer.OrdinalIgnoreCase);
        var files = Directory.EnumerateFiles(dir).Select(Norm)
            .Where(f => f.EndsWith(".fits", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".fit",  StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".fts",  StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".fz",   StringComparison.OrdinalIgnoreCase))
            .Where(f => !skip.Contains(f) && !FrameAnalysisViewModel.IsExoticMasterName(Path.GetFileName(f)))
            .Where(IsSolved)   // before sampling, so a few solved frames among many aren't skipped
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count == 0) return null;

        if (files.Count > MaxFramesScored)
        {
            var step = (double)(files.Count - 1) / (MaxFramesScored - 1);
            files = Enumerable.Range(0, MaxFramesScored)
                .Select(i => files[(int)Math.Round(i * step)]).Distinct().ToList();
        }
        if (!files.Contains(firstPath, StringComparer.OrdinalIgnoreCase)) files.Insert(0, firstPath);

        string bestPath = firstPath; int bestStars = -1; int firstStars = -1; int scored = 0;
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            int n = Score(f, ra, dec);
            if (n < 0) continue;
            scored++;
            if (string.Equals(f, firstPath, StringComparison.OrdinalIgnoreCase)) firstStars = n;
            if (n > bestStars) { bestStars = n; bestPath = f; }
        }
        if (bestStars < 0) return null;
        // Keep the original frame unless another is clearly better (ties keep the first).
        if (firstStars >= 0 && bestStars <= firstStars) { bestPath = firstPath; bestStars = firstStars; }
        return new Pick(bestPath, bestStars, firstPath, firstStars, scored);
    }

    /// <summary>
    /// When few frames are plate-solved: the clearest frame among the NOT-yet-solved,
    /// non-excluded frames (same star count, no WCS needed), plus the first frame's own count,
    /// so the caller can solve just that one frame. Null if there is nothing to choose from.
    /// </summary>
    public static (string Path, int Stars, int FirstStars)? PickClearestUnsolved(
        string firstPath, IEnumerable<string>? excluded, CancellationToken ct)
    {
        firstPath = Norm(firstPath);
        var dir = Path.GetDirectoryName(firstPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
        var skip = new HashSet<string>((excluded ?? []).Select(Norm), StringComparer.OrdinalIgnoreCase);
        var files = Directory.EnumerateFiles(dir).Select(Norm)
            .Where(f => f.EndsWith(".fits", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".fit",  StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".fts",  StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".fz",   StringComparison.OrdinalIgnoreCase))
            .Where(f => !skip.Contains(f) && !FrameAnalysisViewModel.IsExoticMasterName(Path.GetFileName(f)))
            .Where(f => !string.Equals(f, firstPath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count > MaxFramesScored)
        {
            var step = (double)(files.Count - 1) / (MaxFramesScored - 1);
            files = Enumerable.Range(0, MaxFramesScored)
                .Select(i => files[(int)Math.Round(i * step)]).Distinct().ToList();
        }

        int Count(string f)
        {
            try
            {
                var img = FitsImageService.Load(f);
                return img.Width == 0 ? -1 : CountStars(img.Pixels, img.Width, img.Height);
            }
            catch { return -1; }
        }

        int firstStars = Count(firstPath);
        string? best = null; int bestStars = -1;
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            try { if (!string.IsNullOrEmpty(FitsHeaderService.Read(f).Get("CTYPE1"))) continue; }
            catch { continue; }
            int n = Count(f);
            if (n > bestStars) { bestStars = n; best = f; }
        }
        return best is null ? null : (best, bestStars, firstStars);
    }

    /// <summary>Unsaturated stars ≥ 10σ above sky, or −1 if the frame can't be used
    /// (unreadable, not plate-solved, or the target falls outside it).</summary>
    internal static int Score(string path, double ra, double dec)
    {
        try
        {
            var hdr = FitsHeaderService.Read(path);
            if (string.IsNullOrEmpty(hdr.Get("CTYPE1"))) return -1;
            var wcs = WcsService.ReadWcs(hdr);
            if (wcs is null) return -1;

            var img = FitsImageService.Load(path);
            int w = img.Width, h = img.Height;
            if (w == 0 || h == 0) return -1;
            var t = WcsService.SkyToPixel(wcs, ra, dec);
            if (t is null || t.Value.X < EdgeMarginPx || t.Value.Y < EdgeMarginPx ||
                t.Value.X > w - EdgeMarginPx || t.Value.Y > h - EdgeMarginPx) return -1;

            return CountStars(img.Pixels, w, h);
        }
        catch { return -1; }
    }

    internal static int CountStars(float[] px, int w, int h)
    {
        var (sky, sigma) = FrameAnalysisViewModel.SkyStats(px);
        if (sigma <= 0.5) return 0;                       // flat frame — clipped or blank
        float max = 0; foreach (var v in px) if (v > max) max = v;
        float thr = (float)(sky + DetectSigma * sigma);
        float sat = 0.95f * max;
        if (thr >= sat) return 0;

        int count = 0;
        for (int y = 2; y < h - 2; y++)
        {
            int row = y * w;
            for (int x = 2; x < w - 2; x++)
            {
                float v = px[row + x];
                if (v < thr || v >= sat) continue;
                bool peak = true;
                for (int dy = -2; dy <= 2 && peak; dy++)
                {
                    int r = (y + dy) * w;
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        float u = px[r + x + dx];
                        // strict on one side so a flat-topped peak counts once
                        if (u > v || (u == v && (dy < 0 || (dy == 0 && dx < 0)))) { peak = false; break; }
                    }
                }
                if (peak) count++;
            }
        }
        return count;
    }
}
