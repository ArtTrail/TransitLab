using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Archive light curve of one star from the Zwicky Transient Facility (ZTF), through NASA/IPAC
/// IRSA's public light-curve service. Used by Field Scan to check whether a star that dipped on
/// your night has a history of dimming. ZTF observes the sky north of about −30° every few nights
/// since 2018; it saturates on stars brighter than about mag 12.5–13.
/// Answers take 1–3 minutes (measured 73–200 s, 2026-12-13), so results are saved for 30 days.
/// </summary>
public static class ZtfLightCurveService
{
    public sealed record Point(double Mjd, double Mag, double Err, string Band, long Oid);

    public sealed class Result
    {
        public List<Point> Points { get; init; } = new();
        public bool FromCache { get; init; }
    }

    private static readonly HttpClient Http = CreateHttp();
    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"TransitLab/{AppInfo.Version}");
        return h;
    }

    private static string CacheFile(double ra, double dec) =>
        Path.Combine(ConfigService.AppDataDir, "FieldScan", "ztf",
            string.Create(CultureInfo.InvariantCulture, $"ztf_{ra:F5}_{dec:+0.00000;-0.00000}.csv"));

    /// <summary>The saved copy, if there is one from the last 30 days.</summary>
    public static Result? TryCached(double ra, double dec)
    {
        var f = CacheFile(ra, dec);
        try
        {
            if (File.Exists(f) && DateTime.Now - File.GetLastWriteTime(f) < TimeSpan.FromDays(30))
                return new Result { Points = Parse(File.ReadAllText(f)), FromCache = true };
        }
        catch { /* fetch again */ }
        return null;
    }

    /// <summary>All ZTF g and r measurements within 1.4″ that ZTF marks as clean (catflags = 0).</summary>
    public static async Task<Result> FetchAsync(double ra, double dec, CancellationToken ct)
    {
        if (TryCached(ra, dec) is { } cached) return cached;
        string url = string.Create(CultureInfo.InvariantCulture,
            $"https://irsa.ipac.caltech.edu/cgi-bin/ZTF/nph_light_curves?POS=CIRCLE%20{ra:F6}%20{dec:F6}%200.0004&BANDNAME=g,r&FORMAT=csv&BAD_CATFLAGS_MASK=32768");
        var csv = await Http.GetStringAsync(url, ct);
        if (!csv.StartsWith("oid,", StringComparison.Ordinal))
            throw new InvalidOperationException("IRSA answered with something other than a ZTF light curve (the service may be down for maintenance).");
        var pts = Parse(csv);
        try
        {
            var f = CacheFile(ra, dec);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            await File.WriteAllTextAsync(f, csv, ct);
        }
        catch { /* not saved; no harm */ }
        return new Result { Points = pts };
    }

    public static List<Point> Parse(string csv)
    {
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return new();
        var hdr = lines[0].Trim().Split(',').ToList();
        int iOid = hdr.IndexOf("oid"), iMjd = hdr.IndexOf("mjd"), iMag = hdr.IndexOf("mag"), iErr = hdr.IndexOf("magerr"),
            iFlag = hdr.IndexOf("catflags"), iBand = hdr.IndexOf("filtercode");
        if (new[] { iOid, iMjd, iMag, iErr, iFlag, iBand }.Any(i => i < 0)) return new();
        var inv = CultureInfo.InvariantCulture;
        var o = new List<Point>();
        foreach (var l in lines.Skip(1))
        {
            var c = l.Trim().Split(',');
            if (c.Length < hdr.Count) continue;
            if (c[iFlag] != "0") continue;
            if (!double.TryParse(c[iMjd], NumberStyles.Float, inv, out double mjd) ||
                !double.TryParse(c[iMag], NumberStyles.Float, inv, out double mag) ||
                !double.TryParse(c[iErr], NumberStyles.Float, inv, out double err) ||
                !long.TryParse(c[iOid], NumberStyles.Integer, inv, out long oid)) continue;
            string band = c[iBand] switch { "zg" => "g", "zr" => "r", "zi" => "i", var b => b };
            o.Add(new Point(mjd, mag, err, band, oid));
        }
        return o.OrderBy(p => p.Mjd).ToList();
    }

    /// <summary>
    /// Each ZTF object (field/CCD) and band has its own zero point, so each is put on its own
    /// median: the result is magnitudes relative to the star's usual brightness (positive = fainter).
    /// Also returns the robust scatter and how many points are more than 5σ fainter than usual.
    /// </summary>
    public static (List<(double Mjd, double DMag, string Band)> Pts, Dictionary<string, (int N, double Scatter, int Faint5)> Stats)
        Relative(List<Point> pts)
    {
        var o = new List<(double, double, string)>();
        foreach (var g in pts.GroupBy(p => (p.Oid, p.Band)))
        {
            var list = g.ToList();
            if (list.Count < 5) continue;
            double med = FieldScanService.Median(list.Select(p => p.Mag));
            o.AddRange(list.Select(p => (p.Mjd, p.Mag - med, p.Band)));
        }
        var stats = new Dictionary<string, (int, double, int)>();
        foreach (var g in o.GroupBy(p => p.Item3))
        {
            var d = g.Select(p => p.Item2).ToList();
            double sc = 1.4826 * FieldScanService.Median(d.Select(Math.Abs));
            stats[g.Key] = (d.Count, sc, sc > 0 ? d.Count(v => v > 5 * sc) : 0);
        }
        return (o.OrderBy(p => p.Item1).ToList(), stats);
    }
}
