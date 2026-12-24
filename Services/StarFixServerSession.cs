using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Issue #102: one persistent <c>solve.exe --server</c> process for a whole Solve All Frames run,
/// instead of a new process per frame. The process reads one JSON request per line on stdin
/// (<c>{"file","ra","dec","radius"}</c>) and answers with one JSON line on stdout — the same fields
/// as one-shot <c>--json</c>, plus <c>"ok"</c> — writing the WCS into the file as one-shot mode does
/// (TransitLab gives it a temporary copy of the frame, as in one-shot mode).
/// It keeps the Python imports and catalog cache loaded, and carries each frame's solution into the
/// next (StarFix ≥ 2.0.0 "track mode"), so frames after the first take well under a second. A frame
/// that fails answers <c>{"ok": false, "error"}</c> and never ends the session. Closing stdin ends it.
/// Ported from StarFix's own Services/BatchSolverSession.cs.
/// </summary>
public sealed class StarFixServerSession : IAsyncDisposable
{
    public record FrameResult(bool Ok, string Message, int Matched = 0, int Detected = 0,
                              double RmsPixels = 0, double PixelScaleArcsec = 0);

    private Process? _process;
    private bool _stopped;   // its pipes are closed: it is ending, even if Windows still lists it for a moment

    public bool IsRunning
    {
        get { try { return !_stopped && _process is { HasExited: false }; } catch { return false; } }
    }

    /// <summary>Starts <paramref name="solveExe"/> in server mode. Throws if it can't be started.</summary>
    public void Start(string solveExe, string? catalogDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName               = solveExe,
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("--server");
        // Server mode is only used with a solver that has --sip (SupportsTrackModeAsync), so it can
        // always ask for SIP distortion terms; see PlateSolveService.SolveWithStarFixAsync.
        psi.ArgumentList.Add("--sip");
        if (!string.IsNullOrWhiteSpace(catalogDir) && Directory.Exists(catalogDir))
            psi.Environment["STARFIX_GAIA_CATALOG_DIR"] = catalogDir;

        var proc = new Process { StartInfo = psi };
        proc.Start();
        _process = proc;

        // Drain stderr in the background: a full pipe buffer would block the solver, and any
        // warning or traceback still belongs in the session log.
        _ = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await proc.StandardError.ReadLineAsync()) != null)
                    if (line.Trim().Length > 0) SessionLogService.Write($"[PlateSolve/StarFix server] {line.Trim()}");
            }
            catch { /* process gone */ }
        });
        SessionLogService.Write("[PlateSolve/StarFix] Started persistent solver process (solve.exe --server).");
    }

    /// <summary>
    /// Solves one frame. A cancel while a frame is in flight kills the process (the protocol has no
    /// way to abort one request), so after a cancel the session is finished.
    /// </summary>
    public async Task<FrameResult> SolveAsync(string fitsPath, double? ra, double? dec, double radiusDeg, CancellationToken ct)
    {
        var proc = _process ?? throw new InvalidOperationException("StarFix server is not running.");
        ct.ThrowIfCancellationRequested();

        var req = new JsonObject
        {
            ["file"]   = fitsPath,
            ["ra"]     = ra,
            ["dec"]    = dec,
            ["radius"] = radiusDeg,
        };
        try
        {
            await proc.StandardInput.WriteLineAsync(req.ToJsonString());
            await proc.StandardInput.FlushAsync();
            while (await proc.StandardOutput.ReadLineAsync().WaitAsync(ct) is { } line)
            {
                // Anything else on stdout, such as a library's message, isn't the answer: taken for one,
                // it would give every later frame the answer of the frame before it.
                int answer = AnswerStart(line);
                var other  = (answer < 0 ? line : line[..answer]).Trim();
                if (other.Length > 0) SessionLogService.Write($"[PlateSolve/StarFix server] {other}");
                if (answer >= 0) return ParseResponse(line[answer..]);
            }
        }
        catch (IOException) { /* it ended since the last frame */ }
        catch (OperationCanceledException)
        {
            _stopped = true;
            await PlateSolveService.KillAsync(proc);
            throw;
        }
        _stopped = true;
        return new FrameResult(false, "the StarFix solver process stopped unexpectedly (it may have crashed)");
    }

    /// <summary>Where the answer begins in a line of StarFix's output, or -1: only an answer has an "ok".</summary>
    private static int AnswerStart(string line)
    {
        int start = line.IndexOf("{\"ok\"", StringComparison.Ordinal);
        return start < 0 && line.Contains("\"ok\"", StringComparison.Ordinal) ? line.IndexOf("{\"", StringComparison.Ordinal) : start;
    }

    /// <summary>Parses one server response line (public for the regression tests).</summary>
    public static FrameResult ParseResponse(string line)
    {
        try
        {
            var json = JsonNode.Parse(line);
            if (json?["ok"]?.GetValue<bool>() != true)
                return new FrameResult(false, json?["error"]?.GetValue<string>() ?? "unknown error");
            return new FrameResult(true, "",
                json["num_matched"]?.GetValue<int>() ?? 0,
                json["num_detected"]?.GetValue<int>() ?? 0,
                json["rms_pixels"]?.GetValue<double>() ?? 0,
                json["summary"]?["pixel_scale_arcsec"]?.GetValue<double>() ?? 0);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return new FrameResult(false, $"unreadable reply from StarFix: {ex.Message}");
        }
    }

    /// <summary>Closes stdin (the server exits on EOF); kills it if it hasn't gone in 3 s.</summary>
    public async ValueTask DisposeAsync()
    {
        var proc = _process;
        if (proc is null) return;
        _process = null;
        try
        {
            if (!proc.HasExited)
            {
                proc.StandardInput.Close();
                var exit = proc.WaitForExitAsync();
                if (await Task.WhenAny(exit, Task.Delay(3000)).ConfigureAwait(false) != exit)
                    proc.Kill(entireProcessTree: true);
            }
        }
        catch { /* best-effort shutdown */ }
        finally
        {
            proc.Dispose();
            SessionLogService.Write("[PlateSolve/StarFix] Solver process stopped.");
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _capable = new();

    /// <summary>
    /// True when this solve.exe is recent enough for server mode to be worth using (StarFix ≥ 2.0.0).
    /// Measured 2026-12-23 on 24 C11 frames: StarFix 1.0–1.1's server mode seeds each frame from
    /// the previous one through a path that refines to a degraded solution (pixel scale drifting
    /// 0.5%, up to 8″ off at the corners against 2.6″ for a fresh solve per frame); 2.0.0's
    /// track mode matched a fresh solve to within ~0.4″ while 8× faster. StarFix's own version
    /// stamp can't tell them apart (2.0.0's exe still reports 1.0.0) and the solver has no
    /// --version, so the test is the --sip option, which arrived with the same solver build.
    /// Cached per exe for the app session.
    /// </summary>
    public static async Task<bool> SupportsTrackModeAsync(string solveExe, CancellationToken ct)
    {
        string key;
        try { key = solveExe + "|" + File.GetLastWriteTimeUtc(solveExe).Ticks; }
        catch { return false; }
        if (_capable.TryGetValue(key, out var known)) return known;
        bool ok = false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = solveExe, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--help");
            using var proc = Process.Start(psi)!;
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try { await proc.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            ok = HelpShowsTrackMode((await outTask) + (await errTask));
        }
        catch (OperationCanceledException) { throw; }
        catch { ok = false; }
        _capable[key] = ok;
        return ok;
    }

    /// <summary>The --help test of <see cref="SupportsTrackModeAsync"/> (public for the regression tests).</summary>
    public static bool HelpShowsTrackMode(string helpText) =>
        helpText.Contains("--server", StringComparison.Ordinal) && helpText.Contains("--sip", StringComparison.Ordinal);

    /// <summary>Observation start time for ordering frames (DATE-OBS, else file time).</summary>
    internal static DateTime FrameTime(string path)
    {
        try
        {
            var s = FitsHeaderService.Read(path).Get("DATE-OBS").Trim();
            if (s.Length > 0 && DateTime.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
                return t;
        }
        catch { /* fall through */ }
        return File.GetLastWriteTimeUtc(path);
    }
}
