using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using TransitLab.Services;
using TransitLab.ViewModels;

// Issue #133: StarFix Online. TransitLab's own star finder against photutils' answers for the same frame, and
// the whole solve through PlateSolveService.SolveAsync with a stand-in for the service.
static partial class PlateSolveTests
{
    private static async Task StarFixOnlineAsync()
    {
        await Run("The star finder finds what photutils finds in the same frame, at the same positions and fluxes (#133)", StarFinderMatchesPhotutils);
        await Run("StarFix Online sends the first FWHM rung, adds the rungs asked for, and writes the solution into the frame (#133)", StarFixOnlineSolves);
        await Run("Each frame's solution seeds the next; a seeded solve that fails is tried once more without it (#133)", StarFixOnlineSeeds);
        await Run("Without access, or with today's quota used up, StarFix Online is asked once and the run says why (#133)", StarFixOnlineNoAccess);
        await Run("A busy or unreachable StarFix Online fails that frame only, and says so (#133)", StarFixOnlineDown);
        await Run("A list asked for that isn't on TransitLab's ladder is made at that FWHM, and no frame asks without end (#133)", StarFixOnlineOffLadder);
        await Run("A frame whose FOCALLEN or XPIXSZ the service can't take is sent without both, on the unknown-scale ladder (#133)", StarFixOnlineBadOptics);
        await Run("An unreachable StarFix Online is given up after the first frame, one with server errors after five in a row (#133)", StarFixOnlineUnreachableRun);
        await Run("Request solver access keeps one installation ID and the token, and logs neither (#133)", StarFixOnlineRegister);
        await Run("An answer of an unexpected shape is a failure with a message, not an exception (#133)", StarFixOnlineOddAnswers);
        await Run("Plate Solve Setup offers StarFix Online as the active and the fallback solver, without EXOTIC (#133)", StarFixOnlineSetup);
        await Run("StarFix Online solves the first frame only, even with Solve ALL images ticked (#134)", StarFixOnlineFirstFrameOnly);
        await Run("StarFix Online is the fallback for first-frame solves only, never in a run that solves all frames (#134)", StarFixOnlineNoAllFramesFallback);
    }

    private const string TestToken = "sfx_00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private static string StarField => Path.Combine(AppContext.BaseDirectory, "fixtures", "starfinder", "field.fits");

    // ── The stand-in for the service ──────────────────────────────────────────

    /// <summary>Answers /solve and /register as the service does; records every request (headers and JSON body).</summary>
    private sealed class OnlineStandIn : HttpMessageHandler
    {
        public readonly List<(string Path, JsonObject Body, HttpRequestMessage Request)> Calls = [];
        public Func<int, JsonObject, (HttpStatusCode Status, string Body)> Reply = (_, _) => (HttpStatusCode.OK, """{"ok":false,"error":"no"}""");
        public bool Unreachable;
        public int QuotaLeft = 2999;

        public OnlineStandIn() => typeof(HttpMessageInvoker)
            .GetField("_handler", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(typeof(StarFixOnlineService).GetField("Http", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null), this);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            if (request.Content?.Headers.ContentEncoding.Contains("gzip") == true)
            {
                using var gz = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                using var ms = new MemoryStream();
                gz.CopyTo(ms);
                bytes = ms.ToArray();
            }
            var body = JsonNode.Parse(Encoding.UTF8.GetString(bytes)) as JsonObject ?? [];
            lock (Calls) Calls.Add((request.RequestUri!.AbsolutePath, body, request));
            if (Unreachable) throw new HttpRequestException("No such host is known.");
            var (status, text) = Reply(Calls.Count, body);
            var resp = new HttpResponseMessage(status) { Content = new StringContent(text) };
            if (status == HttpStatusCode.OK) resp.Headers.Add("X-Quota-Remaining", (QuotaLeft--).ToString());
            return resp;
        }
    }

    private static string SolvedReply(double crval1, double rotation = 12.5, bool sip = false) => new JsonObject
    {
        ["ok"] = true,
        ["cards"] = new JsonArray(
            new JsonArray("WCSAXES", 2, "Number of WCS axes"),
            new JsonArray("CTYPE1", sip ? "RA---TAN-SIP" : "RA---TAN", "TAN"), new JsonArray("CTYPE2", sip ? "DEC--TAN-SIP" : "DEC--TAN", "TAN"),
            new JsonArray("RADESYS", "ICRS", "Gaia DR3 reference frame"),
            new JsonArray("CRPIX1", 100.5, "x"), new JsonArray("CRPIX2", 80.5, "y"),
            new JsonArray("CRVAL1", crval1, "RA at reference pixel (deg)"), new JsonArray("CRVAL2", 9.4632, "Dec"),
            new JsonArray("CD1_1", -2.7995656090739456e-05, "m"), new JsonArray("CD1_2", 0.0, "m"),
            new JsonArray("CD2_1", 0.0, "m"), new JsonArray("CD2_2", 7.168299022578e-04, "m"),
            new JsonArray("A_ORDER", sip ? 2 : 0, "SIP"), new JsonArray("A_2_0", 1.25e-7, "SIP")),
        ["summary"] = new JsonObject
        {
            ["rotation_deg"] = rotation, ["parity"] = "normal", ["center_ra_deg"] = crval1, ["center_dec_deg"] = 9.4632, ["pixel_scale_arcsec"] = 2.856,
        },
        ["num_matched"] = 37, ["rms_pixels"] = 0.42, ["fwhm_used"] = 3.0, ["method"] = "full", ["server_seconds"] = 0.04,
    }.ToJsonString();

    private static string[] StarFieldFrames(int count)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Work, Guid.NewGuid().ToString("N"))).FullName;
        return [.. Enumerable.Range(1, count).Select(i =>
        {
            var path = Path.Combine(dir, $"f{i}.fits");
            File.Copy(StarField, path);
            SetCards(path, ("DATE-OBS", $"'2026-12-18T08:5{i}:00'"));
            return path;
        })];
    }

    private static PlateSolveService.SolverConfig OnlineConfig(bool all = true) =>
        new(StarFixOnlineService.Key, "", SearchRadius: 60, SolveAllFrames: all);

    /// <summary>A run of every frame in the folder with StarFix Online. Runs give it the first frame only (#134),
    /// so this drives the frame loop itself, which still seeds frames and gives the service up when it must.</summary>
    private static async Task<PlateSolveService.Result> SolveOnlineRun(string first)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var t = typeof(PlateSolveService);
        await using var solver = (PlateSolveService.IFrameSolver)t.GetMethod("CreateFrameSolver", flags)!
            .Invoke(null, [StarFixOnlineService.Key, OnlineConfig(), Path.GetDirectoryName(first)!, null])!;
        return await (Task<PlateSolveService.Result>)t.GetMethod("SolveAllFramesAsync", flags)!
            .Invoke(null, [first, solver, null, null, CancellationToken.None, null])!;
    }

    // ── The star finder ───────────────────────────────────────────────────────

    private static Task StarFinderMatchesPhotutils()
    {
        // A synthetic field (a hot pixel, a streak, a star at the edge, a close pair) and a real MicroObservatory
        // cutout with many detections near the sharpness and roundness limits.
        foreach (var frame in new[] { StarField, Path.Combine(Path.GetDirectoryName(StarField)!, "mobs_cutout.fits") })
        {
            var name = Path.GetFileName(frame);
            var expected = JsonNode.Parse(File.ReadAllText(Path.ChangeExtension(frame, ".photutils.json")))!;
            var img = FitsImageService.Load(frame);
            var bg = StarFinder.BackgroundStats(img.Pixels, img.Width, img.Height);
            var stats = expected["stats"]!.AsArray().Select(v => v!.GetValue<double>()).ToArray();
            Check(Math.Abs(bg.Mean - stats[0]) < 1e-9 && Math.Abs(bg.Median - stats[1]) < 1e-9 && Math.Abs(bg.Std - stats[2]) < 1e-9,
                  $"{name}: background {bg} instead of {string.Join(", ", stats)}");
            var hdr = FitsHeaderService.Read(frame);
            var ladder = StarFinder.FwhmLadder(hdr.GetDouble("FOCALLEN"), hdr.GetDouble("XPIXSZ"));
            var keys = expected["lists"]!.AsObject().Select(p => p.Key).ToArray();
            Check(ladder.Select(StarFinder.Key).SequenceEqual(keys), $"{name}: FWHM ladder {string.Join(" ", ladder.Select(StarFinder.Key))} instead of {string.Join(" ", keys)}");
            foreach (var fwhm in ladder)
            {
                var found = StarFinder.Detect(img.Pixels, img.Width, img.Height, fwhm, bg);
                var key = $"{name}, FWHM {StarFinder.Key(fwhm)}";
                Check(found.Zip(found.Skip(1)).All(p => p.First.Flux >= p.Second.Flux), $"{key}: not brightest first");
                // Stars of exactly the same flux come in numpy's order, which isn't fixed: compare in one order.
                var mine = found.OrderByDescending(s => s.Flux).ThenBy(s => s.X).ThenBy(s => s.Y).ToList();
                var theirs = expected["lists"]![StarFinder.Key(fwhm)]!.AsArray().Select(s => s!.AsArray().Select(v => v!.GetValue<double>()).ToArray())
                    .OrderByDescending(s => s[2]).ThenBy(s => s[0]).ThenBy(s => s[1]).ToList();
                Check(mine.Count == theirs.Count, $"{key}: {mine.Count} stars instead of {theirs.Count}");
                for (int i = 0; i < theirs.Count; i++)
                    Check(Math.Abs(mine[i].X - theirs[i][0]) <= 0.0011 && Math.Abs(mine[i].Y - theirs[i][1]) <= 0.0011 &&
                          Math.Abs(mine[i].Flux - theirs[i][2]) <= 0.011,
                          $"{key}, star {i}: {mine[i]} instead of ({string.Join(", ", theirs[i])})");
            }
        }
        return Task.CompletedTask;
    }

    // ── Solving ───────────────────────────────────────────────────────────────

    private static async Task StarFixOnlineSolves()
    {
        var web = new OnlineStandIn();
        StarFixOnlineService.Token = TestToken;
        var frame = StarFieldFrames(1)[0];
        SetCards(frame, ("CTYPE1", "'RA---TAN'"), ("PC1_1", "1.0"), ("CROTA2", "45.0"));   // an earlier solution
        var pixels = Pixels(frame);
        var log = LogPosition();
        web.Reply = (n, _) => n == 1
            ? (HttpStatusCode.OK, """{"ok":false,"need_fwhm":["5.100"],"error":"needs more stars"}""")
            : (HttpStatusCode.OK, SolvedReply(129.25, sip: true));

        var r = await Solve(frame, OnlineConfig(all: false));

        Check(r.Success, $"not solved: {r.Message}");
        Check(web.Calls.Count == 2, $"{web.Calls.Count} requests instead of 2");
        var (path, first, request) = web.Calls[0];
        var img = FitsImageService.Load(frame);
        var bg = StarFinder.BackgroundStats(img.Pixels, img.Width, img.Height);
        Check(path == "/solve", $"sent to {path}");
        Check(request.Headers.Authorization?.ToString() == "Bearer " + TestToken, "no access token");
        Check(request.Headers.UserAgent.ToString().StartsWith("TransitLab/"), $"User-Agent {request.Headers.UserAgent}");
        Check(first["star_lists"]!.AsObject().Select(p => p.Key).SequenceEqual(["3.000"]), $"first lists: {first["star_lists"]!.AsObject().Select(p => p.Key).Aggregate((a, b) => a + " " + b)}");
        Check(first["star_lists"]!["3.000"]!.AsArray().Count == StarFinder.Detect(img.Pixels, img.Width, img.Height, 3.0, bg).Count, "the first list isn't the star finder's");
        Check(first["shape"]!.ToJsonString() == "[160,200]", $"shape {first["shape"]!.ToJsonString()}");
        Check(first["header"]!["FOCALLEN"]!.GetValue<double>() == 650 && first["header"]!["XPIXSZ"]!.GetValue<double>() == 9, $"header {first["header"]!.ToJsonString()}");
        Check(first["header"]!["DATE-OBS"]!.GetValue<string>() == "2026-12-18T08:51:00", $"DATE-OBS {first["header"]!["DATE-OBS"]}");
        Check(Math.Abs(first["ra"]!.GetValue<double>() - 129.1414) < 1e-9 && Math.Abs(first["dec"]!.GetValue<double>() - 9.4632) < 1e-9 && first["radius"]!.GetValue<double>() == 1.0,
              $"position {first["ra"]}, {first["dec"]} r {first["radius"]}");
        Check(first["seed"] is null, "a first frame with a seed");
        Check(web.Calls[1].Body["star_lists"]!.AsObject().Select(p => p.Key).SequenceEqual(["3.000", "5.100"]), "the rung asked for wasn't added");

        var h = FitsHeaderService.Read(frame);
        Check(h.GetDouble("CRVAL1") == 129.25 && h.Get("CTYPE1") == "RA---TAN-SIP" && h.Get("RADESYS") == "ICRS" && h.GetInt("A_ORDER") == 2, "the solution isn't in the header");
        Check(h.GetDouble("CD1_1") is double cd && Math.Abs(cd / -2.7995656090739456e-05 - 1) < 1e-12, $"CD1_1 {h.Get("CD1_1")}");
        Check(h.Get("PLTSOLVD") == "T", "PLTSOLVD isn't T");
        Check(h.Get("PC1_1") == "" && h.Get("CROTA2") == "", "the earlier solution's cards stayed");
        Check(Pixels(frame).SequenceEqual(pixels), "the pixels have changed");
        Check(StarFixOnlineService.QuotaRemaining is int, "the quota left isn't kept");
        var logged = string.Join("\n", LoggedSince(log));
        Check(!logged.Contains(TestToken) && !logged.Contains("sfx_"), "the token is in the session log");
        Check(logged.Contains("[PlateSolve/StarFix Online] ✓"), "no line for the solved frame");
    }

    private static async Task StarFixOnlineSeeds()
    {
        var web = new OnlineStandIn();
        StarFixOnlineService.Token = TestToken;
        var frames = StarFieldFrames(3);
        // f1 solves; f2 fails seeded, then solves in full; f3 solves seeded from f2.
        web.Reply = (n, body) => n switch
        {
            1 => (HttpStatusCode.OK, SolvedReply(129.1, rotation: 11)),
            2 => (HttpStatusCode.OK, """{"ok":false,"error":"seeded solve rejected"}"""),
            3 => (HttpStatusCode.OK, SolvedReply(129.2, rotation: 22)),
            _ => (HttpStatusCode.OK, SolvedReply(129.3, rotation: 33)),
        };

        var r = await SolveOnlineRun(frames[0]);

        Check(r.Success && r.Message.StartsWith("All 3 frames solved"), r.Message);
        Check(web.Calls.Count == 4, $"{web.Calls.Count} requests instead of 4");
        Check(web.Calls[0].Body["seed"] is null, "the first frame had a seed");
        Check(web.Calls[1].Body["seed"]?["rotation_deg"]?.GetValue<double>() == 11 && web.Calls[1].Body["seed"]?["center_ra_deg"]?.GetValue<double>() == 129.1,
              $"frame 2's seed: {web.Calls[1].Body["seed"]?.ToJsonString()}");
        Check(web.Calls[2].Body["seed"] is null, "the failed seeded solve wasn't tried without the seed");
        Check(web.Calls[3].Body["seed"]?["rotation_deg"]?.GetValue<double>() == 22, $"frame 3's seed: {web.Calls[3].Body["seed"]?.ToJsonString()}");
        Check(frames.Select(SolvedBy).SequenceEqual([129.1, 129.2, 129.3]), $"solutions {string.Join(", ", frames.Select(SolvedBy))}");
    }

    private static async Task StarFixOnlineNoAccess()
    {
        foreach (var (token, status, says) in new[]
        {
            ("", (HttpStatusCode)0, "Request solver access"),
            (TestToken, HttpStatusCode.Unauthorized, "Request solver access"),
            (TestToken, HttpStatusCode.Forbidden, "turned off"),
            (TestToken, (HttpStatusCode)429, "quota is used up"),
        })
        {
            var web = new OnlineStandIn { Reply = (_, _) => (status, """{"ok":false,"error":"x"}""") };
            StarFixOnlineService.Token = token;
            var frames = StarFieldFrames(3);
            var r = await Solve(frames[0], OnlineConfig());
            var what = token.Length == 0 ? "not registered" : $"HTTP {(int)status}";
            Check(!r.Success, $"{what}: solved");
            Check(web.Calls.Count == (token.Length == 0 ? 0 : 1), $"{what}: {web.Calls.Count} requests");
            Check(r.Message.Contains(says), $"{what}: \"{r.Message}\"");
            Check(frames.All(f => SolvedBy(f) is null), $"{what}: a frame has a solution");
        }
    }

    private static async Task StarFixOnlineDown()
    {
        var web = new OnlineStandIn { Reply = (n, _) => n == 1 ? ((HttpStatusCode)503, """{"ok":false,"error":"busy"}""") : (HttpStatusCode.OK, SolvedReply(129.4)) };
        StarFixOnlineService.Token = TestToken;
        var frames = StarFieldFrames(3);
        var log = LogPosition();
        var r = await SolveOnlineRun(frames[0]);
        Check(r.Success && r.Message.StartsWith("2 solved, 1 failed"), r.Message);
        Check(SolvedBy(frames[0]) is null && SolvedBy(frames[1]) == 129.4, "the wrong frames were solved");
        Check(LoggedSince(log).Any(l => l.Contains("f1.fits") && l.Contains("busy")), "the busy frame's line doesn't say so");

        web = new OnlineStandIn { Unreachable = true };
        var single = StarFieldFrames(1)[0];
        r = await Solve(single, OnlineConfig(all: false));
        Check(!r.Success && r.Message.Contains("couldn't be reached") && r.ServiceProblem, $"unreachable: \"{r.Message}\"");
        Check(r.Message.Contains("Choose another solver in Tools → Plate Solve Setup (StarFix, ASTAP or Astrometry.net)"), $"the advice: \"{r.Message}\"");
    }

    private static async Task StarFixOnlineOffLadder()
    {
        var web = new OnlineStandIn();
        StarFixOnlineService.Token = TestToken;
        // The service asks for 3.700 (not on 3.000 3.900 5.100 6.600), then for it again, as one whose ladder differs would.
        web.Reply = (_, _) => (HttpStatusCode.OK, """{"ok":false,"need_fwhm":["3.700"],"error":"needs more stars"}""");
        var r = await Solve(StarFieldFrames(1)[0], OnlineConfig(all: false));
        Check(!r.Success && web.Calls.Count == 2, $"{web.Calls.Count} requests, {r.Message}");
        Check(web.Calls[1].Body["star_lists"]!.AsObject().Select(p => p.Key).SequenceEqual(["3.000", "3.700"]),
              $"second request's lists: {string.Join(" ", web.Calls[1].Body["star_lists"]!.AsObject().Select(p => p.Key))}");

        web = new OnlineStandIn { Reply = (_, _) => (HttpStatusCode.OK, """{"ok":false,"need_fwhm":["abc", 7, null, "1e400"],"error":"x"}""") };
        r = await Solve(StarFieldFrames(1)[0], OnlineConfig(all: false));
        Check(!r.Success && web.Calls.Count == 1, $"keys that aren't FWHMs: {web.Calls.Count} requests, {r.Message}");

        // More lists than the service takes: it is not asked again.
        web = new OnlineStandIn { Reply = (_, _) => (HttpStatusCode.OK, """{"ok":false,"need_fwhm":["4.000","4.500","5.500","6.000","7.000","8.000"],"error":"x"}""") };
        r = await Solve(StarFieldFrames(1)[0], OnlineConfig(all: false));
        Check(!r.Success && web.Calls.Count == 1, $"too many lists: {web.Calls.Count} requests");
    }

    private static async Task StarFixOnlineBadOptics()
    {
        foreach (var (focal, pixel) in new[] { ("0.0", "9.0"), ("650.0", "0.0"), ("5.0", "9.0"), ("650.0", "250.0") })
        {
            var web = new OnlineStandIn { Reply = (_, _) => (HttpStatusCode.OK, SolvedReply(129.5)) };
            StarFixOnlineService.Token = TestToken;
            var frame = StarFieldFrames(1)[0];
            SetCards(frame, ("FOCALLEN", focal), ("XPIXSZ", pixel));
            var r = await Solve(frame, OnlineConfig(all: false));
            var first = web.Calls[0].Body;
            Check(r.Success, $"FOCALLEN {focal}, XPIXSZ {pixel}: {r.Message}");
            Check(first["header"]!["FOCALLEN"] is null && first["header"]!["XPIXSZ"] is null, $"FOCALLEN {focal}, XPIXSZ {pixel}: sent {first["header"]!.ToJsonString()}");
            Check(first["star_lists"]!.AsObject().Select(p => p.Key).SequenceEqual(["6.000"]), $"FOCALLEN {focal}, XPIXSZ {pixel}: lists {string.Join(" ", first["star_lists"]!.AsObject().Select(p => p.Key))}");
        }
    }

    private static async Task StarFixOnlineUnreachableRun()
    {
        var web = new OnlineStandIn { Unreachable = true };
        StarFixOnlineService.Token = TestToken;
        var frames = StarFieldFrames(4);
        var r = await SolveOnlineRun(frames[0]);
        Check(!r.Success && web.Calls.Count == 1, $"{web.Calls.Count} requests for 4 frames: {r.Message}");
        Check(r.Message.Contains("StarFix Online can't be used") && r.Message.Contains("couldn't be reached"), r.Message);

        // A busy service is asked again on the next frame.
        web = new OnlineStandIn { Reply = (_, _) => ((HttpStatusCode)503, """{"ok":false,"error":"busy"}""") };
        r = await SolveOnlineRun(StarFieldFrames(3)[0]);
        Check(web.Calls.Count == 3, $"busy: {web.Calls.Count} requests for 3 frames");

        // A server error may be the frame's: the next frames are still sent, until five in a row have failed so.
        web = new OnlineStandIn { Reply = (n, _) => n == 1 ? (HttpStatusCode.InternalServerError, """{"ok":false,"error":"server error"}""") : (HttpStatusCode.OK, SolvedReply(129.6)) };
        frames = StarFieldFrames(3);
        r = await SolveOnlineRun(frames[0]);
        Check(r.Success && web.Calls.Count == 3 && SolvedBy(frames[1]) == 129.6 && SolvedBy(frames[2]) == 129.6, $"one server error: {web.Calls.Count} requests, {r.Message}");
        web = new OnlineStandIn { Reply = (_, _) => (HttpStatusCode.BadGateway, """{"ok":false,"error":"solver unavailable, try again later"}""") };
        r = await SolveOnlineRun(StarFieldFrames(8)[0]);
        Check(!r.Success && web.Calls.Count == 5 && r.Message.Contains("StarFix Online can't be used"), $"server errors on every frame: {web.Calls.Count} requests, {r.Message}");
    }

    private static async Task StarFixOnlineOddAnswers()
    {
        var registers = new[] { """{"ok":true,"token":"sfx_00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff","daily_quota":3000.0}""",
                                """{"ok":true,"token":12345,"daily_quota":"3000"}""", """["sfx_x"]""", "not json" };
        var outcomes = new List<string>();
        foreach (var body in registers)
        {
            var web = new OnlineStandIn { Reply = (_, _) => (HttpStatusCode.OK, body) };
            var reg = await StarFixOnlineService.RegisterAsync("rr133test-odd");
            outcomes.Add($"{reg.Ok}:{reg.DailyQuota}");
        }
        Check(outcomes.SequenceEqual(["True:3000", "False:0", "False:0", "False:0"]), $"registrations: {string.Join(", ", outcomes)}");

        StarFixOnlineService.Token = TestToken;
        foreach (var body in new[] { """{"ok":"yes"}""", """{"ok":true,"cards":"none","num_matched":"many"}""", """{"ok":true,"cards":[["CTYPE1",1]],"summary":[]}""", "[]", "" })
        {
            var web = new OnlineStandIn { Reply = (_, _) => (HttpStatusCode.OK, body) };
            var frame = StarFieldFrames(1)[0];
            var r = await Solve(frame, OnlineConfig(all: false));
            Check(!r.Success && r.Message.StartsWith("StarFix Online") && SolvedBy(frame) is null, $"answer {body}: {r.Message}");
        }
    }

    private static async Task StarFixOnlineRegister()
    {
        var web = new OnlineStandIn();
        int registered = 0;
        web.Reply = (_, body) => ++registered == 3
            ? (HttpStatusCode.Forbidden, """{"ok":false,"error":"access for this installation has been revoked"}""")
            : (HttpStatusCode.OK, $$"""{"ok":true,"token":"{{TestToken[..^1]}}{{registered}}","daily_quota":3000}""");
        var vm = new MainWindowViewModel();
        var log = LogPosition();
        StarFixOnlineService.Token = "";

        var r1 = await vm.RequestStarFixOnlineAccessAsync();
        var r2 = await vm.RequestStarFixOnlineAccessAsync();
        var r3 = await vm.RequestStarFixOnlineAccessAsync();

        var ids = web.Calls.Select(c => c.Body["install_id"]?.GetValue<string>() ?? "").ToList();
        Check(web.Calls.All(c => c.Path == "/register") && ids.Count == 3 && ids.Distinct().Count() == 1 && ids[0].Length is >= 8 and <= 64,
              $"installation IDs sent: {string.Join(", ", ids)}");
        Check(r1.Ok && r2.Ok && !r3.Ok && r3.Message.Contains("turned off"), $"results: {r1.Message} | {r2.Message} | {r3.Message}");
        var cfg = ConfigService.Load();
        Check(cfg.StarFixOnlineInstallId == ids[0] && cfg.StarFixOnlineToken == TestToken[..^1] + "2" && cfg.StarFixOnlineDailyQuota == 3000,
              "config.json doesn't hold the installation and its latest token");
        Check(StarFixOnlineService.Token == TestToken[..^1] + "2", "the refused request replaced the token");
        var logged = string.Join("\n", LoggedSince(log));
        Check(!logged.Contains("sfx_") && !logged.Contains(ids[0]), "the token or the installation ID is in the session log");
    }

    private static Task StarFixOnlineSetup()
    {
        string? saved = null, savedFallback = null;
        var vm = new PlateSolveSetupViewModel { SaveCallback = (s, _, _, _, _, _, _, fb) => { saved = s; savedFallback = fb; } };
        vm.LoadFromConfig(StarFixOnlineService.Key, "", "", 60, 0);
        Check(vm.UseStarFixOnline && !vm.UseAstrometryNet && vm.ShowStarFixOnlineSettings && vm.ShowSearchRadius, "StarFix Online isn't selected after loading it");
        Check(!vm.FallbackChoices.Contains(StarFixOnlineService.Label), "the active solver is offered as its own fallback");
        vm.SaveCommand.Execute(null);
        Check(saved == StarFixOnlineService.Key, $"saved as {saved}");

        vm.UseAstap = true;
        Check(vm.FallbackChoices.Contains(StarFixOnlineService.Label), $"fallback choices: {string.Join(", ", vm.FallbackChoices)}");
        vm.SelectedFallback = StarFixOnlineService.Label;
        Check(vm.ShowStarFixOnlineSettings, "its settings aren't shown for the fallback");
        vm.SaveCommand.Execute(null);
        Check(saved == "ASTAP" && savedFallback == StarFixOnlineService.Key, $"saved {saved} with fallback {savedFallback}");

        var config = new PlateSolveService.SolverConfig(StarFixOnlineService.Key, "", FallbackSolver: "StarFix");
        Check(!PlateSolveService.NeedsExotic(config) && !PlateSolveService.FallbackNeedsExotic(config with { Solver = "ASTAP", FallbackSolver = StarFixOnlineService.Key }),
              "StarFix Online is taken to need EXOTIC");
        Check(PlateSolveService.SolverKey(PlateSolveService.SolverLabel(StarFixOnlineService.Key)) == StarFixOnlineService.Key, "label and key don't round-trip");

        StarFixOnlineService.Token = "";
        vm.RefreshStarFixOnlineStatus();
        Check(vm.StarFixOnlineStatus.StartsWith("Not registered") && vm.RequestAccessLabel == "Request solver access", vm.StarFixOnlineStatus);
        StarFixOnlineService.Token = TestToken;
        StarFixOnlineService.DailyQuota = 3000;
        vm.RefreshStarFixOnlineStatus();
        Check(vm.StarFixOnlineStatus.StartsWith("✓") && vm.StarFixOnlineStatus.Contains("3000 solves a day"), vm.StarFixOnlineStatus);
        return Task.CompletedTask;
    }

    private static async Task StarFixOnlineFirstFrameOnly()
    {
        var web = new OnlineStandIn { Reply = (_, _) => (HttpStatusCode.OK, SolvedReply(129.7)) };
        StarFixOnlineService.Token = TestToken;
        var frames = StarFieldFrames(3);
        var log = LogPosition();
        var r = await Solve(frames[0], OnlineConfig(all: true));
        Check(r.Success && web.Calls.Count == 1, $"{web.Calls.Count} requests for 3 frames: {r.Message}");
        Check(SolvedBy(frames[0]) == 129.7 && SolvedBy(frames[1]) is null && SolvedBy(frames[2]) is null, "frames after the first were solved");
        Check(LoggedSince(log).Any(l => l.Contains("solves the first frame only")), "the log doesn't say why only the first frame was solved");
        Check(!PlateSolveService.SolvesAllFrames(OnlineConfig(all: true)) && PlateSolveService.SolvesAllFrames(Config("StarFix", all: true)),
              "SolvesAllFrames");

        var vm = new PlateSolveSetupViewModel { UseStarFix = true, SolveAllFrames = true };
        vm.SelectedFallback = StarFixOnlineService.Label;
        Check(vm.StarFixOnlineFallbackNote.Contains("first-frame solves only"), $"setup note with Solve ALL: \"{vm.StarFixOnlineFallbackNote}\"");
        vm.SolveAllFrames = false;
        Check(vm.StarFixOnlineFallbackNote == "", $"setup note without Solve ALL: \"{vm.StarFixOnlineFallbackNote}\"");
    }

    private static async Task StarFixOnlineNoAllFramesFallback()
    {
        // ASTAP that isn't there fails every frame; StarFix Online is the fallback.
        var missingAstap = Path.Combine(Path.GetTempPath(), "no-such-astap", "astap.exe");
        PlateSolveService.SolverConfig Astap(bool all) =>
            new("ASTAP", missingAstap, SearchRadius: 60, SolveAllFrames: all, FallbackSolver: StarFixOnlineService.Key);
        StarFixOnlineService.Token = TestToken;

        var web = new OnlineStandIn { Reply = (_, _) => (HttpStatusCode.OK, SolvedReply(129.8)) };
        var frames = StarFieldFrames(3);
        var log = LogPosition();
        var r = await Solve(frames[0], Astap(all: true));
        Check(web.Calls.Count == 0 && frames.All(f => SolvedBy(f) is null), $"all frames: {web.Calls.Count} requests, {r.Message}");
        Check(LoggedSince(log).Any(l => l.Contains("isn't used as the fallback when all frames are solved")), "the log doesn't say why the fallback wasn't used");
        Check(PlateSolveService.EffectiveFallback(Astap(all: true)) is null, "EffectiveFallback with Solve ALL");

        web = new OnlineStandIn { Reply = (_, _) => (HttpStatusCode.OK, SolvedReply(129.8)) };
        frames = StarFieldFrames(3);
        r = await Solve(frames[0], Astap(all: false));
        Check(r.Success && web.Calls.Count == 1 && SolvedBy(frames[0]) == 129.8, $"first frame: {web.Calls.Count} requests, {r.Message}");
        Check(PlateSolveService.EffectiveFallback(Astap(all: false)) == StarFixOnlineService.Key, "EffectiveFallback without Solve ALL");
    }
}
