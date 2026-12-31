using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using TransitLab.Services;
using TransitLab.ViewModels;

// What a plate solve does to the user's frames, and what it tells the user, when a frame fails, when a
// solution is rejected, on Cancel and when the app is closed. No solver is needed: PlayStandIn plays StarFix,
// ASTAP and EXOTIC's Python.
static partial class PlateSolveTests
{
    // CRVAL1 tells who solved a frame
    private const double StarFixRa = 111, AstapRa = 222, RejectedRa = 333, OnlineRa = 444, EarlierRa = 55;
    private static readonly string Self = Path.Combine(AppContext.BaseDirectory, "TransitLab.RegressionTests" + Exe);
    private static readonly string Work = Path.Combine(Path.GetTempPath(), "tl-solver-test-" + Guid.NewGuid().ToString("N"));
    private static readonly string Temp = Path.Combine(Work, "temp");       // the temp folder TransitLab gets in these tests
    private static readonly List<string> SessionLog = [];
    private static readonly List<string> Failures = [];
    private static readonly List<string> NextTargetFailures = [];
    private static readonly List<string> SetupFailures = [];
    private static readonly List<StandIn> StandIns = [];
    private static string Exe => OperatingSystem.IsWindows() ? ".exe" : "";

    public static async Task RunAsync()
    {
        var tempVariable = OperatingSystem.IsWindows() ? "TMP" : "TMPDIR";
        var tempBefore = Environment.GetEnvironmentVariable(tempVariable);
        Directory.CreateDirectory(Temp);
        Environment.SetEnvironmentVariable(tempVariable, Temp);
        // or .NET on Linux leaves files there for every solver that is killed
        Environment.SetEnvironmentVariable("DOTNET_EnableDiagnostics", "0");
        SessionLogService.Initialize("test");
        SessionLogService.LineWritten += line => { lock (SessionLog) SessionLog.Add(line); };

        // These two spend their time waiting and don't share anything with the others, so they run beside them.
        Task[] beside =
        [
            Run("Closing the app stops ASTAP and leaves the frame as it was", () => CloseApp("ASTAP")),
            Run("Closing the app stops StarFix and leaves the frame it was writing as it was", () => CloseApp("StarFix")),
        ];
        await Run("Cancel stops StarFix at once and leaves the frame it was writing as it was", () => CancelStarFix(all: true));
        await Run("Cancel of a single frame does the same", () => CancelStarFix(all: false));
        await Run("Cancel stops StarFix's child processes too", CancelStarFixChildren);
        await Run("After Cancel the fallback doesn't get the frame", CancelBeforeFallback);
        await Run("Cancel stops ASTAP and its child processes at once and leaves the frame as it was", CancelAstap);
        await Run("Cancel stops EXOTIC's Python at once and leaves the frame as it was", CancelOnline);
        await Run("A new solve replaces the running one and keeps the status line and the Cancel button", SolveAfterSolve);
        await Run("A solve replaced while its result is queued reports that it was replaced", ReplacedResult);
        await Run("The comparison stars' solve says that it is waiting for another one", CompSolveWaits);
        await Run("A solution from 3 quads is rejected without touching the frame, or the solution it already had", RejectedSolution);
        await Run("ASTAP's solution reaches the frame whole, and nothing of an earlier one stays", () => SolutionCards("ASTAP"));
        await Run("StarFix's solution reaches the frame whole, and nothing of an earlier one stays", () => SolutionCards("StarFix"));
        await Run("PLTSOLVD belongs to the solution, and ASTAP reports it in its .ini file on failure", AstapSolutionFlag);
        await Run("StarFix's SIP terms reach plain and compressed frames and are removed by a later linear solution", StarFixSip);
        await Run("StarFix gets a compressed frame as it is, and only the frame's header changes", CompressedFrame);
        await Run("Empty blocks before the header's END don't hide a solution", EmptyHeaderBlocks);
        await Run("The search starts at the position in the frame's header, and at the target's when there is none", StartPosition);
        await Run("A solved frame is swapped in as a new file with the old one's creation time and attributes", SwapIn);
        await Run("The header can be read while another program has the frame open for writing", ReadWhileWriting);
        await Run("Saving waits while another program has the frame open for a moment", FrameOpenElsewhere);
        await Run("A change another program has just made to the frame isn't overwritten", FrameChangedElsewhere);
        await Run("A frame that is replaced by another one meanwhile doesn't get the first one's solution", FrameReplacedMeanwhile);
        await Run("A frame whose header has no end isn't counted as solved", NoEndOfHeader);
        await Run("Copies left by a crash are removed, and another window's aren't", ForgottenCopies);
        await Run("The Archive tab leaves a folder alone while a solve is working in it", FolderInUse);
        await Run("A frame that is a link stays one, and its target gets the solution", LinkedFrame);
        await Run("A read-only frame is refused with a clear message and stays as it was", ReadOnlyFrame);
        await Run("A frame the user may not write stays as it was", ProtectedFrame);
        await Run("A frame that can't be written is one failed frame", UnwritableFrameInRun);
        await Run("A frame that can't be read goes to the fallback, and the run goes on", UnreadableFrameInRun);
        await Run("A frame whose solver throws is one failed frame, and the fallback gets it", ThrowingSolver);
        await Run("A solver that can't be started is tried once, and the fallback solves the frames", UnstartableSolver);
        await Run("With no solver that can be started the reason is said once", NoSolverLeft);
        await Run("A solver that has worked before is given up only after three failed starts in a row", FailedStarts);
        await Run("Without EXOTIC the online solver is tried once, and the fallback solves the frames", NoExotic);
        await Run("When nova.astrometry.net doesn't answer, the result says so and names the other solvers (#94)", AstrometryNetDown);
        await Run("NextAstro as the fallback solves the frames, and the service that is down is asked once (#94)", NextAstroAfterAstrometryNet);
        await Run("A later step of a service that fails is the frame's failure, and is named (#94)", LaterStepFails);
        await Run("ASTAP with Astrometry.net as the fallback (#94)", OnlineFallbackForAstap);
        await Run("Plate Solve Setup offers the online solvers as fallbacks (#94)", OnlineFallbackChoices);
        await StarFixOnlineAsync();
        await Run("When StarFix ends between two frames, the run goes on one process per frame", StarFixEndsBetweenFrames);
        await Run("When StarFix crashes while writing, the next process gets the whole frame", StarFixCrashes);
        await Run("Other text on StarFix's output isn't taken for an answer", StarFixNoise);
        await Run("A frame without a solution in its header isn't counted as solved", NoSolutionWritten);
        await Run("Online solvers work with a save folder in any script", SaveFolderInAnyScript);
        await Run("The status line ends with the result, not with the last progress message", FinalStatus);
        await Run("Progress still queued when the result arrives leaves the result on the status line", LateProgress);
        await Run("Retry with ASTAP or StarFix doesn't ask for EXOTIC", RetryWithoutExotic);
        await Run("Retry leaves the earlier folder alone when another one has been chosen", RetryAfterFolderChange);
        await Run("StarFix picked as the fallback gets its folder filled in", FallbackFolder);
        await Run("\"None\" as the fallback stays when the active solver or the ASTAP path changes", FallbackNoneStays);
        await Run("Solve All with StarFix doesn't warn about a slow online solver", SolveAllWarning);
        await Run("FITS files are found in any letter case, once each and in the same order", ListFitsAnyCase);
        await NextTargetAsync();
        await SetupAsync();
        await Task.WhenAll(beside);
        await Run("No temporary file is left behind", () => { Check(!Directory.EnumerateFileSystemEntries(Temp).Any(), string.Join(", ", Directory.EnumerateFileSystemEntries(Temp))); return Task.CompletedTask; });
        await Run("Without room for a temporary copy the message names the folder", () => NoTemporaryCopy(tempVariable));

        Environment.SetEnvironmentVariable(tempVariable, tempBefore);
        Environment.SetEnvironmentVariable("DOTNET_EnableDiagnostics", null);
        foreach (var process in StandIns.SelectMany(s => s.Running()))
            try { process.Kill(); process.WaitForExit(2000); } catch { }
        foreach (var file in Directory.EnumerateFiles(Work, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        try { Directory.Delete(Work, true); } catch { }
        var failed = new List<string>();
        if (Failures.Count > 0) failed.Add($"{Failures.Count} plate-solver checks failed:\n" + string.Join("\n", Failures));
        else Console.WriteLine("Plate-solver checks passed.");
        if (NextTargetFailures.Count > 0) failed.Add($"{NextTargetFailures.Count} next-target checks failed:\n" + string.Join("\n", NextTargetFailures));
        else Console.WriteLine("Next-target checks passed.");
        if (SetupFailures.Count > 0) failed.Add($"{SetupFailures.Count} setup checks failed:\n" + string.Join("\n", SetupFailures));
        else Console.WriteLine("Setup checks passed.");
        if (failed.Count > 0) throw new Exception(string.Join("\n", failed));
    }

    private static async Task Run(string behavior, Func<Task> test, List<string>? failures = null)
    {
        failures ??= Failures;
        try { await test().WaitAsync(TimeSpan.FromSeconds(120)); }
        catch (Exception ex) { lock (failures) failures.Add($"  {behavior}\n      {ex.Message}"); }
    }

    // Unlike Check in ComparisonRegressionTests.cs, the text says what went wrong: Run lists it under the
    // behavior that was expected.
    private static void Check(bool ok, string otherwise)
    {
        if (!ok) throw new Exception(otherwise);
    }

    // ── Cancel ────────────────────────────────────────────────────────────────

    private static async Task CancelStarFix(bool all)
    {
        var starFix = new StandIn("solve", "f2=rewrite:20000 *=solve");
        var frames = Frames("f1", "f2", "f3");
        var before = File.ReadAllBytes(frames[1]);
        var (error, seconds) = await CancelAt(starFix, "WRITING f2.fits", frames[all ? 0 : 1], Config("StarFix", starFix: starFix, all: all));
        Check(error is OperationCanceledException && seconds < 4, $"it ended after {seconds:F1} s with {error?.GetType().Name ?? "no exception"}");
        Check(await starFix.IsGone(), "StarFix is still running");
        Check(File.ReadAllBytes(frames[1]).SequenceEqual(before), "the frame has changed");
        Check(!starFix.Did("FRAME f3.fits"), "StarFix got another frame after Cancel");
        Check(!all || SolvedBy(frames[0]) == StarFixRa, "the frame solved before is lost");
    }

    private static async Task CancelStarFixChildren()
    {
        var starFix = new StandIn("solve", "*=child+hang");
        var (error, seconds) = await CancelAt(starFix, "CHILD", Frames("f1", "f2")[0], Config("StarFix", starFix: starFix));
        Check(error is OperationCanceledException && seconds < 4, $"it ended after {seconds:F1} s with {error?.GetType().Name ?? "no exception"}");
        Check(await starFix.IsGone(), $"{starFix.Running().Count} processes are still running");
    }

    private static async Task CancelBeforeFallback()
    {
        using var cancel = new CancellationTokenSource();
        var calls = new List<string>();
        var main = new FakeFrameSolver("ASTAP", _ => { cancel.Cancel(); return false; }, calls);
        var error = await ErrorOf(PlateSolveService.SolveFramesAsync(["f1", "f2"], main, new FakeFrameSolver("StarFix", _ => true, calls), null, cancel.Token));
        Check(error is OperationCanceledException, $"the run ended with {error?.GetType().Name ?? "no exception"}");
        Check(string.Join(",", calls) == "ASTAP:f1", $"the solvers got {string.Join(",", calls)}");
    }

    private static async Task CancelAstap()
    {
        var astap = new StandIn("astap_cli", "*=child+hang");
        var frame = Frames("f1")[0];
        var before = File.ReadAllBytes(frame);
        var (error, seconds) = await CancelAt(astap, "CHILD", frame, Config("ASTAP", astap: astap, all: false));
        Check(error is OperationCanceledException && seconds < 4, $"it ended after {seconds:F1} s with {error?.GetType().Name ?? "no exception"}");
        Check(await astap.IsGone(), $"{astap.Running().Count} processes are still running");
        Check(File.ReadAllBytes(frame).SequenceEqual(before), "the frame has changed");
    }

    private static async Task CancelOnline()
    {
        var python = new StandIn("python", "*=child+hang");
        var frame = Frames("f1")[0];
        var before = File.ReadAllBytes(frame);
        var (error, seconds) = await CancelAt(python, "CHILD", frame, Config("AstrometryNet", all: false), python);
        Check(error is OperationCanceledException && seconds < 4, $"it ended after {seconds:F1} s with {error?.GetType().Name ?? "no exception"}");
        Check(await python.IsGone(), $"{python.Running().Count} processes are still running");
        Check(File.ReadAllBytes(frame).SequenceEqual(before), "the frame has changed");
    }

    private static Task SolveAfterSolve() => UiThread.Run(async () =>
    {
        var starFix = new StandIn("solve", "*=hang");
        var astap = new StandIn("astap_cli", "*=wait:800+fail");
        var frame = Frames("f1")[0];
        var vm = new EquipmentTargetViewModel { PlateSolverConfig = Config("StarFix", starFix: starFix, all: false) };
        var seen = new List<string>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.PlateSolveStatus)) seen.Add(vm.PlateSolveStatus); };
        var first = vm.StartPlateSolveAsync(frame, Work, "");
        await starFix.Until("FRAME f1.fits");
        vm.PlateSolverConfig = Config("ASTAP", astap: astap, all: false);
        var second = vm.StartPlateSolveAsync(frame, Work, "");
        Check(!await first, "the replaced solve took itself for the current one");
        Check(!second.IsCompleted && vm.IsPsCancelVisible && !vm.IsPsRetryEnabled, "the Cancel button went away while the new solve was running");
        await astap.Until("START");
        Check(starFix.Running().Count == 0, "ASTAP was started while StarFix was still running");
        Check(await second, "the new solve took itself for a replaced one");
        Check(!seen.Contains("Plate solve cancelled."), "the replaced solve wrote its end into the new solve's status line");
        Check(vm.PlateSolveStatus.StartsWith("✗  ASTAP solve failed") && !vm.IsPsCancelVisible, $"the status line ends with \"{vm.PlateSolveStatus}\"");
    });

    private static Task ReplacedResult() => UiThread.Run(async () =>
    {
        var frame = Frames("first")[0];
        var astap = new StandIn("astap_cli", "*=solve");
        var vm = new EquipmentTargetViewModel { PlateSolverConfig = Config("ASTAP", astap: astap, all: false) };
        int from = LogPosition();
        var first = vm.StartPlateSolveAsync(frame, Work, "");
        // Keep the UI thread busy until the solution is saved, then start another solve before taking the result.
        Check(SpinWait.SpinUntil(() => LoggedSince(from).Any(l => l.Contains("first.fits — WCS written")), 5000), "the first solution wasn't saved");
        vm.PlateSolverConfig = Config("ASTAP", all: false);
        var seen = new List<string>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.PlateSolveStatus)) seen.Add(vm.PlateSolveStatus); };
        await vm.StartPlateSolveAsync(Frames("second")[0], Work, "");
        Check(!await first, "the earlier solve reported that its result was current");
        Check(!seen.Any(msg => msg.Contains("first.fits")), "the earlier solve showed its progress after it was replaced");
    });

    private static Task CompSolveWaits() => UiThread.Run(async () =>
    {
        var starFix = new StandIn("solve", "f1=hang *=solve");
        var frames = Frames("f1", "f2");
        using var cancel = new CancellationTokenSource();
        var running = PlateSolveService.SolveAsync(frames[0], Path.GetDirectoryName(frames[0])!, "", Config("StarFix", starFix: starFix, all: false), null, cancel.Token, "");
        await starFix.Until("FRAME f1.fits");
        var vm = new EquipmentTargetViewModel { PlateSolverConfig = Config("StarFix", starFix: starFix) };
        var solve = (Task<bool>)typeof(EquipmentTargetViewModel).GetMethod("SolveOneFrameForCompsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, [frames[1], CancellationToken.None])!;
        for (int i = 0; i < 1000 && !vm.AavsoCompStatus.Contains("Waiting for the previous"); i++) await Task.Delay(10);
        Check(!solve.IsCompleted && vm.AavsoCompStatus.Contains("Waiting for the previous"), $"the status is \"{vm.AavsoCompStatus}\"");
        cancel.Cancel();
        Check(await ErrorOf(running) is OperationCanceledException, "the first solve wasn't cancelled");
        Check(await solve && SolvedBy(frames[1]) == StarFixRa, "the frame wasn't solved");
    });

    // ── Closing the app ───────────────────────────────────────────────────────

    private static async Task CloseApp(string solver)
    {
        var standIn = new StandIn(solver == "ASTAP" ? "astap_cli" : "solve", "*=rewrite:20000");
        var frames = Frames("f1", "f2");
        var before = File.ReadAllBytes(frames[0]);
        var temp = Directory.CreateDirectory(Path.Combine(Work, $"temp of the app closed during {solver}")).FullName;
        await CloseAppAt("WRITING f1.fits", standIn, frames[0], Config(solver, astap: standIn, starFix: standIn), temp);
        Check(await standIn.IsGone(), $"{solver} is still running");
        Check(File.ReadAllBytes(frames[0]).SequenceEqual(before), "the frame has changed");
        Check(!standIn.Did("FRAME f2.fits"), $"{solver} got another frame");
        Check(!Directory.EnumerateFileSystemEntries(temp).Any(), "the temporary copy is still there");
    }

    // ── What reaches the frame ────────────────────────────────────────────────

    private static async Task RejectedSolution()
    {
        var astap = new StandIn("astap_cli", "*=solve3");
        var frames = Frames("f1", "f2");
        SetCards(frames[1], Solution(EarlierRa));
        var before = frames.Select(File.ReadAllBytes).ToArray();
        var result = await Solve(frames[0], Config("ASTAP", astap: astap));
        Check(!result.Success && result.Message.Contains("0/2 solved"), $"the result is \"{result.Message}\"");
        Check(File.ReadAllBytes(frames[0]).SequenceEqual(before[0]), "the frame got the rejected solution");
        Check(File.ReadAllBytes(frames[1]).SequenceEqual(before[1]), "the frame lost the solution it had");
    }

    private static async Task SolutionCards(string solver)
    {
        var standIn = new StandIn(solver == "ASTAP" ? "astap_cli" : "solve", "f2=solve+sip *=solve");
        var frames = Frames("f1", "f2");
        (string, string)[] earlier =
        [
            .. Solution(EarlierRa), ("CDELT1", "-0.0099"), ("CDELT2", "0.0099"), ("PC1_1", "0.8"), ("PC1_2", "0.6"), ("PC2_1", "-0.6"), ("PC2_2", "0.8"),
            ("CROTA1", "12.0"), ("CROTA2", "12.0"), ("PV1_1", "1.0"), ("PV2_1", "45.0"), ("RADECSYS", "'FK5'"), ("LONPOLE", "170.0"),
            ("A_ORDER", "3"), ("A_0_3", "9.0E-9"), ("B_ORDER", "3"), ("B_3_0", "9.0E-9"), ("OBJECT", "'WASP-52'"),
        ];
        // cards that only begin like a solution's
        (string Key, string Value)[] own = [("B_V", "0.65"), ("A_MAG", "11.9"), ("CD2_NOTE", "7"), ("CTYPE3", "'STOKES'"), ("PC1_TEMP", "-10.0")];
        foreach (var frame in frames) SetCards(frame, [.. earlier, .. own]);
        var pixels = Pixels(frames[0]);
        var result = await Solve(frames[0], Config(solver, astap: standIn, starFix: standIn));
        Check(result.Success, $"the result is \"{result.Message}\"");
        foreach (var (frame, sip) in new[] { (frames[0], false), (frames[1], true) })
        {
            var header = FitsHeaderService.Read(frame);
            var expected = FullSolution(solver == "ASTAP" ? AstapRa : StarFixRa, sip);
            foreach (var (key, value) in expected)
                Check(header.Get(key) == value.Trim('\''), $"{Path.GetFileName(frame)}: {key} is \"{header.Get(key)}\", and {solver} wrote {value}");
            foreach (var (key, _) in earlier.Where(c => c.Item1 != "OBJECT" && !expected.Any(e => e.Key == c.Item1)))
                Check(header.Get(key).Length == 0, $"{Path.GetFileName(frame)}: {key} of the earlier solution is still there");
            foreach (var (key, value) in own) Check(header.Get(key) == value.Trim('\''), $"{Path.GetFileName(frame)}: the frame's own card {key} is \"{header.Get(key)}\"");
            var wcs = WcsService.ReadWcs(header)!;
            Check(wcs.Cd11 == -0.0014 && wcs.Cd22 == 0.0014 && (wcs.Sip is not null) == sip, $"{Path.GetFileName(frame)} is read as {wcs}");
            Check(header.Get("OBJECT") == "WASP-52" && Pixels(frame).SequenceEqual(pixels), $"{Path.GetFileName(frame)}: more than the solution has changed");
        }
    }

    private static async Task AstapSolutionFlag()
    {
        var frame = Frames("f1")[0];
        SetCards(frame, ("PLTSOLVD", "F"));
        WriteWcs(frame, Solution(OnlineRa));
        Check(FitsHeaderService.Read(frame).Get("PLTSOLVD").Length == 0, "PLTSOLVD of the earlier solution is still there");

        var astap = new StandIn("astap_cli", "*=fail");
        var result = await Solve(frame, Config("ASTAP", astap: astap, all: false));
        Check(!result.Success && result.Message.Contains("PLTSOLVD=F"), $"the result is \"{result.Message}\"");
    }

    private static async Task StarFixSip()
    {
        var frames = Frames("f1", "f2.fits.fz");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "fz", "u16_gzip2.fits.fz"), frames[1], true);
        var starFix = new StandIn("solve", "*=solve+sip");
        var terms = FullSolution(StarFixRa, true)
            .Where(c => c.Key.StartsWith("A_") || c.Key.StartsWith("B_") || c.Key.StartsWith("AP_") || c.Key.StartsWith("BP_")).ToArray();
        foreach (var frame in frames)
        {
            var result = await Solve(frame, Config("StarFix", starFix: starFix, all: false));
            Check(result.Success, $"the result is \"{result.Message}\"");
            var header = FitsHeaderService.Read(frame);
            foreach (var (key, value) in terms)
                Check(header.Get(key) == value, $"{Path.GetFileName(frame)}: StarFix wrote {key} = {value}, the frame has \"{header.Get(key)}\"");
            Check(header.Get("CTYPE1") == "RA---TAN-SIP" && header.Get("CTYPE2") == "DEC--TAN-SIP" && WcsService.ReadWcs(header)?.Sip is not null,
                  $"{Path.GetFileName(frame)}: no SIP solution");
        }

        // With --sip StarFix still writes a linear solution when the field doesn't need distortion terms.
        var server = new StandIn("solve", "*=solve");
        var run = await Solve(frames[0], Config("StarFix", starFix: server));
        Check(run.Success && server.Did("ARGS --server --sip") && server.Count("START") == 1, $"Solve All: \"{run.Message}\"");
        foreach (var frame in frames)
        {
            var header = FitsHeaderService.Read(frame);
            Check(header.Get("CTYPE1") == "RA---TAN" && header.Get("CTYPE2") == "DEC--TAN", $"{Path.GetFileName(frame)}: the linear solution is missing");
            foreach (var (key, _) in terms)
                Check(header.Get(key).Length == 0, $"{Path.GetFileName(frame)}: {key} of the SIP solution is still there");
        }
    }

    private static async Task CompressedFrame()
    {
        var starFix = new StandIn("solve", "*=solve");
        var frame = Frames("f1.fits.fz")[0];
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "fz", "u16_gzip2.fits.fz"), frame, true);
        SetCards(frame, [.. Solution(EarlierRa), ("A_ORDER", "3"), ("A_0_3", "9.0E-9")]);
        var before = File.ReadAllBytes(frame);
        var result = await Solve(frame, Config("StarFix", starFix: starFix, all: false));
        var after = File.ReadAllBytes(frame);
        Check(result.Success && SolvedBy(frame) == StarFixRa, $"the result is \"{result.Message}\"");
        Check(FitsHeaderService.Read(frame).Get("A_ORDER").Length == 0, "a distortion term of the earlier solution is still there");
        int image = HeaderEnd(before, 0) / 2880 * 2880 + 2880;
        Check(after[..image].SequenceEqual(before[..image]) && DataBehind(after, image).SequenceEqual(DataBehind(before, image)), "more than the image's header has changed");
        static byte[] DataBehind(byte[] fits, int header) => fits[(HeaderEnd(fits, header) / 2880 * 2880 + 2880)..];
    }

    // astropy's header.append(), for one, leaves such blocks.
    private static async Task EmptyHeaderBlocks()
    {
        var astap = new StandIn("astap_cli", "*=solve");
        var starFix = new StandIn("solve", "*=solve");
        foreach (var solver in new[] { "ASTAP", "StarFix" })
        {
            var frame = Frames("f1")[0];
            var fits = File.ReadAllBytes(frame);
            var end = HeaderEnd(fits, 0);
            var header = Encoding.ASCII.GetString(fits, 0, end).PadRight(3 * 2880 + 800) + "END";
            File.WriteAllBytes(frame, [.. Encoding.ASCII.GetBytes(header.PadRight(4 * 2880)), .. fits[2880..]]);
            SetCards(frame, Solution(EarlierRa));
            var pixels = Pixels(frame);
            var result = await Solve(frame, Config(solver, astap, starFix, all: false));
            Check(result.Success && SolvedBy(frame) == (solver == "ASTAP" ? AstapRa : StarFixRa), $"{solver}: \"{result.Message}\"");
            Check(Pixels(frame).SequenceEqual(pixels), $"{solver}: the pixels have changed");
        }
    }

    // A frame's own position comes first: the target's can still be the one of the target before. ASTAP
    // reads most headers itself.
    private static async Task StartPosition()
    {
        var target = (Astap: " -ra 10.327220 -spd 80.193580", StarFix: " --ra 154.908300 --dec -9.806420", Server: "\"ra\":154.9083,\"dec\":-9.80642");
        var header = (Astap: " -ra 11.000000 -spd 120.000000", StarFix: " --ra 165.000000 --dec 30.000000", Server: "\"ra\":165,\"dec\":30");
        var astap = new StandIn("astap_cli", "*=solve");
        var starFix = new StandIn("solve", "*=solve");
        foreach (var (start, astapReadsIt, cards) in new ((string Astap, string StarFix, string Server), bool, (string, string)[])[]
        {
            (target, false, []),
            (header, true,  [("RA", "165.0"), ("DEC", "30.0")]),
            (header, false, [("RA", "'11 00 00'"), ("DEC", "'+30 00 00'")]),
            (target, false, [("RA", "0.0"), ("DEC", "0.0")]),
            (header, true,  [("OBJCTRA", "'11 00 00'"), ("OBJCTDEC", "'+30 00 00'")]),
            (target, false, [("OBJCTRA", "'00 00 00'"), ("OBJCTDEC", "'+00 00 00'")]),
            (target, true,  [("CRVAL1", "165.0"), ("CRVAL2", "30.0")]),
        })
        {
            foreach (var (solver, all, expected) in new[] { ("ASTAP", false, start.Astap), ("StarFix", false, start.StarFix), ("StarFix", true, start.Server) })
            {
                var frames = Frames("f1", "f2");
                if (cards.Length > 0) foreach (var frame in frames) SetCards(frame, cards);
                var result = await Solve(frames[0], Config(solver, astap, starFix, all) with { Ra = 154.9083, Dec = -9.80642 });
                Check(result.Success, $"the result is \"{result.Message}\"");
                var got = (solver == "ASTAP" ? astap : starFix).Arguments();
                Check(solver == "ASTAP" && astapReadsIt ? !got.Contains(" -ra ") : got.Contains(expected), $"with {string.Join(", ", cards)} {solver} got \"{got}\"");
            }
        }
    }

    private static Task SwapIn()
    {
        var frame = Frames("f1")[0];
        var before = File.ReadAllBytes(frame);
        // A second name of the same file: writing into the file changes what is under both names, a new file only one.
        var secondName = Path.Combine(Path.GetDirectoryName(frame)!, "second name");
        Check(OperatingSystem.IsWindows() ? CreateHardLinkW(secondName, frame, 0) : link(frame, secondName) == 0, "no hard link here");
        var created = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        File.SetCreationTimeUtc(frame, created);
        if (OperatingSystem.IsWindows()) File.SetAttributes(frame, FileAttributes.NotContentIndexed);
        else File.SetUnixFileMode(frame, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        WriteWcs(frame, Solution(AstapRa));

        Check(SolvedBy(frame) == AstapRa, "the solution isn't in the frame");
        Check(File.ReadAllBytes(secondName).SequenceEqual(before), "the solution was written into the old file");
        Check(OperatingSystem.IsLinux() || File.GetCreationTimeUtc(frame) == created, $"the creation time became {File.GetCreationTimeUtc(frame):u}");
        Check(DateTime.UtcNow - File.GetLastWriteTimeUtc(frame) < TimeSpan.FromMinutes(1), "the modified time isn't now");
        if (OperatingSystem.IsWindows())
            Check(File.GetAttributes(frame) == (FileAttributes.NotContentIndexed | FileAttributes.Archive), $"the attributes became {File.GetAttributes(frame)}");
        else
            Check(File.GetUnixFileMode(frame) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead), $"the mode became {File.GetUnixFileMode(frame)}");
        Check(Directory.GetFiles(Path.GetDirectoryName(frame)!).Length == 2, "another file is left in the folder");
        return Task.CompletedTask;
    }

    private static Task ReadWhileWriting()
    {
        var frame = Frames("f1")[0];
        using var writer = new FileStream(frame, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        Check(FitsHeaderService.Read(frame).Get("NAXIS1") == "40", "the width is missing from the header");
        return Task.CompletedTask;
    }

    private static async Task FrameOpenElsewhere()
    {
        if (!OperatingSystem.IsWindows()) return;   // elsewhere an open file can be replaced
        var frame = Frames("f1")[0];
        Task saving;
        using (new FileStream(frame, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            saving = Task.Run(() => WriteWcs(frame, Solution(AstapRa)));
            await Task.Delay(400);
            Check(!saving.IsCompleted, $"saving didn't wait: {saving.Exception?.InnerException?.Message}");
        }
        await saving;
        Check(SolvedBy(frame) == AstapRa, "the solution isn't in the frame");
    }

    private static async Task FrameChangedElsewhere()
    {
        if (!OperatingSystem.IsWindows()) return;
        var frame = Frames("f1")[0];
        var folder = Path.GetDirectoryName(frame)!;
        var changed = File.ReadAllBytes(frame);
        changed[4000] = 0xAB;
        Task saving;
        using (new FileStream(frame, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            saving = Task.Run(() => WriteWcs(frame, Solution(AstapRa)));
            // Its new file lies beside the frame: it has read the frame, and is waiting for it to be closed.
            Check(SpinWait.SpinUntil(() => Directory.GetFiles(folder).Length == 2, 5000), "saving didn't get as far as waiting");
            // It tries every 100 ms. The change comes between two tries, and the frame is closed before the next one,
            // which has to look at the frame once more before it replaces it.
            await Task.Delay(150);   // also a later time of writing than the frame's own
            using (var other = new FileStream(frame, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                other.Seek(4000, SeekOrigin.Begin);
                other.WriteByte(0xAB);
            }
            await Task.Delay(30);    // a try that had already looked at the frame has normally failed by now
        }
        var error = await ErrorOf(saving);
        Check(error is not null && error.Message.Contains("another program has changed the file meanwhile"), $"the message is \"{error?.Message}\"");
        Check(File.ReadAllBytes(frame).SequenceEqual(changed), "the other program's change is lost");
        Check(Directory.GetFiles(folder).Length == 1, "another file is left in the folder");
    }

    private static async Task FrameReplacedMeanwhile()
    {
        foreach (var name in new[] { "astap_cli", "solve", "python" })
        {
            var solver = new StandIn(name, "*=wait:1000+solve");
            var frames = Frames("f1", "f2");
            SetCards(frames[1], ("OBJECT", "'WASP-43'"));
            var solve = Solve(frames[0], Config(name switch { "solve" => "StarFix", "python" => "NextAstro", _ => "ASTAP" }, astap: solver, starFix: solver, all: false), name == "python" ? solver : null);
            await solver.Until("FRAME");
            File.Move(frames[1], frames[0], overwrite: true);
            var other = File.ReadAllBytes(frames[0]);
            var result = await solve;
            Check(!result.Success && result.Message.Contains("another program has changed the file meanwhile"), $"{name}: the result is \"{result.Message}\"");
            Check(File.ReadAllBytes(frames[0]).SequenceEqual(other), $"{name}: the other frame got the solution");
        }
    }

    private static async Task NoEndOfHeader()
    {
        var frame = Frames("f1")[0];
        var fits = File.ReadAllBytes(frame);
        Encoding.ASCII.GetBytes("   ").CopyTo(fits, HeaderEnd(fits, 0));
        File.WriteAllBytes(frame, fits);
        var error = await ErrorOf(Task.Run(() => WriteWcs(frame, Solution(AstapRa))));
        Check(error is InvalidDataException && error.Message.Contains("has no END"), $"the message is \"{error?.Message}\"");
        Check(File.ReadAllBytes(frame).SequenceEqual(fits), "the frame has changed");
    }

    private static async Task ForgottenCopies()
    {
        string old = Path.Combine(Temp, "TransitLab_solve_old"), others = Path.Combine(Temp, "TransitLab_solve_new");
        foreach (var dir in new[] { old, others }) File.WriteAllText(Path.Combine(Directory.CreateDirectory(dir).FullName, "f1.fits"), "");
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-25));
        await Solve(Frames("f1")[0], Config("ASTAP", astap: new StandIn("astap_cli", "*=solve"), all: false));
        Check(!Directory.Exists(old), "the old one is still there");
        Check(File.Exists(Path.Combine(others, "f1.fits")), "the new one is gone");
        Directory.Delete(others, true);
    }

    private static Task FolderInUse() => UiThread.Run(async () =>
    {
        var app = new App();
        var astap = new StandIn("astap_cli", "*=wait:300+solve");
        var frame = Frames("f1")[0];
        string folder = Path.GetDirectoryName(frame)!, around = Path.GetDirectoryName(folder)!;
        string link = ArchiveTests.Link(folder + " link", folder), linkAround = ArchiveTests.Link(around + " link", around), inLink = Directory.CreateDirectory(Path.Combine(link, "results")).FullName;
        string Users(bool links = false) => string.Join(", ", (links ? new[] { link, linkAround, inLink } : [folder, around, folder + "2"]).Select(d => app.Call("FindFolderUser", d) ?? "nobody"));
        var solve = Solve(frame, Config("ASTAP", astap: astap, all: false));
        await astap.Until("FRAME");
        Check(Users() == "a plate solve, a plate solve, nobody", $"during the solve: {Users()}");
        Check(Users(links: true) == "a plate solve, a plate solve, a plate solve", $"by another path: {Users(links: true)}");
        await solve;
        Check(Users() == "nobody, nobody, nobody", $"after it: {Users()}");
        // one lies outside the tests' folder, which can't be deleted with the other
        foreach (var made in new[] { link, linkAround }) Directory.Delete(made);
    });

    private static Task LinkedFrame()
    {
        var target = Frames("f1")[0];
        var link = Path.Combine(Path.GetDirectoryName(target)!, "link.fits");
        try { File.CreateSymbolicLink(link, target); }
        // needs a right that not every user has there
        catch (IOException) when (OperatingSystem.IsWindows()) { return Task.CompletedTask; }
        WriteWcs(link, Solution(AstapRa));
        Check(new FileInfo(link).LinkTarget == target, "the link was replaced by a file");
        Check(SolvedBy(target) == AstapRa, "the solution isn't in the link's target");
        return Task.CompletedTask;
    }

    private static Task ProtectedFrame()
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;   // there a frame without the write permission is read-only
        var frame = Frames("f1")[0];
        var before = File.ReadAllBytes(frame);
        SetMayWrite(frame, false);
        string message = "";
        try { WriteWcs(frame, Solution(AstapRa)); } catch (Exception ex) { message = ex.Message; }
        SetMayWrite(frame, true);
        Check(message.Contains("couldn't be saved in f1.fits"), $"the message is \"{message}\"");
        Check(File.ReadAllBytes(frame).SequenceEqual(before), "the frame has changed");
        Check(Directory.GetFiles(Path.GetDirectoryName(frame)!).Length == 1, "another file is left in the folder");
        return Task.CompletedTask;

        [SupportedOSPlatform("windows")]
        static void SetMayWrite(string file, bool may)
        {
            var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.WriteData, AccessControlType.Deny);
            var security = new FileInfo(file).GetAccessControl();
            if (may) security.RemoveAccessRule(rule); else security.AddAccessRule(rule);
            new FileInfo(file).SetAccessControl(security);
        }
    }

    private static async Task NoTemporaryCopy(string tempVariable)
    {
        var notAFolder = Path.Combine(Work, "not a folder");
        File.WriteAllText(notAFolder, "");
        Environment.SetEnvironmentVariable(tempVariable, notAFolder);
        try
        {
            var frame = Frames("f1")[0];
            var result = await Solve(frame, Config("ASTAP", astap: new StandIn("astap_cli", "*=solve"), all: false));
            Check(!result.Success && result.Message.Contains("No temporary copy of f1.fits") && result.Message.Contains($"could be made in {notAFolder}"), $"the result is \"{result.Message}\"");
        }
        finally { Environment.SetEnvironmentVariable(tempVariable, Temp); }
    }

    private static Task ReadOnlyFrame()
    {
        var frame = Frames("f1")[0];
        var before = File.ReadAllBytes(frame);
        File.SetAttributes(frame, FileAttributes.ReadOnly);
        string message = "";
        try { WriteWcs(frame, Solution(AstapRa)); } catch (Exception ex) { message = ex.Message; }
        Check(message.Contains("f1.fits is read-only"), $"the message is \"{message}\"");
        Check(File.ReadAllBytes(frame).SequenceEqual(before) && File.GetAttributes(frame).HasFlag(FileAttributes.ReadOnly), "the frame has changed");
        Check(Directory.GetFiles(Path.GetDirectoryName(frame)!).Length == 1, "another file is left in the folder");
        return Task.CompletedTask;
    }

    // ── One bad frame, or no solver ───────────────────────────────────────────

    private static async Task UnwritableFrameInRun()
    {
        var python = new StandIn("python", "*=solve");
        var frames = Frames("f1", "f2", "f3");
        File.SetAttributes(frames[1], FileAttributes.ReadOnly);
        int from = LogPosition();
        var result = await Solve(frames[0], Config("AstrometryNet"), python);
        Check(result.IsPartialSuccess && result.Message.StartsWith("2 solved, 1 failed"), $"the result is \"{result.Message}\"");
        Check(SolvedBy(frames[0]) == OnlineRa && SolvedBy(frames[1]) is null && SolvedBy(frames[2]) == OnlineRa, "not the right frames were solved");
        Check(python.Did("FRAME f1.fits") && !python.Did("FRAME f2.fits"), "the solver got a frame that can't be saved");
        Check(LoggedSince(from).Any(l => l.Contains("✗  f2.fits") && l.Contains("read-only")), "the log doesn't say why f2.fits failed");
    }

    private static async Task UnreadableFrameInRun()
    {
        var astap = new StandIn("astap_cli", "*=solve");
        var starFix = new StandIn("solve", "*=solve");
        var frames = Frames("f1", "f2.fits.fz", "f3");
        var compressed = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "fz", "u16_gzip2.fits.fz"));
        File.WriteAllBytes(frames[1], compressed[..8700]);   // its pixels are cut off, as after a copy that broke off
        File.SetLastWriteTimeUtc(frames[1], new DateTime(2026, 12, 14));   // it has no DATE-OBS; this makes it the first frame of the run
        int from = LogPosition();
        var result = await Solve(frames[0], Config("ASTAP", astap, starFix, fallback: "StarFix"));
        Check(result.Success && SolvedBy(frames[0]) == AstapRa && SolvedBy(frames[2]) == AstapRa, $"the result is \"{result.Message}\"");
        Check(starFix.Did("FRAME f2.fits.fz"), "the fallback didn't get the frame");
        Check(LoggedSince(from).Any(l => l.Contains("✗  f2.fits.fz") && l.Contains("cut off")), "the log doesn't say what is wrong with f2.fits.fz");
    }

    private static async Task ThrowingSolver()
    {
        var calls = new List<string>();
        var main = new FakeFrameSolver("ASTAP", f => f switch
        {
            "f2" => throw new IOException("the disk is full"),
            "f3" => throw new OperationCanceledException("not the user's Cancel"),
            _ => true,
        }, calls);
        int from = LogPosition();
        var run = await PlateSolveService.SolveFramesAsync(["f1", "f2", "f3", "f4"], main, new FakeFrameSolver("StarFix", f => f == "f3", calls), null, CancellationToken.None);
        Check(string.Join(",", calls) == "ASTAP:f1,ASTAP:f2,StarFix:f2,ASTAP:f3,StarFix:f3,ASTAP:f4", string.Join(",", calls));
        Check(run is { Solved: 3, Failed: 1 }, $"{run.Solved} solved, {run.Failed} failed");
        Check(LoggedSince(from).Any(l => l.Contains("f2") && l.Contains("the disk is full")), "the log doesn't say why f2 failed");
    }

    private static async Task UnstartableSolver()
    {
        var starFix = new StandIn("solve", "*=solve");
        File.WriteAllText(starFix.Exe, "not a program");
        var astap = new StandIn("astap_cli", "*=solve");
        var frames = Frames("f1", "f2", "f3");
        int from = LogPosition();
        var result = await Solve(frames[0], Config("StarFix", astap, starFix, fallback: "ASTAP"));
        Check(result.Success && frames.All(f => SolvedBy(f) == AstapRa), $"the result is \"{result.Message}\"");
        Check(result.IsPartialSuccess && result.Message.Contains("StarFix couldn't be started"), $"the result doesn't say that StarFix is broken: \"{result.Message}\"");
        Check(LoggedSince(from).Count(l => l.Contains("failed to launch")) == 1, "StarFix wasn't tried once");
    }

    private static async Task NoSolverLeft()
    {
        var frames = Frames("f1", "f2", "f3");
        int from = LogPosition();
        var result = await Solve(frames[0], new PlateSolveService.SolverConfig("ASTAP", Path.Combine(Work, "moved", "astap_cli.exe"), SolveAllFrames: true));
        Check(!result.Success && result.Message.Contains("0/3 solved") && result.Message.Contains("ASTAP executable not found"), $"the result is \"{result.Message}\"");
        Check(LoggedSince(from).Count(l => l.Contains("ERROR — executable not found")) == 1, "the log doesn't say it once");
    }

    private static async Task FailedStarts()
    {
        var calls = new List<string>();
        var files = Enumerable.Range(1, 9).Select(i => $"f{i}").ToArray();
        // It works on f1 and f4 only, so f2 and f3 are two failed starts in a row, and f5 to f7 three.
        var main = new FakeFrameSolver("ASTAP", _ => true, calls) { CanStart = f => f is "f1" or "f4" };
        int from = LogPosition();
        var run = await PlateSolveService.SolveFramesAsync(files, main, new FakeFrameSolver("StarFix", _ => true, calls), null, CancellationToken.None);
        Check(string.Join(" ", calls.Where(c => c.StartsWith("ASTAP"))) == "ASTAP:f1 ASTAP:f2 ASTAP:f3 ASTAP:f4 ASTAP:f5 ASTAP:f6 ASTAP:f7", string.Join(" ", calls));
        Check(run is { Solved: 9, Failed: 0 } && run.SolverProblem.Contains("ASTAP can't be used"), $"{run.Solved} solved, \"{run.SolverProblem}\"");
        Check(LoggedSince(from).Single(l => l.Contains("the ones after it")).Contains("f7"), "the log doesn't say from which frame on ASTAP isn't used");

        // The same for the fallback.
        calls.Clear();
        var fallback = new FakeFrameSolver("StarFix", _ => true, calls) { CanStart = f => f is "f1" };
        run = await PlateSolveService.SolveFramesAsync(files, new FakeFrameSolver("ASTAP", _ => false, calls), fallback, null, CancellationToken.None);
        Check(calls.Count(c => c.StartsWith("StarFix")) == 4 && calls.Count(c => c.StartsWith("ASTAP")) == 9, string.Join(" ", calls));
        Check(run is { Solved: 1, Failed: 8 } && run.SolverProblem.Contains("StarFix can't be used"), $"{run.Solved} solved, \"{run.SolverProblem}\"");
    }

    private static async Task NoExotic()
    {
        var python = new StandIn("python", "*=noexotic");
        var starFix = new StandIn("solve", "*=solve");
        var frames = Frames("f1", "f2", "f3");
        var result = await Solve(frames[0], Config("AstrometryNet", starFix: starFix, fallback: "StarFix"), python);
        Check(result.Success && frames.All(f => SolvedBy(f) == StarFixRa), $"the result is \"{result.Message}\"");
        Check(python.Count("FRAME") == 1, $"Python was started {python.Count("FRAME")} times");
        Check(result.Message.Contains("No module named 'exotic'"), $"the result doesn't say what is missing: \"{result.Message}\"");
    }

    // ── StarFix's persistent process ──────────────────────────────────────────

    private static async Task StarFixEndsBetweenFrames()
    {
        var astap = new StandIn("astap_cli", "f2=wait:500+solve *=fail");   // f2 gives StarFix the time to end
        var starFix = new StandIn("solve", "*=solve+exit");
        var frames = Frames("f1", "f2", "f3");
        var result = await Solve(frames[0], Config("ASTAP", astap, starFix, fallback: "StarFix"));
        Check(result.Success && result.Message.StartsWith("All 3 frames solved (ASTAP 1, StarFix 2)"), $"the result is \"{result.Message}\"");
        Check(SolvedBy(frames[2]) == StarFixRa, "f3.fits has no solution");
    }

    private static async Task StarFixCrashes()
    {
        var starFix = new StandIn("solve", "f2=crash+solve *=solve");
        var frames = Frames("f1", "f2", "f3");
        var before = Pixels(frames[1]);
        var result = await Solve(frames[0], Config("StarFix", starFix: starFix));
        Check(result.Success && result.Message.StartsWith("All 3 frames solved"), $"the result is \"{result.Message}\"");
        Check(Pixels(frames[1]).SequenceEqual(before) && SolvedBy(frames[1]) == StarFixRa, "the frame isn't whole");
    }

    private static async Task StarFixNoise()
    {
        var starFix = new StandIn("solve", "f2=noise+solve f3=glued+solve f4=json+fail *=solve");
        var frames = Frames("f1", "f2", "f3", "f4", "f5");
        int from = LogPosition();
        var result = await Solve(frames[0], Config("StarFix", starFix: starFix));
        Check(result.Message.StartsWith("4 solved, 1 failed"), $"the result is \"{result.Message}\"");
        Check(LoggedSince(from).Any(l => l.Contains("✗  f4.fits") && l.Contains("only 5 stars matched")), "the log blames another frame than f4.fits");
        Check(LoggedSince(from).Count(l => l.Contains("RuntimeWarning")) == 2 && LoggedSince(from).Any(l => l.Contains("{\"progress\": 50}")), "StarFix's messages aren't in the log");
        Check(LoggedSince(from).Any(l => l.Contains("✓  f1.fits — WCS written: 42/50 matched, RMS") && l.Contains("search started at")), "the log doesn't say how good a solution is");
    }

    private static async Task NoSolutionWritten()
    {
        var starFix = new StandIn("solve", "f1=nothing *=solve");
        var frames = Frames("f1", "f2");
        SetCards(frames[0], Solution(EarlierRa));   // an earlier solution isn't taken for the new one
        var result = await Solve(frames[0], Config("StarFix", starFix: starFix));
        Check(result.Message.StartsWith("1 solved, 1 failed") && result.FirstSolvedPath == frames[1], $"StarFix, all frames: \"{result.Message}\"");
        result = await Solve(frames[0], Config("StarFix", starFix: starFix, all: false));
        Check(!result.Success && SolvedBy(frames[0]) == EarlierRa, $"StarFix, one frame: \"{result.Message}\"");
        result = await Solve(frames[0], Config("ASTAP", astap: new StandIn("astap_cli", "*=nothing"), all: false));
        Check(!result.Success, $"ASTAP: \"{result.Message}\"");
        result = await Solve(frames[0], Config("AstrometryNet", all: false), new StandIn("python", "*=nothing"));
        Check(!result.Success, $"Astrometry.net: \"{result.Message}\"");
    }

    private static async Task SaveFolderInAnyScript()
    {
        var saveDir = Directory.CreateDirectory(Path.Combine(Work, "Дмитрий 観測")).FullName;
        foreach (var solver in new[] { "AstrometryNet", "NextAstro" })
        {
            var frame = Frames("f1")[0];
            var result = await Solve(frame, Config(solver, all: false), new StandIn("python", "*=solve"), saveDir);
            Check(result.Success && SolvedBy(frame) == OnlineRa, $"{solver}: the result is \"{result.Message}\"");
        }
    }

    // ── The windows' view models ──────────────────────────────────────────────

    private static Task FinalStatus() => UiThread.Run(async () =>
    {
        var frame = Frames("f1")[0];
        var vm = new EquipmentTargetViewModel { PlateSolverConfig = Config("ASTAP", astap: new StandIn("astap_cli", "*=fail"), all: false, fallback: "StarFix") };
        await vm.StartPlateSolveAsync(frame, Work, "");
        await Task.Delay(200);   // for messages that are still queued
        Check(vm.PlateSolveStatus.StartsWith("✗") && vm.PlateSolveStatus.Contains("StarFix not found"), $"the status line ends with \"{vm.PlateSolveStatus}\"");

        // A solver that can't be started is done at once: "Starting ASTAP…" is still queued then.
        var noProgram = Path.Combine(Path.GetDirectoryName(frame)!, "astap_cli" + Exe);
        File.WriteAllText(noProgram, "no program");
        vm.PlateSolverConfig = Config("ASTAP", all: false) with { AstapExePath = noProgram };
        await vm.StartPlateSolveAsync(frame, Work, "");
        await Task.Delay(200);
        Check(vm.PlateSolveStatus.StartsWith("✗"), $"the status line ends with \"{vm.PlateSolveStatus}\"");
    });

    private static Task LateProgress() => UiThread.Run(async () =>
    {
        var frame = Frames("f1")[0];
        var astap = new StandIn("astap_cli", "*=fail");
        var vm = new EquipmentTargetViewModel { PlateSolverConfig = Config("ASTAP", astap: astap, all: false) };
        // Progress already has the UI thread. Let the result arrive on a worker while the UI is busy.
        var ui = SynchronizationContext.Current;
        vm.GetExcludedPathsFunc = () => { SynchronizationContext.SetSynchronizationContext(null); return []; };
        try { vm.StartPlateSolveAsync(frame, Work, "").WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        finally { SynchronizationContext.SetSynchronizationContext(ui); }
        var result = vm.PlateSolveStatus;
        Check(result.StartsWith("✗  ASTAP solve failed"), $"the result is \"{result}\"");
        await Task.Yield();   // deliver the queued progress
        Check(vm.PlateSolveStatus == result, $"late progress replaced the result with \"{vm.PlateSolveStatus}\"");
    });

    private static Task RetryWithoutExotic() => UiThread.Run(async () =>
    {
        var starFix = new StandIn("solve", "*=solve");
        var frame = Frames("f1")[0];
        var vm = new EquipmentTargetViewModel { PlateSolverConfig = Config("ASTAP", astap: new StandIn("astap_cli", "*=fail"), all: false) };
        await vm.StartPlateSolveAsync(frame, Work, "");
        vm.PlateSolverConfig = Config("StarFix", starFix: starFix, all: false);
        await vm.RetryPlateSolveCommand.ExecuteAsync(null);
        Check(vm.PlateSolveStatus.StartsWith("✓") && SolvedBy(frame) == StarFixRa, $"the status line ends with \"{vm.PlateSolveStatus}\"");
        // Where EXOTIC is installed, it would be found: then the folder of its Python shows that it was looked for.
        var python = (string)typeof(EquipmentTargetViewModel).GetField("_psPythonExe", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm)!;
        Check(python.Length == 0, $"EXOTIC was looked for, and found with {python}");
    });

    private static Task RetryAfterFolderChange() => UiThread.Run(async () =>
    {
        var frame = Frames("f1")[0];
        var python = new StandIn("python", "*=solve");
        var vm = new EquipmentTargetViewModel { PlateSolverConfig = Config("ASTAP", all: false) };
        await vm.StartPlateSolveAsync(frame, Work, python.Exe, python.Exe);
        vm.PlateSolverConfig = Config("AstrometryNet", all: false);
        vm.FitsDirFunc = () => Work;
        await vm.RetryPlateSolveCommand.ExecuteAsync(null);
        Check(python.Did("PROBE"), "Retry never checked for EXOTIC");
        Check(!python.Did("FRAME") && SolvedBy(frame) is null, "Retry solved a frame in the earlier folder");
    });

    private static Task FallbackFolder()
    {
        var starFix = new StandIn("solve", "*=solve");
        using (InstalledStarFix(starFix.Dir))
        {
            var installed = StarFixService.DetectInstalledPath();
            if (OperatingSystem.IsMacOS()) return Task.CompletedTask;   // it looks in /Applications there
            Check(installed is not null, "the test's own StarFix isn't found");
            string saved = "";
            var vm = new PlateSolveSetupViewModel { SaveCallback = (_, _, _, _, _, _, starFixPath, fallback) => saved = $"{fallback} in {starFixPath}" };
            vm.LoadFromConfig("ASTAP", "", "", 60, 0);
            Check(vm.FallbackChoices.Contains("StarFix"), "StarFix isn't in the list");
            vm.SelectedFallback = "StarFix";
            vm.SaveCommand.Execute(null);
            Check(saved == $"StarFix in {installed}", $"saved is \"{saved}\"");
        }
        return Task.CompletedTask;
    }

    private static Task FallbackNoneStays()
    {
        var starFix = new StandIn("solve", "*=solve");
        var astap = new StandIn("astap_cli", "*=solve");
        PlateSolveSetupViewModel Open(string active, string fallback)
        {
            var vm = new PlateSolveSetupViewModel();
            vm.LoadFromConfig(active, astap.Exe, "", 60, 0, starFixPath: starFix.Dir, fallbackSolver: fallback);
            Check(vm.SelectedFallback == fallback, $"{fallback} is shown as {vm.SelectedFallback}");
            return vm;
        }
        var opened = Open("ASTAP", "StarFix");
        opened.SelectedFallback = "None";
        opened.UseAstrometryNet = true;
        Check(opened.SelectedFallback == "None", $"after another active solver it is {opened.SelectedFallback}");
        opened = Open("AstrometryNet", "StarFix");
        opened.SelectedFallback = "None";
        opened.AstapExePath += " ";
        Check(opened.SelectedFallback == "None", $"after another ASTAP path it is {opened.SelectedFallback}");
        // A choice that is only gone for a while comes back: the active solver can't be its own fallback.
        opened = Open("StarFix", "ASTAP");
        opened.UseAstap = true;
        Check(opened.SelectedFallback == "None", $"with ASTAP active the fallback is {opened.SelectedFallback}");
        opened.UseAstrometryNet = true;
        Check(opened.SelectedFallback == "ASTAP", $"with ASTAP possible again it is {opened.SelectedFallback}");
        return Task.CompletedTask;
    }

    private static Task SolveAllWarning()
    {
        var starFix = new StandIn("solve", "*=solve");
        foreach (var (solver, warnings) in new[] { ("StarFix", 0), ("ASTAP", 0), ("AstrometryNet", 1) })
        {
            int shown = 0;
            var vm = new PlateSolveSetupViewModel();
            vm.LoadFromConfig(solver, "", "", 60, 0, starFixPath: starFix.Dir);
            vm.ShowInfoFunc = (_, _) => { shown++; return Task.CompletedTask; };
            vm.SolveAllFrames = true;
            Check(shown == warnings, $"{shown} warnings with {solver}");
        }
        return Task.CompletedTask;
    }

    // On Linux this failed for every name whose extension isn't in lower case.
    private static Task ListFitsAnyCase()
    {
        var dir = Path.GetDirectoryName(Frames("b.FITS", "a.Fits", "c.FIT", "d.fts", "e.FITS.FZ", "f.fits")[0])!;
        foreach (var other in new[] { "g.txt", "h.fits.tmp", "fits" }) File.WriteAllText(Path.Combine(dir, other), "");
        object?[] args = [Path.Combine(dir, "a.Fits"), null, null];
        var run = (string[])typeof(PlateSolveService).GetMethod("ListFramesForRun", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args)!;
        Check(string.Join(" ", run.Select(Path.GetFileName)) == "a.Fits b.FITS c.FIT d.fts e.FITS.FZ f.fits", $"Solve All: {string.Join(" ", run.Select(Path.GetFileName))}");
        Check(Path.GetFileName(FitsHeaderService.FindFirstFits(dir)) == "a.Fits", $"first frame: {FitsHeaderService.FindFirstFits(dir)}");
        return Task.CompletedTask;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static PlateSolveService.SolverConfig Config(string solver, StandIn? astap = null, StandIn? starFix = null, bool all = true, string fallback = "None") =>
        new(solver, astap?.Exe ?? "", SolveAllFrames: all, StarFixExePath: starFix?.Dir ?? "", FallbackSolver: fallback);

    private static Task<PlateSolveService.Result> Solve(string frame, PlateSolveService.SolverConfig config, StandIn? python = null, string? saveDir = null) =>
        PlateSolveService.SolveAsync(frame, saveDir ?? Path.GetDirectoryName(frame)!, "", config, pythonExePath: python?.Exe ?? "");

    // Presses Cancel when the solver has logged `when`: how the solve ended, and how long that took.
    private static async Task<(Exception? Error, double Seconds)> CancelAt(
        StandIn solver, string when, string frame, PlateSolveService.SolverConfig config, StandIn? python = null)
    {
        using var cancel = new CancellationTokenSource();
        var solve = PlateSolveService.SolveAsync(frame, Path.GetDirectoryName(frame)!, "", config, null, cancel.Token, python?.Exe ?? "");
        await solver.Until(when);
        var clock = Stopwatch.StartNew();
        cancel.Cancel();
        var error = await ErrorOf(solve);
        return (error, clock.Elapsed.TotalSeconds);
    }

    private static async Task<Exception?> ErrorOf(Task task)
    {
        try { await task; return null; } catch (Exception ex) { return ex; }
    }

    // Runs this program as the app (PlayApp), which starts the solve and is closed when the solver has logged `when`.
    private static async Task CloseAppAt(string when, StandIn solver, string frame, PlateSolveService.SolverConfig config, string temp)
    {
        var start = new ProcessStartInfo(Self) { UseShellExecute = false, CreateNoWindow = true };
        start.Environment["TL_SOLVER_TEST_APP"] = JsonSerializer.Serialize(new[] { frame, JsonSerializer.Serialize(config), solver.LogFile, when });
        start.Environment[OperatingSystem.IsWindows() ? "TMP" : "TMPDIR"] = temp;
        using var app = Process.Start(start)!;
        await app.WaitForExitAsync();
        Check(app.ExitCode == 0, $"the app ended with exit code {app.ExitCode}");
    }

    private static int LogPosition() { lock (SessionLog) return SessionLog.Count; }
    private static string[] LoggedSince(int position) { lock (SessionLog) return [.. SessionLog.Skip(position)]; }

    // Frames of 40 x 40 px in a folder of their own; ".fits" is added to a name without a dot.
    private static string[] Frames(params string[] names)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Work, Guid.NewGuid().ToString("N"))).FullName;
        var fits = new byte[2880 + 5760];
        Encoding.ASCII.GetBytes("END".PadRight(2880)).CopyTo(fits, 0);
        for (int i = 2880; i < 2880 + 3200; i++) fits[i] = (byte)(i * 7);
        fits = WithCards(fits, 0, ("SIMPLE", "T"), ("BITPIX", "16"), ("NAXIS", "2"), ("NAXIS1", "40"), ("NAXIS2", "40"), ("DATE-OBS", "'2026-12-15T09:01:00'"));
        return [.. names.Select(name =>
        {
            var path = Path.Combine(dir, name.Contains('.') ? name : name + ".fits");
            File.WriteAllBytes(path, fits);
            return path;
        })];
    }

    private static (string Key, string Value)[] Solution(double ra) =>
    [
        ("CTYPE1", "'RA---TAN'"), ("CTYPE2", "'DEC--TAN'"), ("CRVAL1", $"{ra}"), ("CRVAL2", "20"), ("CRPIX1", "20.5"), ("CRPIX2", "20.5"),
        ("CD1_1", "-0.0014"), ("CD1_2", "0"), ("CD2_1", "0"), ("CD2_2", "0.0014"),
    ];

    // All that ASTAP writes with -update, and with -sip as well.
    private static (string Key, string Value)[] FullSolution(double ra, bool sip) =>
    [
        .. Solution(ra).Where(c => !sip || !c.Key.StartsWith("CTYPE")), ("CUNIT1", "'deg'"), ("CUNIT2", "'deg'"), ("EQUINOX", "2000.0"), ("CDELT1", "-0.0014"), ("CDELT2", "0.0014"),
        ("CROTA1", "0.25"), ("CROTA2", "0.25"), ("LONPOLE", "180.0"), ("LATPOLE", "20.0"), ("PLTSOLVD", "T"),
        .. !sip ? [] : new[]
        {
            ("CTYPE1", "'RA---TAN-SIP'"), ("CTYPE2", "'DEC--TAN-SIP'"), ("A_ORDER", "2"), ("A_0_2", "1.0E-6"), ("A_1_1", "2.0E-6"), ("A_2_0", "3.0E-6"),
            ("B_ORDER", "2"), ("B_0_2", "1.5E-6"), ("B_2_0", "2.5E-6"), ("AP_ORDER", "2"), ("AP_2_0", "-3.0E-6"), ("BP_ORDER", "2"), ("BP_2_0", "-2.5E-6"),
        },
    ];

    private static double? SolvedBy(string frame) => FitsHeaderService.Read(frame).GetDouble("CRVAL1");

    private static byte[] Pixels(string frame)
    {
        try
        {
            var fits = File.ReadAllBytes(frame);
            return fits[(HeaderEnd(fits, 0) / 2880 * 2880 + 2880)..];
        }
        catch (Exception ex) { return Encoding.UTF8.GetBytes(ex.Message); }   // half a frame, or none
    }

    private static void SetCards(string frame, params (string, string)[] cards)
    {
        var fits = File.ReadAllBytes(frame);
        // A .fz frame has its own header behind an empty one.
        int header = frame.EndsWith(".fz", StringComparison.OrdinalIgnoreCase) ? HeaderEnd(fits, 0) / 2880 * 2880 + 2880 : 0;
        File.WriteAllBytes(frame, WithCards(fits, header, cards));
    }

    // Changes the cards that are there and adds the others, as ASTAP does; it removes none.
    private static byte[] WithCards(byte[] fits, int header, params (string Key, string Value)[] cards)
    {
        int end = HeaderEnd(fits, header);
        var lines = Enumerable.Range(0, (end - header) / 80).Select(i => Encoding.ASCII.GetString(fits, header + i * 80, 80)).ToList();
        foreach (var (key, value) in cards)
        {
            int at = lines.FindIndex(l => l.StartsWith(key.PadRight(8)));
            var line = $"{key,-8}= {value,20}".PadRight(80);
            if (at < 0) lines.Add(line); else lines[at] = line;
        }
        var text = string.Concat(lines) + "END".PadRight(80);
        return [.. fits[..header], .. Encoding.ASCII.GetBytes(text.PadRight((text.Length + 2879) / 2880 * 2880)), .. fits[(end / 2880 * 2880 + 2880)..]];
    }

    private static int HeaderEnd(byte[] fits, int header)
    {
        for (int i = header; ; i += 80)
            if (Encoding.ASCII.GetString(fits, i, 8) == "END     ") return i;
    }

    private static void WriteWcs(string frame, (string, string)[] cards)
    {
        var solution = WithCards(Encoding.ASCII.GetBytes("END".PadRight(2880)), 0, cards);
        object? Call(string method, params object?[] args) => typeof(PlateSolveService).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args);
        try { Call("WriteWcsToFits", frame, solution, Call("FileVersion", frame)); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }

    // The app's UI thread: what is posted to it runs there in order, one at a time.
    private sealed class UiThread : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _queue = [];
        public override void Post(SendOrPostCallback work, object? state) { try { _queue.Add(() => work(state)); } catch (InvalidOperationException) { } }
        public static Task Run(Func<Task> test) => Task.Run(() =>
        {
            var ui = new UiThread();
            SetSynchronizationContext(ui);
            var running = test();
            running.ContinueWith(_ => ui._queue.CompleteAdding(), TaskScheduler.Default);
            while (!ui._queue.IsCompleted)
            {
                bool any = ui._queue.TryTake(out var work, 10);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();   // what the app has posted there came before this work
                if (any) work!();
            }
            running.GetAwaiter().GetResult();
        });
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool CreateHardLinkW(string newName, string existing, nint security);
    [DllImport("libc", SetLastError = true)] private static extern int link(string existing, string newName);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegLoadAppKeyW(string file, out nint key, int access, int options, int reserved);
    [DllImport("advapi32.dll")] private static extern int RegOverridePredefKey(nint predefined, nint replacement);
    [DllImport("advapi32.dll")] private static extern int RegCloseKey(nint key);

    // Makes this program, and nothing else, see a StarFix installed in the folder until it is disposed.
    private static IDisposable InstalledStarFix(string dir)
    {
        if (!OperatingSystem.IsWindows())
        {
            var before = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.GetDirectoryName(dir));
            return new Undo(() => Environment.SetEnvironmentVariable("XDG_DATA_HOME", before));
        }
        // HKEY_CURRENT_USER is a registry file of the test's own meanwhile: the user's registry isn't touched.
        nint currentUser = unchecked((int)0x80000001);
        Check(RegLoadAppKeyW(Path.Combine(Work, "registry"), out var hive, 0xF003F, 0, 0) == 0, "no registry file");
        Check(RegOverridePredefKey(currentUser, hive) == 0, "HKEY_CURRENT_USER can't be replaced");
        Register(dir);
        return new Undo(() => { RegOverridePredefKey(currentUser, 0); RegCloseKey(hive); });

        [SupportedOSPlatform("windows")]
        static void Register(string dir)
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\StarFix_is1");
            key.SetValue("DisplayName", "StarFix version 1.2.0");
            key.SetValue("InstallLocation", dir + "\\");
        }
    }

    private sealed class Undo(Action action) : IDisposable { public void Dispose() => action(); }

    // ── The solvers ───────────────────────────────────────────────────────────

    // This program under a solver's name, in a folder of its own with its plan and its log.
    private sealed class StandIn
    {
        public readonly string Dir;       // for StarFix the folder it is installed in
        public readonly string Exe, LogFile;

        // The plan has "name=step+step:milliseconds" for the frames whose name begins so; "*" is every other frame. The steps:
        //   solve       writes a solution into the frame and reports it         solve3    ASTAP: one from only 3 quads
        //   rewrite:ms  the same, with a pause while the file is half           sip       adds distortion terms
        //   nothing     reports a solution and writes none                      fail      finds none
        //   wait:ms     takes that long                                         hang      never ends
        //   child       starts a process of its own that never ends             exit      the server ends after the frame
        //   noise       prints a library's message                              glued     prints one without a line end
        //   json        prints messages that look like answers                  crash     the server leaves half a file and ends
        //   noexotic    Python: EXOTIC isn't installed; "exotic=4.3.2" is the version it says it has, and "debayer=fails" is all it does then
        public StandIn(string name, string plan)
        {
            Dir = Path.Combine(Work, Guid.NewGuid().ToString("N"), "StarFix");
            var bin = Directory.CreateDirectory(name == "solve" ? Path.Combine(Dir, "PySolver", "solve") : Dir).FullName;
            Exe = Path.Combine(bin, name + PlateSolveTests.Exe);
            LogFile = Path.Combine(bin, "log.txt");
            File.WriteAllText(Path.Combine(Dir, "StarFix" + PlateSolveTests.Exe), "");
            File.WriteAllLines(Path.Combine(bin, "plan.txt"), plan.Split(' '));
            File.Copy(Self, Exe);
            foreach (var file in new[] { "TransitLab.RegressionTests.dll", "TransitLab.RegressionTests.runtimeconfig.json" })
                File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(bin, file));
            lock (StandIns) StandIns.Add(this);
        }

        // Its log: "<time> <what>", where what is "START <pid>", "ARGS <arguments>", "FRAME <name>", "WRITING
        // <name>", "CHILD <pid>" or "PROBE".
        private string[][] Log()
        {
            try
            {
                using var file = new StreamReader(new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                return [.. file.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ', 2)).Where(l => l.Length == 2)];
            }
            catch (IOException) { return []; }
        }

        public int Count(string what) => Log().Count(l => l[1].StartsWith(what));
        public bool Did(string what) => Count(what) > 0;
        public string Arguments() => Log().Last(l => l[1].StartsWith("ARGS"))[1];

        public async Task Until(string what)
        {
            for (var clock = Stopwatch.StartNew(); !Did(what); await Task.Delay(10))
                Check(clock.Elapsed.TotalSeconds < 20, $"the solver never got to {what}");
        }

        // A process that was killed can stay in the list for a moment, above all on Linux.
        public async Task<bool> IsGone()
        {
            for (var clock = Stopwatch.StartNew(); Running().Count > 0; await Task.Delay(20))
                if (clock.Elapsed.TotalSeconds > 5) return false;
            return true;
        }

        public List<Process> Running()
        {
            var running = new List<Process>();
            foreach (var pid in Log().Where(l => l[1].StartsWith("START") || l[1].StartsWith("CHILD")).Select(l => int.Parse(l[1].Split(' ')[1])))
                try
                {
                    var process = Process.GetProcessById(pid);
                    if (!process.HasExited && process.ProcessName == Path.GetFileNameWithoutExtension(Exe)) running.Add(process);
                }
                // gone; or Windows has given its number to a program that this one may not look at
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return running;
        }
    }

    // This program is the solver when there is a plan next to it. It ends here, before the tests' own code would start.
    [ModuleInitializer]
    internal static void PlayStandIn()
    {
        var plan = Path.Combine(AppContext.BaseDirectory, "plan.txt");
        if (File.Exists(plan))
        {
            int code = 1;
            try { code = PlaySolver(Path.GetFileNameWithoutExtension(Environment.ProcessPath!), Environment.GetCommandLineArgs()[1..], File.ReadAllLines(plan)); }
            catch (Exception ex) { Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}"); }
            Environment.Exit(code);
        }
        if (Environment.GetEnvironmentVariable("TL_SOLVER_TEST_APP") is { } app)
        {
            PlayApp(JsonSerializer.Deserialize<string[]>(app)!);
            Environment.Exit(0);
        }
    }

    // The app: starts a solve and is closed while it is running. (Nothing in here may use another thread:
    // this program's own code is locked for others until PlayStandIn has returned.)
    private static void PlayApp(string[] args)
    {
        var frame = args[0];
        var config = JsonSerializer.Deserialize<PlateSolveService.SolverConfig>(args[1])!;
        var log = args[2];
        var when = args[3];
        _ = PlateSolveService.SolveAsync(frame, Path.GetDirectoryName(frame)!, "", config);
        for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 20; Thread.Sleep(10))
            try
            {
                using var file = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                if (file.ReadToEnd().Contains(when)) return;
            }
            catch (IOException) { /* not there yet */ }
    }

    private static int PlaySolver(string name, string[] args, string[] plan)
    {
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        void Log(string what)
        {
            for (int i = 0; i < 100; i++)
                try
                {
                    using var file = new FileStream(Path.Combine(AppContext.BaseDirectory, "log.txt"), FileMode.Append, FileAccess.Write, FileShare.Read);
                    file.Write(Encoding.UTF8.GetBytes($"{DateTime.UtcNow.Ticks} {what}\n"));
                    return;
                }
                catch (IOException) { Thread.Sleep(5); }
        }

        if (args is ["hang"]) { Thread.Sleep(60_000); return 0; }
        if (args is ["-c", ..])   // is EXOTIC installed in this Python, and which one?
        {
            Log("PROBE");
            if (args[1].Contains("__version__")) stdout.Write(plan.FirstOrDefault(p => p.StartsWith("exotic="))?[7..]);
            return 0;
        }
        if (args is ["--help"]) { stdout.WriteLine("usage: solve [-h] [--json] [--server] [--sip | --no-sip] [file]"); return 0; }
        // takes its time, and says in the headers what it did
        if (args is [var helper, var raw, var green, _] && helper.Contains("debayer_helper_"))
        {
            Thread.Sleep(500);
            if (plan.Contains("debayer=fails")) { Console.Error.WriteLine("No space left on device"); return 1; }
            Directory.CreateDirectory(green);
            int written = 0;
            foreach (var frame in Directory.GetFiles(raw, "*.fits"))
            {
                var fits = Encoding.Latin1.GetString(File.ReadAllBytes(frame));
                int card = fits.IndexOf("BAYERPAT=");
                if (card < 0) continue;
                fits = fits[..card] + "HISTORY Debayered by TransitLab (green channel)".PadRight(80) + fits[(card + 80)..];
                File.WriteAllBytes(Path.Combine(green, Path.GetFileName(frame)), Encoding.Latin1.GetBytes(fits));
                written++;
            }
            stdout.WriteLine($"DONE:{written}");
            return 0;
        }
        Log($"START {Environment.ProcessId}");
        Log($"ARGS {string.Join(' ', args)}");
        if (args is ["-u", "-m", "exotic.exotic", not "-pre", var inits])
            Log($"LIGHTS {string.Join(' ', Directory.GetFiles(JsonNode.Parse(File.ReadAllText(inits))!["user_info"]!["Directory with FITS files"]!.GetValue<string>()).Select(Path.GetFileName).Order())}");
        int code = 0;
        if (args is ["--server", ..])   // TransitLab adds --sip, as StarFix 2.0 takes it
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            while (code == 0 && stdin.ReadLine() is { } request)
            {
                Log($"ARGS {request}");
                code = Play(JsonNode.Parse(request)!["file"]!.GetValue<string>(), server: true);
            }
        }
        else
            code = Play(name == "solve" ? args[0] : name == "python" ? args[2] : args[Array.IndexOf(args, "-f") + 1], server: false);
        return code;

        int Play(string file, bool server)
        {
            Log($"FRAME {Path.GetFileName(file)}");
            var steps = plan.Select(p => p.Split('=')).First(p => p[0] == "*" || Path.GetFileName(file).StartsWith(p[0]))[1].Split('+');
            int result = 0;
            foreach (var step in steps.Select(s => s.Split(':')))
            {
                int ms = step.Length > 1 ? int.Parse(step[1]) : 0;
                switch (step[0])
                {
                    case "wait": Thread.Sleep(ms); break;
                    case "hang": Thread.Sleep(60_000); break;
                    case "noise": stdout.WriteLine("RuntimeWarning: invalid value encountered in sqrt"); break;
                    case "glued": stdout.Write("RuntimeWarning: invalid value encountered in sqrt"); break;
                    case "json": stdout.WriteLine("{\"progress\": 50}"); stdout.Write("INFO {\"stars\": 12}"); break;
                    case "exit": if (server) result = 3; break;
                    case "crash":
                        if (!server) break;
                        File.WriteAllBytes(file, File.ReadAllBytes(file)[..4000]);
                        return 3;
                    case "child":
                        using (var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "hang") { UseShellExecute = false, CreateNoWindow = true })!)
                            Log($"CHILD {child.Id}");
                        break;
                    case "noexotic": stdout.WriteLine("FAILED: No module named 'exotic'"); return 2;
                    case "fail":
                        if (server) { stdout.WriteLine("{\"ok\": false, \"error\": \"only 5 stars matched\"}"); break; }
                        File.WriteAllText(Path.ChangeExtension(file, ".ini"), "PLTSOLVD=F");
                        stdout.WriteLine("No solution found!");
                        return 1;
                    case "rewrite":
                        // As astropy's writeto(overwrite=True) does it: the old file is deleted and a new one written.
                        var fits = WithCards(File.ReadAllBytes(file), 0, Solution(name == "solve" ? StarFixRa : AstapRa));
                        File.Delete(file);
                        using (var half = new FileStream(file, FileMode.CreateNew))
                        {
                            half.Write(fits, 0, fits.Length / 2);
                            half.Flush(true);
                            Log($"WRITING {Path.GetFileName(file)}");
                            Thread.Sleep(ms);
                            half.Write(fits, fits.Length / 2, fits.Length - fits.Length / 2);
                        }
                        Answer(42);
                        break;
                    case "solve" or "solve3" or "nothing":
                        if (name == "python")
                        {
                            var wcs = Path.Combine(args[3], "wcs.fits");
                            File.WriteAllBytes(wcs, WithCards(Encoding.ASCII.GetBytes("END".PadRight(2880)), 0, step[0] == "nothing" ? [("SIMPLE", "T")] : Solution(OnlineRa)));
                            // Python prints a path in the Windows code page unless it is told otherwise.
                            bool utf8 = Environment.GetEnvironmentVariable("PYTHONIOENCODING") == "utf-8";
                            stdout.BaseStream.Write((utf8 ? Encoding.UTF8 : Encoding.Latin1).GetBytes(wcs));
                            break;
                        }
                        bool sip = steps.Contains("sip") && (name != "solve" || args.Contains("--sip"));
                        if (step[0] != "nothing")
                            SetCards(file, step[0] == "solve3" ? Solution(RejectedRa) : FullSolution(name == "solve" ? StarFixRa : AstapRa, sip));
                        Answer(step[0] == "solve3" ? 3 : 42);
                        break;
                }
            }
            return result;
        }

        void Answer(int matched) => stdout.WriteLine(name == "solve"
            ? $"{{\"ok\": true, \"num_detected\": 50, \"num_matched\": {matched}, \"rms_pixels\": 0.3, \"summary\": {{\"pixel_scale_arcsec\": 5.1}}}}"
            : $"{matched} of 60 quads selected matching within 0.007 tolerance.");
    }
}
