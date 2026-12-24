using System;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Issue #96: is the installed EXOTIC 4.3.2 pre-release behind the latest commit on its GitHub
/// branch? A pre-release install reports a setuptools-scm version such as
/// "4.3.2.dev130+g6efeab8f1.d20260829", where g6efeab8f1 is the installed commit. This compares
/// that with the branch HEAD through the GitHub API (unauthenticated: 60 requests/hour per IP,
/// and this makes at most two). Never throws: a failure is a <see cref="State.CouldNotCheck"/>.
/// </summary>
public static class ExoticPrereleaseCheckService
{
    public const string Repo   = "rzellem/EXOTIC";
    public const string Branch = ExoticInstallService.PrereleaseBranchName;

    public enum State { UpToDate, Behind, NotOnBranch, CouldNotCheck }

    public record CheckResult(State State, string HeadSha = "", DateTime? HeadDateUtc = null,
                              int CommitsBehind = 0, string Message = "")
    {
        public string HeadShort => HeadSha.Length >= 7 ? HeadSha[..7] : HeadSha;
    }

    /// <summary>Web page listing the branch's commits, for "what changed".</summary>
    public static string CommitsUrl => $"https://github.com/{Repo}/commits/{Branch}";

    private static readonly HttpClient Http = CreateHttp();
    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("TransitLab");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    /// <summary>True for a 4.3.2 pre-release version string ("4.3.2.dev…").</summary>
    public static bool IsPrerelease(string? version) =>
        version?.StartsWith("4.3.2.dev", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The installed commit's short hash from a setuptools-scm version ("…+g6efeab8f1…"), or null.</summary>
    public static string? InstalledHash(string? version)
    {
        if (!IsPrerelease(version)) return null;
        var m = Regex.Match(version!, @"\+g([0-9a-f]{7,40})(?:\.|$)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    public static async Task<CheckResult> CheckAsync(string? installedVersion, CancellationToken ct = default)
    {
        var hash = InstalledHash(installedVersion);
        if (hash is null)
            return new CheckResult(State.CouldNotCheck, Message: $"the installed version \"{installedVersion}\" has no commit hash to compare");
        try
        {
            var head = JsonNode.Parse(await GetAsync($"https://api.github.com/repos/{Repo}/commits/{Branch}", ct));
            var sha  = head?["sha"]?.GetValue<string>() ?? "";
            if (sha.Length == 0) return new CheckResult(State.CouldNotCheck, Message: "GitHub returned no commit for the branch");
            DateTime? date = DateTime.TryParse(head?["commit"]?["committer"]?["date"]?.GetValue<string>(),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

            if (sha.StartsWith(hash, StringComparison.OrdinalIgnoreCase))
                return new CheckResult(State.UpToDate, sha, date);

            // compare/<installed>...<head>: "ahead" = the branch has commits the install lacks.
            using var resp = await Http.GetAsync($"https://api.github.com/repos/{Repo}/compare/{hash}...{sha}", ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new CheckResult(State.NotOnBranch, sha, date, Message: "the installed commit isn't on GitHub");
            resp.EnsureSuccessStatusCode();
            var cmp = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            var status = cmp?["status"]?.GetValue<string>() ?? "";
            int ahead  = cmp?["ahead_by"]?.GetValue<int>() ?? 0;
            return status switch
            {
                "identical" => new CheckResult(State.UpToDate, sha, date),
                "ahead"     => new CheckResult(State.Behind, sha, date, ahead),
                _           => new CheckResult(State.NotOnBranch, sha, date, ahead,
                                   $"the installed commit isn't on the {Branch} branch (GitHub: {status})"),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            if (ct.IsCancellationRequested) throw;
            return new CheckResult(State.CouldNotCheck, Message: ex.Message);
        }
    }

    private static async Task<string> GetAsync(string url, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>One line for a notice or the Setup status.</summary>
    public static string Describe(CheckResult r) => r.State switch
    {
        State.UpToDate    => "✓  Your EXOTIC pre-release is up to date with the latest dev-branch commit" +
                             (r.HeadDateUtc is { } d0 ? $" ({d0:yyyy-MM-dd})." : "."),
        State.Behind      => $"Your EXOTIC pre-release is {r.CommitsBehind} commit{(r.CommitsBehind == 1 ? "" : "s")} behind the latest dev branch" +
                             (r.HeadDateUtc is { } d1 ? $" (latest: {d1:yyyy-MM-dd})." : "."),
        State.NotOnBranch => "The installed EXOTIC pre-release build is not from the current pre-release branch.",
        _                 => $"Couldn't check for an EXOTIC pre-release update: {r.Message}",
    };
}
