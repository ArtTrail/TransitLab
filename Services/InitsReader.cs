using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TransitLab.Services;

/// <summary>
/// Reads single values out of an inits.json for "Load previous inits" and recent sessions. The
/// file may come from this TransitLab, an older one, EXOTIC itself or a text editor, so a setting
/// can sit under more than one name, a number can be stored as a JSON number or as text, and
/// coordinates can be decimal or sexagesimal. Every reader returns "" (or false) for a value that
/// is missing, null or unreadable, and never throws: one odd value must not stop the rest of the
/// file from loading.
/// </summary>
public static class InitsReader
{
    /// <summary>The only name EXOTIC 4.3.1 knows for the published mid-transit time. Its "BJD-UTC"
    /// says nothing about the value: it stood above every value, and most of them are BJD_TDB.</summary>
    public const string LegacyMidTransitTimeKey = "Published Mid-Transit Time (BJD-UTC)";

    /// <summary>All names EXOTIC accepts for it, in EXOTIC's own order of preference
    /// (EPHEMERIS_EPOCH_KEYS in its timing.py).</summary>
    private static readonly string[] MidTransitTimeKeys = BuildMidTransitTimeKeys();

    private static string[] BuildMidTransitTimeKeys()
    {
        var keys = new List<string> { "Published Mid-Transit Time" };
        foreach (var frame in new[] { "BJD", "HJD", "JD", "MJD" })
            foreach (var scale in new[] { "TDB", "UTC", "TT", "TAI", "TCB" })
                foreach (var separator in new[] { "_", "-" })
                    keys.Add($"Published Mid-Transit Time ({frame}{separator}{scale})");
        keys.Remove(LegacyMidTransitTimeKey);
        keys.Add(LegacyMidTransitTimeKey);
        return keys.ToArray();
    }

    /// <summary>The content of an inits.json. EXOTIC's Colab notebooks write a value the archive
    /// doesn't have as a bare NaN, which Python reads and JSON doesn't allow: it is blank here.</summary>
    public static JsonObject Parse(string json)
    {
        // Repeated names and unreadable strings come to light only when read. Check the sections
        // we use before changing the form. Older EXOTIC files repeat "Comments" in the guide.
        static void CheckValues(JsonNode? node)
        {
            if (node is JsonObject obj)
                foreach (var setting in obj) CheckValues(setting.Value);
            else if (node is JsonArray list)
                foreach (var item in list) CheckValues(item);
            else
                Text(node);
        }

        json = Regex.Replace(json, "\"(?:[^\"\\\\]|\\\\.)*\"|-?\\b(?:NaN|Infinity)\\b", m => m.Value[0] == '"' ? m.Value : "null");
        if (JsonNode.Parse(json) is not JsonObject file || (file["user_info"] ?? file["planetary_parameters"]) is not JsonObject)
            throw new System.IO.InvalidDataException("This is not an EXOTIC inits file: it has no \"user_info\" or \"planetary_parameters\" section.");
        CheckValues(file["user_info"]);
        CheckValues(file["planetary_parameters"]);
        CheckValues(file["optional_info"]);
        return file;
    }

    /// <summary>The first of several names for one setting that holds a value.</summary>
    public static JsonNode? First(JsonObject section, params string[] keys) =>
        keys.Select(key => section[key]).FirstOrDefault(node => !string.IsNullOrEmpty(Text(node)));

    /// <summary>The value as text: a string as it stands, a number in plain invariant form, and a
    /// list in the "[x, y]" form of the position fields (EXOTIC also takes real JSON lists).</summary>
    public static string Text(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s.Trim(),
        JsonArray a => "[" + string.Join(", ", a.Select(item => item is null ? "null" : Text(item))) + "]",
        _ => node.ToJsonString(),
    };

    /// <summary>A finite number, stored as a number or as text; blank otherwise.</summary>
    public static string Number(JsonNode? node)
    {
        var text = Text(node);
        return NumericParseService.TryParse(text, out var value) && double.IsFinite(value) ? text : "";
    }

    /// <summary>Latitude or longitude in decimal degrees; "+31:40:52" is converted, because
    /// TransitLab's own fields and checks are decimal. A sign stays as it is, and so does a missing
    /// one: 110.88 can be a western longitude without its minus, and only the user knows.</summary>
    public static string SiteDegrees(JsonNode? node)
    {
        var degrees = Angle(node, 1);
        if (!NumericParseService.TryParse(degrees, out var value) || !double.IsFinite(value)) return "";
        return !string.IsNullOrEmpty(degrees) && char.IsDigit(degrees[0]) && Text(node).StartsWith('+') ? "+" + degrees : degrees;
    }

    public static bool HasSign(string degrees)
    {
        var s = degrees.TrimStart();
        return s.StartsWith('+') || s.StartsWith('-');
    }

    /// <summary>Right ascension in decimal degrees. As in EXOTIC, a plain number is degrees and a
    /// sexagesimal value is hours.</summary>
    public static string RightAscension(JsonNode? node) => Angle(node, 15);

    /// <summary>Declination in decimal degrees.</summary>
    public static string Declination(JsonNode? node) => Angle(node, 1);

    private static string Angle(JsonNode? node, double degreesPerUnit)
    {
        // Sexagesimal first: NumericParseService drops spaces, so it would read "10 19 38" as 101938.
        var text = Text(node);
        if (text.IndexOfAny([':', ' ']) < 0) return Number(node);
        return Sexagesimal(text) is double value
            ? Math.Round(value * degreesPerUnit, 9).ToString(CultureInfo.InvariantCulture)
            : "";
    }

    /// <summary>"02:04:10.3", "-09 48 23" or "+46 41" as a decimal number of its first unit; null
    /// if it isn't one.</summary>
    public static double? Sexagesimal(string text)
    {
        var parts = (text.StartsWith('+') || text.StartsWith('-') ? text[1..] : text).Split([':', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 3) return null;

        double value = 0, unit = 1;
        for (int i = 0; i < parts.Length; i++, unit *= 60)
        {
            if (!double.TryParse(parts[i], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var part) ||
                (i > 0 && part >= 60))
                return null;
            value += part / unit;
        }
        return text.StartsWith('-') ? -value : value;
    }

    /// <summary>A yes/no setting in any form EXOTIC accepts: true/false, 1/0, y/n, yes/no, on/off.</summary>
    public static bool Flag(JsonNode? node) =>
        Text(node).ToLowerInvariant() is "true" or "1" or "y" or "yes" or "on";

    /// <summary>True for a time EXOTIC 4.3.1 can use: it takes every one as BJD_TDB. (BJD_TT is
    /// the same to 2 ms.)</summary>
    public static bool IsBjdTdb(string standard) =>
        standard.Trim().Replace('-', '_').ToUpperInvariant() is "" or "BJD_TDB" or "BJD_TT";

    /// <summary>
    /// The published mid-transit time, with the time standard and source the file gives for it.
    /// The standard (from its own key, or from a name like "… (HJD_UTC)") has to stay with the
    /// value: without it an HJD or UTC time would be taken for BJD_TDB and be minutes off.
    /// </summary>
    public static (string Value, string Standard, string Reference) MidTransitTime(JsonObject section)
    {
        var key = MidTransitTimeKeys.FirstOrDefault(k => !string.IsNullOrEmpty(Number(section[k])));
        if (key is null) return ("", "", "");

        var standard = Text(section["Published Mid-Transit Time Standard"]);
        if (standard.ToUpperInvariant() is "UNKNOWN" or "NONE" or "NULL" or "NAN") standard = "";
        if (string.IsNullOrEmpty(standard) && key != LegacyMidTransitTimeKey && key.EndsWith(')'))
            standard = key[(key.LastIndexOf('(') + 1)..^1];
        return (Number(section[key]), standard, Text(section["Published Mid-Transit Time Reference"]));
    }
}
