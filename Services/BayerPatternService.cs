using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;

namespace TransitLab.Services;

/// <summary>
/// Issue #95: which Bayer pattern applies to a color camera's pixels as they are stored in the
/// file. The header's BAYERPAT is only the starting point: XBAYROFF/YBAYROFF shift it and
/// ROWORDER = 'BOTTOM-UP' flips it, and then the pixels of the first frame are checked.
///
/// TransitLab keeps only the green channel, so what matters is where the green sites are: on the
/// main diagonal of each 2×2 cell (GRBG, GBRG) or on the other one (RGGB, BGGR). The two green
/// sites see the same light, so their medians match closely; the red and blue sites differ from
/// them and from each other. That can be measured on almost any frame with some color in it —
/// telling red from blue can't, and doesn't change the green channel.
/// </summary>
public static class BayerPatternService
{
    public static readonly string[] Patterns = ["RGGB", "BGGR", "GRBG", "GBRG"];

    /// <summary>
    /// The decision for one folder. <see cref="Pattern"/> is what to debayer with;
    /// <see cref="Source"/> says where it came from, for the log; <see cref="Warning"/> is set
    /// when the pixels contradict the header (the prompt shows it).
    /// </summary>
    public record Decision(string Pattern, string HeaderPattern, string FromHeader, string Source,
                           string? Warning, PixelCheck? Check);

    /// <summary>Result of the pixel check: "main" or "anti" diagonal for green, or null when unclear.</summary>
    public record PixelCheck(string? GreenDiagonal, double DiffMain, double DiffAnti, double StdErr, string Detail);

    public static bool IsValid(string? p) => p is not null && Patterns.Contains(p.Trim().ToUpperInvariant());

    /// <summary>The pattern seen from stored pixel (0,0) when <paramref name="pat"/> starts at (dx, dy).</summary>
    public static string Shift(string pat, int dx, int dy)
    {
        pat = pat.ToUpperInvariant();
        char At(int r, int c) => pat[(((r % 2) + 2) % 2) * 2 + (((c % 2) + 2) % 2)];
        return new string([At(dy, dx), At(dy, dx + 1), At(dy + 1, dx), At(dy + 1, dx + 1)]);
    }

    /// <summary>
    /// The pattern for the array as stored, from the header: BAYERPAT describes the sensor read
    /// top-down from (XBAYROFF, YBAYROFF). A BOTTOM-UP file stores the last sensor row first, so
    /// with an even number of rows the two pattern rows swap (odd: unchanged).
    /// </summary>
    public static string ForStoredArray(string bayerpat, int xOff, int yOff, string? rowOrder, int height)
    {
        var p = Shift(bayerpat, xOff, yOff);
        if (string.Equals(rowOrder?.Trim(), "BOTTOM-UP", StringComparison.OrdinalIgnoreCase) && height % 2 == 0)
            p = Shift(p, 0, 1);
        return p;
    }

    /// <summary>"main" for GRBG/GBRG (green at (0,0) and (1,1)), "anti" for RGGB/BGGR.</summary>
    public static string GreenDiagonal(string pattern) => pattern.ToUpperInvariant()[0] == 'G' ? "main" : "anti";

    /// <summary>
    /// Compares the medians of the four 2×2 sites over the central 80% of the frame. Clear when
    /// one diagonal pair matches (difference at most a quarter of the other pair's) and the other
    /// pair differs by more than 10 standard errors; otherwise unclear (a dark or colorless frame).
    /// </summary>
    public static PixelCheck CheckGreens(float[,] img)
    {
        int h = img.GetLength(0), w = img.GetLength(1);
        if (h < 8 || w < 8) return new PixelCheck(null, 0, 0, 0, "frame too small");
        int y0 = (h / 10) & ~1, y1 = h - h / 10, x0 = (w / 10) & ~1, x1 = w - w / 10;
        long cells = (long)((y1 - y0) / 2) * ((x1 - x0) / 2);
        int step = (int)Math.Max(1, Math.Ceiling(Math.Sqrt(cells / 200_000.0)));
        var s = new System.Collections.Generic.List<float>[4];
        for (int i = 0; i < 4; i++) s[i] = new((int)Math.Min(cells, 210_000));
        for (int y = y0; y + 1 < y1; y += 2 * step)
            for (int x = x0; x + 1 < x1; x += 2 * step)
            {
                float a = img[y, x], b = img[y, x + 1], c = img[y + 1, x], d = img[y + 1, x + 1];
                if (float.IsNaN(a) || float.IsNaN(b) || float.IsNaN(c) || float.IsNaN(d)) continue;
                s[0].Add(a); s[1].Add(b); s[2].Add(c); s[3].Add(d);
            }
        int n = s[0].Count;
        if (n < 100) return new PixelCheck(null, 0, 0, 0, "too few pixels");
        var med = new double[4];
        double se = 0;
        for (int i = 0; i < 4; i++)
        {
            var arr = s[i].ToArray();
            med[i] = Median(arr);
            var dev = arr.Select(v => (float)Math.Abs(v - med[i])).ToArray();
            double sigma = 1.4826 * Median(dev);
            se = Math.Max(se, 1.2533 * sigma / Math.Sqrt(n));
        }
        // The difference of two medians has about √2 times one median's standard error.
        double seDiff = Math.Max(se * Math.Sqrt(2), 1e-12);
        double dMain = Math.Abs(med[0] - med[3]), dAnti = Math.Abs(med[1] - med[2]);
        string detail = string.Create(CultureInfo.InvariantCulture,
            $"site medians (0,0)={med[0]:G6} (0,1)={med[1]:G6} (1,0)={med[2]:G6} (1,1)={med[3]:G6}; " +
            $"main-diagonal difference {dMain:G4}, other {dAnti:G4}, standard error {seDiff:G3}");
        string? green = null;
        if (dAnti > 10 * seDiff && dMain <= 0.25 * dAnti) green = "main";
        else if (dMain > 10 * seDiff && dAnti <= 0.25 * dMain) green = "anti";
        return new PixelCheck(green, dMain, dAnti, seDiff, detail);
    }

    private static double Median(float[] a)
    {
        Array.Sort(a);
        int m = a.Length / 2;
        return a.Length % 2 == 1 ? a[m] : 0.5 * (a[m - 1] + a[m]);
    }

    /// <summary>
    /// Decides from a header and (optionally) the pixels. Pure — no files — for the tests.
    /// <paramref name="reference"/> is the Lights' decision: a calibration folder whose own pixel
    /// check is unclear (darks always are) follows the Lights' correction when its header matches.
    /// </summary>
    public static Decision Decide(string bayerpat, int xOff, int yOff, string? rowOrder, int height,
                                  float[,]? pixels, Decision? reference = null)
    {
        var header = bayerpat.Trim().ToUpperInvariant();
        var fromHeader = ForStoredArray(header, xOff, yOff, rowOrder, height);
        var adjusted = fromHeader != header;
        var src = adjusted
            ? $"header BAYERPAT {header} with XBAYROFF={xOff}, YBAYROFF={yOff}, ROWORDER={(string.IsNullOrWhiteSpace(rowOrder) ? "(none)" : rowOrder.Trim())} → {fromHeader}"
            : $"header BAYERPAT {header}";

        var check = pixels is null ? null : CheckGreens(pixels);
        if (check?.GreenDiagonal is null)
        {
            if (reference is not null && reference.FromHeader == fromHeader && reference.Pattern != fromHeader)
                return new Decision(reference.Pattern, header, fromHeader,
                    $"{src}; pixel check unclear here, so the Lights' corrected pattern {reference.Pattern} is used", null, check);
            return new Decision(fromHeader, header, fromHeader,
                $"{src}; the pixel check couldn't confirm it ({check?.Detail ?? "no pixels"})", null, check);
        }
        if (check.GreenDiagonal == GreenDiagonal(fromHeader))
            return new Decision(fromHeader, header, fromHeader, $"{src}; confirmed by the pixels", null, check);

        // Green is on the other diagonal: one column over gives the same rows with green moved.
        var fixedPat = Shift(fromHeader, 1, 0);
        var warning = $"The header's Bayer pattern ({fromHeader}{(adjusted ? $", from BAYERPAT {header}" : "")}) doesn't fit the pixels: " +
                      $"the green sites are on the other diagonal, which fits {fixedPat}. TransitLab will use {fixedPat}, " +
                      "so the green channel is built from green pixels.";
        return new Decision(fixedPat, header, fromHeader, $"{src}; pixel check: green on the other diagonal → {fixedPat}", warning, check);
    }

    private static readonly ConcurrentDictionary<string, Decision> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The decision for a folder of raw color frames, from its first FITS file (cached per file and
    /// its modification time, so the debayer step and a later Debayer-with-EXOTIC run agree).
    /// Null when the folder has no frame with BAYERPAT.
    /// </summary>
    public static Decision? ResolveFolder(string dir, Decision? reference = null)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
        var first = Directory.GetFiles(dir, "*.*", SearchOption.TopDirectoryOnly)
            .Where(f => new[] { ".fits", ".fit", ".fts", ".fz" }.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (first is null) return null;
        var key = $"{first}|{File.GetLastWriteTimeUtc(first).Ticks}|{reference?.Pattern}";
        if (_cache.TryGetValue(key, out var hit)) return hit;

        var hdr = FitsHeaderService.Read(first);
        var bayerpat = hdr.Get("BAYERPAT").Trim().Trim('\'').Trim();
        if (!IsValid(bayerpat)) return null;
        int Int(string k) => int.TryParse(hdr.Get(k).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v
                           : double.TryParse(hdr.Get(k).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (int)Math.Round(d) : 0;
        float[,]? px = null;
        try { px = PsfService.ReadFitsPixels(first); } catch { /* unreadable: header only */ }
        var dec = Decide(bayerpat, Int("XBAYROFF"), Int("YBAYROFF"), hdr.Get("ROWORDER").Trim().Trim('\''),
                         px?.GetLength(0) ?? Int("NAXIS2"), px, reference);
        _cache[key] = dec;
        return dec;
    }
}
