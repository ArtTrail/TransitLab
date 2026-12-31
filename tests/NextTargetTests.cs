using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TransitLab.Services;
using TransitLab.ViewModels;

// Going on to another target: nothing of the previous one stays (issue #104), and nothing that still holds is
// lost. These checks use the stand-ins and helpers of the plate-solver ones, so they are a part of that class
// with a list of their own.
static partial class PlateSolveTests
{
    private static async Task NextTargetAsync()
    {
        Task Run(string behavior, Func<Task> test) => PlateSolveTests.Run(behavior, test, NextTargetFailures);
        await Run("Another Lights folder clears all that is known about the previous target, whichever way it is chosen", NextFolder);
        await Run("A typed Lights path makes a run wait for its header, and loses nothing if it was a typing error", TypedFolder);
        await Run("After a run the values are its folder's, even if all of them were typed", TypedAndRun);
        await Run("So are typed values whose folder is left without a run", TypedAndLeft);
        await Run("A Save Plots folder that can't be made is a message", NoPlotsFolder);
        await Run("The run says why it stops or leaves calibration frames out", RunMessages);
        await Run("A run is active from the click, even before EXOTIC starts", RunStarting);
        await Run("A run isn't started with another folder than the one it was started for", NextWhileStarting);
        await Run("Frames that were excluded stay out when their debayered ones are used", ExcludedRawFrames);
        await Run("Another night's frames in the same folder have their own list and darks", NextNightInSameFolder);
        await Run("Its debayered frames take the previous night's place, but those aren't lost", NextNightDebayered);
        await Run("Not while EXOTIC is still reading the previous night's", NextNightDuringRun);
        await Run("What is saved for the next night during a run doesn't point to the run's folder", NextDuringRun);
        await Run("Another target's header doesn't get the previous one's values, position or comparison stars", NextHeader);
        await Run("What a header doesn't give isn't taken from the previous night", NextHeaderLacksIt);
        await Run("An unattended run keeps the observatory the user chose, and says why it isn't started", Unattended);
        await Run("It waits for no answer, but for the run that is on, and takes nothing from an inits file", UnattendedAmongOthers);
        await Run("MicroObservatory's code goes with its night", NightAfterMobs);
        await Run("Frames that only EXOTIC can read can be run", FramesForExoticOnly);
        await Run("A scan whose end the window hasn't heard of yet has found the frames", ScanEndsUnseen);
        await Run("A header read ends when another folder is chosen meanwhile", NextWhileReading);
        await Run("The planet the user has corrected stays when the same header is read again", CorrectedPlanet);
        await Run("The archive's values stay for the same planet, and go for one it can't be asked about", NextLookupFails);
        await Run("An answer that arrives as the next lookup starts isn't taken", LateAnswer);
        await Run("Comparison stars go with their star, not with their planet", NextPlanet);
        await Run("A candidate gets its own star's position, not the previous planet's values", NextCandidate);
        await Run("A search for comparison stars ends with its target", () => NextWhileSearching("AAVSO VSP"));
        await Run("So does the Stone method", () => NextWhileSearching("Stone"));
        await Run("Nothing of it is said or started afterwards", NextAtTheLastMoment);
        await Run("A search that is replaced by another one doesn't end the other one's progress", SearchAfterSearch);
        await Run("A plate solve ends with its folder, and goes on for the same one", NextWhileSolving);
        await Run("A plate solve doesn't start for a folder that was left, nor for one without frames", NextBeforeSolving);
        await Run("Auto Select Target doesn't answer for the next target", NextWhileSelecting);
        await Run("The frames that were debayered take the raw ones' place, but not another folder's", NextWhileDebayering);
        await Run("Every night gets its own calibration folders, and its debayered frames when it comes back", NextCalibration);
        await Run("The list of observatories goes back with the site", NextSite);
        await Run("An inits file isn't mixed with the previous target", NextInitsFile);
        await Run("Its values aren't taken for another folder's or planet's", AfterInitsFile);
        await Run("A complete inits file can be run as soon as it is loaded", RunInitsFile);
        await Run("A file saved by TransitLab keeps its site and can be run after another folder was picked", RunSavedInitsFile);
        await Run("Its calibration folders are used for frames that were moved, if those have none of their own", MovedLights);
        await Run("A report that is imported leaves nothing for the frames, and ends when another target is loaded", NextReport);
        await Run("Clear All Fields clears the status lines too", NextIsNothing);
        await Run("Stars picked by hand stay with their folder", NextFolderInAnalysis);
        await Run("Use This Data asks first when it would stop Fetch Comps or a plate solve (#116)", UseDataWhileBusy);
        await Run("Fetch Comps solves its clearest frame with the active EXOTIC environment, also when the frames had a WCS", CompSolveInActiveEnvironment);
        await Run("Fetch Comps' status counts the stars that fell off the first frame (#121)", CompsOffTheFirstFrame);
        await Run("A filter EXOTIC knows shows EXOTIC's range, from saved settings and from a header (#122)", ExoticFilterRange);
        await Run("A finished run's light curve comes back after a restart and with Recent Sessions, and opens Field Scan (#123)", SavedResultsReturn);
        await Run("AAVSO VSP comps that are saturated are dropped as too bright, not as undetected (#120)", SaturatedVspComps);
        await Run("Comp Star Details names a VSP comp by its AUID, also when Gaia can't be reached (#127)", VspCompNames);
        await Run("GSPC magnitudes come from the Gaia mirror first, DR4 then DR3, with ESA as the backup (#129, #130)", GspcFromMirror);
        await Run("A VSP comp without GSPC or APASS gets its own VSP magnitude before the G→V estimate (#131)", VspBeforeGtoV);
        await Run("APASS is given up after a short wait when it can't be reached, and skipped for 5 minutes after (#132)", ApassGivesUpSooner);
        await Run("Stable EXOTIC isn't installed on a Python it can't run on (3.13 and later)", StableOnNewerPython);
    }

    // A MicroObservatory-like frame (12-bit detector, sky 366) at RA 31.0, Dec 46.7, with a star at each
    // position of its AAVSO VSP chart (AUIDs 000-TST-000, 000-TST-001, …); a clipped star stops at 4095.
    private static (string Frame, JsonArray Chart) VspField((double Peak, bool Clip)[] stars)
    {
        const int size = 160;
        var cards = new List<(string, string)> { ("SIMPLE", "T"), ("BITPIX", "16"), ("NAXIS", "2"), ("NAXIS1", $"{size}"), ("NAXIS2", $"{size}"), ("BZERO", "32768"),
            ("TELESCOP", "'Cecilia'"), ("CTYPE1", "'RA---TAN'"), ("CTYPE2", "'DEC--TAN'"), ("CRVAL1", "31.0"), ("CRVAL2", "46.7"),
            ("CRPIX1", "80.5"), ("CRPIX2", "80.5"), ("CD1_1", "-0.0014"), ("CD1_2", "0"), ("CD2_1", "0"), ("CD2_2", "0.0014") };
        var header = string.Concat(cards.Select(c => $"{c.Item1,-8}= {c.Item2,20}".PadRight(80))) + "END".PadRight(80);
        header = header.PadRight((header.Length + 2879) / 2880 * 2880);
        var image = new double[size, size];
        var noise = new Random(120);
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) image[y, x] = 366 + noise.NextDouble() * 12 - 6;
        var wcs = new WcsService.WcsInfo(80.5, 80.5, 31.0, 46.7, -0.0014, 0, 0, 0.0014, null);   // the cards above
        var chart = new JsonArray();
        for (int i = 0; i < stars.Length; i++)
        {
            double cx = 25 + (i % 5) * 24, cy = i < 5 ? 40 + (i % 2) * 70 : 75;   // well apart, away from the edges; a sixth in the middle row
            for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
            {
                double v = image[y, x] + stars[i].Peak * Math.Exp(-((x + 1 - cx) * (x + 1 - cx) + (y + 1 - cy) * (y + 1 - cy)) / (2 * 1.3 * 1.3));
                image[y, x] = stars[i].Clip ? Math.Min(v, 4095) : v;
            }
            var (ra, dec) = WcsService.PixelToSky(wcs, cx, cy);
            chart.Add(new JsonObject { ["auid"] = $"000-TST-{i:000}", ["ra"] = $"{ra:F6}", ["dec"] = $"{dec:F6}", ["bands"] = new JsonArray(new JsonObject { ["band"] = "V", ["mag"] = 9 + i }) });
        }
        var data = new byte[(size * size * 2 + 2879) / 2880 * 2880];
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
        {
            short stored = (short)(Math.Round(image[y, x]) - 32768);
            data[(y * size + x) * 2] = (byte)(stored >> 8); data[(y * size + x) * 2 + 1] = (byte)stored;
        }
        var frame = Path.Combine(NewFolder(), "f1.fits");
        File.WriteAllBytes(frame, [.. Encoding.ASCII.GetBytes(header), .. data]);
        return (frame, chart);
    }

    // A MicroObservatory-like frame (12-bit detector, sky 366) with stars at the chart's positions, as in #120:
    // the chart's brightest stars clip at 4095.
    private static Task SaturatedVspComps() => UiThread.Run(async () =>
    {
        async Task<AavsoCompService.CompResult> Fetch((double Peak, bool Clip)[] stars)
        {
            var (frame, chart) = VspField(stars);
            new CannedWeb(url => url.Contains("/vsp/api/chart/") ? new JsonObject { ["photometry"] = chart }.ToJsonString() : null) { Halfway = null }.InPlaceOf(typeof(AavsoCompService));
            return await AavsoCompService.FetchAsync(frame, 31.0, 46.7, "CV");
        }

        var r = await Fetch([(30000, true), (30000, true), (30000, true), (1500, false), (0, false)]);
        Check(r.Pairs.Count == 1 && r.StatusMessage.EndsWith("⚠  4 candidates dropped: 3 too bright (saturated), 1 with no detectable signal"), $"three saturated, one blank: {r.Pairs.Count}, \"{r.StatusMessage}\"");
        r = await Fetch([(30000, true), (30000, true)]);
        Check(r.Pairs.Count == 0 && r.StatusMessage.Contains("All 2 AAVSO chart stars are saturated (too bright)") && !r.StatusMessage.Contains("too faint"), $"all saturated: \"{r.StatusMessage}\"");
        r = await Fetch([(0, false), (0, false)]);
        Check(r.Pairs.Count == 0 && r.StatusMessage.Contains("too faint"), $"all blank: \"{r.StatusMessage}\"");
        r = await Fetch([(1500, false), (1800, false)]);
        Check(r.Pairs.Count == 2 && !r.StatusMessage.Contains("dropped"), $"none dropped: \"{r.StatusMessage}\"");
    });

    // #129/#130: GSPC magnitudes come from the Gaia mirror first, DR4 then DR3 for the stars DR4 lacks; ESA's TAP
    // server is the backup for each release. The comp stars are found as in a real run: a frame, ESA's Gaia field
    // answer, then the GSPC lookups.
    private static Task GspcFromMirror() => UiThread.Run(async () =>
    {
        var (frame, chart) = VspField([(1500, false), (1500, false), (1500, false), (1500, false), (1500, false), (1500, false), (1500, false)]);
        const int pixel = 562;
        // Stars 0-4 are in one mirror file per release, 0-3 at rows 301,000-301,003 and 4 past its last row. Star 5
        // is in another file (pixel 563, DR4 only), which arrives damaged when there is one. Star 6's pixel (564) has
        // no file: no star there has GSPC.
        long Id(int i) => i == 6 ? (564L << 49) + 6 : i == 5 ? (563L << 49) + 5 : ((long)pixel << 49) + (i < 4 ? 301_000 + i : 900_000);
        var field = new StringBuilder("source_id,ra,dec,phot_g_mean_mag,bp_rp,ruwe,phot_g_mean_flux_over_error,phot_variable_flag,pmra,pmdec,ref_epoch,ipd_frac_multi_peak,ipd_gof_harmonic_amplitude,non_single_star,duplicated_source\n");
        for (int i = 0; i < chart.Count; i++)
            field.Append(FormattableString.Invariant($"{Id(i)},{chart[i]!["ra"]},{chart[i]!["dec"]},{10.5 + i * 0.2},0.8,1.0,2000,NOT_AVAILABLE,0,0,2016.0,0,0.01,0,False\n"));

        // DR4: stars 0-1 have V, 2-3 have a row with V empty. DR3: star 0 has another V (DR4's must win), star 2 has V,
        // star 3's is empty. So 0-1 take DR4, 2 takes DR3, and 3 has no GSPC.
        var v4 = new Dictionary<long, float?> { [Id(0)] = 10.912345f, [Id(1)] = 11.1f, [Id(2)] = null, [Id(3)] = null };
        var v3 = new Dictionary<long, float?> { [Id(0)] = 10.95f, [Id(1)] = null, [Id(2)] = 11.333333f, [Id(3)] = null };
        var bands = new[] { "b_jkc", "v_jkc", "r_jkc", "i_jkc", "g_sdss", "r_sdss", "i_sdss", "z_sdss" };
        // A mirror file as the build writes it: sorted by source_id, in row groups (DR4: 4 of 150,000 rows, about
        // 60 MB, so it is read in parts when large files are; DR3: one group).
        async Task<byte[]> MirrorFile(int groups, int n, Dictionary<long, float?> v)
        {
            var fields = new List<Parquet.Schema.Field> { new Parquet.Schema.DataField<long?>("source_id") };
            foreach (var band in bands)
                fields.AddRange([new Parquet.Schema.DataField<float?>($"{band}_mag"), new Parquet.Schema.DataField<float?>($"{band}_flux"),
                                 new Parquet.Schema.DataField<float?>($"{band}_flux_error"), new Parquet.Schema.DataField<sbyte?>($"{band}_flag")]);
            var schema = new Parquet.Schema.ParquetSchema(fields);
            var file = new MemoryStream();
            await using (var writer = await Parquet.ParquetWriter.CreateAsync(schema, file))
            {
                var noise = new Random(129);
                for (int g = 0; g < groups; g++)
                {
                    var ids = new long?[n];
                    for (int k = 0; k < n; k++) ids[k] = ((long)pixel << 49) + (long)g * n + k;
                    using var rg = writer.CreateRowGroup();
                    var dataFields = schema.GetDataFields();
                    await rg.WriteAsync<long>(dataFields[0], ids.AsMemory());
                    foreach (var f in dataFields.Skip(1))
                    {
                        if (f.ClrType == typeof(sbyte)) { await rg.WriteAsync<sbyte>(f, new sbyte?[n].AsMemory()); continue; }
                        var col = new float?[n];
                        for (int k = 0; k < n; k++) col[k] = (float)(10 + noise.NextDouble() * 8);
                        if (f.Name == "v_jkc_mag")
                            for (int k = 0; k < n; k++) if (v.TryGetValue(ids[k]!.Value, out var mag)) col[k] = mag;
                        if (f.Name == "v_jkc_flux_error")
                            for (int k = 0; k < n; k++) if (v.ContainsKey(ids[k]!.Value)) col[k] = 0.002f * col[k];   // σ 0.002 mag: floored to 0.005
                        await rg.WriteAsync<float>(f, col.AsMemory());
                    }
                }
            }
            return file.ToArray();
        }
        var dr4File = await MirrorFile(4, 150_000, v4);
        var dr3File = await MirrorFile(1, 310_000, v3);
        string Manifest(byte[] parquet, bool with563) => $"{{\"files\":{{\"{pixel}\":{{\"rows\":600000,\"bytes\":{parquet.Length}}}" +
            (with563 ? ",\"563\":{\"rows\":10,\"bytes\":5000}" : "") + "}}";
        string dr4Url = GspcMirrorService.TableUrl("dr4"), dr3Url = GspcMirrorService.TableUrl("dr3");

        // Gaia answers are saved in a folder of the test's own, so none is reused from another test or run.
        var cacheField = typeof(GaiaTapService).GetField("_cacheDir", BindingFlags.NonPublic | BindingFlags.Static)!;
        var savedCache = cacheField.GetValue(null);
        cacheField.SetValue(null, NewFolder());
        try
        {
            CannedWeb.NoNetwork();
            // ESA's GSPC answers (none: it can't be reached): DR4 has every star but 2, DR3 has star 2.
            string esaDr4Answer = "source_id,v_jkc_mag,v_jkc_flux,v_jkc_flux_error\n" + string.Concat(new[] { 0, 1, 3, 4, 5, 6 }.Select(i => $"{Id(i)},12.5,1000,10\n"));
            string esaDr3Answer = $"source_id,v_jkc_mag,v_jkc_flux,v_jkc_flux_error\n{Id(2)},12.75,1000,10\n";
            string? esaDr4 = null, esaDr3 = null;
            var gspcAsked = new List<string>();   // the GSPC queries sent to a TAP server: "host table"
            new CannedWeb(_ => null)
            {
                Halfway = null,
                Posted = (url, body) =>
                {
                    if (body.Contains("gaiadr3.gaia_source")) return field.ToString();
                    var table = System.Text.RegularExpressions.Regex.Match(body, @"gaiadr\d\.synthetic_photometry_gspc").Value;
                    if (table == "") return null;
                    lock (gspcAsked) gspcAsked.Add($"{new Uri(url).Host} {table}");
                    return table.StartsWith("gaiadr4") ? esaDr4 : esaDr3;
                },
            }.InPlaceOf(typeof(GaiaTapService));
            var mirrorType = typeof(GspcMirrorService);
            void SetMirror(string name, object? value) => mirrorType.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, value);
            // A new session of the app: nothing of the mirror kept, and no Gaia answer saved by the one before.
            void NewSession(long wholeFileBytes)
            {
                cacheField.SetValue(null, NewFolder());
                ((System.Collections.IDictionary)mirrorType.GetField("_sizes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
                ((System.Collections.IDictionary)mirrorType.GetField("Files", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
                SetMirror("_filesBytes", 0L);
                SetMirror("WholeFileBytes", wholeFileBytes);
                SetMirror("LookupDeadline", TimeSpan.FromSeconds(30));
                SetMirror("ManifestDeadline", TimeSpan.FromSeconds(10));
                typeof(GaiaCompService).GetField("_mirrorDownUntil", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, DateTime.MinValue);
                esaDr4 = esaDr4Answer; esaDr3 = esaDr3Answer;
                lock (gspcAsked) gspcAsked.Clear();
            }
            // The mirror's replies come late, from another thread, as over a network: reading must not block on them.
            // With563: the DR4 table has a file for pixel 563, which arrives shorter than the manifest says; damaged4:
            // DR4's pixel-562 file does too. A hanging mirror answers nothing, or no range request.
            // missing4: DR4's pixel-562 file is in its manifest but can't be fetched (an HTTP error).
            CannedWeb Mirror(bool up, bool rangesHang = false, bool damaged4 = false, bool with563 = false, bool hangs = false, bool hangs563 = false, bool missing4 = false) => new CannedWeb(_ => null)
            {
                Halfway = null,
                Late = true,
                Hang = req => hangs || rangesHang && req.Headers.Range is not null || hangs563 && req.RequestUri!.ToString().EndsWith("00563.parquet"),
                Binary = url => !up ? null
                              : url == dr4Url + "manifest.json" ? Encoding.UTF8.GetBytes(Manifest(dr4File, with563))
                              : url == dr4Url + "00/00562.parquet" ? (missing4 ? null : damaged4 ? dr4File[..1000] : dr4File)
                              : url == dr4Url + "00/00563.parquet" ? new byte[100]
                              : url == dr3Url + "manifest.json" ? Encoding.UTF8.GetBytes(Manifest(dr3File, false))
                              : url == dr3Url + "00/00562.parquet" ? dr3File : null,
            }.InPlaceOf(mirrorType);
            async Task<(GaiaCompService.CompResult R, List<string> Log)> Fetch(double atMostSeconds = 8, CancellationToken ct = default)
            {
                var log = new List<string>();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var r = await GaiaCompService.FetchAsync(frame, 31.0, 46.7, "CV", aavsoCode: null, useVsp: false, logProgress: new Lines(log), ct: ct);
                Check(watch.Elapsed.TotalSeconds < atMostSeconds, $"Fetch Comps took {watch.Elapsed.TotalSeconds:F0} s");
                return (r, log);
            }
            GaiaCompService.CompStarInfo? Star(GaiaCompService.CompResult r, int i) => r.Stars?.FirstOrDefault(s => s.GaiaId == Id(i).ToString());
            bool Gspc(GaiaCompService.CompResult r, int i, double mag, string release) =>
                Star(r, i) is { MagSource: "GSPC" } s && s.Mag == mag && s.GspcRelease == release;
            bool NotGspc(GaiaCompService.CompResult r, params int[] stars) => stars.All(i => Star(r, i)?.MagSource is not null and not "GSPC" && Star(r, i)!.GspcRelease is null);
            string Sources(GaiaCompService.CompResult r) => string.Join(", ", Enumerable.Range(0, 7).Select(i => $"{i}:{Star(r, i)?.MagSource} {Star(r, i)?.GspcRelease}={Star(r, i)?.Mag}"));
            string GspcLog(List<string> log) => string.Join(" / ", log.Where(l => l.Contains("GSPC")));
            string Asked() { lock (gspcAsked) return string.Join(", ", gspcAsked); }
            const string esaHost = "gea.esac.esa.int";
            // From the mirror: 0-1 DR4, 2 DR3 (DR4's row has no V), 3 none (neither has V), 4-6 none (no row, no file).
            bool MirrorAnswer(GaiaCompService.CompResult r) =>
                Gspc(r, 0, (double)v4[Id(0)]!.Value, "DR4") && Gspc(r, 1, (double)v4[Id(1)]!.Value, "DR4") && Gspc(r, 2, (double)v3[Id(2)]!.Value, "DR3")
                && NotGspc(r, 3, 4, 5, 6) && Enumerable.Range(0, 3).All(i => Star(r, i)!.MagErr == 0.005);
            // From ESA: all but 2 DR4, 2 DR3.
            bool EsaAnswer(GaiaCompService.CompResult r) =>
                new[] { 0, 1, 3, 4, 5, 6 }.All(i => Gspc(r, i, 12.5, "DR4")) && Gspc(r, 2, 12.75, "DR3");

            // The mirror answers, its files read whole, then (another session) in parts: ESA isn't asked, DR4 wins
            // where both have V, and DR3 fills the star DR4 has no V for.
            foreach (var whole in new[] { true, false })
            {
                NewSession(whole ? long.MaxValue : 8_000_000);
                var mirror = Mirror(up: true);
                var (r, log) = await Fetch();
                string how = whole ? "whole" : "in parts";
                Check(MirrorAnswer(r), $"read {how}: {Sources(r)}");
                Check(Asked() == "", $"read {how}: ESA was asked: {Asked()}");
                Check(log.Any(l => l.EndsWith("GSPC matched: 3/7 (DR4 2, DR3 1)")), $"read {how}, log: {GspcLog(log)}");
                long manifests = Encoding.UTF8.GetByteCount(Manifest(dr4File, false)) + Encoding.UTF8.GetByteCount(Manifest(dr3File, false));
                long fromFiles = mirror.BytesSent - manifests;
                // In parts: the footer and 4 of the 33 columns of the one row group that holds the stars, per file.
                Check(whole ? fromFiles == dr4File.Length + dr3File.Length : fromFiles < (dr4File.Length + dr3File.Length) / 4,
                      $"read {how}: {fromFiles} of the files' {dr4File.Length + dr3File.Length} bytes were fetched");
            }

            // The mirror can't be reached: ESA gives DR4, then DR3 for the star DR4 lacks. The mirror isn't asked
            // again for DR3, and IRSA (no GSPC table) isn't asked at all.
            NewSession(8_000_000);
            var down = Mirror(up: false);
            {
                var (r, log) = await Fetch();
                Check(EsaAnswer(r), $"mirror down: {Sources(r)}");
                Check(Asked() == $"{esaHost} gaiadr4.synthetic_photometry_gspc, {esaHost} gaiadr3.synthetic_photometry_gspc", $"mirror down, asked: {Asked()}");
                Check(down.Requests == 1, $"mirror down: asked {down.Requests} times");
                Check(log.Any(l => l.EndsWith("GSPC matched: 7/7 (DR4 6, DR3 1)  (DR4 from ESA: the Gaia mirror failed; DR3 from ESA: the Gaia mirror failed)")),
                      $"mirror down, log: {GspcLog(log)}");
            }

            // Neither the mirror nor ESA can be reached: the magnitudes fall down the chain as before. ESA failed
            // at once for DR4 (not busy, not slow), so it is still asked for DR3.
            NewSession(8_000_000);
            Mirror(up: false);
            esaDr4 = esaDr3 = null;
            {
                var (r, log) = await Fetch();
                Check(r.Stars is { Count: 7 } && NotGspc(r, 0, 1, 2, 3, 4, 5, 6), $"all down: {r.StatusMessage} | {Sources(r)}");
                Check(Asked() == $"{esaHost} gaiadr4.synthetic_photometry_gspc, {esaHost} gaiadr3.synthetic_photometry_gspc", $"all down, asked: {Asked()}");
                Check(log.Any(l => l.EndsWith("GSPC matched: 0/7 (DR4 0, DR3 0)  (no DR4: the Gaia mirror and ESA both failed; no DR3: the Gaia mirror and ESA both failed)")),
                      $"all down, log: {GspcLog(log)}");
            }

            // Its DR4 query fails at ESA, but DR3 doesn't: DR3 still comes from ESA.
            NewSession(8_000_000);
            Mirror(up: false);
            esaDr4 = null;
            {
                var (r, log) = await Fetch();
                Check(Gspc(r, 2, 12.75, "DR3") && NotGspc(r, 0, 1, 3, 4, 5, 6), $"ESA fails DR4 only: {Sources(r)} | {GspcLog(log)}");
            }

            // A mirror found down isn't asked again for the next target meanwhile: ESA answers at once.
            {
                var again = Mirror(up: true);
                esaDr4 = esaDr4Answer;
                var (r, _) = await Fetch();
                Check(again.Requests == 0 && EsaAnswer(r), $"mirror down before: asked {again.Requests} times; {Sources(r)}");
            }

            // DR4's file can't be fetched (an HTTP error), though the mirror is up: ESA gives DR4, and the mirror DR3.
            NewSession(long.MaxValue);
            Mirror(up: true, missing4: true);
            {
                var (r, log) = await Fetch();
                Check(new[] { 0, 1, 3, 4, 5, 6 }.All(i => Gspc(r, i, 12.5, "DR4")) && Gspc(r, 2, (double)v3[Id(2)]!.Value, "DR3"), $"DR4 file missing: {Sources(r)}");
                Check(Asked() == $"{esaHost} gaiadr4.synthetic_photometry_gspc", $"DR4 file missing, asked: {Asked()}");
            }

            // The mirror's DR4 file is damaged: ESA gives DR4, and the mirror, still up, gives DR3.
            NewSession(long.MaxValue);
            Mirror(up: true, damaged4: true);
            {
                var (r, log) = await Fetch();
                Check(new[] { 0, 1, 3, 4, 5, 6 }.All(i => Gspc(r, i, 12.5, "DR4")) && Gspc(r, 2, (double)v3[Id(2)]!.Value, "DR3"), $"DR4 file damaged: {Sources(r)}");
                Check(Asked() == $"{esaHost} gaiadr4.synthetic_photometry_gspc", $"DR4 file damaged, asked: {Asked()}");
                Check(log.Any(l => l.EndsWith("GSPC matched: 7/7 (DR4 6, DR3 1)  (DR4 from ESA: the Gaia mirror failed)")), $"DR4 file damaged, log: {GspcLog(log)}");
            }

            // One of the mirror's two DR4 files can't be read: ESA gives the whole DR4 field. If ESA can't be reached,
            // the mirror's part stands, and the log says what is missing; DR3 still comes from the mirror.
            foreach (var esaUp in new[] { true, false })
            {
                NewSession(long.MaxValue);
                Mirror(up: true, with563: true);
                if (!esaUp) esaDr4 = esaDr3 = null;
                var (r, log) = await Fetch();
                Check(esaUp ? new[] { 0, 1, 3, 4, 5, 6 }.All(i => Gspc(r, i, 12.5, "DR4")) && Gspc(r, 2, (double)v3[Id(2)]!.Value, "DR3") : MirrorAnswer(r),
                      $"part of the DR4 mirror, ESA {(esaUp ? "up" : "down")}: {Sources(r)}");
                Check(Asked() == $"{esaHost} gaiadr4.synthetic_photometry_gspc", $"part of the DR4 mirror, asked: {Asked()}");
                Check(log.Any(l => l.EndsWith(esaUp
                          ? "GSPC matched: 7/7 (DR4 6, DR3 1)  (DR4 from ESA: 1 Gaia mirror file could not be read)"
                          : "GSPC matched: 3/7 (DR4 2, DR3 1)  (1 DR4 mirror file could not be read and ESA failed, their stars have no DR4 GSPC)")),
                      $"part of the DR4 mirror, log: {GspcLog(log)}");
            }

            // The mirror never answers: after its manifest's time limit ESA is asked, for both releases, without
            // waiting on the mirror again.
            NewSession(8_000_000);
            Mirror(up: true, hangs: true);
            SetMirror("ManifestDeadline", TimeSpan.FromSeconds(2));
            {
                var (r, log) = await Fetch();
                Check(EsaAnswer(r), $"mirror hangs: {Sources(r)} | {GspcLog(log)}");
            }

            // The time limit runs out on DR4's second file and ESA can't be reached: the first file's stars keep theirs.
            NewSession(long.MaxValue);
            Mirror(up: true, with563: true, hangs563: true);
            SetMirror("LookupDeadline", TimeSpan.FromSeconds(2));
            esaDr4 = esaDr3 = null;
            {
                var (r, log) = await Fetch();
                Check(MirrorAnswer(r) && log.Any(l => l.EndsWith("GSPC matched: 3/7 (DR4 2, DR3 1)  (1 DR4 mirror file could not be read and ESA failed, their stars have no DR4 GSPC)")),
                      $"out of time on the second file: {Sources(r)} | {GspcLog(log)}");
            }

            // Cancel while the mirror's file is read in parts and a part is on its way: the search ends at once.
            NewSession(8_000_000);
            Mirror(up: true, rangesHang: true);
            using (var cancel = new CancellationTokenSource())
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var search = Fetch(ct: cancel.Token);
                while (!search.IsCompleted && watch.Elapsed.TotalSeconds < 2) await Task.Delay(50);
                cancel.Cancel();
                Exception? ended = null;
                try { await search.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { ended = ex; }
                Check(ended is OperationCanceledException, $"cancelled during a part: {ended?.GetType().Name ?? "it finished"} after {watch.Elapsed.TotalSeconds:F0} s");
            }
            NewSession(8_000_000);
        }
        finally { cacheField.SetValue(null, savedCache); }
    });

    // #131: a VSP comp with no GSPC or APASS magnitude gets its own VSP magnitude, not the G→V estimate (a VSP comp
    // matched to a Gaia star has Gaia's G and BP−RP, so G→V used to win). Found as in a real VSP + Stone run: a frame,
    // the VSP chart, ESA's Gaia field answer, the GSPC lookup (mirror down, ESA answers) and APASS.
    private static Task VspBeforeGtoV() => UiThread.Run(async () =>
    {
        var (frame, chart) = VspField([(1500, false), (1500, false), (1500, false), (1500, false), (1500, false), (1500, false), (1500, false)]);
        // Stars 0-4 are on the VSP chart (V 9, 10, 11, 12, 13); stars 5 and 6 are Gaia stars only.
        var vspChart = new JsonArray([.. chart.Take(5).Select(n => n!.DeepClone())]);
        long Id(int i) => (562L << 49) + 301_000 + i;
        var field = new StringBuilder("source_id,ra,dec,phot_g_mean_mag,bp_rp,ruwe,phot_g_mean_flux_over_error,phot_variable_flag,pmra,pmdec,ref_epoch,ipd_frac_multi_peak,ipd_gof_harmonic_amplitude,non_single_star,duplicated_source\n");
        for (int i = 0; i < chart.Count; i++)
            field.Append(FormattableString.Invariant($"{Id(i)},{chart[i]!["ra"]},{chart[i]!["dec"]},{10.5 + i * 0.2},0.8,1.0,2000,NOT_AVAILABLE,0,0,2016.0,0,0.01,0,False\n"));
        // GSPC: star 0 only (DR4). APASS: star 1 (a VSP comp) and star 5 (a Gaia star). Stars 2-4 (VSP) and 6 (Gaia)
        // have neither.
        string esaDr4 = $"source_id,v_jkc_mag,v_jkc_flux,v_jkc_flux_error\n{Id(0)},12.5,1000,10\n";
        const string esaDr3 = "source_id,v_jkc_mag,v_jkc_flux,v_jkc_flux_error\n";
        string apass = "RAJ2000,DEJ2000,Bmag,e_Bmag,Vmag,e_Vmag,g'mag,e_g'mag,r'mag,e_r'mag,i'mag,e_i'mag\n" +
                       $"{chart[1]!["ra"]},{chart[1]!["dec"]},,,13.25,0.04,,,,,,\n{chart[5]!["ra"]},{chart[5]!["dec"]},,,13.75,0.04,,,,,,\n";

        var cacheField = typeof(GaiaTapService).GetField("_cacheDir", BindingFlags.NonPublic | BindingFlags.Static)!;
        var savedCache = cacheField.GetValue(null);
        cacheField.SetValue(null, NewFolder());
        var mirrorType = typeof(GspcMirrorService);
        void Reset()
        {
            ((System.Collections.IDictionary)mirrorType.GetField("_sizes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
            ((System.Collections.IDictionary)mirrorType.GetField("Files", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
            typeof(GaiaCompService).GetField("_mirrorDownUntil", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, DateTime.MinValue);
            typeof(GaiaCompService).GetField("_apassDownUntil", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, DateTime.MinValue);   // #132
        }
        try
        {
            Reset();
            CannedWeb.NoNetwork();   // the Gaia mirror among them: it can't be reached, so ESA answers GSPC
            new CannedWeb(_ => null)
            {
                Halfway = null,
                Posted = (url, body) => body.Contains("gaiadr3.gaia_source") ? field.ToString()
                                      : body.Contains("gaiadr4.synthetic_photometry_gspc") ? esaDr4
                                      : body.Contains("gaiadr3.synthetic_photometry_gspc") ? esaDr3 : null,
            }.InPlaceOf(typeof(GaiaTapService));
            new CannedWeb(url => url.Contains("/vsp/api/chart/") ? new JsonObject { ["photometry"] = vspChart }.ToJsonString() : null)
            {
                Halfway = null,
                Posted = (url, body) => body.Contains("II/336/apass9") ? apass : null,
            }.InPlaceOf(typeof(GaiaCompService));

            var log = new List<string>();
            var r = await GaiaCompService.FetchAsync(frame, 31.0, 46.7, "CV", aavsoCode: null, useVsp: true, logProgress: new Lines(log));
            GaiaCompService.CompStarInfo? Star(int i) => r.Stars?.FirstOrDefault(s => s.GaiaId == Id(i).ToString());
            string Sources() => string.Join(", ", Enumerable.Range(0, 7).Select(i => $"{i}:{Star(i)?.CatalogSource}/{Star(i)?.MagSource}={Star(i)?.Mag}"));
            Check(Enumerable.Range(0, 7).All(i => Star(i) is not null), $"all seven are comps: {r.StatusMessage} | {Sources()}");
            Check(Star(0) is { CatalogSource: "VSP", MagSource: "GSPC", Mag: 12.5 }, $"a VSP comp with GSPC keeps GSPC: {Sources()}");
            Check(Star(1) is { CatalogSource: "VSP", MagSource: "APASS", Mag: 13.25 }, $"a VSP comp with APASS keeps APASS: {Sources()}");
            Check(new[] { 2, 3, 4 }.All(i => Star(i) is { CatalogSource: "VSP", MagSource: "VSP" } s && s.Mag == 9 + i),
                  $"VSP comps with neither get their VSP magnitude: {Sources()}");
            Check(Star(5) is { MagSource: "APASS", Mag: 13.75 } && Star(6) is { MagSource: "G→V" } s6 && Math.Abs(s6.Mag!.Value - (11.7 - 0.0176 + 0.00686 * 0.8 + 0.1732 * 0.64)) < 1e-6,
                  $"Gaia stars without GSPC or APASS still get G→V: {Sources()}");
            Check(log.Any(l => l.Contains("Magnitude sources: GSPC:1  APASS:2  G→V:1  VSP:3")), $"the log counts: {string.Join(" | ", log.Where(l => l.Contains("Magnitude sources")))}");
        }
        finally { cacheField.SetValue(null, savedCache); Reset(); }
    });

    // #132: an APASS server that can't be reached or doesn't answer is given up at ApassDeadline, and APASS is
    // skipped for 5 minutes after a failure. Found as in a real Stone run: a frame, ESA's Gaia field answer, GSPC
    // (mirror down, ESA answers) and APASS.
    private static Task ApassGivesUpSooner() => UiThread.Run(async () =>
    {
        var (frame, chart) = VspField([(1500, false), (1500, false), (1500, false), (1500, false), (1500, false)]);
        long Id(int i) => (562L << 49) + 302_000 + i;
        var field = new StringBuilder("source_id,ra,dec,phot_g_mean_mag,bp_rp,ruwe,phot_g_mean_flux_over_error,phot_variable_flag,pmra,pmdec,ref_epoch,ipd_frac_multi_peak,ipd_gof_harmonic_amplitude,non_single_star,duplicated_source\n");
        for (int i = 0; i < chart.Count; i++)
            field.Append(FormattableString.Invariant($"{Id(i)},{chart[i]!["ra"]},{chart[i]!["dec"]},{10.5 + i * 0.2},0.8,1.0,2000,NOT_AVAILABLE,0,0,2016.0,0,0.01,0,False\n"));
        const string noGspc = "source_id,v_jkc_mag,v_jkc_flux,v_jkc_flux_error\n";
        string apass = "RAJ2000,DEJ2000,Bmag,e_Bmag,Vmag,e_Vmag,g'mag,e_g'mag,r'mag,e_r'mag,i'mag,e_i'mag\n" +
                       $"{chart[1]!["ra"]},{chart[1]!["dec"]},,,13.25,0.04,,,,,,\n";

        var cacheField = typeof(GaiaTapService).GetField("_cacheDir", BindingFlags.NonPublic | BindingFlags.Static)!;
        var savedCache = cacheField.GetValue(null);
        var mirrorType = typeof(GspcMirrorService);
        var downUntil = typeof(GaiaCompService).GetField("_apassDownUntil", BindingFlags.NonPublic | BindingFlags.Static)!;
        var deadlineField = typeof(GaiaCompService).GetField("ApassDeadline", BindingFlags.NonPublic | BindingFlags.Static)!;
        var savedDeadline = deadlineField.GetValue(null);
        void NewSession()
        {
            cacheField.SetValue(null, NewFolder());
            ((System.Collections.IDictionary)mirrorType.GetField("_sizes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
            ((System.Collections.IDictionary)mirrorType.GetField("Files", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
            typeof(GaiaCompService).GetField("_mirrorDownUntil", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, DateTime.MinValue);
            downUntil.SetValue(null, DateTime.MinValue);
        }
        int apassAsked = 0;
        // How APASS behaves: "hangs" (connects, never answers), "down" (can't be reached), "busy" (answers 503) or "up".
        string apassIs = "up";
        void Web()
        {
            CannedWeb.NoNetwork();   // the Gaia mirror among them: it can't be reached, so ESA answers GSPC
            new CannedWeb(_ => null)
            {
                Halfway = null,
                Posted = (url, body) => body.Contains("gaiadr3.gaia_source") ? field.ToString() : body.Contains("synthetic_photometry_gspc") ? noGspc : null,
            }.InPlaceOf(typeof(GaiaTapService));
            new CannedWeb(_ => null)
            {
                Halfway = null,
                Late = true,
                Hang = req => req.RequestUri!.Host.StartsWith("tapvizier") && Interlocked.Increment(ref apassAsked) > 0 && apassIs == "hangs",
                Busy = (url, body) => body.Contains("II/336/apass9") && apassIs == "busy",
                Posted = (url, body) => body.Contains("II/336/apass9") && apassIs == "up" ? apass : null,
            }.InPlaceOf(typeof(GaiaCompService));
        }
        async Task<(GaiaCompService.CompResult R, List<string> Log, double Seconds)> Fetch(CancellationToken ct = default)
        {
            var log = new List<string>();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var r = await GaiaCompService.FetchAsync(frame, 31.0, 46.7, "CV", aavsoCode: null, useVsp: false, logProgress: new Lines(log), ct: ct);
            return (r, log, watch.Elapsed.TotalSeconds);
        }
        string ApassLine(List<string> log) => log.FirstOrDefault(l => l.Contains("Result: APASS") || l.Contains("Result: 1 stars")) ?? "(no APASS result line)";
        string? Source(GaiaCompService.CompResult r, int i) => r.Stars?.FirstOrDefault(s => s.GaiaId == Id(i).ToString())?.MagSource;
        try
        {
            deadlineField.SetValue(null, TimeSpan.FromSeconds(2));

            // A server that connects but never answers is given up at the deadline, and APASS is then skipped.
            NewSession(); apassIs = "hangs"; apassAsked = 0; Web();
            var (r, log, seconds) = await Fetch();
            Check(seconds < 10 && ApassLine(log).EndsWith("APASS gave no answer within 2 s; skipped for the next 5 minutes") && r.Stars is { Count: > 0 },
                  $"APASS hangs: {seconds:F0} s, \"{ApassLine(log)}\", {r.StatusMessage}");

            // A Fetch Comps within 5 minutes doesn't ask APASS, and says so.
            apassIs = "up"; apassAsked = 0;
            (r, log, seconds) = await Fetch();
            Check(apassAsked == 0 && ApassLine(log).Contains("APASS skipped: it failed less than 5 minutes ago") && Source(r, 1) == "G→V",
                  $"within 5 minutes: asked {apassAsked}, \"{ApassLine(log)}\", star 1 {Source(r, 1)}");

            // After 5 minutes it is asked again, and its magnitudes are used.
            downUntil.SetValue(null, DateTime.UtcNow.AddSeconds(-1));
            (r, log, seconds) = await Fetch();
            Check(apassAsked == 1 && Source(r, 1) == "APASS" && Source(r, 0) == "G→V", $"after 5 minutes: asked {apassAsked}, \"{ApassLine(log)}\", star 1 {Source(r, 1)}");

            // A server that can't be reached: failed, and skipped for 5 minutes too.
            NewSession(); apassIs = "down"; Web();
            (r, log, seconds) = await Fetch();
            Check(ApassLine(log).EndsWith("APASS query failed on all VizieR mirrors; skipped for the next 5 minutes") &&
                  (DateTime)downUntil.GetValue(null)! > DateTime.UtcNow.AddMinutes(4.9), $"APASS down: \"{ApassLine(log)}\"");

            // A server that is up but answers with an error (503 busy) fails this once, and isn't skipped after.
            NewSession(); apassIs = "busy"; Web();
            (r, log, seconds) = await Fetch();
            Check(ApassLine(log).EndsWith("APASS query failed on all VizieR mirrors") && (DateTime)downUntil.GetValue(null)! == DateTime.MinValue,
                  $"APASS busy: \"{ApassLine(log)}\", down until {downUntil.GetValue(null)}");
            apassIs = "up"; apassAsked = 0;
            (r, log, seconds) = await Fetch();
            Check(apassAsked == 1 && Source(r, 1) == "APASS", $"after a busy answer: asked {apassAsked}, \"{ApassLine(log)}\", star 1 {Source(r, 1)}");

            // Cancelling while APASS hangs ends the search at once, and isn't taken as APASS failing.
            NewSession(); apassIs = "hangs"; Web();
            deadlineField.SetValue(null, TimeSpan.FromSeconds(30));
            using (var cancel = new CancellationTokenSource())
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var search = Fetch(cancel.Token);
                while (!search.IsCompleted && apassAsked == 0 && watch.Elapsed.TotalSeconds < 10) await Task.Delay(20);
                await Task.Delay(200);
                cancel.Cancel();
                Exception? ended = null;
                try { await search.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception ex) { ended = ex; }
                Check(ended is OperationCanceledException && (DateTime)downUntil.GetValue(null)! == DateTime.MinValue,
                      $"cancelled during APASS: {ended?.GetType().Name ?? "it finished"}, down until {downUntil.GetValue(null)}");
            }
        }
        finally { cacheField.SetValue(null, savedCache); deadlineField.SetValue(null, savedDeadline); NewSession(); }
    });

    private sealed class Lines(List<string> lines) : IProgress<string>
    {
        public void Report(string value) { lock (lines) lines.Add(value); }
    }

    // #127: the Stone method with Gaia down (both servers failed in the run reported) takes its comps from
    // VSP alone. They have no Gaia ID and aren't in VSX, so Comp Star Details showed "—" for each.
    private static Task VspCompNames() => UiThread.Run(async () =>
    {
        var (frame, chart) = VspField([(1500, false), (1500, false), (1500, false), (1500, false), (1500, false)]);
        CannedWeb.NoNetwork();
        new CannedWeb(url => url.Contains("/vsp/api/chart/") ? new JsonObject { ["photometry"] = chart }.ToJsonString() : null) { Halfway = null }.InPlaceOf(typeof(GaiaCompService));
        var r = await GaiaCompService.FetchAsync(frame, 31.0, 46.7, "CV", aavsoCode: null, useVsp: true);
        Check(r is { GaiaUsed: false, Stars.Count: > 0 } && r.Stars.All(s => s.CatalogSource == "VSP" && s.GaiaId is null && s.Auid is not null),
              $"VSP comps without Gaia: {r.StatusMessage}, {r.Stars?.Count} stars");
        var names = Names(r.Stars!);
        Check(names.Count == r.Stars!.Count && names.Zip(r.Stars).All(p => p.First == p.Second.Auid) && names.All(n => n.StartsWith("000-TST-")),
              $"the Name column reads {string.Join(", ", names)}");

        // The order: a VSX name, then the AUID (also when Gaia matched the star), then the Gaia ID, then "—".
        GaiaCompService.CompStarInfo Star(string? gaia, string? auid, string? vsx) =>
            new(1, 1, 12, 0.01, "VSP", "CV", 2, 100, false, auid is null ? "Gaia" : "VSP", gaia, auid, vsx, 60, null, null);
        names = Names([Star("123", "000-ABC-001", "V0123 Cen"), Star("123", "000-ABC-001", null), Star(null, "000-ABC-001", null),
                       Star("123", null, null), Star(null, null, null), Star("123", " ", null)]);
        Check(string.Join(" | ", names) == "V0123 Cen | 000-ABC-001 | 000-ABC-001 | Gaia 123 | — | Gaia 123", $"names in order: {string.Join(" | ", names)}");

        static List<string> Names(List<GaiaCompService.CompStarInfo> stars)
        {
            var vm = Activator.CreateInstance(typeof(TransitLab.App).Assembly.GetType("TransitLab.Views.CompStarDetailsVm")!, [stars])!;
            var rows = (System.Collections.IEnumerable)vm.GetType().GetProperty("Rows")!.GetValue(vm)!;
            return [.. rows.Cast<object>().Select(row => (string)row.GetType().GetProperty("Name")!.GetValue(row)!)];
        }
    });

    // Check System finds only a Python 3.13: Stable's Install Environment stays off, also after the check ends.
    private static Task StableOnNewerPython() => UiThread.Run(async () =>
    {
        using var programs = Programs((_, args) => args.Contains("import encodings") ? "ok" : null);
        foreach (var (version, ok) in new[] { ("3.13.1", false), ("3.14.0", false), ("3.12.10", true), ("3.10.11", true) })
        {
            (int, int) asked = default;
            string? warned = null;
            var setup = new ExoticSetupViewModel { FindPythonFunc = (min, max, _) => { asked = (min, max); return Task.FromResult<PythonInfo?>(new(version, NewFile("python.exe"))); } };
            setup.ShowWarningAsync = text => { warned = text; return Task.CompletedTask; };
            await setup.CheckSystemCommand.ExecuteAsync(null);
            Check(asked is (10, 12), $"Stable looks for {asked}");
            Check(setup.StableCanInstall == ok && (warned is null) == ok && setup.HeadlineText.Contains("too new") != ok,
                  $"Python {version}: Install Environment {setup.StableCanInstall}, warned \"{warned}\", \"{setup.HeadlineText}\"");
        }

        // The next launch: the Python 3.13 an earlier check saved is used without a new check.
        var saved = NewFile("python.exe");
        using var answers = Programs((exe, args) => exe == saved && args == "--version" ? "Python 3.13.1" : null);
        var next = new ExoticSetupViewModel();
        next.SeedPythonExe(saved);
        bool confirmAsked = false;
        next.ShowConfirmAsync = (_, _) => { confirmAsked = true; return Task.FromResult(false); };
        await next.InstallStableCommand.ExecuteAsync(null);
        Check(!confirmAsked && !next.StableCanInstall && next.HeadlineText.Contains("too new"), $"after a restart: asked {confirmAsked}, Install Environment {next.StableCanInstall}, \"{next.HeadlineText}\"");
    });

    // Comps chosen on a clearer frame are mapped back to the first frame; two land outside it (#121).
    private static Task CompsOffTheFirstFrame() => UiThread.Run(() =>
    {
        var frames = Frames("clear", "first");
        foreach (var f in frames) SetCards(f, Solution(154.908));
        var map = typeof(EquipmentTargetViewModel).GetMethod("MapCompsToFrame", BindingFlags.NonPublic | BindingFlags.Static)!;
        GaiaCompService.CompResult Map(List<(int X, int Y)> pairs, string status) =>
            (GaiaCompService.CompResult)map.Invoke(null, [new GaiaCompService.CompResult(pairs, status), frames[0], frames[1]])!;
        var some = Map([(20, 20), (5, 20), (20, 36)], "✓  3 comp stars — VSP + Stone (1 VSP, 2 Stone) | mags: GSPC:3");
        Check(some.Pairs.Count == 1 && some.StatusMessage == "✓  3 selected, 1 on the first frame — VSP + Stone (1 VSP, 2 Stone) | mags: GSPC:3", $"{some.Pairs.Count}: \"{some.StatusMessage}\"");
        var all = Map([(20, 20), (22, 18)], "✓  2 comp stars — Stone (2 Stone)");
        Check(all.Pairs.Count == 2 && all.StatusMessage == "✓  2 comp stars — Stone (2 Stone)", $"nothing dropped: {all.Pairs.Count}: \"{all.StatusMessage}\"");
        return Task.CompletedTask;
    });

    // EXOTIC replaces the range of a filter it knows with its own. The pre-release does so for CV
    // (350–1000 nm) and CBB as well; the stable version uses the range it is sent for those (#122).
    private static Task ExoticFilterRange() => UiThread.Run(async () =>
    {
        static double N(string v) => double.Parse(v.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture);
        string Range(App a) => $"{N(a.Target.FilterMin)}-{N(a.Target.FilterMax)}";
        var config = new AppConfig();
        config.LastUi.Filter = "CV"; config.LastUi.FilterMin = "350"; config.LastUi.FilterMax = "850";   // saved by an earlier version
        var app = new App(config);
        Check(Range(app) == "350-850", $"saved CV, stable EXOTIC: {Range(app)}");
        typeof(EquipmentTargetViewModel).GetField("_filter", Private)!.SetValue(app.Target, "CV");   // as restored; the test's App clears it
        app.Main.IsPrereleaseActive = true;
        Check(Range(app) == "350-1000", $"saved CV once the pre-release is found active: {Range(app)}");
        app.Main.IsPrereleaseActive = false;
        Check(Range(app) == "350-850", $"CV back on the stable version: {Range(app)}");
        foreach (var (filter, saved, shown) in new[] { ("N/A", ("400", "800"), "400-800"), ("L", ("410", "690"), "410-690"), ("R", ("570", "700"), "561.7-719.7"), ("L", ("", ""), "430-700") })
        {
            config.LastUi.Filter = filter; (config.LastUi.FilterMin, config.LastUi.FilterMax) = saved;
            app = new App(config);
            Check(Range(app) == shown, $"saved {filter} {saved}: {Range(app)}");
        }

        foreach (var prerelease in new[] { false, true })
            foreach (var (card, stable, pre) in new[] { ("CV", "350-850", "350-1000"), ("C", "350-850", "350-1000"), ("CBB", "500-1000", "500-1000"), ("B", "391.6-480.6", "391.6-480.6"), ("SG'", "402.5-551.5", "402.5-551.5"), ("CG", "350-850", "350-850") })
            {
                app = new App();
                app.Main.IsPrereleaseActive = prerelease;
                var folder = Folder("WASP-43");
                SetCards(Path.Combine(folder, "f1.fits"), ("FILTER", $"'{card}'"));
                await app.Read(folder);
                Check(Range(app) == (prerelease ? pre : stable), $"FILTER='{card}', {(prerelease ? "pre-release" : "stable")}: {app.Target.Filter} {Range(app)}");
            }
    });

    // A run folder as EXOTIC leaves it; TransitLab is closed and opened again (#123).
    private static Task SavedResultsReturn() => UiThread.Run(async () =>
    {
        Avalonia.Skia.SkiaPlatform.Initialize();   // reads the picture; nothing is drawn
        var dot = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var plots = NewFolder();
        var run = Directory.CreateDirectory(Path.Combine(plots, "HAT-P-32 b_15-DEC-2026_Results2_4.3.2")).FullName;
        File.WriteAllBytes(Path.Combine(run, "FinalLightCurve_HAT-P-32b_15-DEC-2026.png"), dot);
        Directory.CreateDirectory(Path.Combine(run, "AAVSO_Files"));
        File.WriteAllText(Path.Combine(run, "AAVSO_Files", "AAVSO_HAT-P-32b_15-DEC-2026.txt"), "#TYPE=EXOPLANET\n");

        var config = new AppConfig();
        config.LastUi.SaveDir = plots;
        var app = new App(config);
        Check(app.Main.Results.HasLightCurve && app.Main.FieldScan.CanStart, $"after a restart: light curve {app.Main.Results.HasLightCurve}, Field Scan \"{app.Main.FieldScan.GateText}\"");

        // The session's own inits file, in its run folder, from a TransitLab with nothing shown.
        app = await App.WithTarget("WASP-43 b");
        app.Target.Filter = "V"; app.Target.PixelScale = "5.04"; app.Observation.SaveDir = NewFolder();
        var inits = Path.Combine(run, "inits_20261227_193815.json");
        app.Main.SaveFilePickerFunc = (_, _) => Task.FromResult<string?>(inits);
        await app.Main.SaveInitsOnlyCommand.ExecuteAsync(null);
        app = new App();
        Check(!app.Main.Results.HasLightCurve && !app.Main.FieldScan.CanStart, "a new session shows a light curve before one is opened");
        // A later run started from its settings lies inside its folder: the session still shows its own.
        var later = Directory.CreateDirectory(Path.Combine(run, "HAT-P-32 b_15-DEC-2026_Results3_4.3.2", "AAVSO_Files")).FullName;
        File.WriteAllText(Path.Combine(later, "AAVSO_HAT-P-32b_15-DEC-2026.txt"), "#TYPE=EXOPLANET\n");
        File.WriteAllBytes(Path.Combine(later, "..", "FinalLightCurve_HAT-P-32b_15-DEC-2026.png"), dot);
        await app.Main.LoadRecentSessionCommand.ExecuteAsync(new SessionRecord { Path = inits });
        Check(app.Main.Results.HasLightCurve && app.Main.FieldScan.CanStart && app.Main.Results.ReportFile.Contains("AAVSO_HAT-P-32b") && !app.Main.Results.ReportFile.Contains("Results3"),
              $"Recent Sessions: light curve {app.Main.Results.HasLightCurve}, \"{app.Main.Results.ReportFile}\", Field Scan \"{app.Main.FieldScan.GateText}\"");

        // An inits file kept outside a run folder shows no run: the newest one may be another target's.
        var elsewhere = Path.Combine(plots, "next_night.json");
        File.Copy(inits, elsewhere);
        app = new App();
        await app.Main.LoadRecentSessionCommand.ExecuteAsync(new SessionRecord { Path = elsewhere });
        Check(!app.Main.Results.HasLightCurve && !app.Main.FieldScan.CanStart, $"an inits file outside its run shows {app.Main.Results.ReportFile}");
    });

    private static Task NextFolder() => UiThread.Run(async () =>
    {
        // The names begin alike: the previous folder's frames were taken for the next one's.
        var parent = Directory.CreateDirectory(Path.Combine(Work, Guid.NewGuid().ToString("N"))).FullName;
        var last = Path.Combine(parent, "WASP-43");
        var next = Path.Combine(parent, "WASP-4");
        var zip = Path.Combine(parent, "WASP-4.zip");
        Directory.Move(Folder("WASP-43"), last);
        Directory.Move(Folder("WASP-47"), next);
        ZipFile.CreateFromDirectory(next, zip);

        var app = new App();
        app.Observation.FolderPickerFunc = (_, _) => Task.FromResult<string?>(next); app.Observation.ZipFilePickerFunc = () => Task.FromResult<string?>(zip);
        foreach (var (way, choose) in new (string, Func<Task>)[]
        {
            ("Browse", () => app.Observation.BrowseFitsDirCommand.ExecuteAsync(null)),
            ("Use This Data", () => { app.Main.MObs.UseDataCallback!(next, ""); return Task.CompletedTask; }),
            ("Import Zip", () => app.Observation.ImportDcsCommand.ExecuteAsync(null)),
            ("the same folder once more", () => { app.Observation.UseLights(app.Observation.FitsDir); return Task.CompletedTask; }),
        })
        {
            await app.Load(last, "WASP-43 b");
            await choose();
            await app.IsEmpty();
            Check(app.Observation is { ObsDate: "", Latitude: "", Longitude: "", Elevation: "" }, $"{way}: the previous night's date or site is still there");
            await app.CannotRun();
            if (app.Observation.FitsDir == last) continue;
            await app.Load(app.Observation.FitsDir, "WASP-47 b");
            Check(Path.GetDirectoryName(app.Main.FrameAnalysis.Frames[0].Path) == app.Observation.FitsDir, $"{way}: the frames are still the previous folder's");
        }
    });

    private static Task TypedFolder() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        var folder = app.Observation.FitsDir;
        var values = app.Values();
        string? saved = null;
        app.Main.SaveFilePickerFunc = (_, _) => Task.FromResult<string?>(saved = Path.Combine(Work, "mixed.json"));
        app.Observation.FitsDir = Folder("WASP-47");
        Check(app.Values() == values && app.Target.CompXY == "[[5, 5]]" && app.Observation.FitsHeaderStatus.StartsWith("⚠  Click Read FITS Header"), $"\"{app.Observation.FitsHeaderStatus}\": {app.Values()}");
        await app.CannotRun();
        await app.Main.SaveInitsOnlyCommand.ExecuteAsync(null);
        Check(saved is null, "one night's folder is saved with the other night's values");
        Check(((FieldScanService.Options?, string?))app.Call("BuildFieldScanOptions")! is (null, { } why) && why.Contains("Read FITS Header"), "Field Scan would look for the previous target");
        app.Observation.FitsDir = folder.Replace('\\', '/') + "/";
        Check(app.CanRun && app.Observation.FitsHeaderStatus.Length == 0 && app.Target.CompXY == "[[5, 5]]", "the first folder isn't recognized");

        app.Observation.FitsDir = Folder("WASP-47");
        await app.Observation.StartPlateSolveCommand.ExecuteAsync(null);      // from the previous target's position? No, the header comes first
        await app.Until(() => app.Target.NeaStatus.StartsWith('✓') && app.Target.PlanetName == "WASP-47 b", "the new folder's planet");
        Check(app.CanRun && app.Target.CompXY.Length == 0, "Plate Solve goes on with the previous target");

        var frame = Frames("f1")[0];                                          // a solve that ends while a path is typed
        var starFix = new StandIn("solve", "*=wait:300+solve");
        SetCards(frame, ("OBJECT", "'WASP-43'"));
        app.Target.PlateSolverConfig = Config("StarFix", starFix: starFix, all: false);
        await app.Read(Path.GetDirectoryName(frame)!);
        await starFix.Until("FRAME");
        app.Observation.FitsDir = Folder("WASP-47");
        await app.Until(() => app.Target.PlateSolveStatus.StartsWith('✓'), "the solution");
        await Task.Delay(50);
        Check(app.Observation.FitsHeaderStatus.StartsWith("⚠  Click Read FITS Header"), $"the solve hides that the header has to be read: {app.Observation.FitsHeaderStatus}");

        app = new App();                                                      // a new session: there are no values of another folder
        app.Observation.FitsDir = Folder("WASP-47");
        Check(app.CanRun && app.Observation.FitsHeaderStatus.Length == 0, "a run waits for the header, although everything could be typed");
    });

    private static Task TypedAndRun() => UiThread.Run(async () =>
    {
        var python = new StandIn("python", "*=nothing");
        var app = await App.WithTarget("WASP-43 b");
        app.Config.PythonExePath = python.Exe;
        app.Target.Filter = "V"; app.Target.PixelScale = "5.04"; app.Observation.SaveDir = Folder("plots");
        app.Observation.SetLights(app.Observation.FitsDir, null);      // as if typed in a new session
        var said = "";
        app.Main.ShowErrorFunc = (title, text) => { said += $"{title}: {text}\n"; return Task.CompletedTask; };
        await app.Main.SaveAndRunCommand.ExecuteAsync(null);
        Check(python.Did("ARGS -u -m exotic.exotic -red"), $"it doesn't start: {said}");
        Directory.Delete(app.Observation.FitsDir, true);               // the night was archived, say
        app.Observation.FitsDir = Folder("WASP-47");
        await app.CannotRun();
    });

    private static async Task CheckFolderFailure(Task run, string what)
    {
        try { await run; }
        catch (IOException ex) { Check(false, $"{what}: the run threw instead of explaining the folder problem: {ex.Message}"); }
    }

    private static Task NoPlotsFolder() => UiThread.Run(async () =>
    {
        var python = new StandIn("python", "*=nothing");
        var app = await App.WithTarget("WASP-43 b");
        app.Config.PythonExePath = python.Exe;
        app.Target.Filter = "V"; app.Target.PixelScale = "5.04";
        app.Observation.SaveDir = Path.Combine(app.Observation.FitsDir, "f1.fits", "plots");      // a frame isn't a folder
        var said = "";
        app.Main.ShowErrorFunc = (title, text) => { said += $"{title}: {text}\n"; return Task.CompletedTask; };
        await CheckFolderFailure(app.Main.SaveAndRunCommand.ExecuteAsync(null), "Save Plots");
        Check(!python.Did("ARGS -u -m exotic.exotic") && said.StartsWith("Cannot Run EXOTIC") && said.Contains("Save Plots"), $"\"{said}\"");
    });

    private static Task RunStarting() => UiThread.Run(async () =>
    {
        var python = new StandIn("python", "*=nothing exotic=4.3.2.dev55");
        var app = await ArmedFor(Tonight(Site), python);
        var vm = app.Main;
        vm.IsPrereleaseActive = true;
        vm.ShowConfirmFunc = (_, _) => Task.FromResult(true);
        var hold = new TaskCompletionSource<bool>();
        var before = (Task)app.Call("OneRunAsync", (Func<Task>)(() => hold.Task))!;
        Check(!vm.IsExoticRunning && vm.Archive.InUseFunc!(app.Observation.FitsDir) == "EXOTIC", "Archive waits during preparation");
        int starts = 0;
        vm.SelectTabFunc = tab => { if (tab == 3) starts++; };
        await vm.SaveAndRunCommand.ExecuteAsync(null);
        await vm.QuickLookCommand.ExecuteAsync(null);
        Check(starts == 0 && !python.Did("ARGS -u -m exotic.exotic"), "A second Save & Run or Quick Look started during preparation");
        var run = vm.RunAutomationSequenceAsync();
        await app.Until(() => run.IsCompleted || vm.Automation.AutomationStatus.Contains("waiting for the EXOTIC run"), "automation to reach Save & Run");
        Check(!run.IsCompleted && !python.Did("ARGS -u -m exotic.exotic"), "Automation waits for the run being prepared");
        hold.SetResult(true);
        await before;
        await run;
        Check(python.Did("ARGS -u -m exotic.exotic -red"), "Automation continues when preparation ends");

        var staged = Path.Combine(NewFolder(), "TransitLab_RawForExotic");
        Directory.CreateDirectory(staged);
        var plan = typeof(MainWindowViewModel).GetField("_exoticDebayerPlan", Private)!;
        plan.SetValue(vm, new ExoticDebayerService.Plan(staged, app.Observation.FitsDir, null, null, null, "RGGB"));
        app.Call("PutBackAfterRun");
        Check(plan.GetValue(vm) is null && !Directory.Exists(staged), "An ordinary run inherits no staged frames");
    });

    private static Task RunMessages() => UiThread.Run(async () =>
    {
        var python = new StandIn("python", "*=nothing exotic=4.3.1");
        var app = await App.WithTarget("WASP-43 b");
        var vm = app.Main;
        var ob = app.Observation;
        app.Config.PythonExePath = python.Exe;
        app.Target.Filter = "V"; app.Target.PixelScale = "5.04";
        var unattended = typeof(MainWindowViewModel).GetField("_isAutomationRunning", Private)!;
        unattended.SetValue(vm, true);
        app.Target.RpRs = "0.9";
        await vm.SaveAndRunCommand.ExecuteAsync(null);
        Check(vm.Automation.AutomationStatus.Contains("suspicious Rp/Rs value: 0.9"), vm.Automation.AutomationStatus);
        app.Target.RpRs = "0.1";
        ob.SaveDir = Path.Combine(ob.FitsDir, "f1.fits", "plots");
        await CheckFolderFailure(vm.SaveAndRunCommand.ExecuteAsync(null), "Unattended Save Plots");
        Check(vm.Automation.AutomationStatus.Contains("the results folder") && vm.Automation.AutomationStatus.Contains("can't be made"), vm.Automation.AutomationStatus);
        app.Call("AbortUnattendedRun");
        Check(vm.Automation.AutomationStatus.Contains("EXOTIC runtime could not be resolved automatically"), vm.Automation.AutomationStatus);
        unattended.SetValue(vm, false);
        var path = typeof(SessionLogService).GetField("_logPath", BindingFlags.Static | BindingFlags.NonPublic)!;
        var before = path.GetValue(null);
        path.SetValue(null, Path.Combine(NewFolder(), "session.log"));
        try
        {
            await vm.SaveAndRunCommand.ExecuteAsync(null);
            Check(File.ReadAllText(SessionLogService.CurrentLogPath).Contains("[Run] Aborted — the results folder"), "Log an unusable Save Plots folder");
        }
        finally { path.SetValue(null, before); }

        var dir = NewFolder();
        ob.DarksDir = ob.BiasDir = NewFolder();
        ob.FlatsDir = Path.Combine(ob.FitsDir, "f1.fits");
        foreach (var mode in new[] { "-red", "-pre" })
        {
            var file = Path.Combine(dir, "inits.json");
            File.WriteAllText(file, "{}");
            await (Task)app.Call("LaunchExoticAsync", file, false, mode, new ExoticRuntime(python.Exe, null, "4.3.1"))!;
            await app.Until(() => vm.Results.GetLogText().Contains("Run time:"), "the end of the log");
            var log = vm.Results.GetLogText();
            foreach (var kind in new[] { "darks", "flats", "bias frames" })
                Check(log.Contains("This run uses no " + kind) == (mode != "-pre"), $"{mode}, {kind}: {log}");
            if (mode == "-red") Check(log.Contains("EXOTIC 4.3.1 takes a folder, not the file"), log);
        }

        // The report's directory becomes unavailable after the report has been read.
        var parent = Path.Combine(NewFolder(), "reports");
        var report = Path.Combine(Directory.CreateDirectory(parent).FullName, "AAVSO_test.txt");
        File.WriteAllLines(report, ["#TYPE=EXOPLANET", "#EXOPLANET_NAME=WASP-47 b", "#STAR_NAME=WASP-47", "#FILTER=V",
            "#PRIORS-XC={\"Period\":{\"value\":\"4.1591\"},\"Rp/R*\":{\"value\":\"0.102\"},\"a/R*\":{\"value\":\"9.7\"},\"inc\":{\"value\":\"89.0\"},\"ecc\":{\"value\":\"0.0\"},\"Tc\":{\"value\":\"2457007.932131\"}}",
            "#RESULTS-XC={\"Tc\":{\"value\":\"2461389.9\"}}"]);
        vm.OpenAavsoFilePickerFunc = _ => Task.FromResult<string?>(report);
        Web(url =>
        {
            if (Directory.Exists(parent)) { Directory.Move(parent, parent + ".old"); File.WriteAllText(parent, ""); }
            return Archive(url);
        });
        var said = "";
        vm.ShowErrorFunc = (_, text) => { said = text; return Task.CompletedTask; };
        await CheckFolderFailure(vm.ImportAavsoReportCommand.ExecuteAsync(null), "Import report");
        Check(said.Contains("copy it to a folder you can write to"), $"Unwritable report directory: {said}");
    });

    private static Task TypedAndLeft() => UiThread.Run(async () =>
    {
        foreach (var known in new[] { "a date", "a target star", "comparison stars", "a plate solution" })
        {
            var app = new App();
            var folder = Folder("WASP-43");
            // letter by letter
            foreach (int length in Enumerable.Range(folder.Length - 20, 21)) app.Observation.FitsDir = folder[..length];
            await app.Look("WASP-43 b");
            await app.Settled();
            Check(app.CanRun, "typed values can't be run");
            switch (known)
            {
                case "a date": app.Observation.ObsDate = "15-DEC-2026"; break;
                case "a target star": app.Target.TargetXY = "[20, 20]"; break;
                case "comparison stars": app.Target.CompXY = "[[5, 5]]"; break;
                default: app.Target.NotifyWcsReady(Path.Combine(folder, "f1.fits"), Work, ""); break;
            }
            app.Observation.FitsDir = Folder("WASP-47");
            Check(app.Observation.FitsHeaderStatus.StartsWith("⚠  Click Read FITS Header"), $"{known}: the header line says \"{app.Observation.FitsHeaderStatus}\"");
            await app.CannotRun();
            app.Observation.FitsDir = folder;
            Check(app.CanRun, $"{known}: the first folder isn't recognized");
            app.Observation.FitsDir = Folder("Field 7");
            await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
            await app.Until(() => app.Target.NeaStatus.StartsWith('✗'), "an answer");
            Check(app.Target.PlanetName == "Field 7 b" && app.CanRun, $"{known}: the planet is {app.Target.PlanetName}");
            app.HasOnly("");
            await app.HasNoStars("Plate solve complete");
        }

        var typed = new App();                                // typed before the path: it isn't about any folder on the way there
        typed.Observation.ObsDate = "15-DEC-2026";
        var next = Folder("WASP-43");
        foreach (int length in Enumerable.Range(next.Length - 20, 21)) typed.Observation.FitsDir = next[..length];
        Check(typed.CanRun && typed.Observation.ObsDate == "15-DEC-2026", "a date that was typed before the path stops the run");
    });

    // Save & Run debayers, looks for Python, asks the archive and copies raw frames before EXOTIC starts.
    private static Task NextWhileStarting() => UiThread.Run(async () =>
    {
        foreach (var (when, how) in new[] { "debayering", "Python", "archive", "copying" }.SelectMany(when => new[] { (when, "typed"), (when, "browsed") })
                     .Concat([("debayering", "nothing"), ("archive", "nothing"), ("copying", "nothing"), ("copying", "another date"), ("copying", "called off")]))
        {
            var app = new App();
            var python = new StandIn("python", "*=nothing exotic=4.3.2");
            var config = app.Config;
            config.PythonExePath = app.Observation.PythonExePath = python.Exe;
            var raw = Folder("WASP-43");
            var next = Folder("WASP-47");
            var lights = raw;
            var frame = Path.Combine(raw, "f1.fits");
            if (when == "copying")
            {
                config.DebayerWith = "EXOTIC";
                lights = Directory.CreateDirectory(Path.Combine(raw, "Debayered")).FullName;
                File.Copy(frame, Path.Combine(lights, "f1.fits"));
                SetCards(frame, ("BAYERPAT", "'RGGB'"));
            }
            await app.Load(lights, "WASP-43 b");
            app.Target.Filter = "V"; app.Target.PixelScale = "5.04"; app.Observation.SaveDir = NewFolder(); app.Observation.SaveDirUserSet = true;
            if (when == "debayering") SetCards(frame, ("BAYERPAT", "'RGGB'"));
            if (when == "archive") { app.Target.PlanetName = "TIC 123456789.01"; app.Target.RpRs = ""; }

            bool gone = false;
            void GoOn()
            {
                if (gone) return;
                gone = true;
                if (how == "typed") app.Observation.FitsDir = next;
                if (how == "browsed") app.Observation.UseLights(next);
                if (how == "another date") app.Observation.ObsDate = "24-DEC-2026";
            }
            var ui = SynchronizationContext.Current!;
            if (how == "called off") app.Main.FrameAnalysis.Frames.Add(new() { Path = frame, Filename = "f1.fits", IsExcluded = true });
            app.Main.ShowConfirmFunc = (title, _) => Task.FromResult(!(gone = gone || title == "Excluded Frames") || how != "called off");
            app.Observation.PropertyChanged += (_, _) => { if (when == "debayering" && app.Observation.IsDebayering) GoOn(); };
            app.Main.SelectTabFunc = tab => { if (when == "Python" && tab == 3) GoOn(); };
            if (when == "archive") Web(url => { app.OnUi(GoOn); return Archive(url); });
            app.Main.FrameAnalysis.PropertyChanged += (_, _) => { if (app.Main.FrameAnalysis.ScanStatus.StartsWith("⟳  Preparing raw")) ui.Post(_ => GoOn(), null); };
            var said = "";
            var plots = app.Observation.SaveDir;
            app.Main.ShowErrorFunc = (title, _) => { said += title; return Task.CompletedTask; };
            await app.Main.SaveAndRunCommand.ExecuteAsync(null);

            bool started = python.Did("ARGS -u -m exotic.exotic -red");
            Check(gone, $"{when}: that wasn't done");
            Check(started == (how == "nothing") && said == (started || how == "called off" ? "" : "Run Not Started"), $"{how} while {when}: EXOTIC is {(started ? "" : "not ")}started, and the user is told \"{said}\"");
            Check(Directory.GetDirectories(plots).Length == (started ? 1 : 0), $"{how} while {when}: {Directory.GetDirectories(plots).Length} results folders");
            Check(!Directory.Exists(Path.Combine(raw, "TransitLab_RawForExotic")) && !app.Main.FrameAnalysis.ScanStatus.StartsWith("⟳  Preparing"), $"{how} while {when}: the copies stay, or \"{app.Main.FrameAnalysis.ScanStatus}\"");
            if (how is "typed" or "browsed") await app.CannotRun();
            if (how == "browsed") await app.IsEmpty();
            if (how == "nothing") Check(app.CanRun && app.Observation.FitsDir == (when == "archive" ? raw : Path.Combine(raw, "Debayered")), $"{when}: the lights are {app.Observation.FitsDir} now");
            if (when != "debayering" || how != "nothing") continue;

            app.Observation.SetLights(raw, raw);              // the raw frames again, as from the night's inits file
            app.Main.ShowConfirmFunc = (title, _) => { if (title.Contains("Color")) said += title; return Task.FromResult(true); };
            await app.Main.SaveAndRunCommand.ExecuteAsync(null);
            Check(said.Length == 0 && Directory.GetDirectories(plots).Length == 2 && app.Observation.FitsDir == Path.Combine(raw, "Debayered"), $"the second run: \"{said}\", {Directory.GetDirectories(plots).Length} results folders, lights {app.Observation.FitsDir}");
        }
    });

    private static Task ExcludedRawFrames() => UiThread.Run(async () =>
    {
        // debayered before the frame was excluded, or after it
        foreach (var when in new[] { "before", "by Read FITS Header", "by Save & Run" })
        {
            var app = new App();
            var python = new StandIn("python", "*=nothing exotic=4.3.2");
            app.Config.PythonExePath = app.Observation.PythonExePath = python.Exe;
            app.Main.ShowConfirmFunc = (_, _) => Task.FromResult(true);
            var raw = Folder("WASP-43");
            string[] frames = [.. new[] { "f1", "f2", "f3" }.Select(name => Path.Combine(raw, name + ".fits"))];
            foreach (var frame in frames[1..]) File.Copy(frames[0], frame);
            void Color() { foreach (var frame in frames) SetCards(frame, ("BAYERPAT", "'RGGB'")); }
            if (when == "before") Color();
            await app.Load(raw, "WASP-43 b");
            app.Target.Filter = "V"; app.Target.PixelScale = "5.04"; app.Observation.SaveDir = NewFolder(); app.Observation.SaveDirUserSet = true;
            if (when == "before") app.Observation.SetLights(raw, raw);      // as its inits file does
            await app.Main.FrameAnalysis.ScanExcludeAndGetFirstAsync();
            app.Main.FrameAnalysis.Frames.Single(f => f.Path == frames[1]).IsExcluded = true;
            if (when != "before") Color();
            if (when == "by Read FITS Header")
            {
                await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
                var analysis = app.Main.FrameAnalysis;
                async Task Excluded(string expected, string what, params Func<Task>[] scans)
                {
                    await Task.WhenAll([.. scans.Select(scan => scan())]);
                    await analysis.ScanExcludeAndGetFirstAsync();
                    Check(analysis.ExclusionStatus == expected, $"{what}, and the list says {analysis.ExclusionStatus}");
                }
                await Excluded("1 image excluded", "the header is read");
                var darks = Folder("darks");
                SetCards(Path.Combine(darks, "f1.fits"), ("BAYERPAT", "'RGGB'"));
                await Excluded("1 image excluded", "color darks are chosen after that", () => { app.Observation.DarksDir = darks; return app.Observation.EnsureOscResolvedForRunAsync(); });
                Check(app.Observation.DarksDir == Path.Combine(darks, "Debayered"), $"the darks are {app.Observation.DarksDir}");
                var dark = typeof(FrameAnalysisViewModel).GetMethod("HandleDarkSubtractToggledAsync", Private)!;
                foreach (bool on in new[] { true, false }) await Excluded("1 image excluded", $"Dark Subtract is switched {(on ? "on" : "off")}", () => (Task)dark.Invoke(analysis, [on])!);
                analysis.Frames[0].IsExcluded = true;
                using (File.Open(analysis.Frames[0].Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) await Excluded("2 images excluded", "another program has the first frame open");
                await Excluded("0 images excluded", "Scan Frames is clicked", () => analysis.ScanFilesCommand.ExecuteAsync(null));
                app.Observation.SetLights(raw, raw);
                await analysis.ScanExcludeAndGetFirstAsync();
                analysis.Frames.Single(f => f.Path == frames[1]).IsExcluded = true;
                app.Observation.UseDebayeredFrames();
                await Excluded("1 image excluded", "a scan is given up for another one", () => analysis.ScanAsync(), () => analysis.ScanAsync());
                app.Target.TargetXY = "[20, 20]"; app.Target.CompXY = "[[5, 5]]";
            }
            await app.Main.SaveAndRunCommand.ExecuteAsync(null);
            static string Files(string folder) => string.Join(" ", Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).Order());
            var green = Path.Combine(raw, "Debayered");
            Check(python.Did("LIGHTS f1.fits f3.fits") && app.Observation.FitsDir == green, $"debayered {when}: EXOTIC gets the excluded frame, or isn't started");
            Check(Files(raw) == "Debayered f1.fits f2.fits f3.fits" && Files(green) == "f1.fits f2.fits f3.fits", $"afterwards the folders hold {Files(raw)}, {Files(green)}");

            foreach (bool color in new[] { true, false })     // another night, whose frames have the same names
            {
                app.Main.FrameAnalysis.Frames.Single(f => f.Filename == "f2.fits").IsExcluded = true;
                var other = Folder("WASP-47");
                if (color) SetCards(Path.Combine(other, "f1.fits"), ("BAYERPAT", "'RGGB'"));
                File.Copy(Path.Combine(other, "f1.fits"), Path.Combine(other, "f2.fits"));
                await app.Read(other);
                Check(app.Main.FrameAnalysis.Frames.Count == 2 && app.Main.FrameAnalysis.ExclusionStatus == "0 images excluded", $"in another folder {app.Main.FrameAnalysis.ExclusionStatus}");
                if (color) continue;
                app.Main.FrameAnalysis.Frames[1].IsExcluded = true;
                var copies = Directory.CreateDirectory(Path.Combine(other, "calibrated")).FullName;
                foreach (var frame in Directory.GetFiles(other)) File.Copy(frame, Path.Combine(copies, Path.GetFileName(frame)));
                await app.Read(copies);
                Check(app.Main.FrameAnalysis is { Frames.Count: 2, ExclusionStatus: "0 images excluded" }, $"in a folder in it {app.Main.FrameAnalysis.ExclusionStatus}");
            }
        }
    });

    // Some capture programs write every night into the same folder, and name the frames alike.
    private static Task NextNightInSameFolder() => UiThread.Run(async () =>
    {
        foreach (bool color in new[] { false, true })
            foreach (var way in new[] { "browsed", "typed", "not chosen again" })
            {
                var app = new App();
                var night = NewFolder();
                var debayers = false;
                var folder = Directory.CreateDirectory(Path.Combine(night, "lights")).FullName;
                app.Observation.PythonExePath = new StandIn("python", "*=nothing").Exe;
                app.Main.ShowConfirmFunc = (_, _) => Task.FromResult(debayers);
                void Holds(string target, string date)
                {
                    foreach (var frame in new[] { "f1.fits", "f2.fits", "f3.fits" }.Select(name => Path.Combine(folder, name)))
                    {
                        File.Copy(Path.Combine(Folder(target), "f1.fits"), frame, true);
                        SetCards(frame, [("DATE-OBS", $"'{date}T09:01:00'"), .. color ? new[] { ("BAYERPAT", "'RGGB'") } : []]);
                    }
                }
                Holds("WASP-43", "2026-12-15");
                app.Observation.UseLights(folder);
                await app.Main.FrameAnalysis.ScanExcludeAndGetFirstAsync();
                app.Main.FrameAnalysis.Frames[1].IsExcluded = true;
                Holds("WASP-47", "2026-12-16");
                var darks = Path.Combine(night, "darks");
                Directory.Move(Folder("darks"), darks);
                if (color) SetCards(Path.Combine(darks, "f1.fits"), ("BAYERPAT", "'RGGB'"));
                debayers = true;
                Task Choose()
                {
                    if (way == "browsed") app.Observation.UseLights(folder);
                    if (way == "typed") foreach (var path in new[] { folder[..^1], folder }) app.Observation.FitsDir = path;
                    return app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
                }
                await Choose();
                var what = $"{(color ? "color" : "mono")}, {way}";
                Check(app.Target.PlanetName == "WASP-47 b" && app.Main.FrameAnalysis is { Frames.Count: 3, ExclusionStatus: "0 images excluded" }, $"{what}: {app.Target.PlanetName}, {app.Main.FrameAnalysis.ExclusionStatus}");
                Check(app.Observation.DarksDir == (way == "not chosen again" ? "" : color ? Path.Combine(darks, "Debayered") : darks), $"{what}: the darks are {app.Observation.DarksDir}");

                app.Main.FrameAnalysis.Frames[1].IsExcluded = true;
                File.Copy(Path.Combine(folder, "f3.fits"), Path.Combine(folder, "f4.fits"));      // the night goes on
                await Choose();
                await app.Main.FrameAnalysis.ScanExcludeAndGetFirstAsync();
                int listed = way == "browsed" || way == "typed" && color ? 4 : 3;      // the same path typed again changes nothing
                Check(app.Main.FrameAnalysis.Frames.Count == listed && app.Main.FrameAnalysis.ExclusionStatus == "1 image excluded",
                      $"{what}, and one more frame: of {app.Main.FrameAnalysis.Frames.Count} {app.Main.FrameAnalysis.ExclusionStatus}");
            }
    });

    private static Task NextNightDebayered() => UiThread.Run(async () =>
    {
        foreach (var way in new[] { "browsed", "typed" })
        {
            var app = new App();
            var raw = NewFolder();
            var asked = 0;
            var day = 14;
            var green = Path.Combine(raw, "Debayered");
            app.Observation.PythonExePath = new StandIn("python", "*=nothing").Exe;
            // Read FITS Header retries a failed pass, for example when a file was open for a moment.
            // Count a fresh question, not that retry. A successful pass must not ask again.
            bool retry = false;
            app.Main.DebayerCompleteFunc = status => retry = status.StartsWith('✗');
            app.Main.ShowConfirmFunc = (_, _) => { if (!retry) asked++; return Task.FromResult(true); };
            string Raw(string name) => Path.Combine(raw, name);
            void Holds(string target)
            {
                day++;
                foreach (var frame in new[] { Raw("f1.fits"), Raw("f2.fits") })
                {
                    File.Copy(Path.Combine(Folder(target), "f1.fits"), frame, true);
                    SetCards(frame, ("BAYERPAT", "'RGGB'"), ("DATE-OBS", $"'2026-12-{day}T09:01:00'"));
                }
            }
            async Task Choose()
            {
                retry = false;
                if (way == "browsed") app.Observation.UseLights(raw);
                else foreach (var path in new[] { raw[..^1], raw }) app.Observation.FitsDir = path;
                await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
            }
            static string Files(string folder) => string.Join(" ", Directory.GetFiles(folder).Select(Path.GetFileNameWithoutExtension).Order());
            string Aside() => string.Join(", ", Directory.GetDirectories(green).Order().Select(Files));
            async Task Has(string planet, int questions, string files, string aside)
            {
                await Choose();
                Check(app.Target.PlanetName == planet, $"{way}: the target is {app.Target.PlanetName} instead of {planet}: {app.Observation.FitsHeaderStatus}");
                Check(asked == questions, $"{way}: {asked} questions, expected {questions}: {app.Observation.DebayerStatus}");
                Check(app.Observation.FitsDir == green && Files(green) == files && Aside() == aside, $"{way}: {app.Observation.FitsDir} holds {Files(green)}, and set aside are {Aside()}");
            }
            Holds("WASP-43");
            File.Copy(Raw("f1.fits"), Raw("f3.fits"));
            await Has("WASP-43 b", 1, "f1 f2 f3", "");
            await Has("WASP-43 b", 1, "f1 f2 f3", "");
            var analysis = app.Main.FrameAnalysis;
            await analysis.ScanExcludeAndGetFirstAsync();
            analysis.Frames[1].IsExcluded = true;
            File.Copy(Raw("f1.fits"), Raw("f4.fits"));        // the night goes on
            await Has("WASP-43 b", 2, "f1 f2 f3 f4", "");
            await analysis.ScanExcludeAndGetFirstAsync();
            Check(analysis.Frames.Count == 4 && analysis.Frames.Single(f => f.IsExcluded).Filename == "f2.fits", $"{way}: of {analysis.Frames.Count} frames {analysis.ExclusionStatus}");
            foreach (var f4 in new[] { Raw("f4.fits"), Path.Combine(green, "f4.fits") }) File.Delete(f4);
            asked = 1;
            Holds("WASP-47");                                 // as many as before: f3 is still there
            await Has("WASP-47 b", 2, "f1 f2 f3", "f1 f2");
            File.Delete(Raw("f3.fits"));
            Holds("WASP-11");
            await Has("WASP-11 b", 3, "f1 f2", "f1 f2, f1 f2 f3");
            // another program's
            foreach (var name in new[] { "mine.fits", "g2.fits" }) File.Copy(Raw("f1.fits"), Path.Combine(green, name));
            File.Move(Raw("f2.fits"), Raw("g2.fits"));
            await Has("WASP-11 b", 4, "f1 g2 mine", "f1 f2, f1 f2 f3, f2 g2");
            // can't be debayered now
            File.WriteAllBytes(Raw("g2.fits"), Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(File.ReadAllBytes(Raw("g2.fits"))).Replace("BAYERPAT=", "NOTHING =")));
            await Has("WASP-11 b", 5, "f1 mine", "f1 f2, f1 f2 f3, f2 g2, g2");

            if (!OperatingSystem.IsWindows()) continue;       // elsewhere a file that is open can be moved
            Holds("WASP-43");
            ArchiveService.WaitScale = 0.02;
            using (File.OpenRead(Path.Combine(green, "f1.fits"))) await Choose();
            ArchiveService.WaitScale = 1;
            Check(app.Observation.FitsHeaderStatus.Contains("not debayered. Lights: f1.fits in the Debayered folder is of earlier frames") && Files(green) == "f1 mine" && Aside() == "f1 f2, f1 f2 f3, f2 g2, g2",
                  $"{way}, open in another program: \"{app.Observation.FitsHeaderStatus}\", {Files(green)}, {Aside()}");
            asked = 0;
            var briefly = File.OpenRead(Path.Combine(green, "f1.fits"));      // a virus scanner
            _ = app.Until(() => app.Observation.IsDebayering, "a start").ContinueWith(async _ => { await Task.Delay(400); briefly.Dispose(); });
            await Has("WASP-43 b", 1, "f1 f2 mine", "f1 f2, f1 f2 f3, f2 g2, g2, f1");
        }
    });

    private static Task NextNightDuringRun() => UiThread.Run(async () =>
    {
        var app = new App();
        var python = new StandIn("python", "*=hang exotic=4.3.2");
        var raw = Folder("WASP-43");
        var asked = 0;
        app.Config.PythonExePath = app.Observation.PythonExePath = python.Exe;
        app.Main.ShowConfirmFunc = (title, _) => { if (title.StartsWith("One-Shot-Color")) asked++; return Task.FromResult(true); };
        var frame = Path.Combine(raw, "f1.fits");
        SetCards(frame, ("BAYERPAT", "'RGGB'"));
        await app.Load(raw, "WASP-43 b");
        app.Target.Filter = "V"; app.Target.PixelScale = "5.04"; app.Observation.SaveDir = NewFolder(); app.Observation.SaveDirUserSet = true;
        var run = app.Main.SaveAndRunCommand.ExecuteAsync(null);
        await python.Until("ARGS -u -m exotic.exotic -red");
        File.Copy(Path.Combine(Folder("WASP-47"), "f1.fits"), frame, true);
        SetCards(frame, ("BAYERPAT", "'RGGB'"), ("DATE-OBS", "'2026-12-16T09:01:00'"));
        var green = File.ReadAllBytes(Path.Combine(raw, "Debayered", "f1.fits"));
        app.Observation.UseLights(raw);
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        Check(asked == 1 && File.ReadAllBytes(Path.Combine(raw, "Debayered", "f1.fits")).SequenceEqual(green) && app.Observation.FitsHeaderStatus.Contains("EXOTIC is still reading"),
              $"the run's frame is replaced after {asked} questions: \"{app.Observation.FitsHeaderStatus}\"");
        app.Call("CancelExotic");
        await run;
        app.Main.ShowConfirmFunc = (_, _) => Task.FromResult(false);
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        Check(app.Observation.FitsHeaderStatus.EndsWith("were not debayered."), $"the user doesn't want it: \"{app.Observation.FitsHeaderStatus}\"");
        app.Main.ShowConfirmFunc = (_, _) => { asked++; return Task.FromResult(true); };
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        Check(asked == 2 && app.Target.PlanetName == "WASP-47 b", $"after the run the planet is {app.Target.PlanetName}: \"{app.Observation.FitsHeaderStatus}\"");
    });

    private static Task NextDuringRun() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        var python = new StandIn("python", "*=hang");
        app.Config.PythonExePath = python.Exe;
        var plots = NewFolder();
        app.Target.Filter = "V"; app.Target.PixelScale = "5.04"; app.Observation.SaveDir = plots;
        var run = app.Main.SaveAndRunCommand.ExecuteAsync(null);
        await python.Until("ARGS -u -m exotic.exotic -red");
        var file = Path.Combine(NewFolder(), "next.json");
        var suggested = "";
        app.Main.SaveFilePickerFunc = (_, dir) => { suggested = dir; return Task.FromResult<string?>(file); };
        await app.Main.SaveInitsOnlyCommand.ExecuteAsync(null);
        static string Plots(string inits) => JsonNode.Parse(File.ReadAllText(inits))!["user_info"]!["Directory to Save Plots"]!.GetValue<string>();
        Check(Plots(file) == plots && suggested == plots, $"the next night's results would go to {Plots(file)}, and its settings to {suggested}");
        Check(app.Config.LastUi.SaveDir == plots, $"the app would open with {app.Config.LastUi.SaveDir}");
        var own = Directory.GetFiles(plots, "inits_*.json", SearchOption.AllDirectories).Single();
        Check(Plots(own) == Path.GetDirectoryName(own) && Plots(own) != plots, $"the run writes to {Plots(own)}");
        app.Call("CancelExotic");
        await run;
        Check(app.Observation.SaveDir == plots, $"after the run the folder is {app.Observation.SaveDir}");
    });

    private static Task NextHeader() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        app.Target.Eccentricity = "0.5";                      // changed by the user, for the last one
        string? asked = null;
        Web(url => { asked ??= app.Target.TargetRa; return Archive(url); });
        app.Observation.FitsDir = Folder("TOI-9999.01");      // typed: that clears nothing yet
        app.Target.ArgPeriastron = "12";                      // for the next one
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        await app.Until(() => app.Target.NeaStatus.StartsWith('✗'), "an answer");
        Check(app.Target.PlanetName == "TOI-9999.01" && app.Target.NeaStatus.Contains("not found"), $"{app.Target.PlanetName}: {app.Target.NeaStatus}");
        Check(asked?.Length == 0, $"the plate solve, which starts now, gets the previous target's position: {asked}");
        app.HasOnly("ArgPeriastron=12");
        await app.HasNoStars("Plate solve complete");

        // The same frames again, after another planet was looked up for them.
        app = await App.WithTarget("WASP-43 b");
        app.Target.PlanetName = "WASP-11 b";
        await app.Target.FetchFromNeaAsync();
        Check(app.Target.TargetRa != "", "the other planet wasn't found");
        asked = null;
        Web(url => { asked ??= app.Target.TargetRa; return Archive(url); });
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        await app.Until(() => app.Target.NeaStatus.StartsWith('✓') && app.Target.PlanetName == "WASP-43 b", "the header's planet");
        Check(asked?.Length == 0, $"the plate solve of the same frames gets the other planet's position: {asked}");

        // Read the same folder again while a search waits to retry. Its only frame is now
        // excluded, so no new solution can take the previous one's place.
        app = await App.WithTarget("WASP-43 b");
        app.Target.Filter = "V";
        app.Target.SelectedCompMethod = "AAVSO VSP";
        Web(_ => """{"photometry":[]}""");
        var search = app.Target.FetchCompsCommand.ExecuteAsync(null);
        await app.Until(() => app.Target.AavsoCompStatus.Contains("Retrying"), "another try");
        app.Target.CompXY = "[[5, 5]]";                       // picked by hand meanwhile
        app.Main.FrameAnalysis.Frames[0].IsExcluded = true;
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        await app.HasNoStars("");
        Check(!app.Target.IsCompQuerying && !app.Target.IsAutoTargetEnabled && !app.Target.FetchCompsCommand.CanExecute(null),
              "the search or the plate solution of the excluded frame is still in use");
        await search;
    });

    private static Task NextHeaderLacksIt() => UiThread.Run(async () =>
    {
        static string Bare(params (string, string)[] cards)   // a solved frame that says nothing about itself
        {
            var frame = Frames("f1")[0];
            SetCards(frame, [.. Solution(154.908), ("DATE-OBS", "''"), .. cards]);
            return Path.GetDirectoryName(frame)!;
        }
        async Task<App> TypeAndRead(string folder, Action<App>? before = null, Func<App, Task>? then = null)
        {
            var app = await App.WithTarget("WASP-43 b");
            before?.Invoke(app);
            app.Observation.FitsDir = folder;
            if (then is not null) await then(app);
            await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
            Check(app.CanRun && app.Observation.FitsHeaderStatus.StartsWith("✓  f1.fits"), $"the header isn't read: {app.Observation.FitsHeaderStatus}");
            await app.HasNoStars("Plate solve complete");
            return app;
        }

        var app = await TypeAndRead(Bare(), app => app.Target.Eccentricity = "0.5");
        app.HasOnly("");
        Check(app.Target is { PlanetName: "", NeaStatus: "" } && app.Observation is { ObsDate: "", Latitude: "", Longitude: "", Elevation: "" },
              $"left over: \"{app.Target.PlanetName}\", \"{app.Target.NeaStatus}\", {app.Observation.ObsDate}, {app.Observation.Latitude}, {app.Observation.Longitude}, {app.Observation.Elevation}");
        app.Observation.FitsDir = Folder("WASP-47");          // the third night, and the fourth: again only what is new
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        await app.Until(() => app.Target.NeaStatus.StartsWith('✓'), "an answer");
        Check(app.Observation.Latitude == "+31.68" && app.Main.FrameAnalysis.VspStar == "WASP-47", $"{app.Observation.Latitude}, a chart of {app.Main.FrameAnalysis.VspStar}");
        app.Observation.FitsDir = Bare();
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        app.HasOnly("");
        Check(app.Target.PlanetName.Length == 0 && app.Observation is { ObsDate: "", Latitude: "" } && app.Main.FrameAnalysis.VspStar.Length == 0,
              $"left over from the third: \"{app.Target.PlanetName}\", {app.Observation.ObsDate}, {app.Observation.Latitude}, a chart of {app.Main.FrameAnalysis.VspStar}");

        app = await App.WithTarget("WASP-43 b");
        var site = (app.Observation.Latitude, app.Observation.Longitude, app.Observation.Elevation);
        app.Observation.FitsDir = Folder("WASP-47");
        app.Observation.UseLights(Bare());                    // the typed path was a slip
        app.Observation.Latitude  = site.Latitude;           // typed for this folder
        app.Observation.Longitude = site.Longitude;
        app.Observation.Elevation = site.Elevation;
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        Check((app.Observation.Latitude, app.Observation.Longitude, app.Observation.Elevation) == site, $"the site typed for a chosen folder goes: {app.Observation.Latitude}");

        app = new App();                                      // a star without a planet's name
        await app.Read(Bare());
        app.Target.OrbitalPeriod = "3.25";
        app.Observation.FitsDir = Bare();
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        app.HasOnly("");

        app = await TypeAndRead(Bare(("OBJECT", "'wasp-43b'")), app => app.Target.Eccentricity = "0.5");      // the same planet
        await app.Until(() => app.Target.NeaStatus.StartsWith('✓'), "an answer");
        Check(app.Target.PlanetName == "WASP-43 b" && app.Observation is { ObsDate: "", Latitude: "" }, $"{app.Target.PlanetName}, {app.Observation.ObsDate}, {app.Observation.Latitude}");
        app = await TypeAndRead(Bare(("OBJECT", "'wasp43b'")), app => { Web(_ => null); app.Target.Eccentricity = "0.5"; });
        await app.Until(() => app.Target.NeaStatus.StartsWith('✗'), "an answer");
        Check(app.Values().Contains("Eccentricity=0.5 ") && app.Target.TargetRa == "101", $"the same planet loses its values: {app.Values()}");

        // Typed or looked up after the path, so it is about the new frames.
        app = await TypeAndRead(Bare(), then: app =>
        {
            app.Observation.ObsDate = "24-DEC-2026"; app.Observation.Latitude = "+40"; app.Observation.Longitude = "-105";
            app.Target.PlanetName = "Field 7"; app.Target.OrbitalPeriod = "3.25";
            var folder = app.Observation.FitsDir;             // and the path is corrected after that
            foreach (int cut in new[] { 2, 1, 0 }) app.Observation.FitsDir = folder[..^cut];
            return Task.CompletedTask;
        });
        app.HasOnly("OrbitalPeriod=3.25");
        Check(app.Target.PlanetName == "Field 7" && app.Observation is { ObsDate: "24-DEC-2026", Latitude: "+40", Longitude: "-105" }, $"{app.Target.PlanetName}, {app.Observation.ObsDate}, {app.Observation.Latitude}");
        app = await TypeAndRead(Bare(), then: app => app.Look("WASP-47 b"));
        Check(app.Target is { PlanetName: "WASP-47 b", TargetRa: "102" }, $"{app.Target.PlanetName}: {app.Values()}");

        // The previous folder's lookup ends after the path is typed, or even after the header is read.
        foreach (bool afterHeader in new[] { false, true })
        {
            using var arrives = new ManualResetEventSlim();
            var lookup = Task.FromResult(false);
            app = await TypeAndRead(Folder("WASP-43"), then: async app =>
            {
                await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
                await app.Until(() => app.Target.NeaStatus.StartsWith('✓'), "an answer");
                Web(url => { arrives.Wait(5000); return Archive(url); }).Late = true;
                lookup = app.Look("wasp-47 b");
                app.Observation.FitsDir = Bare();
                if (afterHeader) return;
                arrives.Set();
                Check(await lookup && app.Target.PlanetName == "WASP-47 b", "no answer");
            });
            arrives.Set();
            await lookup;
            app.HasOnly("");
            Check(app.Target is { PlanetName: "", NeaStatus: "" }, $"the previous folder's {app.Target.PlanetName} is taken for the next one's: \"{app.Target.NeaStatus}\"");
        }

        // Two nights whose headers have the same name, which means nothing: the user has
        // corrected the first one's planet.
        app = new App();
        await app.Read(Folder("Field 7"));
        await app.Until(() => app.Target.NeaStatus.StartsWith('✗'), "an answer");
        await app.Look("WASP-43 b");
        app.Observation.FitsDir = Folder("Field 7");
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        await app.Until(() => app.Target.NeaStatus.StartsWith('✗'), "an answer");
        Check(app.Target.PlanetName == "Field 7 b", $"the planet is {app.Target.PlanetName}");
        app.HasOnly("");

        // A frame that can't be read says nothing about the folder: the previous one's values don't count for it either.
        app = await App.WithTarget("WASP-43 b");
        var damaged = Frames("f1")[0];
        File.WriteAllText(damaged, new string('x', 5000));
        app.Observation.FitsDir = Path.GetDirectoryName(damaged)!;
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        Check(app.Observation.FitsHeaderStatus.StartsWith("✗  f1.fits"), $"\"{app.Observation.FitsHeaderStatus}\"");
        await app.CannotRun();
    });

    // A night of four frames, the last one cloudy, whose header has these values too.
    private static string Tonight(params (string, string)[] cards)
    {
        var tonight = NewFolder();
        var frame = WithCards(OneStar(64, 21, 31), 0, [.. Solution(101), ("CRVAL2", "11"), ("CRPIX1", "32.5"), ("CRPIX2", "32.5"), ("OBJECT", "'WASP-43'"), ("DATE-OBS", "'2026-12-15T09:01:00'"), .. cards]);
        foreach (var name in new[] { "f1.fits", "f2.fits", "f3.fits" }) File.WriteAllBytes(Path.Combine(tonight, name), frame);
        for (int i = HeaderEnd(frame, 0) / 2880 * 2880 + 2880; i < frame.Length; i += 2) frame[i] += 16;      // clouds
        File.WriteAllBytes(Path.Combine(tonight, "f4.fits"), frame);
        return tonight;
    }
    private static readonly (string, string)[] Site = [("SITELAT", "31.68"), ("SITELONG", "-110.88")], Color = [("BAYERPAT", "'RGGB'")];

    // After another night, armed for this one.
    private static async Task<App> ArmedFor(string tonight, StandIn python)
    {
        var app = new App(new AppConfig { Observatories = [new() { Name = "Home", Lat = "+40", Lon = "-105", Elev = "1600" }] });
        await app.Load(Folder("WASP-47"), "WASP-47 b");
        app.Config.PythonExePath = app.Observation.PythonExePath = python.Exe;
        app.Main.ShowConfirmFunc = (_, _) => new TaskCompletionSource<bool>().Task;      // nobody is there to answer
        app.Target.Filter = "V"; app.Target.PixelScale = "5.04"; app.Target.SelectedCompMethod = "AAVSO VSP";
        Web(url => url.Contains("vsp") ? """{"photometry":[{"ra":"06:44:03.59","dec":"+10:59:57.5","bands":[{"band":"V","mag":12.1}]}]}""" : Archive(url));
        app.Main.Automation.MonitorFolder = tonight;
        return app;
    }

    private static async Task<string> Alone(App app, string what)
    {
        var run = app.Main.RunAutomationSequenceAsync();
        Check(await Task.WhenAny(run, Task.Delay(30_000)) == run, $"{what}: it waits for something: {app.Main.Automation.AutomationStatus}");
        await run;
        return app.Main.Automation.AutomationStatus;
    }

    private static Task Unattended() => UiThread.Run(async () =>
    {
        foreach (var (site, header, runsAt) in new[] { ("chosen", "none", "+40, -105"), ("chosen", "site", "+31.68, -110.88"), ("the last header's", "none", null), ("the last header's", "site", "+31.68, -110.88"), ("chosen", "color", "+40, -105") })
        {
            var tonight = Tonight(header switch { "color" => Color, "site" => Site, _ => [] });
            var python = new StandIn("python", "*=nothing");
            var app = await ArmedFor(tonight, python);
            if (site == "chosen") app.Observation.SelectedObservatory = "Home";
            var what = $"{site}, header: {header}";
            if (header == "color")                            // once more: its frames are debayered already
            {
                await Alone(app, what);
                app.Config.PythonExePath = (python = new StandIn("python", "*=nothing")).Exe;
            }
            var status = await Alone(app, what);
            Check(python.Did("ARGS -u -m exotic.exotic -red") == runsAt is not null, $"{what}: it is {(runsAt is null ? "" : "not ")}started: {status}");
            Check(python.Did("LIGHTS f1.fits f2.fits f3.fits") == runsAt is not null, $"{what}: EXOTIC gets the cloudy frame, or not all others: {app.Main.FrameAnalysis.ExclusionStatus}");
            if (runsAt is null) Check(status.StartsWith("⚠  Sequence aborted") && status.Contains("Observatory Latitude"), $"{what}: \"{status}\"");
            else Check($"{app.Observation.Latitude}, {app.Observation.Longitude}" == runsAt, $"{what}: the site is {app.Observation.Latitude}, {app.Observation.Longitude}");
            Check(app.Observation.FitsDir == (header == "color" ? Path.Combine(tonight, "Debayered") : tonight), $"{what}: the lights are {app.Observation.FitsDir}");
        }
    });

    private static Task UnattendedAmongOthers() => UiThread.Run(async () =>
    {
        // Somebody has picked a color folder, tonight's or another one, and left the question open.
        foreach (bool isTonights in new[] { true, false })
        {
            var tonight = Tonight(Color);
            var other = Tonight(Color);
            var python = new StandIn("python", "*=nothing");
            var asked = 0;
            var app = await ArmedFor(tonight, python);
            app.Observation.SelectedObservatory = "Home";
            app.Main.ShowConfirmFunc = (_, _) => { asked++; return new TaskCompletionSource<bool>().Task; };
            app.Observation.FitsDir = isTonights ? tonight : other;
            await app.Until(() => asked == 1, "the question");
            var status = await Alone(app, "a question is open");
            Check(python.Did("LIGHTS f1.fits f2.fits f3.fits") && asked == 1 && !Directory.Exists(Path.Combine(other, "Debayered")), $"a question about {(isTonights ? "tonight's" : "another")} folder is open: {asked} questions, {status}");
        }

        // Frames that can't be debayered
        {
            var app = await ArmedFor(Tonight(Color), new StandIn("python", "*=nothing debayer=fails"));
            var status = await Alone(app, "no debayering");
            Check(status.StartsWith("⚠  Sequence aborted — raw one-shot-color frames were not debayered. Lights: ") && status.Contains("No space left on device"), $"no debayering: \"{status}\"");
            app.Main.ShowConfirmFunc = (_, _) => Task.FromResult(true);
            await app.Load(Folder("WASP-43"), "WASP-43 b");
            var darks = Folder("darks");
            SetCards(Path.Combine(darks, "f1.fits"), Color);
            app.Observation.DarksDir = darks;
            await app.Main.SaveAndRunCommand.ExecuteAsync(null);
            status = app.Observation.DebayerStatus;
            Check(status.StartsWith("⚠  Run cancelled — raw color frames were not debayered. Darks: ") && status.Contains("No space left on device"), $"no debayering, by hand: \"{status}\"");
        }

        // Somebody types another path while the sequence waits for the earlier run,
        // or comes back while its own run is on.
        foreach (bool changed in new[] { false, true })
        {
            var tonight = Tonight(Site);
            var next = changed ? Folder("WASP-47") : Tonight(Color);
            var first = new StandIn("python", "*=hang");
            var second = new StandIn("python", changed ? "*=nothing" : "*=hang");
            var asked = 0;
            var app = await ArmedFor(tonight, first);
            app.Main.ShowConfirmFunc = (_, _) => Task.FromResult(true);
            var before = app.Main.SaveAndRunCommand.ExecuteAsync(null);
            await first.Until("ARGS -u -m exotic.exotic -red");
            app.Config.PythonExePath = second.Exe;
            var run = app.Main.RunAutomationSequenceAsync();
            await app.Until(() => app.Main.Automation.AutomationStatus.Contains("waiting for the EXOTIC run"), "that status");
            if (changed) app.Observation.FitsDir = next;
            app.Call("CancelExotic");
            await before;
            if (changed)
            {
                await run;
                var status = app.Main.Automation.AutomationStatus;
                Check(!second.Did("ARGS -u -m exotic.exotic") && status == "⚠  Sequence aborted — FITS directory changed since last header read; Read FITS Header is required.",
                      $"another path was typed while waiting: {status}");
                continue;
            }
            await second.Until("LIGHTS f1.fits f2.fits f3.fits");
            app.Main.ShowConfirmFunc = (_, _) => { asked++; return Task.FromResult(false); };
            app.Observation.UseLights(next);
            await app.Until(() => asked == 1, "the question");
            Check(!Directory.Exists(Path.Combine(next, "Debayered")), "the next color folder is debayered against the user's will");
            app.Call("CancelExotic");
            await run;
        }

        // An inits file is loaded whose frames aren't here: they aren't tonight's, not even when
        // those come into its folder.
        foreach (var (hasSite, isItsFolder) in new[] { (true, false), (false, false), (true, true) })
        {
            var tonight = Tonight(hasSite ? Site : []);
            var python = new StandIn("python", "*=nothing");
            var app = await ArmedFor(tonight, python);
            var file = InitsFile(isItsFolder ? tonight : Path.Combine(Work, "gone", "HAT-P-32"), "HAT-P-32 b");
            file["user_info"]!["Directory of Flats"] = Folder("flats"); file["user_info"]!["Obs. Latitude"] = "+10"; file["user_info"]!["Obs. Longitude"] = "+20";
            var later = Path.Combine(NewFolder(), "frames");
            Directory.Move(tonight, later);
            app.Call("ApplyInits", file);
            Directory.Move(later, tonight);
            app.Target.Filter = "V"; app.Target.PixelScale = "5.04"; app.Target.CameraType = "CCD"; app.Target.Binning = "1x1"; app.Observation.SaveDir = NewFolder();
            var what = $"an inits file{(isItsFolder ? " of the same folder" : "")}, {(hasSite ? "a" : "no")} site";
            var status = await Alone(app, what);
            Check(app.Observation.FlatsDir.Length == 0, $"{what}: the flats are {app.Observation.FlatsDir}");
            Check(python.Did("ARGS -u -m exotic.exotic -red") == hasSite && (hasSite || status.Contains("Observatory Latitude")), $"{what}: {app.Observation.Latitude}, \"{status}\"");
        }
    });

    private static Task NightAfterMobs() => UiThread.Run(async () =>
    {
        var app = new App();
        foreach (var (observatory, before, after) in new[] { ("Whipple Observatory", "MOBS", "MOBS"), ("Home", "MOBS, ABCD", "ABCD"), ("Whipple Observatory", "", "MOBS"),
                     // the last one is the user's
                     ("Whipple Observatory", "ABCD", "ABCD, MOBS"), ("Home", "ABCD, MOBS", "ABCD"), ("Home", "MOBS", "MOBS") })
        {
            var night = Folder("WASP-43");
            SetCards(Path.Combine(night, "f1.fits"), ("OBSERVAT", $"'{observatory}'"));
            app.Observation.SecondaryCode = before;
            await app.Read(night);
            Check(app.Observation.SecondaryCode == after, $"{observatory}: the codes \"{before}\" are now \"{app.Observation.SecondaryCode}\"");
        }
        // from an inits file, whose header nobody reads
        foreach (var (observatory, after) in new[] { ("Whipple Observatory", "ABCD"), ("Home", "ABCD, MOBS") })
        {
            var file = InitsFile(Folder("WASP-43"), "WASP-43 b");
            SetCards(Path.Combine(file["user_info"]!["Directory with FITS files"]!.GetValue<string>(), "f1.fits"), ("OBSERVAT", $"'{observatory}'"));
            file["user_info"]!["Secondary Observer Codes (blank if none)"] = "ABCD, MOBS";
            app.Call("ApplyInits", file);
            await app.Read(Folder("WASP-47"));
            Check(app.Observation.SecondaryCode == after, $"after an inits file from {observatory} the codes are \"{app.Observation.SecondaryCode}\"");
        }
    });

    private static Task ScanEndsUnseen() => UiThread.Run(async () =>
    {
        var app = new App();
        app.Observation.FitsDir = Folder("WASP-43");
        var ui = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);      // what comes after the scan doesn't wait for this thread, …
        var first = app.Main.FrameAnalysis.ScanExcludeAndGetFirstAsync();
        SynchronizationContext.SetSynchronizationContext(ui);
        Thread.Sleep(500);                                           // … which is busy until then
        Check(await first is { } path && Path.GetFileName(path) == "f1.fits", "it has frames, and none is found");
    });

    // A .fits.gz folder: this app can't read its header, so no run may wait for that.
    private static Task FramesForExoticOnly() => UiThread.Run(async () =>
    {
        var folder = NewFolder();
        using (var gz = new GZipStream(File.Create(Path.Combine(folder, "f1.fits.gz")), CompressionLevel.Fastest))
            gz.Write(File.ReadAllBytes(Path.Combine(Folder("WASP-47"), "f1.fits")));
        foreach (var typed in new[] { true, false })
        {
            var app = await App.WithTarget("WASP-43 b");
            if (typed) app.Observation.FitsDir = folder; else app.Observation.UseLights(folder);
            await app.CannotRun();
            app.Observation.ObsDate = "24-DEC-2026"; app.Target.CompXY = "[[7, 7]]"; app.Target.OrbitalPeriod = "3.25";
            await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
            Check(app.CanRun && app.Observation.FitsHeaderStatus.StartsWith("⚠  EXOTIC can read"), $"\"{app.Observation.FitsHeaderStatus}\"");
            app.HasOnly("OrbitalPeriod=3.25");
            Check(app.Target is { PlanetName: "", TargetXY: "", CompXY: "[[7, 7]]" } && app.Observation is { ObsDate: "24-DEC-2026", Latitude: "" }, $"{app.Target.PlanetName}, {app.Target.TargetXY}, {app.Target.CompXY}, {app.Observation.ObsDate}, {app.Observation.Latitude}");
        }
    });

    private static Task NextWhileReading() => UiThread.Run(async () =>
    {
        foreach (var when in new[] { "scan", "scan, which has found frames", "Reading f1.fits…", "look for a solved frame" })
        {
            var app = await App.WithTarget("WASP-43 b");
            var folder = app.Observation.FitsDir;
            var frame = Path.Combine(folder, "f1.fits");
            void GoOn() { if (app.Observation.FitsDir == folder) app.Observation.UseLights(Folder("HAT-P-32")); }
            if (when.StartsWith("scan"))
                app.Observation.AutoScanAndGetFitsFunc = () => { GoOn(); return Task.FromResult(when == "scan" ? null : frame); };
            else if (when.StartsWith("look"))                 // f1 has no solution, and f2 has one
            {
                File.Move(frame, Path.Combine(folder, "f2.fits"));
                File.Move(Frames("f1")[0], frame);
                SetCards(frame, ("OBJECT", "'WASP-43'"));
                app.Observation.FitsDirNeedsHeaderReadChanged += GoOn;                        // the header is read
            }
            else
                app.Observation.PropertyChanged += (_, _) => { if (app.Observation.FitsHeaderStatus == when) GoOn(); };
            await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
            Check(app.Observation.FitsDir != folder, $"no other folder is chosen: {when}");
            await app.IsEmpty();
            await app.CannotRun();
        }
    });

    private static Task CorrectedPlanet() => UiThread.Run(async () =>
    {
        var app = new App();
        var frames = Folder("Field 7");
        await app.Read(frames);
        await app.Until(() => app.Target.NeaStatus.StartsWith('✗'), "an answer");
        await app.Look("WASP-43 b");
        var values = app.Values();
        await app.Read(frames);
        await app.Until(() => app.Target.NeaStatus.StartsWith('✓'), "an answer");
        Check(app.Target.PlanetName == "WASP-43 b" && app.Values() == values, $"{app.Target.PlanetName}: {app.Values()}");

        app.Target.PlanetName = "Field 8";                     // typed, and a run found out that the archive doesn't have it either
        Check(await app.Target.IsCandidateAsync(), "the archive has a planet called Field 8");
        await app.Read(frames);
        Check(app.Target.PlanetName == "Field 7 b", $"the planet is {app.Target.PlanetName}");

        await app.Look("Field 7 b");
        app.Target.PlanetName = "WASP-43 b";                   // typed again, without another successful lookup
        await app.Read(frames);
        Check(app.Target.PlanetName == "Field 7 b", $"the planet is {app.Target.PlanetName}");

        await app.Load(Folder("WASP-43"), "WASP-43 b");        // a name the archive knows is the frames' planet
        await app.Look("WASP-47 b");
        await app.Load(app.Observation.FitsDir, "WASP-43 b");
        await app.Look("Field 7");
        await app.Look("WASP-47 b");
        await app.Load(app.Observation.FitsDir, "WASP-43 b");
    });

    private static Task LateAnswer() => UiThread.Run(async () =>
    {
        async Task During(string first, int requests)
        {
            var app = await App.WithTarget("WASP-43 b");
            using var arrives = new ManualResetEventSlim();
            using var nextArrives = new ManualResetEventSlim();
            int asked = 0;
            var web = Web(url =>
            {
                if (url.Contains("'Field 7'")) nextArrives.Wait(5000);
                else if (Interlocked.Increment(ref asked) == requests) arrives.Wait(5000);
                return Archive(url);
            });
            web.Late = true;
            var last = app.Look(first);
            await app.Until(() => asked == requests, "a lookup");
            arrives.Set();
            Thread.Sleep(100);                                 // the app's own thread is busy meanwhile
            var next = app.Look("Field 7");
            var before = app.Values();
            Check(!await last && app.Target.PlanetName == "Field 7" && app.Values() == before, $"{first}'s answer is taken for {app.Target.PlanetName}: {app.Values()}");
            nextArrives.Set();
            Check(await next && app.Target.NeaStatus.StartsWith("✗  \"Field 7\" not found"), $"the status is \"{app.Target.NeaStatus}\"");
        }
        foreach (var planet in new[] { "WASP-47 b", "TIC 123456789.01" })
        {
            var app = await App.WithTarget("WASP-43 b");
            var web = Web(Archive);
            await app.Look(planet);
            Check(web.Requests > 1, $"only {web.Requests} request for {planet}");
            for (int n = 1; n <= web.Requests; n++) await During(planet, n);
        }
    });

    private static Task NextLookupFails() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-11 b");
        var before = app.Values();
        app.Target.Filter = "V";                              // so that comparison stars can be fetched
        void StarsStay(string why) => Check(app.Target is { CompXY: "[[5, 5]]", AavsoCompStatus: "✓  1 comparison star", IsCompQuerying: false },
                                            $"{why}: the comparison stars are fetched anew ({app.Target.CompXY}, {app.Target.AavsoCompStatus})");
        Web(_ => throw new TaskCanceledException("", new TimeoutException()));
        await app.Look("WASP-11 b");
        Check(app.Target.NeaStatus.StartsWith('✗') && app.Values() == before, $"an archive that doesn't answer: {app.Target.NeaStatus}");
        StarsStay("a time-out");
        Web(_ => null);
        foreach (var same in new[] { "WASP-11 b", "wasp11b", "HAT-P-10 b", "hat-p-10b" })      // other names of the same planet
        {
            await app.Look(same);
            Check(app.Target.NeaStatus.StartsWith('✗') && app.Values() == before, $"without network {same} loses its values: {app.Values()}");
            StarsStay(same);
        }
        Web(url => url.Contains("vsp") ? null : "[]");        // an archive that doesn't have it
        await app.Look("WASP-11 b");
        Check(app.Target.NeaStatus.Contains("not found") && app.Values() == before, $"{app.Target.NeaStatus}: {app.Values()}");
        StarsStay("not found");
        app.Target.Filter = "";
        Web(_ => null);
        app.Observation.FitsDir = Folder("HAT-P-10");
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        Check(app.Values() == before, $"its other name in a header clears the values: {app.Values()}");
        await app.HasNoStars("Plate solve complete");         // but the stars were on other frames
        await app.Look("WASP-43 b");
        app.HasOnly("");
        await app.HasNoStars("⚠  Set a filter");
    });

    private static Task NextPlanet() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-47 b");
        var before = app.Values();
        await app.Look("WASP-47 e");
        Check(app.Values() != before && app.Target.TargetXY == "[20, 20]" && app.Target is { CompXY: "[[5, 5]]", HasCompStarDetails: true, HasImageQuality: true }
              && app.Target.AavsoCompStatus.StartsWith('✓'), "another planet of the same star loses the comparison stars");
        await app.Look("WASP-43 b");
        await app.HasNoStars("Plate solve complete");

        app = new App();
        app.Target.CompXY = "[[7, 7]]";                       // picked by hand before the planet was looked up
        await app.Look("WASP-43 b");
        Check(app.Target.CompXY == "[[7, 7]]", "the first planet of the session clears the comparison stars");
    });

    private static Task NextCandidate() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        await app.Look("TIC 123456789");
        app.HasOnly("HostStarName=TIC 123456789 PmDec=-4 PmRa=3 TargetDec=2.5 TargetRa=1.5");
        await app.HasNoStars("⚠  Set a filter");
        app.Target.OrbitalPeriod = "3.25";
        app.Target.CompXY = "[[7, 7]]";
        await app.Look("TIC 123456789");
        app.HasOnly("HostStarName=TIC 123456789 OrbitalPeriod=3.25 PmDec=-4 PmRa=3 TargetDec=2.5 TargetRa=1.5");
        Check(app.Target.CompXY == "[[7, 7]]", "asking again clears the comparison stars");
        await app.Look("TIC 987654321");                      // ExoFOP doesn't have it
        app.HasOnly("OrbitalPeriod=3.25");
        await app.HasNoStars("⚠  Set a filter");

        foreach (var (ra, dec) in new[] { ("100", "10"), ("06:40:00", "+10 00 00"), ("1.5", "+10:00:00") })
        {
            app = new App();                                  // a typed position isn't cleared, but the stars were chosen for it
            app.Target.TargetRa = ra; app.Target.TargetDec = dec; app.Target.CompXY = "[[5, 5]]";
            await app.Look("TIC 123456789");
            await app.HasNoStars("");
        }
    });

    private static Task NextWhileSearching(string method) => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        app.Target.Filter = "V";
        app.Target.SelectedCompMethod = method;
        bool gone = false;
        Web(url =>
        {
            if (!gone)                                        // the user goes on while the first answer is on its way
            {
                gone = true;
                app.OnUi(() => app.Observation.UseLights(Folder("HAT-P-32")));
            }
            return url.Contains("vsp") ? """{"photometry":[{"ra":"10:19:37.92","dec":"-09:48:21.6","bands":[{"band":"V","mag":12.1}]}]}""" : null;
        });
        await app.Target.FetchCompsCommand.ExecuteAsync(null);
        await Task.Delay(100);
        Check(gone, "nothing was asked for");
        Check(!app.Target.IsCompQuerying, "the search still counts as running");
        await app.IsEmpty();
    });

    private static Task NextAtTheLastMoment() => UiThread.Run(async () =>
    {
        // A search is about to say that it asks another server
        var app = await App.WithTarget("WASP-43 b");
        app.Target.SelectedCompMethod = "Stone";
        using var answers = new ManualResetEventSlim();
        var web = Web(_ => { answers.Wait(5000); return null; });
        web.Late = true;
        var search = app.Target.FetchCompsCommand.ExecuteAsync(null);
        await app.Until(() => web.Requests > 0, "a search");
        answers.Set();
        Thread.Sleep(100);                                     // the app's own thread is busy meanwhile
        app.Observation.UseLights(Folder("HAT-P-32"));
        await search;
        await app.IsEmpty();

        // It has just solved the clearest frame, to measure the stars on it
        app = new App();
        var folder = Folder("WASP-43");
        File.Move(Frames("f2")[0], Path.Combine(folder, "f2.fits"));
        AddStars(Path.Combine(folder, "f2.fits"));
        await app.Load(folder, "WASP-43 b");
        app.Target.SelectedCompMethod = "Stone";
        app.Target.PlateSolverConfig = Config("StarFix", starFix: new StandIn("solve", "*=solve"));
        bool gone = false;
        app.Target.CompLogAction = line => { if (line.Contains("measuring on f1.fits")) { gone = true; app.Observation.UseLights(Folder("HAT-P-32")); } };
        await app.Target.FetchCompsCommand.ExecuteAsync(null);
        Check(gone, $"the clearest frame isn't solved: {app.Target.AavsoCompStatus}");
        await app.IsEmpty();

        // A plate solve has just ended
        app = new App();
        var starFix = new StandIn("solve", "*=wait:300+solve");
        var frame = Frames("f1")[0];
        app.Observation.FitsDir = Path.GetDirectoryName(frame)!;
        app.Target.PlateSolverConfig = Config("StarFix", starFix: starFix);
        var solve = app.Target.StartPlateSolveAsync(frame, Work, "");
        await starFix.Until("FRAME f1.fits");
        // the app's own thread is busy meanwhile
        Check(SpinWait.SpinUntil(() => starFix.Running().Count == 0, 20_000), "StarFix is still running");
        Thread.Sleep(300);
        app.Observation.UseLights(Folder("HAT-P-32"));
        Check(!await solve, "the previous folder's solve took itself for the current one");
        await app.IsEmpty();

        // It waits for the archive's answer about the star
        app = await App.WithTarget("WASP-43 b");
        app.Target.TargetRa = app.Target.TargetDec = "";
        using var answer = new ManualResetEventSlim();
        Web(url => { answer.Wait(5000); return Archive(url); }).Late = true;
        var lookup = app.Look("WASP-47 b");
        await app.Target.FetchCompsCommand.ExecuteAsync(null);
        Check(app.Target.AavsoCompStatus.StartsWith("⟳  Waiting for NEA"), $"the search doesn't wait: {app.Target.AavsoCompStatus}");
        app.Observation.UseLights(Folder("WASP-11"));
        answer.Set();
        Check(!await lookup, "the previous folder's lookup goes on");
        await app.Read(app.Observation.FitsDir);
        await app.Until(() => app.Target.NeaStatus.StartsWith('✓'), "the archive's values");
        await app.HasNoStars("Plate solve complete");
    });

    // A square frame with a round star at this pixel.
    private static byte[] OneStar(int size, int x, int y)
    {
        var pixels = new byte[(2 * size * size + 2879) / 2880 * 2880];
        for (int i = 0; i < size * size; i++)
        {
            var dx = i % size - x;
            var dy = i / size - y;
            int value = 100 + i * 7 % 5 + (int)(9000 * Math.Exp(-(dx * dx + dy * dy) / 4.0));
            pixels[2 * i] = (byte)(value >> 8); pixels[2 * i + 1] = (byte)value;
        }
        byte[] frame = [.. Encoding.ASCII.GetBytes("END".PadRight(2880)), .. pixels];
        return WithCards(frame, 0, ("SIMPLE", "T"), ("BITPIX", "16"), ("NAXIS", "2"), ("NAXIS1", $"{size}"), ("NAXIS2", $"{size}"));
    }

    // 36 stars on a noisy sky.
    private static void AddStars(string frame)
    {
        var fits = File.ReadAllBytes(frame);
        for (int i = 0; i < 1600; i++)
        {
            int value = i % 40 % 6 == 3 && i / 40 % 6 == 3 ? i < 200 ? 5000 : 1000 : 100 + i * 7 % 5;
            fits[2880 + 2 * i] = (byte)(value >> 8); fits[2881 + 2 * i] = (byte)value;
        }
        File.WriteAllBytes(frame, fits);
    }

    private static Task SearchAfterSearch() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        app.Target.Filter = "V";
        app.Target.SelectedCompMethod = "AAVSO VSP";
        int asked = 0;
        Web(_ =>
        {
            if (Interlocked.Increment(ref asked) == 1) app.OnUi(() => app.Target.FetchCompsCommand.Execute(null));
            return """{"photometry":[]}""";                   // none found: it asks again after 10 s
        });
        await app.Target.FetchCompsCommand.ExecuteAsync(null);
        await app.Until(() => app.Target.AavsoCompStatus.Contains("Retrying"), "another try");
        Check(asked == 2 && app.Target.IsCompQuerying, $"{asked} searches, the second one {(app.Target.IsCompQuerying ? "runs" : "doesn't count as running")}: {app.Target.AavsoCompStatus}");
        app.Target.CancelCompsCommand.Execute(null);
        Check(!app.Target.IsCompQuerying, "after Cancel a search still counts as running");
    });

    private static Task NextWhileSolving() => UiThread.Run(async () =>
    {
        var app = new App();
        var starFix = new StandIn("solve", "*=hang");
        var frames = Frames("f1", "f2");
        app.Observation.FitsDir = Path.GetDirectoryName(frames[0])!;
        app.Target.PlateSolverConfig = Config("StarFix", starFix: starFix);
        var solve = app.Target.StartPlateSolveAsync(frames[0], Work, "");
        await starFix.Until("FRAME f1.fits");
        app.Target.IsPsRetryEnabled = true;
        app.Observation.UseLights(Folder("HAT-P-32"));
        Check(!await solve.WaitAsync(TimeSpan.FromSeconds(10)), "the previous folder's solve took itself for the current one");
        await app.IsEmpty();
        Check(app.Target is { IsPsCancelVisible: false, IsPsRetryEnabled: false }, "Cancel or Retry are still there");

        starFix = new StandIn("solve", "*=wait:300+solve");
        app.Observation.FitsDir = Path.GetDirectoryName(frames[0])!.Replace('\\', '/') + "/";
        app.Target.PlateSolverConfig = Config("StarFix", starFix: starFix);
        solve = app.Target.StartPlateSolveAsync(frames[0], Work, "");
        await starFix.Until("FRAME f1.fits");
        app.Target.ResetFrameValues();                            // the same folder's header is read again
        app.Target.CompXY = "[[5, 5]]"; app.Target.AavsoCompStatus = "✓  1 comparison star";      // and stars are chosen
        Check(await solve && frames.All(f => SolvedBy(f) == StarFixRa) && app.Target.FetchCompsCommand.CanExecute(null), $"the solve didn't go on: {app.Target.PlateSolveStatus}");
        Check(app.Target.AavsoCompStatus == "✓  1 comparison star", $"the end of the solve hides what is said about the stars: {app.Target.AavsoCompStatus}");
    });

    // A user's frames already had a WCS, so Read FITS Header started no solve; Fetch Comps then solved its
    // clearest frame with the base Python, which had the stable EXOTIC, and NextAstro failed there.
    private static Task CompSolveInActiveEnvironment() => UiThread.Run(async () =>
    {
        var active = new StandIn("python", "*=solve");
        var other = new StandIn("python", "*=solve");
        var app = new App(new AppConfig
        {
            PythonExePath = other.Exe,
            ExoticEnvironments = [new ExoticEnvironment { Name = "Stable", PythonExePath = other.Exe },
                                  new ExoticEnvironment { Name = "Pre-release", PythonExePath = active.Exe }],
            ActiveEnvironmentName = "Pre-release",
        });
        var folder = Folder("WASP-43");
        File.Move(Frames("f2")[0], Path.Combine(folder, "f2.fits"));
        AddStars(Path.Combine(folder, "f2.fits"));
        await app.Load(folder, "WASP-43 b");
        app.Target.SelectedCompMethod = "Stone";
        app.Target.PlateSolverConfig = Config("AstrometryNet", all: false);
        string said = "";
        app.Target.CompLogAction = line =>
        {
            // The solve's own end, not the line about the best frame solved before it
            if (!line.Contains("Measuring comps on f2.fits") && !line.Contains("f2.fits solved") && !line.Contains("Could not plate-solve f2.fits")) return;
            said = line;
            app.Observation.UseLights(Folder("HAT-P-32"));   // nothing more is needed from the search
        };
        await app.Target.FetchCompsCommand.ExecuteAsync(null);
        Check(said.Contains("Measuring comps on f2.fits") || said.Contains("f2.fits solved"), $"the clearest frame wasn't solved: \"{said}\"");   // the stand-in's solution may leave the target out
        Check(active.Did("FRAME f2.fits") && !other.Did("FRAME"), $"solved with the active environment {active.Did("FRAME f2.fits")}, with the other {other.Did("FRAME")}");
        Check(app.Observation.PythonExePath == other.Exe, $"the saved Python became {app.Observation.PythonExePath}");
        await app.IsEmpty();
    });

    // MObs has downloaded another night, and Use This Data is clicked while the current target's search or solve goes on (#116).
    private static Task UseDataWhileBusy() => UiThread.Run(async () =>
    {
        var downloads = Directory.CreateDirectory(Path.Combine(Work, Guid.NewGuid().ToString("N"))).FullName;
        var next = Path.Combine(downloads, "HAT-P-32_2026-12-24");
        Directory.Move(Folder("HAT-P-32"), next);
        async Task<(List<string> Asked, bool Used)> Click(App app, bool proceed)
        {
            var mobs = app.Main.MObs;
            typeof(MObsViewModel).GetField("_lastDownloaded", Private)!.SetValue(mobs, new MObsService.Observation { ObjectName = "HAT-P-32", Date = new DateTime(2026, 12, 24) });
            mobs.DownloadFolder = downloads;
            var asked = new List<string>();
            app.Main.ShowConfirmFunc = (title, text) => { asked.Add($"{title}: {text}"); return Task.FromResult(proceed); };
            var use = mobs.UseDataCallback!;
            bool called = false;
            mobs.UseDataCallback = (science, darks) => { called = true; use(science, darks); };
            await mobs.UseDataCommand.ExecuteAsync(null);
            mobs.UseDataCallback = use;
            return (asked, called && Path.GetFullPath(app.Observation.FitsDir.TrimEnd('\\', '/')) == next);
        }

        // Nothing is running: no question.
        var app = await App.WithTarget("WASP-43 b");
        var (asked, used) = await Click(app, proceed: false);
        Check(asked.Count == 0 && used, $"Nothing running: asked {string.Join(" | ", asked)}, used {used}");

        // A plate solve of the current folder: Cancel leaves it running, Proceed ends it and takes the new folder.
        app = new App();
        var starFix = new StandIn("solve", "*=hang");
        var frames = Frames("f1", "f2");
        app.Observation.FitsDir = Path.GetDirectoryName(frames[0])!;
        app.Target.PlateSolverConfig = Config("StarFix", starFix: starFix);
        var solve = app.Target.StartPlateSolveAsync(frames[0], Work, "");
        await starFix.Until("FRAME f1.fits");
        (asked, used) = await Click(app, proceed: false);
        Check(asked is [var solving] && solving.StartsWith("Stop What Is Running?: The plate solve is still running") && !used && app.Target.IsPsCancelVisible && !solve.IsCompleted,
            $"Solve, Cancel: asked {string.Join(" | ", asked)}, used {used}, solving {app.Target.IsPsCancelVisible}");
        (asked, used) = await Click(app, proceed: true);
        var tookItself = await solve.WaitAsync(TimeSpan.FromSeconds(10));   // ends, and takes its temporary files along, whatever was asked
        Check(asked.Count == 1 && used && !tookItself && !app.Target.IsPsCancelVisible,
            $"Solve, Proceed: asked {asked.Count}, used {used}, solving {app.Target.IsPsCancelVisible}");

        // A plate solve of the downloaded night itself goes on: nothing is asked.
        app = new App();
        starFix = new StandIn("solve", "*=hang");
        var downloaded = Directory.GetFiles(next, "*.fits")[0];
        app.Observation.FitsDir = next;
        app.Target.PlateSolverConfig = Config("StarFix", starFix: starFix);
        solve = app.Target.StartPlateSolveAsync(downloaded, Work, "");
        await starFix.Until($"FRAME {Path.GetFileName(downloaded)}");
        (asked, used) = await Click(app, proceed: false);
        Check(asked.Count == 0 && used && app.Target.IsPsCancelVisible && !solve.IsCompleted,
            $"Solve of the same night: asked {string.Join(" | ", asked)}, used {used}, solving {app.Target.IsPsCancelVisible}");
        app.Target.CancelPlateSolveCommand.Execute(null);
        await solve.WaitAsync(TimeSpan.FromSeconds(10));

        // Fetch Comps waits for a catalog's answer: the same.
        app = await App.WithTarget("WASP-43 b");
        app.Target.Filter = "V";
        app.Target.SelectedCompMethod = "Stone";
        using var answers = new ManualResetEventSlim();
        var web = Web(_ => { answers.Wait(10000); return null; });
        web.Late = true;                                       // the answer is awaited on another thread, as it is on the network
        var search = app.Target.FetchCompsCommand.ExecuteAsync(null);
        try
        {
            await app.Until(() => web.Requests > 0 && app.Target.IsCompQuerying, "a search");
            (asked, used) = await Click(app, proceed: false);
            Check(asked is [var searching] && searching.StartsWith("Stop What Is Running?: Fetch Comps is still running") && !used && app.Target.IsCompQuerying,
                $"Fetch Comps, Cancel: asked {string.Join(" | ", asked)}, used {used}, searching {app.Target.IsCompQuerying}");
            (asked, used) = await Click(app, proceed: true);
            Check(asked.Count == 1 && used && !app.Target.IsCompQuerying, $"Fetch Comps, Proceed: asked {asked.Count}, used {used}, searching {app.Target.IsCompQuerying}");
        }
        finally { answers.Set(); }
        await search;
        Check(!app.Target.IsCompQuerying, "the search still counts as running afterwards");
    });

    private static Task NextBeforeSolving() => UiThread.Run(async () =>
    {
        string Unsolved(string target) { var frame = Frames("f1")[0]; SetCards(frame, ("OBJECT", $"'{target}'")); return Path.GetDirectoryName(frame)!; }
        foreach (var button in new[] { "Read FITS Header", "Plate Solve", "Retry" })
        {
            var app = new App();
            var python = new StandIn("python", "*=solve");
            app.Target.PlateSolverConfig = Config("AstrometryNet", all: false);
            app.Observation.SetLights(Unsolved("WASP-43"), null);
            var next = Folder("HAT-P-32");
            void GoOn() => app.Observation.UseLights(next);
            Task pressed;
            if (button == "Retry")
            {
                app.Target.PlateSolverConfig = Config("ASTAP", astap: new StandIn("astap_cli", "*=fail"), all: false);
                await app.Target.StartPlateSolveAsync(Path.Combine(app.Observation.FitsDir, "f1.fits"), Work, "", python.Exe);
                app.Target.PlateSolverConfig = Config("AstrometryNet", all: false);
                pressed = app.Target.RetryPlateSolveCommand.ExecuteAsync(null);      // it looks for EXOTIC first
                GoOn();
            }
            else
            {
                app.Observation.ResolveActivePythonPathFunc = () => { GoOn(); return python.Exe; };
                pressed = (button == "Plate Solve" ? app.Observation.StartPlateSolveCommand : app.Observation.ReadFitsHeaderCommand).ExecuteAsync(null);
            }
            await pressed;
            Check(!app.Target.IsPsCancelVisible && !python.Did("FRAME"), $"{button}: the previous folder's solve starts in the next one");
            await app.IsEmpty();
        }

        // ASTAP: the header is looked at first, because some cameras' frames are hard for it.
        var asking = new App();
        var astap = new StandIn("astap_cli", "*=solve");
        asking.Target.ShowInfoFunc = (_, _) => Task.CompletedTask;
        asking.Target.PlateSolverConfig = Config("ASTAP", astap: astap, all: false);
        asking.Observation.SetLights(Unsolved("WASP-43"), null);
        var solve = asking.Target.StartPlateSolveAsync(Path.Combine(asking.Observation.FitsDir, "f1.fits"), Work, "");
        asking.Observation.UseLights(Folder("HAT-P-32"));
        Check(!await solve && !astap.Did("FRAME"), "ASTAP solves a folder that was left");
        await asking.IsEmpty();

        var solved = await App.WithTarget("WASP-43 b");
        solved.Observation.UseLights(Path.GetDirectoryName(StandInDir())!);
        solved.Target.PlateSolverConfig = Config("StarFix", starFix: new StandIn("solve", "*=solve"));
        await solved.Observation.StartPlateSolveCommand.ExecuteAsync(null);
        Check(solved.Target.PlateSolveStatus.StartsWith("⚠  No FITS file found") && !solved.Target.FetchCompsCommand.CanExecute(null), $"a folder without frames: {solved.Target.PlateSolveStatus}");

        static string StandInDir() => Directory.CreateDirectory(Path.Combine(Work, Guid.NewGuid().ToString("N"), "nothing")).FullName;
    });

    private static Task NextWhileSelecting() => UiThread.Run(async () =>
    {
        foreach (var known in new[] { "the solved frame", "the folder", "nothing" })
            foreach (var then in new[] { "nothing", "another folder", "another position" })
            {
                var app = await App.WithTarget("WASP-43 b");
                app.Target.TargetRa = "154.908"; app.Target.TargetDec = "-9.806";
                var frame = Path.Combine(app.Observation.FitsDir, "f1.fits");
                if (known != "the solved frame") typeof(EquipmentTargetViewModel).GetField("_wcsFitsPath", Private)!.SetValue(app.Target, "");
                app.Target.GetFirstNonExcludedFitsFunc = async () => { await Task.Delay(50); return known == "nothing" ? null : frame; };
                var select = app.Target.AutoSelectTargetCommand.ExecuteAsync(null);
                if (then == "another folder") app.Observation.UseLights(Folder("HAT-P-32"));
                if (then == "another position") app.Target.TargetRa = "154.9";
                await select;
                var status = app.Target.AutoTargetStatus;
                if (then == "nothing") Check(known == "nothing" ? status.StartsWith("⚠  No FITS file found") : app.Target.TargetXY == "[20, 21]", $"{known}: the target is at {app.Target.TargetXY}: {status}");
                else Check(app.Target.TargetXY.Length == 0 && status != "Searching…" && !status.Contains('[') && !status.Contains("No FITS file"), $"{known}, {then}: the target is at {app.Target.TargetXY}, \"{status}\"");
                if (then == "another folder") await app.IsEmpty();
            }
    });

    private static Task NextCalibration() => UiThread.Run(async () =>
    {
        static string Night(string target, bool color, params string[] calibration)
        {
            var night = NewFolder();
            foreach (var kind in calibration.Prepend("lights"))
            {
                Directory.Move(Folder(target), Path.Combine(night, kind));
                if (color) SetCards(Path.Combine(night, kind, "f1.fits"), ("BAYERPAT", "'RGGB'"));
            }
            return night;
        }
        static string Lights(string night) => Path.Combine(night, "lights");
        int asked = 0;
        App Start()
        {
            var app = new App();
            app.Observation.PythonExePath = new StandIn("python", "*=nothing").Exe;
            app.Main.ShowConfirmFunc = (_, _) => { asked++; return Task.FromResult(true); };
            return app;
        }
        var app = Start();
        void Uses(string what, int questions, string darks, string flats, string bias)
        {
            var ob = app.Observation;
            Check(ob.DarksDir == darks && ob.FlatsDir == flats && ob.BiasDir == bias, $"{what}: the calibration folders are {ob.DarksDir}, {ob.FlatsDir}, {ob.BiasDir}");
            Check(asked == questions, $"{what}: {asked} questions, not {questions}");
            Check(app.CanRun && !ob.HasUnhandledOscData(), $"{what}: raw color frames are in use, or it can't be run");
        }
        async Task Type(string folder) { app.Observation.FitsDir = folder; await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null); }
        string Color(string night, string kind) => Path.Combine(night, kind, "Debayered");

        var first = Night("WASP-43", true, "darks", "flats", "bias");
        var second = Night("WASP-47", true, "darks");
        var mono = Night("WASP-11", false, "Dark", "flats");
        await app.Read(Lights(first));
        Uses("a color night", 1, Color(first, "darks"), Color(first, "flats"), Color(first, "bias"));
        await app.Read(Lights(second));
        Uses("the next one", 2, Color(second, "darks"), "", "");
        await app.Read(Lights(mono));
        Uses("a mono night after it", 2, Path.Combine(mono, "Dark"), Path.Combine(mono, "flats"), "");

        // Back to a night whose frames are debayered already
        app.Observation.UseLights(Lights(first));
        Check(app.Observation.FitsDir == Color(first, "lights"), $"before the header is read, the lights are {app.Observation.FitsDir}");
        await app.Read(Lights(first));
        Uses("the first night again", 2, Color(first, "darks"), Color(first, "flats"), Color(first, "bias"));
        Check(app.Observation.FitsDir == Color(first, "lights"), $"the lights are {app.Observation.FitsDir}");
        await Type(Lights(second));
        Uses("the second one, typed", 2, Color(second, "darks"), "", "");
        Check(app.Observation.FitsDir == Color(second, "lights") && app.Target.PlanetName == "WASP-47 b", $"typed: the lights are {app.Observation.FitsDir}, of {app.Target.PlanetName}");
        app.Observation.DarksDir = Path.Combine(first, "darks");      // chosen by hand, and raw
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        Uses("another night's darks", 2, Color(first, "darks"), "", "");
        await app.Read(Lights(mono));
        File.Copy(Path.Combine(Lights(second), "f1.fits"), Path.Combine(Lights(second), "f2.fits"));      // more frames have come
        await app.Read(Lights(second));
        Uses("the second night with a new frame", 3, Color(second, "darks"), "", "");
        Check(File.Exists(Path.Combine(app.Observation.FitsDir, "f2.fits")), "the new frame isn't there");

        // The same after a restart, from the folder it remembers
        app = Start();
        app.Observation.FitsDir = Color(first, "lights");
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        Uses("after a restart", 3, Color(first, "darks"), Color(first, "flats"), Color(first, "bias"));

        // Downloaded or imported frames come with their darks. Those aren't the next night's.
        var library = Folder("darks");
        app.Main.MObs.UseDataCallback!(Lights(mono), library);
        await app.Read(Lights(mono));                          // (the same folder: that only reads its header)
        Uses("Use This Data", 3, library, "", "");
        var plain = Night("WASP-43", false, "flats");
        await app.Read(Lights(plain));
        Uses("after Use This Data", 3, "", Path.Combine(plain, "flats"), "");
        var zip = Path.Combine(NewFolder(), "night.zip");
        ZipFile.CreateFromDirectory(Folder("WASP-43"), zip);
        app.Observation.ZipFilePickerFunc = () => Task.FromResult<string?>(zip);
        await app.Observation.ImportDcsCommand.ExecuteAsync(null);
        Check(app.Observation.FitsDir != Lights(plain) && app.Observation is { FlatsDir: "", BiasDir: "" }, $"Import Zip: {app.Observation.FitsDir}, {app.Observation.FlatsDir}");
        await app.Read(Lights(mono));
        Uses("after Import Zip", 3, Path.Combine(mono, "Dark"), Path.Combine(mono, "flats"), "");

        // The user's own choice stays, but closing the window is none.
        app.Observation.FolderPickerFunc = (title, _) => Task.FromResult(title.Contains("Darks") ? library : null);
        await app.Observation.BrowseDarksDirCommand.ExecuteAsync(null);
        await app.Observation.BrowseFlatsDirCommand.ExecuteAsync(null);
        await app.Observation.BrowseBiasDirCommand.ExecuteAsync(null);
        await app.Read(Lights(first));
        Uses("a library of darks", 4, library, Color(first, "flats"), Color(first, "bias"));
        app = Start();
        app.Observation.FolderPickerFunc = (_, _) => Task.FromResult<string?>(null);
        await app.Observation.BrowseDarksDirCommand.ExecuteAsync(null);
        await app.Read(Lights(mono));
        Uses("after closing the window", 4, Path.Combine(mono, "Dark"), Path.Combine(mono, "flats"), "");

        // Darks from elsewhere, typed or from an inits file, stay with their night's frames when those are debayered.
        app.Observation.UseLights(Lights(Night("WASP-43", true, "flats")));
        app.Observation.DarksDir = Path.Combine(second, "darks");
        app.Observation.FlatsDir = "";
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        Uses("darks from elsewhere", asked, Color(second, "darks"), "", "");

        app = Start();                                         // the debayered frames have been deleted
        await app.Read(Lights(first));
        await app.Read(Lights(mono));
        Directory.Delete(Color(first, "lights"), true);
        asked = 0;
        await app.Read(Lights(first));
        Uses("a night whose debayered frames are gone", 1, Color(first, "darks"), Color(first, "flats"), Color(first, "bias"));
    });

    private static Task NextSite() => UiThread.Run(async () =>
    {
        var home = new TransitLab.Models.Observatory { Name = "Home", Lat = "+40", Lon = "-105", Elev = "1600" };
        var app = new App(new AppConfig { Observatories = [home] });
        foreach (var way in new[] { "another folder", "an inits file", "a report" })
        {
            await app.Load(Folder("WASP-43"), "WASP-43 b");
            app.Observation.SelectedObservatory = "Home";
            Check(app.Observation.Latitude == "+40", $"{way}: the site isn't filled in");
            if (way == "another folder") app.Observation.UseLights(Folder("WASP-47"));
            else if (way == "an inits file") app.Call("ApplyInits", InitsFile(Folder("WASP-47"), "WASP-47 b"));
            else app.Call("ClearPreviousNight", false);
            Check(app.Observation is { Latitude: "", Longitude: "", Elevation: "" } && app.Observation.SelectedObservatory != "Home", $"{way}: {app.Observation.SelectedObservatory}, {app.Observation.Latitude}");
            app.Observation.SelectedObservatory = "Home";
            Check(app.Observation is { Latitude: "+40", Longitude: "-105", Elevation: "1600" }, $"{way}: the site can't be chosen again");
        }

        // Frames whose header names no site, their folder typed: the user's own choice holds, and
        // the header line says so.
        async Task Next(string site, string status)
        {
            var frame = Path.Combine(Folder("WASP-47"), "f1.fits");
            SetCards(frame, ("SITELAT", "''"), ("SITELONG", "''"), ("SITEELEV", "''"));
            app.Observation.FitsDir = Path.GetDirectoryName(frame)!;
            await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
            Check($"{app.Observation.SelectedObservatory} {app.Observation.Latitude} {app.Observation.Longitude} {app.Observation.Elevation}" == site && app.Observation.FitsHeaderStatus == status,
                  $"{app.Observation.SelectedObservatory} {app.Observation.Latitude} {app.Observation.Longitude} {app.Observation.Elevation}, \"{app.Observation.FitsHeaderStatus}\"");
        }
        const string isHome = "Home +40 -105 1600", nobody = "— custom —   ", used = "✓  f1.fits  —  no site in its header: Home is used";
        app = new App(new AppConfig { Observatories = [home, new() { Name = "Desert", Lat = "+31.68", Lon = "-110.88", Elev = "1268" }] });
        await app.Load(Folder("WASP-43"), "WASP-43 b");
        Check(app.Observation.SelectedObservatory == "Desert", $"the header's site isn't recognized: {app.Observation.SelectedObservatory}");
        await Next(nobody, "✓  f1.fits");                     // the last header's isn't the user's choice, …
        app.Observation.Latitude = "+31.68"; app.Observation.Longitude = "-110.88"; app.Observation.Elevation = "1268";
        await Next("Desert +31.68 -110.88 1268", used.Replace("Home", "Desert"));      // … and now it is, because it was typed
        app.Observation.SelectedObservatory = "Home";
        await Next(isHome, used);
        await Next(isHome, used);
        // the line stays when its solve is over
        app.Target.PlateSolverConfig = Config("StarFix", starFix: new StandIn("solve", "*=solve"));
        var unsolved = Frames("f1")[0];
        app.Observation.FitsDir = Path.GetDirectoryName(unsolved)!;
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        await app.Until(() => app.Observation.FitsHeaderStatus.Contains(" solved "), "the solve");
        Check(app.Observation.FitsHeaderStatus.EndsWith("  |  " + used[3..]), $"after a plate solve the line is \"{app.Observation.FitsHeaderStatus}\"");
        app.Observation.Longitude = "-105.5";                 // corrected by hand: that isn't Home any more
        await Next("Home +40 -105.5 1600", used.Replace("Home", "+40, -105.5"));
        var file = InitsFile(Folder("WASP-43"), "WASP-43 b");
        file["user_info"]!["Obs. Latitude"] = "+40"; file["user_info"]!["Obs. Longitude"] = "-105";
        app.Call("ApplyInits", file);
        app.Observation.SelectedObservatory = "Home";         // the file's site is the same, but the user has chosen it
        await Next(isHome, used);
        app.Call("ApplyInits", file);
        await Next(nobody, "✓  f1.fits");                     // an inits file's isn't chosen

        file["user_info"]!["Obs. Latitude"] = "NaN"; file["user_info"]!["Obs. Longitude"] = "Infinity";
        app.Call("ApplyInits", file);
        Check(app.Observation is { Latitude: "", Longitude: "" }, $"a non-finite site: {app.Observation.Latitude}, {app.Observation.Longitude}");
    });

    private static string NewFolder() => Directory.CreateDirectory(Path.Combine(Work, Guid.NewGuid().ToString("N"))).FullName;

    private static Task NextWhileDebayering() => UiThread.Run(async () =>
    {
        string Raw(string target) { var dir = Folder(target); SetCards(Path.Combine(dir, "f1.fits"), ("BAYERPAT", "'RGGB'")); return dir; }
        string Green(string dir) => Path.Combine(dir, "Debayered");
        var app = new App();
        app.Observation.PythonExePath = new StandIn("python", "*=nothing").Exe;
        app.Main.ShowConfirmFunc = (_, _) => Task.FromResult(true);
        var raw = Raw("WASP-43");
        app.Call("ApplyInits", InitsFile(raw, "WASP-43 b"));
        await app.Until(() => app.Observation.FitsDir == Green(raw), "the debayered frames");
        await app.Until(() => !app.Observation.IsDebayering, "the end of it");
        Check(app.CanRun && app.Target.CompXY == "[[7, 7]]", "the inits file isn't about its frames any more once they are debayered");

        app.Observation.FitsDir = raw = Raw("WASP-47");       // typed: the values on the form are still the previous folder's then
        await app.Until(() => app.Observation.FitsDir == Green(raw), "the debayered frames");
        await app.Until(() => !app.Observation.IsDebayering, "the end of it");
        await app.CannotRun();

        app.Main.ShowConfirmFunc = (_, text) => Task.FromResult(text.Contains("Lights, Darks, Flats, Biases"));      // all in one go
        app.Observation.FitsDir = raw = Raw("WASP-47");
        string[] calibration = [Raw("darks"), Raw("flats"), Raw("bias")];
        app.Observation.DarksDir = calibration[0]; app.Observation.FlatsDir = calibration[1]; app.Observation.BiasDir = calibration[2];
        await app.Until(() => app.Observation.IsDebayering, "a start");
        var next = Folder("WASP-43");
        app.Observation.UseLights(next);
        app.Observation.DarksDir = next; app.Observation.FlatsDir = next; app.Observation.BiasDir = next;
        await app.Until(() => !app.Observation.IsDebayering && calibration.Append(raw).All(d => Directory.Exists(Green(d))), "the end of it");
        await Task.Delay(100);
        string[] now = [app.Observation.FitsDir, app.Observation.DarksDir, app.Observation.FlatsDir, app.Observation.BiasDir];
        Check(now.All(d => d == next), $"the folders are {string.Join(", ", now)}");
    });

    private static JsonObject InitsFile(string folder, string planet) => new()
    {
        ["user_info"] = new JsonObject { ["Directory with FITS files"] = folder, ["Target Star X & Y Pixel"] = "[3, 4]", ["Comparison Star(s) X & Y Pixel"] = "[[7, 7]]" },
        ["planetary_parameters"] = new JsonObject { ["Planet Name"] = planet, ["Target Star RA"] = "31.0427", ["Target Star Dec"] = "46.6879" },
    };

    private static Task NextInitsFile() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        var folder = Folder("HAT-P-32");
        var teff = app.Target.Teff;
        var file = InitsFile(folder, "HAT-P-32 b");
        app.Target.PlanetName = "TIC 123456789";
        // the file comes while ExoFOP is asked
        Web(url => { if (url.Contains("exofop")) app.Call("ApplyInits", file); return Archive(url); });
        await app.Target.FetchFromNeaAsync();
        Check(app.Values().Contains("TargetRa=31.0427 "), $"ExoFOP's answer lands in the file's planet: {app.Values()}");
        app.Target.PlanetName = "WASP-43 b";
        // or while the archive is
        Web(url => { if (app.Target.PlanetName != "HAT-P-32 b") app.Call("ApplyInits", file); return Archive(url); });
        await app.Target.FetchFromNeaAsync();
        app.HasOnly("TargetDec=46.6879 TargetRa=31.0427");
        Check(app.Target is { PlanetName: "HAT-P-32 b", TargetXY: "[3, 4]", CompXY: "[[7, 7]]", HasCompStarDetails: false, HasImageQuality: false, AavsoCompStatus: "", NeaStatus: "", PlateSolveStatus: "" },
              $"{app.Target.PlanetName}, {app.Target.TargetXY}, {app.Target.CompXY}, \"{app.Target.AavsoCompStatus}\", \"{app.Target.NeaStatus}\", \"{app.Target.PlateSolveStatus}\"");
        Check(!app.Target.FetchCompsCommand.CanExecute(null), "the previous folder's plate solution is taken for the file's");

        app = await App.WithTarget("WASP-43 b");              // the file is about the same folder: its plate solution holds
        file["user_info"]!["Directory with FITS files"] = app.Observation.FitsDir;
        app.Call("ApplyInits", file);
        Check(app.Target.FetchCompsCommand.CanExecute(null) && app.Target.AavsoCompStatus.StartsWith("Plate solve complete"), $"the plate solution is lost: \"{app.Target.AavsoCompStatus}\"");
        app.Target.Teff = teff;                               // the user's own, although the archive had the same for the previous planet
        await app.Look("hat-p-32b");
        app.HasOnly($"TargetDec=46.6879 TargetRa=31.0427 Teff={teff}");
        Check(app.Target is { TargetXY: "[3, 4]", CompXY: "[[7, 7]]" }, "a lookup of the file's planet loses its stars");
        await app.Look("TOI-9999 b");
        app.HasOnly($"Teff={teff}");
        await app.HasNoStars("⚠  Set a filter");
    });

    private static Task MovedLights() => UiThread.Run(async () =>
    {
        string[] kinds = ["darks", "flats", "bias"];
        foreach (var (own, gone, source, way) in new[]
        {
            ("", "bias", "the file", "Browse"), ("", "bias", "the file", "typed"), ("darks", "flats", "the file", "typed"), ("flats", "darks", "the file", "Browse"),
            ("", "bias", "the file, beside its lights", "Browse"), ("", "", "the user", "Browse"),
        })
        {
            var old = NewFolder();
            var parent = NewFolder();
            string Given(string kind) => Path.Combine(old, source == "the file, beside its lights" ? kind : $"library of {kind}");
            foreach (var kind in kinds.Where(kind => kind != gone)) Directory.Move(Folder(kind), Given(kind));
            var night  = Directory.CreateDirectory(Path.Combine(parent, "night")).FullName;
            var lights = Path.Combine(night, "lights");
            Directory.Move(Folder("HAT-P-32"), lights);
            if (own != "") Directory.Move(Folder(own), Path.Combine(night, own));
            // The path is typed through a folder with a frame, and with other darks beside it.
            File.Copy(Path.Combine(lights, "f1.fits"), Path.Combine(night, "stack.fits"));
            if (own != "darks") Directory.Move(Folder("darks"), Path.Combine(parent, "darks"));

            var app  = new App();
            var file = InitsFile(Path.Combine(old, "lights"), "HAT-P-32 b");
            if (source != "the user")
                file["user_info"]!["Directory of Darks"] = Given("darks"); file["user_info"]!["Directory of Flats"] = Given("flats"); file["user_info"]!["Directory of Biases"] = Given("bias");
            app.Call("ApplyInits", file);
            if (source == "the user") { app.Observation.DarksDir = Given("darks"); app.Observation.FlatsDir = Given("flats"); app.Observation.BiasDir = Given("bias"); }
            app.Observation.FolderPickerFunc = (_, _) => Task.FromResult<string?>(lights);
            string Now() => string.Join(", ", app.Observation.DarksDir, app.Observation.FlatsDir, app.Observation.BiasDir);
            string Own(string kind) => kind == own ? Path.Combine(night, kind) : "";
            if (way == "Browse") await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);
            else
            {
                await app.Settled();
                foreach (int length in Enumerable.Range(night.Length - 5, lights.Length - night.Length + 6)) app.Observation.FitsDir = lights[..length];
            }
            var what = $"from {source}, {way}, its own {(own.Length == 0 ? "none" : own)}";
            Check(app.CanRun && app.Target is { PlanetName: "HAT-P-32 b", CompXY: "[[7, 7]]" }, $"{what}: it can't be run, or the file's values are gone");
            Check(Now() == string.Join(", ", kinds.Select(kind => kind == own ? Own(kind) : kind == gone ? "" : Given(kind))), $"{what}: the calibration folders are {Now()}");
            // once more: the file isn't about this night
            if (way == "Browse") await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);
            else { await app.Settled(); app.Observation.FitsDir = Folder("WASP-47"); }
            Check(Now() == string.Join(", ", kinds.Select(kind => way == "Browse" ? Own(kind) : "")), $"{what}: the next night's calibration folders are {Now()}");
        }
    });

    private static Task AfterInitsFile() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        var folder = Folder("HAT-P-32");
        var next = Folder("WASP-47");
        void Holds(string what) => Check(app.CanRun && app.Target is { PlanetName: "HAT-P-32 b", TargetRa: "31.0427", TargetXY: "[3, 4]", CompXY: "[[7, 7]]" },
                                         $"{what}: it can't be run, or its values are gone ({app.Target.PlanetName}, {app.Target.TargetRa}, {app.Target.CompXY})");
        app.Observation.FolderPickerFunc = (_, _) => Task.FromResult<string?>(next);
        await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);
        app.Call("ApplyInits", InitsFile(folder, "HAT-P-32 b"));
        Holds("a file that is loaded after another folder was picked");
        await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);
        await app.IsEmpty();
        await app.CannotRun();

        // From Google Colab: its folder isn't on this computer, so the one that is picked is the file's.
        const string elsewhere = "/content/drive/MyDrive/HatP32";
        foreach (var other in OperatingSystem.IsWindows() ? new[] { elsewhere } : [@"D:\HatP32", elsewhere])
        {
            var file = InitsFile(other, "HAT-P-32 b");
            file["user_info"]!["Directory to Save Plots"] = other + "/plots";
            app.Call("ApplyInits", file);
            Check(app.Observation is { FitsDir: "", SaveDir: "" }, $"the folders of another computer: {app.Observation.FitsDir}, {app.Observation.SaveDir}");
        }
        app.Observation.FolderPickerFunc = (_, _) => Task.FromResult<string?>(folder);
        await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);
        Holds("a file from another computer");
        app.Observation.FolderPickerFunc = (_, _) => Task.FromResult<string?>(next);
        await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);
        await app.IsEmpty();
        await app.CannotRun();

        // Its folder was moved, or it is another PC's, whose paths look like this one's.
        var moved = Path.Combine(Work, "moved", "HAT-P-32");
        Directory.CreateDirectory(moved);                     // it is even there, but has no frames
        foreach (var path in new[] { Path.Combine(Work, "gone", "HAT-P-32"), moved })
            foreach (var way in new[] { "Browse", "typed" })
            {
                app.Call("ApplyInits", InitsFile(path, "HAT-P-32 b"));
                app.Observation.FolderPickerFunc = (_, _) => Task.FromResult<string?>(folder);
                if (way == "Browse") await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);
                // letter by letter
                else foreach (int length in Enumerable.Range(folder.Length - 20, 21)) app.Observation.FitsDir = folder[..length];
                Holds($"a folder that isn't there, {way}");
                Check(app.Observation.FitsHeaderStatus.StartsWith("The inits file's values are kept") == (way == "Browse"), $"{way}: \"{app.Observation.FitsHeaderStatus}\"");
                if (path == moved)
                {
                    await app.Settled();
                    app.Observation.FitsDir = next;           // typed: another night's, whatever came before
                    await app.CannotRun();
                    await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
                    await app.Until(() => app.Target.NeaStatus.StartsWith('✓'), "the archive's values");
                    Check(app.Target is { PlanetName: "WASP-47 b", CompXY: "" }, $"{app.Target.PlanetName}, {app.Target.CompXY}");
                    continue;
                }
                await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);      // the same folder once more: the file isn't about it
                await app.IsEmpty();
                await app.CannotRun();
            }
        app.Observation.FolderPickerFunc = (_, _) => Task.FromResult<string?>(next);
        app.Call("ApplyInits", InitsFile(moved, "HAT-P-32 b"));
        app.Observation.FitsDir = folder;                     // here are the file's frames
        await app.Settled();
        app.Observation.FitsDir = moved;                      // a slip
        await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);
        await app.IsEmpty();
        await app.CannotRun();

        app.Call("ApplyInits", InitsFile(elsewhere, "HAT-P-32 b"));
        app.Main.MObs.UseDataCallback!(next, "");             // chosen for another reason
        await app.IsEmpty();
        await app.CannotRun();
        app.Call("ApplyInits", InitsFile("", "HAT-P-32 b"));      // no folder at all: any can be picked, for any target
        await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);
        await app.IsEmpty();
        await app.CannotRun();
    });

    private static Task RunInitsFile() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        var python = new StandIn("python", "*=nothing");
        app.Config.PythonExePath = python.Exe;
        app.Target.Filter = "V"; app.Target.PixelScale = "5.04"; app.Observation.SaveDir = NewFolder();
        var file = (JsonObject)app.Call("BuildInits", Type.Missing)!;
        // This file gives the site as numbers.
        file["user_info"]!["Obs. Latitude"] = 31.68;
        file["user_info"]!["Obs. Longitude"] = -110.88;
        app.Observation.FitsDir = Folder("WASP-47");
        app.Call("ApplyInits", file);
        var said = "";
        app.Main.ShowErrorFunc = (title, text) => { said += $"{title}: {text}"; return Task.CompletedTask; };
        await app.Main.SaveAndRunCommand.ExecuteAsync(null);
        Check(python.Did("ARGS -u -m exotic.exotic -red"), $"the file can't be run: {said}");
    });

    private static Task RunSavedInitsFile() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        var python = new StandIn("python", "*=nothing");
        app.Config.PythonExePath = python.Exe;
        app.Target.Filter = "V"; app.Target.PixelScale = "5.04"; app.Observation.SaveDir = NewFolder();
        var latitude = app.Observation.Latitude;
        var longitude = app.Observation.Longitude;
        var file = Path.Combine(app.Observation.SaveDir, "saved.json");
        app.Main.SaveFilePickerFunc = (_, _) => Task.FromResult<string?>(file);
        await app.Main.SaveInitsOnlyCommand.ExecuteAsync(null);

        var next = Folder("WASP-47");
        app.Observation.FolderPickerFunc = (_, _) => Task.FromResult<string?>(next);
        await app.Observation.BrowseFitsDirCommand.ExecuteAsync(null);
        app.Main.OpenFilePickerFunc = _ => Task.FromResult<string?>(file);
        await app.Main.LoadInitsCommand.ExecuteAsync(null);
        Check(app.Observation.Latitude == latitude && app.Observation.Longitude == longitude,
              $"the site {latitude}, {longitude} came back as {app.Observation.Latitude}, {app.Observation.Longitude}");
        var said = "";
        app.Main.ShowErrorFunc = (title, text) => { said += $"{title}: {text}"; return Task.CompletedTask; };
        await app.Main.SaveAndRunCommand.ExecuteAsync(null);
        Check(python.Did("ARGS -u -m exotic.exotic -red"), $"the saved file can't be run: {said}");

        // Non-finite values used to reach the form and stop Save inits Only from writing a file.
        File.WriteAllText(file, """
        {"planetary_parameters": {"Planet Name": "Field 7", "Orbital Period (days)": "NaN",
          "Orbital Period Uncertainty": "Infinity", "Mid-Transit Time Uncertainty": "-Infinity", "Rp/Rs": 1e999}}
        """);
        said = "";
        await app.Main.LoadInitsCommand.ExecuteAsync(null);
        Check(app.Target is { PlanetName: "Field 7", OrbitalPeriod: "", OrbitalPeriodUnc: "", MidTransitTimeUnc: "", RpRs: "" },
              $"a non-finite number reached the form: {app.Values()}");
        var saved = Path.Combine(NewFolder(), "finite.json");
        app.Main.SaveFilePickerFunc = (_, _) => Task.FromResult<string?>(saved);
        await app.Main.SaveInitsOnlyCommand.ExecuteAsync(null);
        Check(said.Length == 0 && File.Exists(saved) && (string?)JsonNode.Parse(File.ReadAllText(saved))!["planetary_parameters"]!["Planet Name"] == "Field 7",
              $"the file with blank numbers wasn't saved: {said}");
    });

    private static Task NextReport() => UiThread.Run(async () =>
    {
        var report = Path.Combine(Work, "AAVSO_report.txt");
        File.WriteAllLines(report,
        [
            "#TYPE=EXOPLANET", "#EXOPLANET_NAME=WASP-47 b", "#STAR_NAME=WASP-47", "#FILTER=V",
            "#PRIORS-XC={\"Period\":{\"value\":\"4.1591\"},\"Rp/R*\":{\"value\":\"0.102\"},\"a/R*\":{\"value\":\"9.7\"},\"inc\":{\"value\":\"89.0\"},\"ecc\":{\"value\":\"0.0\"},\"Tc\":{\"value\":\"2457007.932131\"}}",
            "#RESULTS-XC={\"Tc\":{\"value\":\"2461389.9\",\"uncertainty\":\"0.001\",\"units\":\"BJD_TDB\"}}",
            "#DATE,DIFF,ERR,DETREND_1,DETREND_2", "2461391.0833,1.01,0.008,1.9,1.0", "2461391.25,1.0,0.008,1.9,1.0",
        ]);
        var data = AavsoReportImportService.Parse(report);
        File.WriteAllLines(report + "2", [.. File.ReadAllLines(report), "#OBSDATE=16-December-2026"]);
        Check(AavsoReportImportService.Parse(report + "2").ObsDate == "16-December-2026", "a date the report gives isn't taken");
        foreach (bool prerelease in new[] { false, true })
        {
            var last = await App.WithTarget("WASP-43 b");
            last.Main.IsPrereleaseActive = prerelease;
            last.Observation.DarksDir = Folder("darks");
            Check(await (Task<bool>)last.Call("ApplyReportAsync", data)!, "it isn't imported");
            await last.HasNoStars("");
            Check(last.Target is { PlanetName: "WASP-47 b", OrbitalPeriod: "4.1591" } && last.Observation is { ObsDate: "16-DEC-2026", FitsHeaderStatus: "" }, $"{last.Target.PlanetName}, {last.Target.OrbitalPeriod}, {last.Observation.ObsDate}");
            var extras = new MainWindowViewModel.PreReducedExtras(report, "BJD_TDB", "flux", null, null, null, null, null);
            var ui = ((JsonObject)last.Call("BuildInits", extras)!)["user_info"]!;
            Check(ui["Directory with FITS files"] is null && ui["Directory of Darks"] is null && ui["Target Star X & Y Pixel"] is null, $"the previous night is in the report's inits file: {ui}");
            // EXOTIC 4.3.1 would stop to ask for a site, which it then doesn't use. 4.3.2 would write
            // the previous night's into the new report.
            Check((string?)ui["Observation date"] == "16-DEC-2026" && (string?)ui["Obs. Latitude"] == (prerelease ? null : "+31.68") && (string?)ui["Obs. Longitude"] == (prerelease ? null : "-110.88"), $"4.3.{(prerelease ? 2 : 1)}: {ui}");
            await last.CannotRun();                            // the folder on the form is still the previous night's
            SetCards(Path.Combine(last.Observation.FitsDir, "f1.fits"), ("OBJECT", "''"), ("DATE-OBS", "''"), ("SITELAT", "''"), ("SITELONG", "''"), ("SITEELEV", "''"));
            await last.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
            last.HasOnly("");
            Check(last.Target.PlanetName.Length == 0 && last.Observation is { ObsDate: "", Latitude: "", Longitude: "", Elevation: "" }, $"the report's values are taken for the frames': {last.Target.PlanetName}, {last.Observation.ObsDate}, {last.Observation.Latitude}");
        }

        // An import uses its own results folder until the run ends. A choice made meanwhile stays.
        foreach (bool change in new[] { false, true })
        {
            var last = await App.WithTarget("WASP-43 b");
            var python = new StandIn("python", "*=hang");
            last.Config.PythonExePath = python.Exe;
            last.Main.OpenAavsoFilePickerFunc = _ => Task.FromResult<string?>(report);
            var plots = NewFolder();
            last.Observation.SaveDir = plots;
            var run = last.Main.ImportAavsoReportCommand.ExecuteAsync(null);
            await python.Until("ARGS -u -m exotic.exotic -pre");
            var during = last.Observation.SaveDir;
            var next = change ? NewFolder() : plots;
            if (change) last.Observation.SaveDir = next;
            last.Call("CancelExotic");
            await run;
            Check(during != plots && last.Config.LastUi.SaveDir == plots && last.Observation.SaveDir == next,
                  $"Save Plots during the import: {during}, saved as {last.Config.LastUi.SaveDir}, afterwards: {last.Observation.SaveDir}, expected {next}");
        }

        var app = await App.WithTarget("WASP-43 b");
        await (Task<bool>)app.Call("ApplyReportAsync", data)!;
        await app.Look("TOI-9999 b");
        app.HasOnly("");

        app = await App.WithTarget("WASP-43 b");               // the import fails, and the user goes back to the frames
        Web(_ => null);
        Check(!await (Task<bool>)app.Call("ApplyReportAsync", data)! && app.Target.PlanetName == "WASP-47 b", $"it is imported without the archive: {app.Target.PlanetName}");
        SetCards(Path.Combine(app.Observation.FitsDir, "f1.fits"), ("OBJECT", "''"), ("DATE-OBS", "''"));
        await app.Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        Check(app.Target.PlanetName.Length == 0 && app.Observation.ObsDate.Length == 0, $"the report's values are taken for the frames': {app.Target.PlanetName}, {app.Observation.ObsDate}");
        Web(Archive);

        app = await App.WithTarget("WASP-43 b");
        Web(url => { app.OnUi(() => app.Observation.UseLights(Folder("HAT-P-32"))); return Archive(url); });
        var asked = "";
        app.Main.ShowErrorFunc = (title, _) => { asked = title; return Task.CompletedTask; };
        Check(!await (Task<bool>)app.Call("ApplyReportAsync", data)! && asked == "Import Stopped", $"the import goes on without the planet: \"{app.Target.PlanetName}\", {app.Values()}");
        await app.IsEmpty();
    });

    private static Task NextIsNothing() => UiThread.Run(async () =>
    {
        var app = await App.WithTarget("WASP-43 b");
        app.Call("ClearAllFields");
        await app.IsEmpty();
        app.Observation.FitsDir = Folder("WASP-47");          // as in a new session
        Check(app.CanRun && app.Observation.FitsHeaderStatus.Length == 0, $"\"{app.Observation.FitsHeaderStatus}\"");
        app.Target.PlanetName = "Field 7";                    // whose stars the user picks before the archive says that it doesn't have it
        app.Target.CompXY = "[[5, 5]]";
        await app.Look("Field 7");
        Check(app.Target.CompXY == "[[5, 5]]", "the stars go as if the planet that was cleared were still there");
    });

    private static Task NextFolderInAnalysis() => UiThread.Run(async () =>
    {
        var first = Folder("WASP-43");
        var second = Folder("HAT-P-32");
        var current = first;
        var analysis = new FrameAnalysisViewModel { FitsDirFunc = () => current };
        Task ScanIn(FrameAnalysisViewModel tab) => (Task)typeof(FrameAnalysisViewModel).GetMethod("ScanFiles", Private)!.Invoke(tab, null)!;
        Task Scan() => ScanIn(analysis);
        await analysis.LoadFrameAsync(Path.Combine(first, "f1.fits"));
        analysis.PickCompStarsCommand.Execute(null);
        analysis.HandleImageClick(5, 5);
        analysis.PickTargetStarCommand.Execute(null);
        analysis.HandleImageClick(20, 20);
        Check(analysis is { CompPickCoords.Count: 1, TargetPickCoords: not null }, "the stars weren't picked");
        await Scan();
        Check(analysis is { CompPickCoords.Count: 1, TargetPickCoords: not null }, "scanning the same folder again loses the picked stars");
        current = second;
        await Scan();
        Check(analysis is { CompPickCoords.Count: 0, CompPickCount: 0, CompPickStatus: "", TargetPickCoords: null, TargetPickStatus: "" }, "the previous folder's stars are still picked");

        // The star for the VSP chart
        var app = await App.WithTarget("WASP-43 b");
        await app.Look("WASP-47 b");
        Check(app.Main.FrameAnalysis.VspStar == "WASP-47", $"the chart is of {app.Main.FrameAnalysis.VspStar}");
        await app.Look("TOI-9999 b");
        Check(app.Main.FrameAnalysis.VspStar == "TOI-9999 b", $"the chart is of {app.Main.FrameAnalysis.VspStar}");
        await app.Look("WASP-47 b");
        Web(_ => null);
        await app.Look("WASP-47 b");
        Check(app.Main.FrameAnalysis.VspStar == "WASP-47", $"without network the chart is of {app.Main.FrameAnalysis.VspStar}");
        Web(Archive);
        app.Main.FrameAnalysis.VspStar = "V1723 Cyg";         // typed
        await app.Look("WASP-43 b");
        Check(app.Main.FrameAnalysis.VspStar == "V1723 Cyg", $"the chart is of {app.Main.FrameAnalysis.VspStar}");
        app = await App.WithTarget("WASP-43 b");
        app.Observation.UseLights(Folder("WASP-47"));
        Check(app.Main.FrameAnalysis.VspStar.Length == 0, $"in another folder the chart is of {app.Main.FrameAnalysis.VspStar}");
        app = new App();
        app.Observation.FitsDir = Folder("WASP-43");          // scanned before anything is known but the object in the frames
        await ScanIn(app.Main.FrameAnalysis);
        Check(app.Main.FrameAnalysis.VspStar == "WASP-43", $"the chart is of {app.Main.FrameAnalysis.VspStar}");
        await app.Look("WASP-47 b");
        Check(app.Main.FrameAnalysis.VspStar == "WASP-47", $"after a scan the chart is of {app.Main.FrameAnalysis.VspStar}");
    });

    // ── The app without its window ────────────────────────────────────────────

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed class App
    {
        public readonly MainWindowViewModel Main;
        public ObservationViewModel Observation => Main.Observation;
        public EquipmentTargetViewModel Target => Main.EquipmentTarget;
        private readonly SynchronizationContext _ui = SynchronizationContext.Current!;

        public AppConfig Config => (AppConfig)typeof(MainWindowViewModel).GetField("_cfg", Private)!.GetValue(Main)!;

        public App(AppConfig? config = null)
        {
            Web(Archive);
            ConfigService.Save(config ?? new AppConfig());    // a new session, with nothing from the previous one
            Main = new MainWindowViewModel();
            Target.Filter = "";                               // no comparison stars are fetched unless a test wants them
            Main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Main.CanQuickLook)) _shown = Main.CanSaveAndRun; };
        }

        private bool _shown = true;   // the Quick Look button, as the window has it
        public bool CanRun { get { Check(_shown == Main.CanSaveAndRun, $"the window isn't told that a run is {(_shown ? "not " : "")}possible now"); return _shown; } }

        public async Task Until(Func<bool> done, string what)
        {
            for (var clock = System.Diagnostics.Stopwatch.StartNew(); !done(); await Task.Delay(10))
                Check(clock.Elapsed.TotalSeconds < 20, $"waited in vain for {what}: \"{Target.PlanetName}\", \"{Target.NeaStatus}\", \"{Observation.FitsHeaderStatus}\"");
        }

        // The path stands there for a moment, so it isn't one on the way to a longer one.
        public Task Settled() => Until(() => (bool)typeof(ObservationViewModel).GetField("_isSettled", Private)!.GetValue(Observation)!, "the path to be taken");

        // A run isn't started, and the user is told why.
        public async Task CannotRun()
        {
            var said = "";
            Main.ShowErrorFunc = (title, _) => { said = title; return Task.CompletedTask; };
            await Main.SaveAndRunCommand.ExecuteAsync(null);
            Check(!CanRun && !Main.CanQuickLook && said == "Read FITS Header Required", $"a run could start with the last header's values: \"{said}\"");
        }

        public Task Read(string folder)
        {
            if (Observation.FitsDir != folder) Observation.UseLights(folder);
            return Observation.ReadFitsHeaderCommand.ExecuteAsync(null);
        }

        // Reads a folder's header and chooses stars on its frames.
        public async Task Load(string folder, string planet)
        {
            await Read(folder);
            await Until(() => Target.NeaStatus.StartsWith('✓'), "the archive's values");
            Check(Target.PlanetName == planet && CanRun && Observation.FitsHeaderStatus == "✓  f1.fits", $"{folder}: {Target.PlanetName}, \"{Observation.FitsHeaderStatus}\"");
            Check(!Regex.IsMatch(Values(), "=( |$)"), $"the archive leaves fields empty: {Values()}");
            Check(Target.PlateSolveStatus.StartsWith("✓  WCS already present") && Target.IsAutoTargetEnabled, $"the plate solution isn't used: {Target.PlateSolveStatus}");
            Target.TargetXY = "[20, 20]";
            Target.CompXY = "[[5, 5]]";
            typeof(EquipmentTargetViewModel).GetProperty(nameof(Target.CompStarDetails))!.SetValue(Target, new List<GaiaCompService.CompStarInfo>());
            Target.HasCompStarDetails = true;
            typeof(EquipmentTargetViewModel).GetMethod("SetImageQuality", Private)!.Invoke(Target, [new GaiaCompService.ImageQualityInfo(true, 9, 9, 2, 2, 2, "uniform", false, "poor", true, "")]);
            Target.AavsoCompStatus = "✓  1 comparison star";
        }

        // For a web reply during which the user does something: the app's own thread does it, and the reply waits.
        public void OnUi(Action act)
        {
            if (SynchronizationContext.Current == _ui) { act(); return; }
            using var done = new ManualResetEventSlim();
            _ui.Post(_ => { act(); done.Set(); }, null);
            done.Wait(5000);
        }

        public object? Call(string method, params object[] args) => typeof(MainWindowViewModel).GetMethod(method, Private)!.Invoke(Main, args);

        public Task<bool> Look(string planet) { Target.PlanetName = planet; return Target.FetchFromNeaAsync(); }

        // A target with all that belongs to it: the archive's values, a plate solution, comparison stars.
        public static async Task<App> WithTarget(string planet)
        {
            var app = new App();
            await app.Load(Folder(planet[..^2]), planet);
            return app;
        }

        // Every planet and star value there is, as "name=value".
        public string Values() => string.Join(' ', typeof(NeaService.PlanetData).GetProperties().Select(p => p.Name)
            .Except(["PlanetName", "RpRsWarning", "DefaultsApplied", "FromNextAstroCache"]).Select(n => n is "Ra" or "Dec" ? "Target" + n : n).Order()
            .Select(n => $"{n}={typeof(EquipmentTargetViewModel).GetProperty(n)!.GetValue(Target)}"));

        public void HasOnly(string values)
        {
            var filled = string.Join(' ', Regex.Matches(Values(), @"(\w+)=(?! |$)(.*?)(?= \w+=|$)").Select(m => m.Value));
            Check(filled == values, $"the fields have \"{filled}\", not \"{values}\"");
        }

        public async Task HasNoStars(string status)
        {
            for (int i = 0; i < 1000 && !Target.AavsoCompStatus.StartsWith(status); i++) await Task.Delay(10);
            Check(Target is { TargetXY: "", CompXY: "", CompStarDetails: null, HasCompStarDetails: false, HasImageQuality: false, LastCompSelectionAllLowSnr: false },
                  $"left over: target {Target.TargetXY}, comparison stars {Target.CompXY}, details {Target.HasCompStarDetails}, image quality {Target.HasImageQuality}");
            Check(status.Length == 0 ? Target.AavsoCompStatus.Length == 0 : Target.AavsoCompStatus.StartsWith(status), $"the comparison stars' status is \"{Target.AavsoCompStatus}\"");
        }

        public async Task IsEmpty()
        {
            HasOnly("");
            await HasNoStars("");
            Check(Target is { PlanetName: "", NeaStatus: "", PlateSolveStatus: "", IsAutoTargetEnabled: false }, $"left over: \"{Target.PlanetName}\", \"{Target.NeaStatus}\", \"{Target.PlateSolveStatus}\"");
            Check(!Target.FetchCompsCommand.CanExecute(null) && !Target.IsPsCancelVisible, "the previous folder's plate solution is still in use, or its solve goes on");
            Check(Observation.FitsHeaderStatus.Length == 0, $"the header line still says {Observation.FitsHeaderStatus}");
        }
    }

    // A folder with one solved frame of this object.
    private static string Folder(string target)
    {
        var frame = Frames("f1")[0];
        SetCards(frame, [.. Solution(154.908), ("CRVAL2", "-9.806"), ("OBJECT", $"'{target}'"), ("SITELAT", "31.68"), ("SITELONG", "-110.88"), ("SITEELEV", "1268.0")]);
        return Path.GetDirectoryName(frame)!;
    }

    private static CannedWeb Web(Func<string, string?> reply) =>
        new CannedWeb(reply) { Halfway = null }.InPlaceOf(typeof(NeaService), typeof(ExoFopService), typeof(AavsoCompService), typeof(GaiaCompService), typeof(GaiaTapService));

    // The archive and ExoFOP: every value differs from planet to planet, but the two planets of WASP-47 have one star.
    private static string? Archive(string url)
    {
        if (url.Contains("exofop")) return url.Contains("123456789") ? """{"coordinates":{"ra":"1.5","dec":"2.5","pm_ra":"3","pm_dec":"-4"}}""" : "{}";
        var planet = Regex.Match(url, @"'([^']+)'").Groups[1].Value;
        string[] known = ["WASP-43 b", "WASP-47 b", "WASP-47 e", "WASP-11 b"];
        int n = Array.FindIndex(known, k => k.Equals(planet, StringComparison.OrdinalIgnoreCase)) + 1;
        if (n == 0) return "[]";
        double star = n == 3 ? 2 : n;
        var row = new JsonObject { ["pl_name"] = known[n - 1], ["hostname"] = known[n - 1][..^2], ["ra"] = 100 + star, ["dec"] = 10 + star, ["pl_ratror"] = 0.1 + n / 100.0 };
        foreach (var column in "pl_orbper pl_orbpererr1 pl_tranmid pl_tranmiderr1 pl_ratrorerr1 pl_ratdor pl_ratdorerr1 pl_orbincl pl_orbinclerr1 pl_orbeccen pl_orblper st_teff st_tefferr1 st_tefferr2 st_met st_meterr1 st_meterr2 st_logg st_loggerr1 st_loggerr2 sy_dist sy_pmra sy_pmdec".Split(' '))
            row[column] = row.Count + n / 10.0;
        return $"[{row.ToJsonString()}]";
    }
}
