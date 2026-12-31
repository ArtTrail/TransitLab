using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// The StarFix Online Solver (#133): TransitLab finds the stars itself (<see cref="StarFinder"/>) and
/// sends only the star list; the service matches it against its Gaia catalog and answers with the WCS.
/// Access is per installation: an installation ID (made once) and the token <c>/register</c> gives for it.
/// Neither is ever written to the session log.
/// </summary>
public static class StarFixOnlineService
{
    public const string Key   = "StarFixOnline";    // the solver's key in config.json
    public const string Label = "StarFix Online";   // its name as the user sees it

    internal static string BaseUrl = "https://starfix-solver.mobs-sync-trigger.workers.dev";   // a test points it elsewhere

    /// <summary>The access token, from config.json (set at startup and after a registration). Empty: not registered.</summary>
    public static string Token { get; set; } = "";

    /// <summary>Solves a day, as the registration gave it (kept in config.json); 0 when not known.</summary>
    public static int DailyQuota { get; set; }

    /// <summary>Solves left today, as the last answer from the service gave it; null before the first.</summary>
    public static int? QuotaRemaining { get; private set; }

    public static bool IsRegistered => Token.StartsWith("sfx_", StringComparison.Ordinal);

    // The service gives up on a hard frame after 3 minutes (its own budget), so no answer in 200 s means it is
    // in trouble; a connection that can't even be made is given up on sooner.
    internal static HttpClient Http = CreateHttp();
    private static HttpClient CreateHttp()
    {
        var h = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
        { Timeout = TimeSpan.FromSeconds(200) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"TransitLab/{AppInfo.Version}");
        return h;
    }

    // ── Registration ──────────────────────────────────────────────────────────

    public sealed record Registration(bool Ok, string Token, int DailyQuota, string Message);

    /// <summary>Asks for access for this installation. Asking again with the same ID gives a new token
    /// and the old one stops working (that is how a lost token is replaced).</summary>
    public static async Task<Registration> RegisterAsync(string installId, CancellationToken ct = default)
    {
        HttpResponseMessage resp;
        try
        {
            var body = new StringContent(new JsonObject { ["install_id"] = installId }.ToJsonString(), Encoding.UTF8, "application/json");
            resp = await Http.PostAsync(BaseUrl + "/register", body, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new Registration(false, "", 0, $"The StarFix Online Solver couldn't be reached ({Reason(ex)}). Check the internet connection and try again.");
        }
        using (resp)
        {
            var json = await ReadJsonAsync(resp, ct);
            if (resp.IsSuccessStatusCode && Str(json, "token") is { } token && System.Text.RegularExpressions.Regex.IsMatch(token, "^sfx_[0-9a-f]{64}$"))
            {
                int quota = (int)Math.Clamp(Num(json, "daily_quota") ?? 0, 0, int.MaxValue);
                return new Registration(true, token, quota, $"Access granted: {quota} solves a day.");
            }
            return new Registration(false, "", 0, (int)resp.StatusCode switch
            {
                403 => "Access for this installation has been turned off by the service's owner.",
                429 => "The service has had too many sign-ups today. Try again tomorrow.",
                _   => $"The StarFix Online Solver refused the request ({ServerError(json, resp)}).",
            });
        }
    }

    // ── Solving ───────────────────────────────────────────────────────────────

    /// <summary>What the service needs to know about a frame besides its stars.</summary>
    public sealed record FrameInfo(int Width, int Height, double? FocalLengthMm, double? PixelSizeUm,
                                   string DateObs, string UtObs, double Ra, double Dec, double RadiusDeg);

    /// <summary>The five summary values of a solution that make the next frame's solve a fast seeded one.</summary>
    public sealed record Seed(double RotationDeg, string Parity, double CenterRaDeg, double CenterDecDeg, double PixelScaleArcsec);

    public enum Outcome
    {
        Solved,
        NotSolved,       // the service tried and found no solution for this frame
        NoAccess,        // not registered, unknown/replaced token (401) or revoked (403): every frame would fail
        QuotaUsedUp,     // 429: every frame would fail until 00:00 UTC
        ServiceDown,     // no connection, or no answer in time: every frame would wait for it and fail
        Unavailable,     // a server error (a quick answer): perhaps this frame only, perhaps the service
        Busy,            // 503: the service is there but busy; the next frame may get through
    }

    public sealed record SolveResult(
        Outcome Outcome, string Message,
        IReadOnlyList<string> Cards,      // 80-character FITS cards of the WCS, when solved
        Seed? Next,                       // the seed for the next frame, when solved
        int Matched = 0, double RmsPixels = 0, double PixelScaleArcsec = 0, string Method = "",
        int Requests = 0, int Detected = 0);

    /// <summary>
    /// Solves one frame: sends the first FWHM rung's stars, adds the rungs the service asks for
    /// (<c>need_fwhm</c>) and sends again. <paramref name="seed"/> is the previous frame's solution.
    /// </summary>
    public static async Task<SolveResult> SolveAsync(float[] pixels, FrameInfo frame, Seed? seed, CancellationToken ct)
    {
        if (!IsRegistered)
            return Fail(Outcome.NoAccess, $"{Label} needs access first: click Request solver access in Tools → Plate Solve Setup.", 0);

        frame = WithServerOptics(frame);
        var ladder = StarFinder.FwhmLadder(frame.FocalLengthMm, frame.PixelSizeUm);
        var bg = StarFinder.BackgroundStats(pixels, frame.Width, frame.Height);
        if (!double.IsFinite(bg.Std) || bg.Std <= 0)
            return Fail(Outcome.NotSolved, "the frame has no usable pixels (blank, or all the same value)", 0);

        var lists = new Dictionary<string, List<StarFinder.Star>>();
        // A list is detected at the FWHM its key names, so it is the list the service asks for.
        void AddRung(double fwhm) => lists[StarFinder.Key(fwhm)] = StarFinder.Detect(pixels, frame.Width, frame.Height, fwhm, bg);
        await Task.Run(() => AddRung(ladder[0]), ct);

        // Every request counts against the quota: each one after the first must add a list, and the
        // service takes at most MaxLists of them.
        for (int requests = 1; ; requests++)
        {
            ct.ThrowIfCancellationRequested();
            var (status, json, quotaLeft, problem) = await PostSolveAsync(BuildRequest(frame, lists, seed), ct);
            if (quotaLeft is int q) QuotaRemaining = q;
            if (problem is not null) return Fail(Outcome.ServiceDown, problem, requests);
            switch (status)
            {
                case 401: return Fail(Outcome.NoAccess, $"{Label} no longer accepts this installation's access key (perhaps TransitLab was registered again on another computer with the same settings). Click Request solver access in Tools → Plate Solve Setup.", requests);
                case 403: return Fail(Outcome.NoAccess, $"Access to {Label} has been turned off for this installation.", requests);
                case 429: QuotaRemaining = 0;
                          return Fail(Outcome.QuotaUsedUp, $"Today's {Label} quota is used up; it starts again at 00:00 UTC. Choose another solver until then.", requests);
                case 503: return Fail(Outcome.Busy, $"{Label} is busy; try again in a minute", requests);
                case 413: return Fail(Outcome.NotSolved, "the star list was too large to send", requests);
                case 200: break;
                default:  return Fail(Outcome.Unavailable, $"{Label} is unavailable ({ServerError(json, null)}; HTTP {status})", requests);
            }

            int detected = lists.Values.Max(l => l.Count);
            if (json is not null && Bool(json, "ok") == true)
                return Solved(json, requests, detected);

            var missing = new List<double>();
            foreach (var n in Field(json, "need_fwhm") as JsonArray ?? [])
                if (FwhmOf(n) is double f && !lists.ContainsKey(StarFinder.Key(f)) && !missing.Contains(f)) missing.Add(f);
            if (missing.Count == 0 || lists.Count + missing.Count > MaxLists)
                return Fail(Outcome.NotSolved, ServerError(json, null), requests, detected);
            await Task.Run(() => { foreach (var f in missing) AddRung(f); }, ct);
        }
    }

    /// <summary>The service takes at most this many star lists in one request.</summary>
    internal const int MaxLists = 6;

    /// <summary>The FWHM a <c>need_fwhm</c> key names ("5.363"), or null for one that isn't a sensible FWHM.</summary>
    private static double? FwhmOf(JsonNode? key) =>
        key is JsonValue v && v.TryGetValue<string>(out var s) &&
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f is >= 0.5 and <= 100
            ? f : null;

    /// <summary>
    /// The frame with FOCALLEN and XPIXSZ only when the service accepts both (10–50000 mm, 0.5–100 µm), as
    /// its own checks require; otherwise neither, so both sides take the scale as unknown and use the same
    /// FWHM ladder (base 6 px). A camera program that writes FOCALLEN = 0 still gets its frames solved.
    /// </summary>
    internal static FrameInfo WithServerOptics(FrameInfo f) =>
        f.FocalLengthMm is double fl && pixelOk(f.PixelSizeUm) && fl is >= 10 and <= 50000
            ? f : f with { FocalLengthMm = null, PixelSizeUm = null };
    private static bool pixelOk(double? p) => p is double v && v is >= 0.5 and <= 100;

    private static SolveResult Fail(Outcome o, string message, int requests, int detected = 0) =>
        new(o, message, [], null, Requests: requests, Detected: detected);

    private static SolveResult Solved(JsonNode json, int requests, int detected)
    {
        var cards = new List<string>();
        foreach (var c in Field(json, "cards") as JsonArray ?? [])
            if (c is JsonArray { Count: >= 2 } a && Str(a[0]) is { Length: > 0 and <= 8 } key &&
                System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Z0-9_-]+$"))
                cards.Add(FormatCard(key, a[1], a.Count > 2 ? Str(a[2]) ?? "" : ""));
        var s = Field(json, "summary");
        // Without all five, no seed: the next frame gets a full solve.
        Seed? next = Num(s, "rotation_deg") is double rot && Str(s, "parity") is string parity &&
                     Num(s, "center_ra_deg") is double cra && Num(s, "center_dec_deg") is double cdec &&
                     Num(s, "pixel_scale_arcsec") is double scale
            ? new Seed(rot, parity, cra, cdec, scale) : null;
        if (!cards.Any(c => c.StartsWith("CTYPE1 ", StringComparison.Ordinal)) || !cards.Any(c => c.StartsWith("CRVAL1 ", StringComparison.Ordinal)))
            return Fail(Outcome.NotSolved, $"{Label} reported a solution, but its answer holds none", requests, detected);
        return new SolveResult(Outcome.Solved, "", cards, next,
            Matched: (int)Math.Clamp(Num(json, "num_matched") ?? 0, 0, int.MaxValue),
            RmsPixels: Num(json, "rms_pixels") ?? 0,
            PixelScaleArcsec: next?.PixelScaleArcsec ?? 0,
            Method: Str(json, "method") ?? "",
            Requests: requests, Detected: detected);
    }

    internal static JsonObject BuildRequest(FrameInfo f, Dictionary<string, List<StarFinder.Star>> lists, Seed? seed)
    {
        static JsonNode? Text(string s) => s.Length is > 0 and <= 40 ? JsonValue.Create(s) : null;
        var starLists = new JsonObject();
        foreach (var (key, stars) in lists)
        {
            var arr = new JsonArray();
            foreach (var st in stars) arr.Add(new JsonArray(st.X, st.Y, st.Flux));
            starLists[key] = arr;
        }
        var req = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["FOCALLEN"] = f.FocalLengthMm, ["XPIXSZ"] = f.PixelSizeUm,
                ["DATE-OBS"] = Text(f.DateObs), ["UT-OBS"] = Text(f.UtObs),
            },
            ["shape"] = new JsonArray(f.Height, f.Width),
            ["ra"] = f.Ra, ["dec"] = f.Dec, ["radius"] = f.RadiusDeg,
            ["star_lists"] = starLists,
        };
        if (seed is not null)
            req["seed"] = new JsonObject
            {
                ["rotation_deg"] = seed.RotationDeg, ["parity"] = seed.Parity,
                ["center_ra_deg"] = seed.CenterRaDeg, ["center_dec_deg"] = seed.CenterDecDeg,
                ["pixel_scale_arcsec"] = seed.PixelScaleArcsec,
            };
        return req;
    }

    /// <summary>One POST /solve. A problem reaching the service (no network, no such host, refused, no answer in
    /// time) comes back as text, not as an exception; Cancel still throws.</summary>
    private static async Task<(int Status, JsonNode? Json, int? QuotaLeft, string? Problem)> PostSolveAsync(JsonObject req, CancellationToken ct)
    {
        byte[] body;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                gz.Write(Encoding.UTF8.GetBytes(req.ToJsonString()));
            body = ms.ToArray();
        }
        var msg = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/solve") { Content = new ByteArrayContent(body) };
        msg.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        msg.Content.Headers.ContentEncoding.Add("gzip");
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        try
        {
            using var resp = await Http.SendAsync(msg, ct);
            int? left = resp.Headers.TryGetValues("X-Quota-Remaining", out var v) && int.TryParse(v.FirstOrDefault(), out var n) ? n : null;
            return ((int)resp.StatusCode, await ReadJsonAsync(resp, ct), left, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (0, null, null, ex is TaskCanceledException
                ? $"{Label} gave no answer in {Http.Timeout.TotalSeconds:F0} s"
                : $"{Label} couldn't be reached ({Reason(ex)})");
        }
    }

    private static async Task<JsonNode?> ReadJsonAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try { return JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    private static string ServerError(JsonNode? json, HttpResponseMessage? resp)
    {
        var e = Str(json, "error");
        if (e is { Length: > 200 }) e = e[..200];
        return string.IsNullOrWhiteSpace(e) ? resp is null ? "no reason given" : $"HTTP {(int)resp.StatusCode}" : e.Trim();
    }

    // Values of the service's answer, or null when one is missing or of another type than expected:
    // an answer of an unexpected shape is a failed solve or registration, never an exception.
    private static JsonNode? Field(JsonNode? obj, string name) => obj is JsonObject o && o.TryGetPropertyValue(name, out var v) ? v : null;
    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static string? Str(JsonNode? obj, string name) => Str(Field(obj, name));
    private static bool? Bool(JsonNode? obj, string name) => Field(obj, name) is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
    private static double? Num(JsonNode? obj, string name) =>
        Field(obj, name) is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;

    private static string Reason(Exception ex) => ex switch
    {
        TaskCanceledException => "no answer in time",
        HttpRequestException { InnerException: System.Net.Sockets.SocketException se } => se.Message.TrimEnd('.'),
        _ => ex.Message.TrimEnd('.'),
    };

    // ── FITS cards ────────────────────────────────────────────────────────────

    /// <summary>
    /// A FITS header card (80 characters) from one of the service's [key, value, comment]: a string
    /// quoted from column 11, a number right-aligned to column 30, as astropy writes them.
    /// </summary>
    internal static string FormatCard(string key, JsonNode? value, string comment)
    {
        string v;
        if (value is JsonValue jv && jv.TryGetValue<string>(out var s))
            v = $"'{s.Replace("'", "''").PadRight(8)}'".PadRight(20);
        else if (value is JsonValue jb && jb.TryGetValue<bool>(out var b))
            v = (b ? "T" : "F").PadLeft(20);
        else if (value is JsonValue jn && jn.GetValueKind() == JsonValueKind.Number)
        {
            var raw = jn.ToJsonString();
            v = raw.Contains('.') || raw.Contains('e') || raw.Contains('E')
                ? Real(jn.GetValue<double>()).PadLeft(20)
                : raw.PadLeft(20);
        }
        else v = "".PadLeft(20);
        var card = $"{key,-8}= {v}";
        if (comment.Length > 0) card += " / " + comment;
        card = new string(card.Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
        return card.Length > 80 ? card[..80] : card.PadRight(80);
    }

    /// <summary>A real number in at most 20 characters, as precise as fits, always with a decimal point.</summary>
    internal static string Real(double d)
    {
        foreach (var fmt in new[] { "R", "G17", "G16", "G15", "G14", "G13", "G12" })
        {
            var t = d.ToString(fmt, CultureInfo.InvariantCulture);
            int e = t.IndexOf('E');
            var mantissa = e < 0 ? t : t[..e];
            if (!mantissa.Contains('.')) t = mantissa + ".0" + (e < 0 ? "" : t[e..]);
            if (t.Length <= 20) return t;
        }
        return d.ToString("E12", CultureInfo.InvariantCulture);
    }
}
