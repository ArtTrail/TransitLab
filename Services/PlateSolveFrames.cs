using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Frame-by-frame solving shared by every solver, with an optional fallback solver (issue #94):
/// when the active solver fails a frame, the fallback is tried on the same frame at once.
/// </summary>
public static partial class PlateSolveService
{
    /// <summary>The solvers that can be a fallback: the two local ones and, since the online services
    /// are sometimes down, the three online ones too.</summary>
    public static readonly string[] FallbackSolvers = ["ASTAP", "StarFix", StarFixOnlineService.Key, "NextAstro", "AstrometryNet"];

    /// <summary>True for the solvers that run through EXOTIC's Python: Astrometry.net and NextAstro.
    /// ASTAP, StarFix and StarFix Online (#133) run on their own.</summary>
    public static bool GoesThroughExotic(string? solver) => solver is not ("ASTAP" or "StarFix" or StarFixOnlineService.Key);

    /// <summary>A solver's name as the user sees it: "Astrometry.net" for the key "AstrometryNet".</summary>
    public static string SolverLabel(string key) => key switch
    {
        "AstrometryNet"          => "Astrometry.net",
        StarFixOnlineService.Key => StarFixOnlineService.Label,
        _                        => key,
    };

    /// <summary>The key of a solver's name as the user sees it.</summary>
    public static string SolverKey(string label) => label switch
    {
        "Astrometry.net"           => "AstrometryNet",
        StarFixOnlineService.Label => StarFixOnlineService.Key,
        _                          => label,
    };

    /// <summary>
    /// True when a plate solve with this config needs EXOTIC's Python: only Astrometry.net and
    /// NextAstro go through EXOTIC; ASTAP, StarFix and StarFix Online run on their own.
    /// </summary>
    public static bool NeedsExotic(SolverConfig? config) => GoesThroughExotic(config?.Solver ?? "AstrometryNet");

    /// <summary>True when only the fallback goes through EXOTIC. EXOTIC is then looked for, but a solve
    /// can start without it: the fallback is given up, and the active solver still runs.</summary>
    public static bool FallbackNeedsExotic(SolverConfig? config) => !NeedsExotic(config) && EffectiveFallback(config) is { } fb && GoesThroughExotic(fb);

    /// <summary>The fallback to use, or null: "None", unknown, the same as the active solver, or StarFix Online
    /// in a run that solves all frames (#134: it is the fallback for a first-frame solve only).</summary>
    public static string? EffectiveFallback(SolverConfig? config)
    {
        var fb = config?.FallbackSolver;
        return fb is not null && FallbackSolvers.Contains(fb) && fb != config!.Solver
               && !(fb == StarFixOnlineService.Key && SolvesAllFrames(config)) ? fb : null;
    }

    /// <summary>True when a run solves every frame: "Solve ALL images" is ticked and the active solver isn't
    /// StarFix Online, which solves the first frame only (#134).</summary>
    public static bool SolvesAllFrames(SolverConfig? config) =>
        config is { SolveAllFrames: true } && config.Solver != StarFixOnlineService.Key;

    /// <summary>One solver, used frame by frame.</summary>
    public interface IFrameSolver : IAsyncDisposable
    {
        /// <summary>Display name, also the session-log tag: "ASTAP", "StarFix", "StarFix Online", "Astrometry.net", "NextAstro".</summary>
        string Name { get; }
        bool IsOnline { get; }
        /// <summary>Called once before the first frame of a run, with the most frames it may get.</summary>
        Task BeginRunAsync(int maxFrames, CancellationToken ct);
        Task<Result> SolveFrameAsync(string path, CancellationToken ct, IProgress<string>? progress = null);
    }

    public record FrameRunResult(
        int Total, int Solved, int Failed,
        IReadOnlyDictionary<string, int> SolvedBy,
        string FirstSolvedPath, bool AnySmallImageWarning,
        string SolverProblem = "",    // which solver can't be started, and why
        bool AnyServiceProblem = false);   // an online service failed, rather than a frame

    /// <summary>What to do when an online service fails and no fallback is set.</summary>
    public static string OtherSolversAdvice(string failedSolver) =>
        "Choose another solver in Tools → Plate Solve Setup (" + failedSolver switch
        {
            "NextAstro"                => $"Astrometry.net, {StarFixOnlineService.Label}, ASTAP or StarFix",
            StarFixOnlineService.Label => "StarFix, ASTAP or Astrometry.net",
            _                          => $"NextAstro with the EXOTIC pre-release, {StarFixOnlineService.Label}, ASTAP or StarFix",
        } + "), or set one as the fallback solver.";

    /// <summary>
    /// Solves <paramref name="files"/> in order with <paramref name="main"/>; a frame it fails is
    /// retried at once with <paramref name="fallback"/> (no second pass over the folder). The
    /// fallback's run starts only when the first frame needs it. Only Cancel ends a run early, or
    /// that no solver can be started (<see cref="SolverState"/>).
    /// </summary>
    public static async Task<FrameRunResult> SolveFramesAsync(
        IReadOnlyList<string> files, IFrameSolver main, IFrameSolver? fallback,
        IProgress<string>? progress, CancellationToken ct)
    {
        var solvedBy = new Dictionary<string, int> { [main.Name] = 0 };
        if (fallback is not null) solvedBy[fallback.Name] = 0;
        int solved = 0, failed = 0;
        bool smallImage = false, fallbackStarted = false, serviceProblem = false;
        string first = "";
        SolverState mainState = new(), fallbackState = new();

        await main.BeginRunAsync(files.Count, ct);
        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (mainState.GivenUp && (fallback is null || fallbackState.GivenUp))
            {
                int left = files.Count - i;
                SessionLogService.Write($"[PlateSolve/{main.Name}] ✗  {left} more frame{(left == 1 ? "" : "s")} not tried: no solver can be started.");
                failed += left;
                break;
            }
            bool skipMain = mainState.GivenUp;   // already in the log, with the frame it was tried on
            var via = main.IsOnline && !skipMain ? $" via {main.Name}" : "";
            progress?.Report($"⟳  Solving {i + 1}/{files.Count}{via}…  ({solved} solved, {failed} failed so far)");
            var name = Path.GetFileName(files[i]);
            if (ReadOnlyMessage(files[i]) is { } readOnly)
            {
                SessionLogService.Write($"[PlateSolve/{main.Name}] ✗  {name} — {readOnly}");
                failed++;
                continue;
            }

            var r = skipMain ? new Result(false, mainState.Problem) : await TryFrameAsync(main, files[i], ct);
            if (!skipMain) mainState.Add(r);
            if (r.SmallImageWarning) smallImage = true;
            if (r.ServiceProblem) serviceProblem = true;
            string? by = r.Success ? main.Name : null;

            if (!r.Success && fallback is not null && !fallbackState.GivenUp)
            {
                if (!skipMain)
                    SessionLogService.Write($"[PlateSolve/{main.Name}] ✗  {name} — {r.Message} — trying the fallback solver, {fallback.Name}" +
                                            (mainState.GivenUp ? ", on this frame and the ones after it." : "."));
                if (!fallbackStarted)
                {
                    await fallback.BeginRunAsync(files.Count - i, ct);
                    fallbackStarted = true;
                }
                var r2 = await TryFrameAsync(fallback, files[i], ct);
                fallbackState.Add(r2);
                if (r2.SmallImageWarning) smallImage = true;
                if (r2.Success)
                {
                    by = fallback.Name;
                    if (!skipMain) SessionLogService.Write($"[PlateSolve/{fallback.Name}] ✓  {name} solved after {main.Name} failed: {r.Message}");
                }
                else
                    SessionLogService.Write($"[PlateSolve/{fallback.Name}] ✗  {name} — {r2.Message} (the fallback failed too)");
            }
            else if (!r.Success)
                SessionLogService.Write($"[PlateSolve/{main.Name}] ✗  {name} — {r.Message}");

            if (by is not null)
            {
                solved++;
                solvedBy[by]++;
                if (first.Length == 0) first = files[i];
            }
            else failed++;
        }
        var problems = new[] { (Solver: main, State: mainState), (Solver: fallback, State: fallbackState) }
            .Where(s => s.State.GivenUp)
            .Select(s => $"{s.Solver!.Name} can't be used: {s.State.Problem.TrimEnd('.')}.");
        return new FrameRunResult(files.Count, solved, failed, solvedBy, first, smallImage, string.Join(" ", problems), serviceProblem);
    }

    /// <summary>
    /// Whether a run goes on with a solver. One that can't be started is given up at once, so that it isn't
    /// tried on every frame. If it has already worked in this run, it is given up only after three frames in
    /// a row, because then the reason may pass (a virus scan, a drive that was away for a moment).
    /// </summary>
    private sealed class SolverState
    {
        private bool _worked;
        private int _failedStarts;
        public string Problem { get; private set; } = "";   // why it was given up
        public bool GivenUp => Problem.Length > 0;

        public void Add(Result r)
        {
            if (!r.SolverUnavailable) { _worked = true; _failedStarts = 0; }
            else if (++_failedStarts >= 3 || !_worked) Problem = r.Message;
        }
    }

    /// <summary>One frame with one solver. Whatever goes wrong is that frame's result, unless the user
    /// has cancelled.</summary>
    private static async Task<Result> TryFrameAsync(IFrameSolver solver, string path, CancellationToken ct, IProgress<string>? progress = null)
    {
        try
        {
            ct.ThrowIfCancellationRequested();   // the fallback doesn't get a frame after Cancel either
            return await solver.SolveFrameAsync(path, ct, progress);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new Result(false, ex.Message);
        }
    }

    /// <summary>
    /// The status-line summary of a run. With a fallback configured the solved count is split by
    /// solver, e.g. "158 solved (ASTAP 120, StarFix 38), 4 failed".
    /// </summary>
    public static string SummarizeRun(FrameRunResult run, bool showSolvers)
    {
        var by = showSolvers ? $" ({string.Join(", ", run.SolvedBy.Select(kv => $"{kv.Key} {kv.Value}"))})" : "";
        return (run.Solved, run.Failed) switch
        {
            (_, 0) => $"All {run.Solved} frame{(run.Solved == 1 ? "" : "s")} solved{by} — no errors.",
            (0, _) => $"Plate solve failed — 0/{run.Total} solved. EXOTIC cannot run without at least one solved frame.",
            _      => $"{run.Solved} solved{by}, {run.Failed} failed — usable (EXOTIC only needs one solved reference frame), but check the excluded/failed frames.",
        };
    }

    /// <summary>
    /// The frames of a Solve All Frames run: every FITS file in the folder of
    /// <paramref name="firstFitsPath"/> that isn't excluded, in observation-time order (DATE-OBS),
    /// so StarFix can carry each frame's solution into the next (#102).
    /// </summary>
    private static string[]? ListFramesForRun(string firstFitsPath, HashSet<string>? excludedSet, out string dir)
    {
        dir = Path.GetDirectoryName(firstFitsPath) ?? "";
        if (dir.Length == 0 || !Directory.Exists(dir)) return null;
        return FitsHeaderService.ListFits(dir)
            .Where(f => excludedSet is null || !excludedSet.Contains(f))
            .OrderBy(StarFixServerSession.FrameTime)
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IFrameSolver CreateFrameSolver(string solver, SolverConfig config, string saveDir, string? pythonExe) =>
        solver switch
        {
            "ASTAP"   => new AstapFrameSolver(config),
            "StarFix" => new StarFixFrameSolver(config),
            StarFixOnlineService.Key => new StarFixOnlineFrameSolver(config),
            _         => new OnlineFrameSolver(config with { Solver = solver }, saveDir, pythonExe ?? ""),
        };

    private sealed class AstapFrameSolver(SolverConfig config) : IFrameSolver
    {
        public string Name => "ASTAP";
        public bool IsOnline => false;
        public Task BeginRunAsync(int maxFrames, CancellationToken ct) => Task.CompletedTask;
        public Task<Result> SolveFrameAsync(string path, CancellationToken ct, IProgress<string>? progress = null) =>
            SolveWithAstapAsync(path, config, progress, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class OnlineFrameSolver(SolverConfig config, string saveDir, string pythonExe) : IFrameSolver
    {
        public string Name => config.Solver == "NextAstro" ? "NextAstro" : "Astrometry.net";
        public bool IsOnline => true;
        public Task BeginRunAsync(int maxFrames, CancellationToken ct) => Task.CompletedTask;
        public Task<Result> SolveFrameAsync(string path, CancellationToken ct, IProgress<string>? progress = null) =>
            SolveOneWithOnlineSolverAsync(path, saveDir, config, pythonExe, progress, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// StarFix, one frame at a time. For a run of more than one frame with StarFix ≥ 2.0.0 it keeps
    /// one solve.exe --server process (#102); if that can't start or stops, it goes on with one
    /// process per frame.
    /// </summary>
    private sealed class StarFixFrameSolver(SolverConfig config) : IFrameSolver
    {
        private StarFixServerSession? _server;
        public string Name => "StarFix";
        public bool IsOnline => false;

        public async Task BeginRunAsync(int maxFrames, CancellationToken ct)
        {
            if (maxFrames <= 1) return;
            var solveExe = StarFixService.SolveExePath(config.StarFixExePath);
            if (!File.Exists(solveExe)) return;   // the per-frame solve reports "not found"
            if (!await StarFixServerSession.SupportsTrackModeAsync(solveExe, ct))
            {
                SessionLogService.Write("[PlateSolve/StarFix] This StarFix solver predates 2.0.0 — solving one process per frame. " +
                                        "Updating StarFix makes Solve All Frames several times faster.");
                return;
            }
            var s = new StarFixServerSession();
            try { s.Start(solveExe, StarFixCatalogDir); _server = s; }
            catch (Exception ex)
            {
                SessionLogService.Write($"[PlateSolve/StarFix] Could not start the solver in server mode ({ex.Message}) — solving one process per frame.");
                await s.DisposeAsync();
            }
        }

        public async Task<Result> SolveFrameAsync(string path, CancellationToken ct, IProgress<string>? progress = null)
        {
            if (_server is { } server)
            {
                var r = await SolveWithStarFixAsync(path, config, async tmp =>
                {
                    var hint = StarFixHint(tmp, config);
                    var fr = await server.SolveAsync(tmp, hint.Ra, hint.Dec, config.SearchRadius / 60.0, ct);
                    return fr.Ok ? StarFixSolved(fr.Matched, fr.Detected, fr.RmsPixels, fr.PixelScaleArcsec, $" (search started at: {hint.Text})")
                                 : new Result(false, $"StarFix solve failed — {fr.Message} (search started at: {hint.Text})");
                }, ct);
                if (r.Success || server.IsRunning) return r;
                SessionLogService.Write($"[PlateSolve/StarFix] Solver process stopped ({r.Message}) — solving the remaining frames one process per frame.");
                await server.DisposeAsync();
                _server = null;
            }
            return await SolveWithStarFixAsync(path, config, tmp => SolveWithStarFixCoreAsync(tmp, config, progress, ct), ct);
        }

        public async ValueTask DisposeAsync()
        {
            if (_server is not null) await _server.DisposeAsync();
            _server = null;
        }
    }

    /// <summary>Single-frame solve with the fallback (Solve All Frames off).</summary>
    private static async Task<Result> SolveOneFrameAsync(string fitsPath, IFrameSolver main, IFrameSolver? fallback,
                                                         IProgress<string>? progress, CancellationToken ct)
    {
        var readOnly = ReadOnlyMessage(fitsPath);
        var r = readOnly is null ? await TryFrameAsync(main, fitsPath, ct, progress) : new Result(false, readOnly);
        if (r.Success) return r;
        if (fallback is null || readOnly is not null)
        {
            SessionLogService.Write($"[PlateSolve/{main.Name}] ✗  {Path.GetFileName(fitsPath)} — {r.Message}");
            return r.ServiceProblem && fallback is null ? r with { Message = $"{r.Message}. {OtherSolversAdvice(main.Name)}" } : r;
        }

        SessionLogService.Write($"[PlateSolve/{main.Name}] ✗  {Path.GetFileName(fitsPath)} — {r.Message} — trying the fallback solver, {fallback.Name}.");
        progress?.Report($"⟳  {main.Name} failed — trying {fallback.Name}…");
        var r2 = await TryFrameAsync(fallback, fitsPath, ct, progress);
        if (r2.Success)
        {
            SessionLogService.Write($"[PlateSolve/{fallback.Name}] ✓  {Path.GetFileName(fitsPath)} solved after {main.Name} failed: {r.Message}");
            return r2 with { Message = $"{r2.Message} (fallback solver: {main.Name} failed)" };
        }
        SessionLogService.Write($"[PlateSolve/{fallback.Name}] ✗  {Path.GetFileName(fitsPath)} — {r2.Message} (the fallback failed too)");
        return new Result(false, $"{r.Message} — the fallback, {fallback.Name}, failed too: {r2.Message}",
            SmallImageWarning: r.SmallImageWarning || r2.SmallImageWarning);
    }

    /// <summary>Solve All Frames with the fallback.</summary>
    private static async Task<Result> SolveAllFramesAsync(string firstFitsPath, IFrameSolver main, IFrameSolver? fallback,
                                                          IProgress<string>? progress, CancellationToken ct,
                                                          HashSet<string>? excludedSet)
    {
        var files = ListFramesForRun(firstFitsPath, excludedSet, out var dir);
        if (files is null)
        {
            SessionLogService.Write($"[PlateSolve/{main.Name}] ERROR — cannot determine FITS directory from: {firstFitsPath}");
            return new Result(false, "Cannot determine FITS directory.");
        }
        if (files.Length == 0) return new Result(false, "No FITS files found in directory.");

        SessionLogService.Write($"[PlateSolve/{main.Name}] Starting all-frames solve in: {dir}  ({files.Length} files" +
                                (fallback is null ? ")" : $", fallback solver {fallback.Name})"));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var run = await SolveFramesAsync(files, main, fallback, progress, ct);
        var counts = string.Join(", ", run.SolvedBy.Select(kv => $"{kv.Key} {kv.Value}"));
        SessionLogService.Write($"[PlateSolve/{main.Name}] All-frames solve complete — {run.Solved} solved" +
                                (fallback is null ? "" : $" ({counts})") +
                                $", {run.Failed} failed, in {sw.Elapsed.TotalSeconds:F1} s.");

        string summary = $"{SummarizeRun(run, showSolvers: fallback is not null)} {run.SolverProblem}".TrimEnd();

        if (run.Solved == 0 && main.IsOnline && fallback is null && run.AnyServiceProblem)
            summary = $"{summary} {OtherSolversAdvice(main.Name)}";

        if (run.Solved == 0 && main.Name == "ASTAP")
        {
            var advice = fallback is null
                ? "Switch to StarFix or Astrometry.net, or set StarFix as the fallback solver (Tools → Plate Solve Setup)."
                : "Switch to Astrometry.net in Tools → Plate Solve Setup.";
            if (run.AnySmallImageWarning)
            {
                // All frames failed because of image size — a specific, actionable summary rather
                // than the generic diagnostic (which covers BITPIX/catalog/galactic-plane issues).
                summary = $"ASTAP: image dimensions too small for quad-matching — 0/{files.Length} solved. {advice} {run.SolverProblem}".TrimEnd();
                SessionLogService.Write(
                    "[PlateSolve/ASTAP] ⚠  All frames failed with 'small image dimensions'. " +
                    "At this pixel scale, star centroids are sub-pixel precise and ASTAP's " +
                    $"quad geometry cannot converge. {advice}");
            }
            else
            {
                SessionLogService.Write(
                    "[PlateSolve/ASTAP] ⚠  Zero frames solved.  " +
                    "Check the per-frame lines above for BITPIX and NAXIS values.  " +
                    "If ASTAP produced no output for any frame, likely causes: " +
                    "BITPIX=-32 (float FITS — not supported by all ASTAP builds); " +
                    "missing H18 zone for this Dec (H18 only — D80/W08 are all-sky); " +
                    $"or extreme star density near the galactic plane.  {advice}");
            }
        }

        // Succeed if at least one frame solved; individual frame failures (bad/excluded frames) are expected.
        return new Result(run.Solved > 0, summary, SmallImageWarning: run.AnySmallImageWarning,
            FirstSolvedPath: run.FirstSolvedPath, IsPartialSuccess: run.Solved > 0 && (run.Failed > 0 || run.SolverProblem.Length > 0));
    }
}
