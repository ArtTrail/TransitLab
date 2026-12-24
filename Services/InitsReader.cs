using System.Text.Json.Nodes;

namespace TransitLab.Services;

public static class InitsReader
{
    /// <summary>Latitude or longitude in decimal degrees. TransitLab writes these as text so
    /// that a sign stays as it is. A file can also give them as numbers.</summary>
    public static string SiteDegrees(JsonNode? node)
    {
        if (node is not JsonValue value) return "";
        var text = value.TryGetValue<string>(out var s) ? s.Trim() : value.ToJsonString();
        return text.IndexOfAny([':', ' ']) < 0 && NumericParseService.TryParse(text, out double degrees) && double.IsFinite(degrees) ? text : "";
    }
}
