using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// StarFix Online (#133): the stars are found here, the solution comes from the StarFix Online Solver,
/// and the WCS is written into the frame in the same way as the local solvers' (one step, and not
/// over a frame another program has changed meanwhile). Each solved frame's solution seeds the next.
/// </summary>
public static partial class PlateSolveService
{
    private sealed class StarFixOnlineFrameSolver(SolverConfig config) : IFrameSolver
    {
        private StarFixOnlineService.Seed? _seed;
        private int _unavailableInRow;
        public string Name => StarFixOnlineService.Label;
        public bool IsOnline => true;
        public Task BeginRunAsync(int maxFrames, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<Result> SolveFrameAsync(string path, CancellationToken ct, IProgress<string>? progress = null)
        {
            var (r, next, outcome) = await SolveWithStarFixOnlineAsync(path, config, _seed, progress, ct);
            _seed = next;   // a failed frame starts the next one afresh
            // A server error may be this frame's alone, so the first two in a row fail only their frames. From
            // the third on, the run counts them as failed starts, and gives the service up after three of
            // those (SolverState): five frames in a row with server errors, each a quick answer.
            _unavailableInRow = outcome == StarFixOnlineService.Outcome.Unavailable ? _unavailableInRow + 1 : 0;
            return _unavailableInRow >= 3 ? r with { SolverUnavailable = true } : r;
        }
    }

    /// <summary>One frame. A seeded solve that fails is tried once more without the seed.</summary>
    internal static async Task<(Result Result, StarFixOnlineService.Seed? Next, StarFixOnlineService.Outcome Outcome)> SolveWithStarFixOnlineAsync(
        string fitsPath, SolverConfig config, StarFixOnlineService.Seed? seed, IProgress<string>? progress, CancellationToken ct)
    {
        const string tag = "StarFix Online";
        var name = Path.GetFileName(fitsPath);
        if (!File.Exists(fitsPath))
            return (new Result(false, $"FITS file not found: {fitsPath}"), null, StarFixOnlineService.Outcome.NotSolved);

        var hint = StarFixHint(fitsPath, config);
        if (hint is not { Ra: double ra, Dec: double dec })
            return (new Result(false, $"{tag} needs a starting position: there is none in the frame's header, so enter the Target RA/Dec."), null, StarFixOnlineService.Outcome.NotSolved);

        (long Length, DateTime Written) version;
        FitsImageService.FitsImage img;
        FitsHeaderService.FitsHeader hdr;
        try
        {
            version = FileVersion(fitsPath);
            hdr = FitsHeaderService.Read(fitsPath);
            img = await Task.Run(() => FitsImageService.Load(fitsPath), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return (new Result(false, $"{name} couldn't be read ({ex.Message.TrimEnd('.')})"), null, StarFixOnlineService.Outcome.NotSolved);
        }
        if (img.Width < 16 || img.Height < 16 || img.Pixels.Length != img.Width * img.Height)
            return (new Result(false, $"{name} holds no image {tag} can solve"), null, StarFixOnlineService.Outcome.NotSolved);

        var frame = new StarFixOnlineService.FrameInfo(img.Width, img.Height,
            hdr.GetDouble("FOCALLEN"), hdr.GetDouble("XPIXSZ"), hdr.Get("DATE-OBS").Trim(), hdr.Get("UT-OBS").Trim(),
            ra, dec, Math.Clamp(config.SearchRadius / 60.0, 0.05, 2.0));

        progress?.Report($"⟳  {tag}: solving {name}…");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var s = await StarFixOnlineService.SolveAsync(img.Pixels, frame, seed, ct);
        if (s.Outcome == StarFixOnlineService.Outcome.NotSolved && seed is not null)
        {
            SessionLogService.Write($"[PlateSolve/{tag}] {name}: the solve seeded from the previous frame failed ({s.Message}) — trying a full solve.");
            int earlier = s.Requests;
            s = await StarFixOnlineService.SolveAsync(img.Pixels, frame, null, ct);
            s = s with { Requests = s.Requests + earlier };
        }

        var left = StarFixOnlineService.QuotaRemaining is int q ? $", {q} solves left today" : "";
        if (s.Outcome != StarFixOnlineService.Outcome.Solved)
        {
            // No access, no quota left, or a service that can't be reached: the next frame would fail the same
            // way (after waiting for it), so the run gives it up as a solver that can't be started. A busy
            // service only fails this frame.
            bool everyFrame = s.Outcome is StarFixOnlineService.Outcome.NoAccess or StarFixOnlineService.Outcome.QuotaUsedUp
                                        or StarFixOnlineService.Outcome.ServiceDown;
            bool service = s.Outcome is StarFixOnlineService.Outcome.ServiceDown or StarFixOnlineService.Outcome.Unavailable
                                     or StarFixOnlineService.Outcome.Busy;
            var message = s.Message.StartsWith(tag, StringComparison.Ordinal) ? s.Message : $"{tag}: {s.Message}";
            return (new Result(false, message, SolverUnavailable: everyFrame, ServiceProblem: service), null, s.Outcome);
        }

        ct.ThrowIfCancellationRequested();
        var header = new StringBuilder();
        foreach (var c in s.Cards) header.Append(c);
        // As ASTAP and StarFix leave it: the frame has a solution.
        header.Append(StarFixOnlineService.FormatCard("PLTSOLVD", System.Text.Json.Nodes.JsonValue.Create(true), "Solved by StarFix Online"));
        header.Append("END".PadRight(80));
        WriteWcsToFits(fitsPath, Encoding.ASCII.GetBytes(header.ToString()), version);

        var quality = $"{s.Matched}/{s.Detected} matched, RMS {s.RmsPixels:F2}px";
        var details = $"{quality}, {s.Method}, {s.Requests} request{(s.Requests == 1 ? "" : "s")}, {sw.Elapsed.TotalSeconds:F1} s{left} (search started at: {hint.Text})";
        SessionLogService.Write($"[PlateSolve/{tag}] ✓  {name} — WCS written: {details}.");
        return (new Result(true, $"{tag} plate solve complete — {quality}.", WcsPixelScaleArcsec: s.PixelScaleArcsec, Details: details), s.Next, s.Outcome);
    }
}
