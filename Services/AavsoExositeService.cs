using HtmlAgilityPack;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

public record AavsoSiteEquip(string Id, string Name);

/// <summary>
/// Handles Auth0 login and multipart upload to apps.aavso.org/exosite.
/// Create one instance per login session; dispose when done.
/// </summary>
public sealed class AavsoExositeService : IDisposable
{
    private readonly HttpClient _http;

    public AavsoExositeService()
    {
        var handler = new HttpClientHandler
        {
            CookieContainer          = new CookieContainer(),
            UseCookies               = true,
            AllowAutoRedirect        = true,
            MaxAutomaticRedirections = 20,
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Add("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
    }

    // ── HTTP helpers ──────────────────────────────────────────────────────────

    // Issue #99: the diagnostics log is a file users send to other people, so secrets in form
    // fields are never written: the password at all, CSRF tokens only as present/missing.
    public static string Redact(string key, string value) =>
        key.Equals("password", StringComparison.OrdinalIgnoreCase) ? "[REDACTED]"
        : key.Contains("csrf", StringComparison.OrdinalIgnoreCase) ? (string.IsNullOrEmpty(value) ? "[missing]" : "[present]")
        : value;

    /// <summary>A Set-Cookie value with the cookie's value hidden and its attributes kept:
    /// "app1_session=abc; expires=…; Path=/" → "app1_session=[REDACTED]; expires=…; Path=/".</summary>
    public static string RedactSetCookie(string setCookie)
    {
        int semi = setCookie.IndexOf(';');
        string first = semi < 0 ? setCookie : setCookie[..semi];
        string rest  = semi < 0 ? "" : setCookie[semi..];
        int eq = first.IndexOf('=');
        return eq < 0 ? setCookie : first[..(eq + 1)] + "[REDACTED]" + rest;
    }

    // Response headers worth a line in the log; the rest (CF-Ray, ETag, Alt-Svc, HSTS, …) is
    // boilerplate that buried the useful lines.
    private static readonly HashSet<string> LoggedHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "Location", "Content-Type", "Content-Length", "Set-Cookie", "Retry-After",
          "x-ratelimit-remaining", "x-ratelimit-limit", "x-ratelimit-reset" };

    private static async Task LogResponseAsync(HttpResponseMessage r, bool logPageSummary = false)
    {
        try
        {
            SessionLogService.Write($"[AAVSO HTTP] <-- {(int)r.StatusCode} {r.ReasonPhrase}  final-url: {r.RequestMessage?.RequestUri}");
            int skipped = 0;
            foreach (var h in r.Headers.Concat(r.Content.Headers))
            {
                if (!LoggedHeaders.Contains(h.Key)) { skipped++; continue; }
                foreach (var v in h.Value)
                    SessionLogService.Write($"[AAVSO HTTP]     {h.Key}: " +
                        (h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ? RedactSetCookie(v) : v));
            }
            if (skipped > 0) SessionLogService.Write($"[AAVSO HTTP]     ({skipped} other headers not logged)");
            if (logPageSummary)
                SessionLogService.Write($"[AAVSO HTTP]     page: {PageSummary(await r.Content.ReadAsStringAsync())}");
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[AAVSO HTTP]     (failed to log response: {ex.Message})");
        }
    }

    /// <summary>
    /// A short, safe description of an HTML page for the log: its title and the visible text of any
    /// error/alert elements, capped — never the whole page (60 KB, with tokens in hidden inputs).
    /// </summary>
    public static string PageSummary(string html, int cap = 400)
    {
        try
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var title = HtmlEntity.DeEntitize(doc.DocumentNode.SelectSingleNode("//title")?.InnerText ?? "").Trim();
            var alerts = (doc.DocumentNode.SelectNodes(
                    "//*[@role='alert' or contains(@class,'ulp-') and contains(@class,'error') " +
                    "or contains(concat(' ',normalize-space(@class),' '),' alert ') or contains(@class,'alert-') " +
                    "or contains(concat(' ',normalize-space(@class),' '),' errorlist ')]")
                    ?? Enumerable.Empty<HtmlNode>())
                .Select(n => System.Text.RegularExpressions.Regex.Replace(HtmlEntity.DeEntitize(n.InnerText), @"\s+", " ").Trim())
                .Where(t => t.Length > 0).Distinct().ToList();
            var s = $"title=\"{title}\"" + (alerts.Count > 0 ? $", alerts: {string.Join(" | ", alerts)}" : ", no alert text") +
                    $" ({html.Length} chars)";
            return s.Length <= cap ? s : s[..cap] + "…";
        }
        catch (Exception ex) { return $"(could not read page: {ex.Message})"; }
    }

    /// <summary>"email" or "username (no @)" — what kind of entry the login used (issue #99).</summary>
    public static string EntryKind(string entry) => entry.Contains('@') ? "email" : "username (no @)";

    private async Task<(string Html, string Url)> GetAsync(string url, CancellationToken ct)
    {
        SessionLogService.Write($"[AAVSO HTTP] --> GET {url}");
        var r = await _http.GetAsync(url, ct);
        await LogResponseAsync(r);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadAsStringAsync(ct),
                r.RequestMessage?.RequestUri?.ToString() ?? url);
    }

    private async Task<(string Html, string Url)> PostFormAsync(
        string url, IEnumerable<KeyValuePair<string, string>> data,
        string referer, CancellationToken ct)
    {
        var dataList = data.ToList();
        SessionLogService.Write($"[AAVSO HTTP] --> POST {url}  (referer: {referer})");
        foreach (var kv in dataList)
            SessionLogService.Write($"[AAVSO HTTP]     {kv.Key} = {Redact(kv.Key, kv.Value)}");

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Referrer     = new Uri(referer);
        req.Content              = new FormUrlEncodedContent(dataList);
        var r = await _http.SendAsync(req, ct);
        await LogResponseAsync(r);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadAsStringAsync(ct),
                r.RequestMessage?.RequestUri?.ToString() ?? url);
    }

    /// <summary>
    /// POST of the Auth0 credentials form. Unlike PostFormAsync, a 4xx answer
    /// does not throw: Auth0 Universal Login replies 400 with the login page
    /// re-rendered and the reason in an error element (e.g. "Wrong email or
    /// password"), and the caller needs that page to tell the user why.
    /// </summary>
    private async Task<(string Html, string Url, int Status)> PostLoginFormAsync(
        string url, IEnumerable<KeyValuePair<string, string>> data,
        string referer, CancellationToken ct)
    {
        var dataList = data.ToList();
        SessionLogService.Write($"[AAVSO HTTP] --> POST {url}  (referer: {referer})");
        foreach (var kv in dataList)
            SessionLogService.Write($"[AAVSO HTTP]     {kv.Key} = {Redact(kv.Key, kv.Value)}");

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Referrer = new Uri(referer);
        req.Content          = new FormUrlEncodedContent(dataList);
        var r = await _http.SendAsync(req, ct);
        await LogResponseAsync(r);
        var status = (int)r.StatusCode;
        if (status < 400 || status >= 500) r.EnsureSuccessStatusCode();
        return (await r.Content.ReadAsStringAsync(ct),
                r.RequestMessage?.RequestUri?.ToString() ?? url, status);
    }

    /// <summary>
    /// Reads Auth0's error from a re-rendered login page: the first
    /// span.ulp-input-error-message / [data-error-code] element with text.
    /// Returns (code, text); either may be empty.
    /// </summary>
    private static (string Code, string Text) ParseAuth0Error(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var nodes = doc.DocumentNode.SelectNodes("//*[@data-error-code]")
                    ?? Enumerable.Empty<HtmlNode>();
        string code = "", text = "";
        foreach (var n in nodes)
        {
            if (code.Length == 0) code = n.GetAttributeValue("data-error-code", "").Trim();
            var t = HtmlEntity.DeEntitize(n.InnerText).Trim();
            if (t.Length > 0) { text = t; code = n.GetAttributeValue("data-error-code", code).Trim(); break; }
        }
        if (text.Length == 0)
        {
            var alt = doc.DocumentNode.SelectSingleNode(
                "//*[contains(concat(' ',normalize-space(@class),' '),' ulp-input-error-message ') or " +
                "contains(concat(' ',normalize-space(@class),' '),' ulp-error-info ')]");
            if (alt is not null) text = HtmlEntity.DeEntitize(alt.InnerText).Trim();
        }
        return (code, text);
    }

    private static string LoginFailureMessage(string code, string text, string username)
    {
        var reason = text.Length > 0 ? text
                   : code.Length > 0 ? code
                   : "AAVSO rejected the login";
        var msg = $"✗  Login failed — AAVSO says: {reason}";
        if (code.Contains("captcha", StringComparison.OrdinalIgnoreCase))
            msg += ". AAVSO wants a CAPTCHA: log in once at apps.aavso.org in a web browser, then try again here";
        else if (!username.Contains('@'))
            msg += ". AAVSO logins use your EMAIL ADDRESS, not your username";
        return msg;
    }

    // ── HTML helpers ──────────────────────────────────────────────────────────

    private static Dictionary<string, string> ParseFormInputs(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in doc.DocumentNode.SelectNodes("//input[@name]") ?? Enumerable.Empty<HtmlNode>())
        {
            var name = node.GetAttributeValue("name", "");
            if (!string.IsNullOrEmpty(name))
                result[name] = node.GetAttributeValue("value", "");
        }
        return result;
    }

    private static string ResolveAction(string action, string baseUrl)
    {
        if (string.IsNullOrEmpty(action)) return baseUrl;
        if (action.StartsWith('/'))
        {
            var uri = new Uri(baseUrl);
            return $"{uri.Scheme}://{uri.Host}{action}";
        }
        return action.StartsWith("http") ? action : baseUrl;
    }

    private static string? ParseFormAction(string html, string baseUrl)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var form = doc.DocumentNode.SelectSingleNode("//form");
        if (form is null) return null;
        return ResolveAction(form.GetAttributeValue("action", "").Trim(), baseUrl);
    }

    private static bool HasRelayForm(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return doc.DocumentNode.SelectSingleNode("//form[@id='oauth2Form']") is not null ||
               doc.DocumentNode.SelectSingleNode(
                   "//form[translate(@method,'POST','post')='post']") is not null;
    }

    private static List<AavsoSiteEquip> ParseSelect(string html, string selectName)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var sel = doc.DocumentNode.SelectSingleNode($"//select[@name='{selectName}']");
        if (sel is null)
        {
            SessionLogService.Write($"[AAVSO Login] WARNING — <select name=\"{selectName}\"> not found in page HTML");
            return [];
        }
        var result = new List<AavsoSiteEquip>();
        foreach (var opt in sel.SelectNodes(".//option") ?? Enumerable.Empty<HtmlNode>())
        {
            var val  = opt.GetAttributeValue("value", "").Trim();
            var text = opt.InnerText.Trim();
            if (!string.IsNullOrEmpty(val))
            {
                result.Add(new AavsoSiteEquip(val, text));
            }
            else
            {
                // Log any option that is being skipped so we can diagnose missing entries
                SessionLogService.Write($"[AAVSO Login] Skipped {selectName} option with empty value — text: \"{text}\"");
            }
        }
        return result;
    }

    // ── Login ─────────────────────────────────────────────────────────────────

    public async Task<(bool Success, string Message, List<AavsoSiteEquip> Sites, List<AavsoSiteEquip> Equips)>
        LoginAsync(string username, string password, Action<string> status, CancellationToken ct)
    {
        // Which step is running, for the log when one fails (issue #99): a timeout or a 5xx at
        // step 1 is a different problem from a credential rejection at step 2.
        string step = "step 1 (apps.aavso.org)";
        try
        {
            const string loginUrl  = "https://apps.aavso.org/accounts/login/?next=/exosite/submit";
            const string submitUrl = "https://apps.aavso.org/exosite/submit";

            SessionLogService.Write($"[AAVSO Login] Starting login; entry looks like: {EntryKind(username)}");
            status("⟳  Step 1/2: Connecting to AAVSO…");
            var (html, url) = await GetAsync(loginUrl, ct);

            // Follow relay form if not yet on Auth0
            if (!url.Contains("auth.aavso.org") && HasRelayForm(html))
            {
                var action = ParseFormAction(html, url) ?? url;
                var data   = ParseFormInputs(html);
                (html, url) = await PostFormAsync(action, data, url, ct);
            }

            // Auth0 login page
            if (url.Contains("auth.aavso.org"))
            {
                step = "step 2 (auth.aavso.org credentials)";
                var action = ParseFormAction(html, url) ?? url;
                var data   = ParseFormInputs(html);
                data["username"] = username;
                data["password"] = password;
                int loginStatus;
                (html, url, loginStatus) = await PostLoginFormAsync(action, data, url, ct);

                if (loginStatus >= 400)
                {
                    var (code, text) = ParseAuth0Error(html);
                    SessionLogService.Write(
                        $"[AAVSO Login] Rejected by AAVSO at {step}: HTTP {loginStatus}, " +
                        $"error-code=\"{code}\", message=\"{text}\", entry looks like: {EntryKind(username)}");
                    if (code.Length == 0 && text.Length == 0)
                        SessionLogService.Write($"[AAVSO Login]     page: {PageSummary(html)}");
                    return (false, LoginFailureMessage(code, text, username), [], []);
                }

                if (url.Contains("auth.aavso.org"))
                {
                    var lower = html.ToLowerInvariant();
                    if (url.Contains("error") || lower.Contains("wrong") ||
                        lower.Contains("invalid") || lower.Contains("incorrect"))
                    {
                        var (code, text) = ParseAuth0Error(html);
                        SessionLogService.Write(
                            $"[AAVSO Login] Rejected by AAVSO at {step}: HTTP 200 (login page shown again), " +
                            $"error-code=\"{code}\", message=\"{text}\", entry looks like: {EntryKind(username)}");
                        if (code.Length == 0 && text.Length == 0)
                            SessionLogService.Write($"[AAVSO Login]     page: {PageSummary(html)}");
                        return (false, LoginFailureMessage(code, text, username), [], []);
                    }

                    if (HasRelayForm(html))
                    {
                        var ra = ParseFormAction(html, url) ?? url;
                        var rd = ParseFormInputs(html);
                        (html, url) = await PostFormAsync(ra, rd, url, ct);
                    }
                }
            }

            step = "step 3 (submit page)";
            status("⟳  Step 2/2: Fetching site and equipment lists…");
            var (submitHtml, submitUrl2) = await GetAsync(submitUrl, ct);

            if (submitUrl2.Contains("auth.aavso.org"))
            {
                var (code, text) = ParseAuth0Error(submitHtml);
                SessionLogService.Write(
                    $"[AAVSO Login] FAILED at {step}: sent back to the AAVSO login page, " +
                    $"error-code=\"{code}\", message=\"{text}\", entry looks like: {EntryKind(username)}");
                SessionLogService.Write($"[AAVSO Login]     page: {PageSummary(submitHtml)}");
                return (false, code.Length > 0 || text.Length > 0
                    ? LoginFailureMessage(code, text, username)
                    : "✗  Authentication failed — could not access submit page", [], []);
            }

            var sites  = ParseSelect(submitHtml, "site");
            var equips = ParseSelect(submitHtml, "equipment");

            SessionLogService.Write($"[AAVSO Login] User: {username}");
            SessionLogService.Write($"[AAVSO Login] Sites found ({sites.Count}): {string.Join(", ", sites.Select(s => $"\"{s.Name}\" (id={s.Id})"))}");
            SessionLogService.Write($"[AAVSO Login] Equipment found ({equips.Count}): {string.Join(", ", equips.Select(e => $"\"{e.Name}\" (id={e.Id})"))}");

            var note   = (sites.Count == 0 || equips.Count == 0)
                ? "  (enter site/equipment manually)" : "";

            var result = $"✓  Logged in{note}";
            SessionLogService.Write($"[AAVSO Login] {result}");
            return (true, result, sites, equips);
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[AAVSO Login] FAILED at {step} — {ex.GetType().Name}: {ex.Message}");
            return (false, $"✗  {ex.GetType().Name}: {ex.Message}", [], []);
        }
    }

    // ── Upload ────────────────────────────────────────────────────────────────

    public async Task<(bool Success, string Message)> UploadAsync(
        string reportPath, string? lcPath,
        string siteId, string equipId,
        string obscode, CancellationToken ct)
    {
        string step = "GET submit page";
        try
        {
            const string submitUrl = "https://apps.aavso.org/exosite/submit";

            var (html, _) = await GetAsync(submitUrl, ct);
            step = "multipart POST";
            var inputs    = ParseFormInputs(html);
            var csrf      = inputs.TryGetValue("csrfmiddlewaretoken", out var c) ? c : "";

            var reportBytes = PatchObscode(reportPath, obscode);
            var reportName  = Path.GetFileName(reportPath);

            SessionLogService.Write($"[AAVSO HTTP] --> POST {submitUrl}  (multipart upload)");
            SessionLogService.Write($"[AAVSO HTTP]     hidden inputs seen on submit page: {string.Join(", ", inputs.Keys)}");
            SessionLogService.Write($"[AAVSO HTTP]     csrfmiddlewaretoken={Redact("csrfmiddlewaretoken", csrf)}  site={siteId}  equipment={equipId}  obscode={obscode}");
            SessionLogService.Write($"[AAVSO HTTP]     report={reportName} ({reportBytes.Length} bytes)  image={(string.IsNullOrEmpty(lcPath) || !File.Exists(lcPath) ? "(none)" : Path.GetFileName(lcPath))}");

            var form = new MultipartFormDataContent();
            form.Add(new StringContent(csrf),    "csrfmiddlewaretoken");
            form.Add(new StringContent(siteId),  "site");
            form.Add(new StringContent(equipId), "equipment");
            form.Add(new StringContent("on"),    "terms");
            form.Add(new StringContent("true"),  "submit");

            var reportContent = new ByteArrayContent(reportBytes);
            reportContent.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            form.Add(reportContent, "report", reportName);

            if (!string.IsNullOrEmpty(lcPath) && File.Exists(lcPath))
            {
                var imgContent = new ByteArrayContent(File.ReadAllBytes(lcPath));
                imgContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(imgContent, "image", Path.GetFileName(lcPath));
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, submitUrl);
            req.Headers.Referrer = new Uri(submitUrl);
            req.Content = form;

            var resp = await _http.SendAsync(req, ct);
            await LogResponseAsync(resp, logPageSummary: true);
            resp.EnsureSuccessStatusCode();

            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? submitUrl;
            var body     = await resp.Content.ReadAsStringAsync(ct);
            var lower    = body.ToLowerInvariant();

            bool success = finalUrl.TrimEnd('/') != submitUrl.TrimEnd('/') ||
                           lower.Contains("upload successful") ||
                           lower.Contains("successfully submitted");

            if (!success)
            {
                var doc2 = new HtmlDocument();
                doc2.LoadHtml(body);
                var alerts = doc2.DocumentNode.SelectNodes(
                    "//*[contains(@class,'alert') or contains(@class,'error')]");
                var texts = (alerts ?? Enumerable.Empty<HtmlNode>())
                    .Select(n => n.InnerText.Trim()).Where(t => t.Length > 0).ToList();

                if (texts.Any(t => t.ToLowerInvariant().Contains("successful")))
                    success = true;
                else if (texts.Count > 0)
                    return (false, $"⚠  Upload rejected: {string.Join("; ", texts.Take(2))}");
            }

            return success
                ? (true,  "✓  Uploaded successfully.")
                : (false, "⚠  Upload rejected (stayed on submit page)");
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[AAVSO Upload] FAILED at {step} — {ex.GetType().Name}: {ex.Message}");
            return (false, $"✗  Upload failed: {ex.Message}");
        }
    }

    private static byte[] PatchObscode(string filePath, string obscode)
    {
        var sb = new StringBuilder();
        foreach (var line in File.ReadAllLines(filePath, Encoding.UTF8))
        {
            sb.AppendLine(line.TrimEnd() == "#OBSCODE=" && !string.IsNullOrEmpty(obscode)
                ? $"#OBSCODE={obscode}" : line);
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public void Dispose() => _http.Dispose();
}
