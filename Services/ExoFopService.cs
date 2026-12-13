using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// ExoFOP-TESS lookup for a TIC star, used when a "TIC nnnn" target isn't in the NASA
/// Exoplanet Archive (a new or private candidate). Returns the star's coordinates and proper
/// motion from ExoFOP's TIC record; no planet parameters (those come from the user, or from
/// EXOTIC's NextAstro candidate auto-fill).
/// </summary>
public static class ExoFopService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(40) };

    public sealed record TicStar(string TicId, double Ra, double Dec, double? PmRa, double? PmDec);

    /// <summary>The TIC number in a name like "TIC 358943696.01 b" or "TIC-358943696", else null.</summary>
    public static string? TicIdFromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var m = Regex.Match(name.Trim(), @"^TIC[\s_-]*(\d{4,})", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static async Task<TicStar?> FetchTicAsync(string ticId, CancellationToken ct)
    {
        var url = $"https://exofop.ipac.caltech.edu/tess/target.php?id={Uri.EscapeDataString(ticId)}&json";
        using var resp = await Http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) as JsonObject;
        if (root?["coordinates"] is not JsonObject c) return null;
        static double? D(JsonNode? n)
        {
            var s = n?.ToString();
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        }
        var ra = D(c["ra"]); var dec = D(c["dec"]);
        if (ra is null || dec is null) return null;
        return new TicStar(ticId, ra.Value, dec.Value, D(c["pm_ra"]), D(c["pm_dec"]));
    }
}
