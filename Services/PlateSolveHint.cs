using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace TransitLab.Services;

public static partial class PlateSolveService
{
    /// <summary>
    /// The starting position StarFix (and ASTAP, when it finds none in the header itself)
    /// searches around for one frame: the frame's own header position when it has one, else the
    /// Target RA/Dec, else none (StarFix then fails with its own "no hint" message). The header
    /// comes first because it belongs to that exact frame; the Target fields can still hold the
    /// previous target's position while a new one loads.
    /// </summary>
    public static (double? Ra, double? Dec, string Text) StarFixHint(string fitsPath, SolverConfig config)
    {
        if (HeaderPosition(fitsPath) is { } p)
            return (p.Ra, p.Dec, $"header {p.Keywords} {p.Ra:F4}, {p.Dec:F4}");
        if (config.Ra is double ra && config.Dec is double dec)
            return (ra, dec, $"Target RA/Dec {ra:F4}, {dec:F4} (no position in the frame's header)");
        return (null, null, "none (no position in the header or Target fields)");
    }

    /// <summary>The frame's pointing from its header, or null. Public for the regression tests.</summary>
    public static (double Ra, double Dec, string Keywords)? HeaderPosition(string fitsPath)
    {
        FitsHeaderService.FitsHeader h;
        try { h = FitsHeaderService.Read(fitsPath); }
        catch { return null; }
        return HeaderPosition(h.Get);
    }

    /// <summary>
    /// RA/DEC first: degrees as numbers (NINA, MicroObservatory) or sexagesimal text (RA in
    /// hours). Then OBJCTRA/OBJCTDEC, which are always sexagesimal with RA in hours. Exactly 0, 0
    /// isn't taken for a position: the Target RA/Dec is as good if it is right, and better if it isn't.
    /// </summary>
    public static (double Ra, double Dec, string Keywords)? HeaderPosition(Func<string, string> get)
    {
        if (ParseCoord(get("RA"), isRa: true, numericIsDegrees: true) is double ra &&
            ParseCoord(get("DEC"), isRa: false, numericIsDegrees: true) is double dec && (ra != 0 || dec != 0))
            return (ra, dec, "RA/DEC");
        if (ParseCoord(get("OBJCTRA"), isRa: true, numericIsDegrees: false) is double ra2 &&
            ParseCoord(get("OBJCTDEC"), isRa: false, numericIsDegrees: false) is double dec2 && (ra2 != 0 || dec2 != 0))
            return (ra2, dec2, "OBJCTRA/OBJCTDEC");
        return null;
    }

    private static double? ParseCoord(string raw, bool isRa, bool numericIsDegrees)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return null;
        double value;
        var parts = Regex.Split(s, @"[\s:hmsd\u00b0'""]+").Where(t => t.Length > 0).ToArray();
        if (parts.Length == 1)
        {
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return null;
            if (isRa && !numericIsDegrees) value *= 15.0;   // a plain number in OBJCTRA is hours
        }
        else if (parts.Length <= 3)
        {
            var neg = parts[0].StartsWith('-');
            double acc = 0, scale = 1;
            foreach (var t in parts)
            {
                if (!double.TryParse(t.TrimStart('+', '-'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return null;
                acc += v / scale;
                scale *= 60;
            }
            value = neg ? -acc : acc;
            if (isRa) value *= 15.0;                         // sexagesimal RA is hours
        }
        else return null;

        if (isRa) return value is >= 0 and < 360 ? value : null;
        return value is >= -90 and <= 90 ? value : null;
    }
}
