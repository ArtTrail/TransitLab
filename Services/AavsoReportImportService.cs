using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TransitLab.Services;

/// <summary>
/// Parses a TYPE=EXOPLANET AAVSO report — the "AAVSO_&lt;planet&gt;_&lt;date&gt;.txt" file EXOTIC's
/// <c>OutputFiles.aavso()</c> writes for Exoplanet Watch submission (distinct from the plain
/// magnitude-based "AID_AAVSO_*.txt" AAVSO-database file). This file already embeds the exact
/// orbital priors and fitted results used to produce it (#PRIORS-XC / #RESULTS-XC), so a rerun via
/// EXOTIC's -pre (--prereduced) mode can reproduce the original transit solution without a fresh
/// NASA Exoplanet Archive query — only stellar parameters (Teff/logg/FeH, needed solely for
/// EXOTIC's own limb-darkening recompute), and the published Tc for a report written before
/// EXOTIC 4.3.2 or rounded, still require an NEA lookup.
/// </summary>
public static class AavsoReportImportService
{
    public record AavsoReportData(
        string PlanetName, string HostStarName,
        string ObsCode, string SecondaryObsCodes, string Camera, string Binning, string Notes,
        string Filter, string? FilterDesc, double? WlMin, double? WlMax,
        double? Exposure,
        string? CompStarRa, string? CompStarDec, string? CompStarX, string? CompStarY,
        double Period, double? PeriodUnc,
        double RpRs, double? RpRsUnc,
        double ARs, double? ARsUnc,
        double Inc, double? IncUnc,
        double Ecc,
        double? Tc, double? TcUnc, string TcStandard, string TcReference,   // published; null if not in the file
        string TcText,                                                      // Tc with the decimals it has in the file, zeros too
        double? TcBjdTdb,                                                   // the same time in BJD_TDB; null if EXOTIC couldn't convert it
        double FittedTc, double? FittedTcUnc,
        string ObsDate, string FileTimeFormat, string FileUnits);

    private static readonly Regex HeaderLine = new(@"^#([A-Za-z0-9_/\-]+)=(.*)$", RegexOptions.Compiled);

    /// <summary>A report's "#KEY=value" lines.</summary>
    public static Dictionary<string, string> ReadHeader(string path)
    {
        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(path))
        {
            if (!line.StartsWith('#')) continue;
            var m = HeaderLine.Match(line);
            if (m.Success) kv[m.Groups[1].Value] = m.Groups[2].Value;
        }
        return kv;
    }

    /// <summary>The date of the first measurement, for a report from before EXOTIC 4.3.2, which doesn't name
    /// one; "" if there is none.</summary>
    private static string FirstDate(string path)
    {
        var first = File.ReadLines(path).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith('#')) ?? "";
        return NumericParseService.TryParse(first.Split(',')[0], out var jd) && jd is > 2400000 and < 2500000
            ? DateTime.UnixEpoch.AddDays(jd - 2440587.5).ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture).ToUpperInvariant() : "";
    }

    /// <summary>The night a report is of.</summary>
    public static string NightOf(string path, Dictionary<string, string> header) =>
        header.GetValueOrDefault("OBSDATE") is { Length: > 0 } date ? date : FirstDate(path);

    /// <summary>Whether a report's time is the archive's, rounded to the report's number of decimals. Exactly
    /// halfway between two such times it is either.</summary>
    public static bool IsRounded(string archiveTime, string reportTime) =>
        IsDecimal(archiveTime, out var full) && IsDecimal(reportTime, out var rounded) &&
        Math.Sign(full) == Math.Sign(rounded) &&   // the difference of two huge ones could overflow otherwise
        Math.Abs(full - rounded) <= new decimal(1, 0, 0, false, rounded.Scale) / 2;

    private static bool IsDecimal(string text, out decimal value) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    public static AavsoReportData Parse(string path)
    {
        var kv = ReadHeader(path);

        if (!kv.TryGetValue("TYPE", out var type) || !type.Equals("EXOPLANET", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "This doesn't look like an EXOTIC Exoplanet Watch AAVSO report (missing #TYPE=EXOPLANET). " +
                "Note: the plain \"AID_AAVSO_*.txt\" file (for AAVSO's own database) is a different, incompatible format — " +
                "use the \"AAVSO_<planet>_<date>.txt\" file instead.");

        if (!kv.TryGetValue("PRIORS-XC", out var priorsJson) || !kv.TryGetValue("RESULTS-XC", out var resultsJson))
            throw new InvalidDataException(
                "This AAVSO report doesn't contain the #PRIORS-XC / #RESULTS-XC metadata needed to recover the " +
                "original transit solution (older EXOTIC versions didn't write it). Re-import isn't possible from this file.");

        var priors  = JsonNode.Parse(priorsJson)  as JsonObject ?? throw new InvalidDataException("Malformed #PRIORS-XC block.");
        var results = JsonNode.Parse(resultsJson) as JsonObject ?? throw new InvalidDataException("Malformed #RESULTS-XC block.");

        JsonObject? filterXc = kv.TryGetValue("FILTER-XC", out var filterJson) ? JsonNode.Parse(filterJson) as JsonObject : null;
        JsonObject? compXc   = kv.TryGetValue("COMP_STAR-XC", out var compJson) ? JsonNode.Parse(compJson) as JsonObject : null;
        JsonObject? timingXc = kv.TryGetValue("TIMING-XC", out var timingJson) ? JsonNode.Parse(timingJson) as JsonObject : null;

        double PriorValue(string key) =>
            NumericParseService.TryParse(priors[key]?["value"]?.GetValue<string>(), out var v)
                ? v : throw new InvalidDataException($"#PRIORS-XC is missing a usable \"{key}\" value.");

        double? PriorUnc(string key) =>
            NumericParseService.TryParse(priors[key]?["uncertainty"]?.GetValue<string>(), out var v)
                ? v : null;

        double ResultValue(string key) =>
            NumericParseService.TryParse(results[key]?["value"]?.GetValue<string>(), out var v)
                ? v : throw new InvalidDataException($"#RESULTS-XC is missing a usable \"{key}\" value.");

        double? ResultUnc(string key) =>
            NumericParseService.TryParse(results[key]?["uncertainty"]?.GetValue<string>(), out var v)
                ? v : null;

        // "filter_width" since EXOTIC 4.3.2, a two-item "fwhm" list before.
        double? WlAt(int index) =>
            NumericParseService.TryParse(InitsReader.Text(
                filterXc?["filter_width"]?[index == 0 ? "left_side_wavelength" : "right_side_wavelength"]?["value"]
                ?? filterXc?["fwhm"]?[index]?["value"]), out var v)
                ? v : null;

        // The published transit time, since EXOTIC 4.3.2: as it was entered, with its time standard,
        // in #TIMING-XC. #RESULTS-XC's "Tc" is the night's own fit.
        var ephemeris = timingXc?["ephemeris"] as JsonObject ?? new JsonObject();
        double? publishedTc = NumericParseService.TryParse(InitsReader.Text(ephemeris["source_epoch"]), out var tc) ? tc : null;
        var tcStandard = InitsReader.Text(ephemeris["source_standard"]);
        if (tcStandard == "UNKNOWN") tcStandard = "";
        // Unless its status is "verified", "model_epoch" is the time as entered, although "model_standard"
        // says BJD_TDB: EXOTIC didn't know the time's standard, or couldn't convert from it.
        double? convertedTc = InitsReader.Text(ephemeris["status"]) == "verified" &&
            NumericParseService.TryParse(InitsReader.Text(ephemeris["model_epoch"]), out var model) ? model : null;

        string? CompField(string key) => compXc?[key]?.GetValue<string>();

        return new AavsoReportData(
            PlanetName:        kv.GetValueOrDefault("EXOPLANET_NAME", ""),
            HostStarName:      kv.GetValueOrDefault("STAR_NAME", ""),
            ObsCode:           kv.GetValueOrDefault("OBSCODE", ""),
            SecondaryObsCodes: kv.GetValueOrDefault("SECONDARY_OBSCODES", ""),
            Camera:            kv.GetValueOrDefault("OBSTYPE", ""),
            Binning:           kv.GetValueOrDefault("BINNING", ""),
            Notes:             kv.GetValueOrDefault("NOTES", ""),
            Filter:            kv.GetValueOrDefault("FILTER", ""),
            FilterDesc:        filterXc?["desc"]?.GetValue<string>(),
            WlMin:             WlAt(0),
            WlMax:             WlAt(1),
            Exposure:          NumericParseService.TryParse(kv.GetValueOrDefault("EXPOSURE_TIME", ""), out var exp) ? exp : null,
            CompStarRa:        CompField("ra"),
            CompStarDec:       CompField("dec"),
            CompStarX:         CompField("x"),
            CompStarY:         CompField("y"),
            Period:            PriorValue("Period"),  PeriodUnc: PriorUnc("Period"),
            RpRs:              PriorValue("Rp/R*"),   RpRsUnc:   PriorUnc("Rp/R*"),
            ARs:               PriorValue("a/R*"),    ARsUnc:    PriorUnc("a/R*"),
            Inc:               PriorValue("inc"),     IncUnc:    PriorUnc("inc"),
            Ecc:               PriorValue("ecc"),
            Tc:                publishedTc,           TcUnc:     PriorUnc("Tc"),
            TcStandard:        tcStandard,            TcReference: InitsReader.Text(ephemeris["source_reference"]),
            TcText:            InitsReader.Text(ephemeris["source_epoch"]),
            TcBjdTdb:          convertedTc,
            FittedTc:          ResultValue("Tc"),      FittedTcUnc: ResultUnc("Tc"),
            ObsDate:           NightOf(path, kv),
            FileTimeFormat:    kv.GetValueOrDefault("DATE_TYPE", "BJD_TDB"),
            FileUnits:         "flux");  // EXOTIC always writes MEASUREMENT_TYPE=Rnflux (normalized flux) for this file
    }
}
