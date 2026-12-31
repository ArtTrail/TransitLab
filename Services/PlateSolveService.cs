using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Plate-solves a FITS file using EXOTIC's built-in exotic.api.plate_solution module,
/// which offers three solvers: PlateSolution (nova.astrometry.net, no API key required),
/// NextAstroPlateSolution (NextAstronomy's hosted service — requires the EXOTIC 4.3.2
/// pre-release dev build, not yet in a stable release), or local ASTAP.
/// </summary>
public static partial class PlateSolveService
{
    public record Result(bool Success, string Message, double WcsPixelScaleArcsec = 0, bool SmallImageWarning = false, string FirstSolvedPath = "", bool IsPartialSuccess = false,
        bool SolverUnavailable = false,    // the solver itself can't be started, so it would fail on every frame
        string Details = "",               // about the solution, for the session log: "48/49 matched, RMS 1.81px"
        bool ServiceProblem = false);      // an online service failed at one of its steps, not the frame (#94)

    /// <summary>Solver selection and ASTAP parameters.</summary>
    public record SolverConfig(
        string Solver,           // "AstrometryNet" | "ASTAP" | "NextAstro" | "StarFix" | "StarFixOnline"
        string AstapExePath,
        string CatalogDir       = "",    // blank = same dir as exe
        int    SearchRadius     = 60,    // arcminutes (converted to degrees when calling ASTAP)
        int    Downsample       = 0,
        bool   SolveAllFrames   = false,
        double PixelScaleArcsec = 0.0,   // arcsec/px from user input; 0 = unknown → ASTAP auto-FOV
        double? Ra              = null,  // decimal degrees — hint for every solver (ASTAP: when the frame's header has no position)
        double? Dec             = null,  // decimal degrees
        string StarFixExePath   = "",    // StarFix install root
        string FallbackSolver   = "None"); // issue #94: "None" | "ASTAP" | "StarFix" | "StarFixOnline" | "NextAstro" | "AstrometryNet" — tried on a frame the main solver fails

    // Inline Python script — called by the conda Python that has EXOTIC installed.
    // Shared by both online solvers (AstrometryNet's PlateSolution and NextAstro's
    // NextAstroPlateSolution expose the same plate_solution() contract), selected via
    // the "astrometrynet"/"nextastro" argv[1] flag. Prints the wcs.fits path on success,
    // or "FAILED: <reason>" on failure.
    private const string PythonScript = """
import sys
from pathlib import Path

solver_name = sys.argv[1]
fits_path   = sys.argv[2]
save_dir    = sys.argv[3]
ra          = sys.argv[4] if len(sys.argv) > 4 and sys.argv[4] else None
dec         = sys.argv[5] if len(sys.argv) > 5 and sys.argv[5] else None
pixel_scale = sys.argv[6] if len(sys.argv) > 6 and sys.argv[6] else None
app_version = sys.argv[7]

# Redirect library stdout to stderr so progress text doesn't pollute our
# result channel — only the final path (or FAILED: line) goes to stdout.
# What EXOTIC prints is also kept: EXOTIC 4.3.1 names the step that failed only there.
class _Kept:
    def __init__(self, stream): self.stream, self.text = stream, []
    def write(self, s): self.text.append(s); return self.stream.write(s)
    def flush(self): self.stream.flush()
    def __getattr__(self, name): return getattr(self.stream, name)   # encoding, isatty, fileno, buffer, ...
_real_stdout = sys.stdout
_kept        = _Kept(sys.stderr)
sys.stdout   = _kept

try:
    Path(save_dir, "temp").mkdir(parents=True, exist_ok=True)
    # Some EXOTIC builds (e.g. the 4.3.2 pre-release) write the solved WCS to
    # <save_dir>/working_artifacts/wcs.fits instead of <save_dir>/temp/wcs.fits,
    # but never create that folder themselves -- pre-create it here so the
    # write doesn't fail with a bare "No such file or directory".
    Path(save_dir, "working_artifacts").mkdir(parents=True, exist_ok=True)
    if solver_name == "nextastro":
        from exotic.api.plate_solution import NextAstroPlateSolution
        # NextAstro's reply names the image size after WCSAXES. EXOTIC passes the reply on as it came,
        # and astropy refuses to save that order. The image brings its own size, so leave it out.
        import exotic.api.plate_solution as solver_module
        make_header = getattr(solver_module, "Header", None)
        def header_without_image_size(*args, **kwargs):
            header = make_header(*args, **kwargs)
            for keyword in ("NAXIS1", "NAXIS2"):
                header.remove(keyword, ignore_missing=True)
            return header
        solver_module.Header = header_without_image_size
        ps = NextAstroPlateSolution(
            file=fits_path, directory=save_dir,
            ra=float(ra) if ra else None,
            dec=float(dec) if dec else None,
            pixel_scale=float(pixel_scale) if pixel_scale else None,
            client_name="transitlab",
            client_api_key="nextastro-transitlab-astrometry-v1",
            software_name=f"TransitLab/{app_version}",
            origin="transitlab",
        )
    else:
        from exotic.api.plate_solution import PlateSolution
        ps = PlateSolution(file=fits_path, directory=save_dir)
    wcs_file = ps.plate_solution()
except ImportError as e:
    sys.stdout = _real_stdout
    extra = ("  (NextAstro plate solving requires the EXOTIC 4.3.2 pre-release dev build -- "
             "see Tools -> Python & EXOTIC Setup -> Pre-release / Development Build)"
             if solver_name == "nextastro" else "")
    print(f"FAILED: {e}{extra}  (Python: {sys.executable})")
    sys.exit(2)  # no frame can be solved without it
except Exception as e:
    sys.stdout = _real_stdout
    print(f"FAILED: {e}")
    sys.exit(1)

sys.stdout = _real_stdout
if wcs_file and Path(str(wcs_file)).exists():
    print(str(wcs_file))
else:
    # EXOTIC 4.3.2 notes the step that failed; 4.3.1 only prints it ("... due to Login. EXOTIC will continue ...").
    import re
    step = " ".join(str(getattr(ps, "last_error_type", None) or "").split())
    if not step:
        said = re.findall(r"could not retrieve a plate solution from .*? due to (.+?)\. EXOTIC will continue", "".join(_kept.text), re.S)
        step = " ".join(said[-1].split()) if said else ""
    service = "NextAstro" if solver_name == "nextastro" else "nova.astrometry.net"
    if step.startswith("Source extraction"):
        print("FAILED: no stars were found in this frame. If it is overexposed or empty, exclude it in Image Analysis and solve again")
    elif step == "Login":
        # The first step: the service didn't answer at all, so no frame will get through.
        print(f"FAILED: {service} didn't answer (its Login step failed after several tries), so the service may be down or unreachable")
        sys.exit(3)
    elif step:
        print(f"FAILED: {service} gave no solution: its {step} step failed after several tries")
        sys.exit(4)
    else:
        print("FAILED: plate solver returned no file")
""";

    // One solve at a time, so that two solves never write into the same frame.
    private static readonly SemaphoreSlim OneSolve = new(1, 1);

    /// <summary>The folder a solve is working in, or null. The Archive tab leaves it alone meanwhile.</summary>
    public static string? WorkingIn { get; private set; }

    // Temporary copies that are still to be deleted. Only the solve that has OneSolve uses this list.
    private static readonly List<string> TemporaryCopies = [];

    // Closing the app ends a solve like Cancel does.
    private static readonly CancellationTokenSource AppClosing = new();
    static PlateSolveService() =>
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { AppClosing.Cancel(); OneSolve.Wait(3000); };

    /// <summary>
    /// Full plate-solve pipeline.  Routes to ASTAP, Astrometry.net, or NextAstro
    /// based on <paramref name="solverConfig"/>.  Waits for an earlier solve that is still finishing.
    /// </summary>
    public static Task<Result> SolveAsync(
        string fitsPath,
        string saveDir,
        string exoticExePath,
        SolverConfig? solverConfig = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        string pythonExePath = "",
        IReadOnlyCollection<string>? excludedPaths = null) =>
        Task.Run(async () =>   // off the UI thread: copying and rewriting a large frame takes a while
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, AppClosing.Token);
            if (!OneSolve.Wait(0))
            {
                progress?.Report("⟳  Waiting for the previous plate solve to finish…");
                await OneSolve.WaitAsync(stop.Token);
            }
            try
            {
                WorkingIn = Path.GetDirectoryName(fitsPath);
                DeleteForgottenCopies();
                return await SolveNowAsync(fitsPath, saveDir, exoticExePath, solverConfig, progress, stop.Token, pythonExePath, excludedPaths);
            }
            finally
            {
                WorkingIn = null;
                // A solver that was just stopped, or a virus scanner, can hold a copy for a moment.
                for (int i = 0; !DeleteTemporaryCopies() && i < 20; i++) await Task.Delay(100);
                OneSolve.Release();
            }
        });

    private static async Task<Result> SolveNowAsync(
        string fitsPath,
        string saveDir,
        string exoticExePath,
        SolverConfig? solverConfig,
        IProgress<string>? progress,
        CancellationToken ct,
        string pythonExePath,
        IReadOnlyCollection<string>? excludedPaths)
    {
        // Built once and threaded through to every "solve all frames" path so excluded
        // frames (checked in Image Analysis) never get attempted — those solvers otherwise
        // list the FITS directory directly, with no knowledge of the app's exclusion state.
        var excludedSet = excludedPaths is { Count: > 0 }
            ? new HashSet<string>(excludedPaths, StringComparer.OrdinalIgnoreCase)
            : null;

        var config   = solverConfig ?? new SolverConfig("AstrometryNet", "");
        var fbName   = EffectiveFallback(config);
        if (config.SolveAllFrames && config.Solver == StarFixOnlineService.Key)
            SessionLogService.Write($"[PlateSolve] {StarFixOnlineService.Label} solves the first frame only; \"Solve ALL images\" doesn't apply to it.");
        else if (SolvesAllFrames(config) && config.FallbackSolver == StarFixOnlineService.Key)
            SessionLogService.Write($"[PlateSolve] {StarFixOnlineService.Label} isn't used as the fallback when all frames are solved.");

        // Python is needed only for Astrometry.net and NextAstro, which run
        // through EXOTIC. Derive python.exe from exotic.exe's location (conda: <env>\Scripts\
        // exotic.exe → <env>\python.exe; venv: both in Scripts), falling back to FindPythonAsync
        // for --user pip installs.
        string? pythonExe = null;
        if (GoesThroughExotic(config.Solver) || fbName is not null && GoesThroughExotic(fbName))
        {
            pythonExe = NormalizePythonExe(pythonExePath)
                     ?? ExoticRuntimeService.DerivePythonExe(exoticExePath)
                     ?? (await ExoticInstallService.FindPythonAsync(ct))?.ExePath;
        }

        await using var main     = CreateFrameSolver(config.Solver, config, saveDir, pythonExe);
        // A fallback that goes through EXOTIC is skipped when no Python for EXOTIC is found.
        if (fbName is not null && GoesThroughExotic(fbName) && !GoesThroughExotic(config.Solver) && pythonExe is null)
        {
            SessionLogService.Write($"[PlateSolve] The fallback solver, {SolverLabel(fbName)}, is skipped: it needs EXOTIC, and no Python was found.");
            fbName = null;
        }
        await using var fallback = fbName is null ? null : CreateFrameSolver(fbName, config, saveDir, pythonExe);

        return SolvesAllFrames(config)
            ? await SolveAllFramesAsync(fitsPath, main, fallback, progress, ct, excludedSet)
            : await SolveOneFrameAsync(fitsPath, main, fallback, progress, ct);
    }

    // ── Solving a temporary copy ──────────────────────────────────────────────

    private static bool IsCompressedFits(string path)
    {
        try { return File.Exists(path) && FitsCompressionService.IsCompressed(path); }
        catch { return false; }
    }

    /// <summary>
    /// Solves a temporary copy of the frame, and writes the WCS into the frame itself only when there is
    /// a solution. ASTAP and StarFix write into the file they are given, so this way a failed, rejected or
    /// cancelled attempt leaves the frame as it was, and stopping them can't leave half a frame.
    /// Issue #97: ASTAP can't read tile-compressed FITS (.fz), and Astrometry.net / NextAstro go
    /// through EXOTIC's uploader. Unless the solver <paramref name="readsCompressed"/>, the copy of a .fz
    /// frame is therefore uncompressed (exact pixel values, every header card kept). The WCS goes into the
    /// .fz frame's image header — the compressed-image extension, where TransitLab, EXOTIC and
    /// astropy read it. The temporary copy is deleted afterwards.
    /// </summary>
    private static async Task<Result> SolveTemporaryCopyAsync(
        string fitsPath, string solverTag, Func<string, Task<Result>> solve, CancellationToken ct, bool readsCompressed = false)
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), CopyFolder + Guid.NewGuid().ToString("N"));
        TemporaryCopies.Add(tmpDir);
        try
        {
            var name = Path.GetFileName(fitsPath);
            bool compressed = IsCompressedFits(fitsPath);
            string tmp;
            (long Length, DateTime Written) version;
            try
            {
                version = FileVersion(fitsPath);
                tmp = MakeTemporaryCopy(fitsPath, tmpDir, uncompress: compressed && !readsCompressed);
            }
            catch (NotSupportedException ex)
            {
                SessionLogService.Write($"[PlateSolve/{solverTag}] ✗  {ex.Message}");
                return new Result(false, ex.Message);
            }
            catch (EndOfStreamException)
            {
                return new Result(false, $"{name} is cut off, so it was probably copied only in part — copy it again");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new Result(false, $"No temporary copy of {name} could be made in {Path.GetTempPath()} ({ex.Message.TrimEnd('.')})");
            }
            if (compressed && !readsCompressed)
                SessionLogService.Write(
                    $"[PlateSolve/{solverTag}] {name} is compressed " +
                    $"({FitsCompressionService.Describe(FitsCompressionService.CompressionType(fitsPath) ?? "")}) — " +
                    $"solving an uncompressed temporary copy, then writing the WCS into the .fz file.");

            var r = await solve(tmp);
            if (r.Success)
            {
                ct.ThrowIfCancellationRequested();
                WriteWcsToFits(fitsPath, await File.ReadAllBytesAsync(tmp, ct), version);
                SessionLogService.Write($"[PlateSolve/{solverTag}] ✓  {name} — WCS written{(compressed ? " into the compressed file" : "")}" +
                                        $"{(r.Details.Length > 0 ? ": " + r.Details : "")}.");
            }
            return r;
        }
        finally { DeleteTemporaryCopies(); }
    }

    private static string MakeTemporaryCopy(string fitsPath, string directory, bool uncompress)
    {
        var name = Path.GetFileName(fitsPath);
        if (uncompress)
        {
            if (name.EndsWith(".fz", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
            if (!name.EndsWith(".fits", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".fit", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".fts", StringComparison.OrdinalIgnoreCase))
                name += ".fits";
        }
        var copy = Path.Combine(directory, name);
        Directory.CreateDirectory(directory);
        if (uncompress) FitsCompressionService.WriteUncompressedCopy(fitsPath, copy);
        else            File.Copy(fitsPath, copy);
        return copy;
    }

    private const string CopyFolder = "TransitLab_solve_";

    /// <summary>Deletes temporary copies from a TransitLab that crashed or was ended by force. A newer one
    /// can be another window's.</summary>
    private static void DeleteForgottenCopies()
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(Path.GetTempPath(), CopyFolder + "*"))
                if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddDays(-1))
                    try { Directory.Delete(dir, recursive: true); } catch { /* the next solve tries again */ }
        }
        catch { /* the temp folder can't be listed */ }
    }

    /// <summary>Deletes the temporary copies that no program holds any more. True when none is left.</summary>
    private static bool DeleteTemporaryCopies()
    {
        TemporaryCopies.RemoveAll(dir =>
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* the next call tries again */ }
            return !Directory.Exists(dir);
        });
        return TemporaryCopies.Count == 0;
    }

    private static Task<Result> SolveWithAstapAsync(
        string fitsPath, SolverConfig config, IProgress<string>? progress, CancellationToken ct)
    {
        if (!File.Exists(config.AstapExePath))
        {
            SessionLogService.Write($"[PlateSolve/ASTAP] ERROR — executable not found: {config.AstapExePath}");
            return Task.FromResult(new Result(false, $"ASTAP executable not found: {config.AstapExePath}", SolverUnavailable: true));
        }

        if (!File.Exists(fitsPath))
        {
            SessionLogService.Write($"[PlateSolve/ASTAP] ERROR — FITS file not found: {fitsPath}");
            return Task.FromResult(new Result(false, $"FITS file not found: {fitsPath}"));
        }

        return SolveTemporaryCopyAsync(fitsPath, "ASTAP", tmp =>
        {
            RemoveOldWcs(tmp);
            return SolveWithAstapCoreAsync(tmp, config, progress, ct);
        }, ct);
    }

    private static Task<Result> SolveOneWithOnlineSolverAsync(
        string fitsPath, string saveDir, SolverConfig? solverConfig, string pythonExe,
        IProgress<string>? progress, CancellationToken ct) =>
        IsCompressedFits(fitsPath)
            ? SolveTemporaryCopyAsync(fitsPath, solverConfig?.Solver == "NextAstro" ? "NextAstro" : "Astrometry.net",
                tmp => SolveOneWithOnlineSolverCoreAsync(tmp,
                    string.IsNullOrWhiteSpace(saveDir) ? Path.GetDirectoryName(fitsPath) ?? "." : saveDir,
                    solverConfig, pythonExe, progress, ct), ct)
            : SolveOneWithOnlineSolverCoreAsync(fitsPath, saveDir, solverConfig, pythonExe, progress, ct);

    /// <summary>
    /// Ends a solver and its child processes at once. None of them has the user's file: ASTAP and StarFix
    /// work on a copy, and the online solvers save their answer in a file of its own.
    /// </summary>
    internal static async Task KillAsync(Process proc)
    {
        try
        {
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch { /* best-effort: it may have just ended */ }
    }

    /// <summary>Why a program couldn't be started, without the paths .NET puts in front of it.</summary>
    private static string StartError(Exception ex) =>
        (ex is Win32Exception w ? new Win32Exception(w.NativeErrorCode).Message : ex.Message).Replace("%1", "the program").TrimEnd('.');

    // ── Astrometry.net / NextAstro (shared online-solver code path) ───────────

    private static async Task<Result> SolveOneWithOnlineSolverCoreAsync(
        string fitsPath,
        string saveDir,
        SolverConfig? solverConfig,
        string pythonExe,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var isNextAstro = solverConfig?.Solver == "NextAstro";
        var solverLabel = isNextAstro ? "NextAstro" : "Astrometry.net";

        if (pythonExe.Length == 0)
            return new Result(false, "Python not found — install Python and EXOTIC using the EXOTIC Setup tab first.", SolverUnavailable: true);

        progress?.Report($"Python: {pythonExe}");
        SessionLogService.Write($"[PlateSolve] Starting {solverLabel} solve: {Path.GetFileName(fitsPath)}");
        SessionLogService.Write($"[PlateSolve] Python: {pythonExe}");

        if (!File.Exists(fitsPath))
            return new Result(false, $"FITS file not found: {fitsPath}");
        var version = FileVersion(fitsPath);

        if (string.IsNullOrWhiteSpace(saveDir))
            saveDir = Path.GetDirectoryName(fitsPath) ?? ".";

        // Strip trailing slash — a path ending in \ breaks argument quoting on Windows
        // (the shell treats \" as an escaped quote rather than a closing quote).
        saveDir = saveDir.TrimEnd('\\', '/');

        // 2. Write the script to a temp file (avoids quoting issues with -c)
        var scriptPath = Path.Combine(Path.GetTempPath(), $"ps_helper_{Guid.NewGuid():N}.py");
        try
        {
            await File.WriteAllTextAsync(scriptPath, PythonScript, ct);

            progress?.Report($"Starting plate solve for {Path.GetFileName(fitsPath)}…");

            var psi = new ProcessStartInfo
            {
                FileName               = pythonExe,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding  = Encoding.UTF8,
            };
            psi.Environment["PYTHONIOENCODING"] = "utf-8";   // the save folder's path may have any letters
            // ArgumentList handles quoting properly — no manual escaping needed,
            // so paths with spaces or trailing backslashes are passed verbatim.
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add(isNextAstro ? "nextastro" : "astrometrynet");
            psi.ArgumentList.Add(fitsPath);
            psi.ArgumentList.Add(saveDir);
            // RA/Dec/pixel-scale hints — optional for Astrometry.net (blind solve works fine
            // without them) but meaningfully speed up and improve reliability for NextAstro,
            // which matches detected sources against the hinted field rather than a blind index search.
            psi.ArgumentList.Add(solverConfig?.Ra?.ToString("F6", System.Globalization.CultureInfo.InvariantCulture) ?? "");
            psi.ArgumentList.Add(solverConfig?.Dec?.ToString("F6", System.Globalization.CultureInfo.InvariantCulture) ?? "");
            psi.ArgumentList.Add(solverConfig?.PixelScaleArcsec > 0
                ? solverConfig.PixelScaleArcsec.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)
                : "");
            psi.ArgumentList.Add(AppInfo.Version);

            using var proc = new Process { StartInfo = psi };

            try
            {
                proc.Start();
            }
            catch (Exception ex)
            {
                SessionLogService.Write($"[PlateSolve] ERROR — failed to launch {pythonExe}: {ex.Message}");
                return new Result(false, $"Python couldn't be started ({StartError(ex)}) — check it in Tools → Python & EXOTIC Setup.", SolverUnavailable: true);
            }

            // Stream stderr as progress updates; capture stdout for the result
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = ConsumeStderrAsync(proc.StandardError, progress, ct);
            try
            {
                await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(ct);

                // Give the process a moment to exit cleanly
                await proc.WaitForExitAsync(ct);
            }
            catch
            {
                await KillAsync(proc);
                throw;
            }

            var output = stdoutTask.Result.Trim();

            if (output.StartsWith("FAILED", StringComparison.OrdinalIgnoreCase))
            {
                var reason = output.Length > 7 ? output[8..].Trim() : "unknown error";
                SessionLogService.Write($"[PlateSolve] ✗  {Path.GetFileName(fitsPath)} — {reason}");
                // 2: EXOTIC can't be loaded; 3: the service didn't answer; 4: the service failed at a later step.
                return new Result(false, $"Plate solve failed — {reason}", SolverUnavailable: proc.ExitCode is 2 or 3,
                                  ServiceProblem: proc.ExitCode is 3 or 4);
            }

            // output is the wcs.fits path
            var wcsPath = output;
            if (!File.Exists(wcsPath))
                return new Result(false, "Plate solve returned a path that does not exist.");

            // 3. Write WCS back into the original FITS
            progress?.Report("Writing WCS to FITS file…");
            var wcsBytes = await File.ReadAllBytesAsync(wcsPath, ct);
            ct.ThrowIfCancellationRequested();
            WriteWcsToFits(fitsPath, wcsBytes, version);

            // 4. Report the actual pixel scale derived from the WCS, for diagnostics —
            //    useful context if the user later tries ASTAP, which uses the configured
            //    scale as a FOV hint and needs it to be accurate to converge.
            double wcsScale = ReadActualPixelScale(wcsBytes);
            if (wcsScale > 0)
            {
                SessionLogService.Write($"[PlateSolve] WCS pixel scale: {wcsScale:F3}\"/px");
                if (solverConfig?.PixelScaleArcsec > 0)
                {
                    double configScale = solverConfig.PixelScaleArcsec;
                    double diffPct = Math.Abs(wcsScale - configScale) / configScale * 100.0;
                    if (diffPct > 5.0)
                        SessionLogService.Write(
                            $"[PlateSolve] ⚠  Pixel scale mismatch: WCS={wcsScale:F3}\"/px vs " +
                            $"configured={configScale:F3}\"/px ({diffPct:F1}% difference). " +
                            $"If you later switch to ASTAP, update the pixel scale in Tools → Plate Solve Setup first — " +
                            $"ASTAP uses it as a FOV hint and a mismatch this large will cause quad matching to fail.");
                    else
                        SessionLogService.Write(
                            $"[PlateSolve] Pixel scale check: WCS={wcsScale:F3}\"/px vs " +
                            $"configured={configScale:F3}\"/px ({diffPct:F1}% — within tolerance).");
                }
            }

            SessionLogService.Write($"[PlateSolve] ✓  {Path.GetFileName(fitsPath)} — WCS written.");
            return new Result(true, "Plate solve complete — WCS written to FITS.", wcsScale);
        }
        finally
        {
            try { File.Delete(scriptPath); } catch { /* best-effort */ }
        }
    }

    // ── ASTAP ─────────────────────────────────────────────────────────────────

    private static async Task<Result> SolveWithAstapCoreAsync(
        string fitsPath,
        SolverConfig config,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        EnsureExecutableOnUnix(config.AstapExePath);

        progress?.Report($"Starting ASTAP plate solve for {Path.GetFileName(fitsPath)}…");
        SessionLogService.Write($"[PlateSolve/ASTAP] Starting solve: {Path.GetFileName(fitsPath)}");

        var psi = new ProcessStartInfo
        {
            FileName               = config.AstapExePath,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
        };
        psi.ArgumentList.Add("-f");   psi.ArgumentList.Add(fitsPath);
        // SearchRadius is stored in arcminutes; ASTAP -r expects degrees
        var radiusDeg = (config.SearchRadius / 60.0).ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
        psi.ArgumentList.Add("-r");   psi.ArgumentList.Add(radiusDeg);
        psi.ArgumentList.Add("-z");   psi.ArgumentList.Add(config.Downsample.ToString());

        // Compute FOV from pixel scale × shorter image dimension.
        // ASTAP -fov expects the SHORTER image dimension in degrees (per ASTAP docs).
        // FITS convention: NAXIS1 = width (columns), NAXIS2 = height (rows).
        // For landscape images (most CCDs) NAXIS1 > NAXIS2, so NAXIS2 is already the shorter
        // side and the result is identical to before.  Reading both ensures portrait-orientation
        // or square images are also handled correctly, and lets us log NAXIS1 for diagnostics.
        // (Hardcoded -fov 0 caused ASTAP to try all FOV values from 9.5° down, producing
        // spurious 3-quad solutions with completely wrong CD matrices on small images.)
        string fovArg = "0";
        if (config.PixelScaleArcsec > 0)
        {
            int? naxis1  = ReadFitsHeaderInt(fitsPath, "NAXIS1");
            int? naxis2  = ReadFitsHeaderInt(fitsPath, "NAXIS2");
            int? bitpix  = ReadFitsHeaderInt(fitsPath, "BITPIX");

            int? shortSide = (naxis1.HasValue && naxis2.HasValue)
                ? Math.Min(naxis1.Value, naxis2.Value)
                : (naxis2 ?? naxis1);

            if (shortSide is > 0)
            {
                double fovDeg = shortSide.Value * config.PixelScaleArcsec / 3600.0;
                fovArg = fovDeg.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
                SessionLogService.Write(
                    $"[PlateSolve/ASTAP] FOV = {fovArg}°  " +
                    $"(NAXIS1={naxis1?.ToString() ?? "?"}, NAXIS2={naxis2?.ToString() ?? "?"}, " +
                    $"shorter={shortSide}, scale={config.PixelScaleArcsec}\"/px, " +
                    $"BITPIX={bitpix?.ToString() ?? "?"})");
            }
        }
        psi.ArgumentList.Add("-fov"); psi.ArgumentList.Add(fovArg);
        psi.ArgumentList.Add("-update");

        // If a separate catalog directory is specified, tell ASTAP where to find it.
        // -d <path>  sets the catalog search directory.
        // -wcs (no argument) writes a .wcs output file — not the same flag.
        if (!string.IsNullOrWhiteSpace(config.CatalogDir) && Directory.Exists(config.CatalogDir))
        {
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add(config.CatalogDir);
        }

        // ASTAP searches around the position in the frame's header, and where it finds none, around RA 0, Dec 0.
        // Then it gets StarFix's: -ra in hours, -spd (south pole distance) because it takes no negative numbers.
        if (!AstapFindsPosition(FitsHeaderService.Read(fitsPath)) && StarFixHint(fitsPath, config) is { Ra: double ra, Dec: double dec } start)
        {
            psi.ArgumentList.Add("-ra");  psi.ArgumentList.Add((ra / 15).ToString("F6", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-spd"); psi.ArgumentList.Add((dec + 90).ToString("F6", CultureInfo.InvariantCulture));
            SessionLogService.Write($"[PlateSolve/ASTAP] ASTAP finds no position in the frame's header — search starts at: {start.Text}.");
        }

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            // Most commonly a Unix "Permission denied" — the file was selected but never
            // marked executable (e.g. a tarball extraction that didn't preserve the bit).
            // EnsureExecutableOnUnix already tried to fix this above; if it's still failing
            // here, surface something actionable instead of a bare Win32Exception message.
            SessionLogService.Write($"[PlateSolve/ASTAP] ERROR — failed to launch {config.AstapExePath}: {ex.Message}");
            var hint = !OperatingSystem.IsWindows()
                ? " — on Linux/macOS, make sure the file is executable (chmod +x)"
                : "";
            return new Result(false, $"Could not launch ASTAP: {StartError(ex)}{hint}", SolverUnavailable: true);
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(ct);
            await proc.WaitForExitAsync(ct);
        }
        catch
        {
            await KillAsync(proc);
            throw;
        }

        var allOutput = (stdoutTask.Result + "\n" + stderrTask.Result).Trim();
        var outputLines = allOutput.Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

        // Detect ASTAP's "Warning, small image dimensions!!" — emitted when pixel count is
        // too low for reliable quad centroiding.  Captured here so it can be checked in both
        // the failure path and the return value regardless of exit code.
        bool smallImageWarning = outputLines.Any(l =>
            l.Contains("small image", StringComparison.OrdinalIgnoreCase));

        // Log every output line ASTAP produced — includes star count, RA/Dec/scale on
        // success, or the full error trace on failure.
        foreach (var line in outputLines)
            SessionLogService.Write($"[PlateSolve/ASTAP] {line}");

        if (proc.ExitCode != 0)
        {
            // When ASTAP writes nothing to stdout/stderr but still fails, it almost always means
            // it could not find its star catalog zone files for the target's sky region.
            // (ASTAP prints star counts and a "Solution NOT found" line when it actually searches;
            //  silent exit = catalog lookup failed before any search was attempted.)
            string iniDetail = "";
            try
            {
                var iniPath = Path.ChangeExtension(fitsPath, ".ini");
                if (File.Exists(iniPath))
                {
                    var iniLines = File.ReadAllLines(iniPath);
                    var relevant = iniLines
                        .Where(l => l.StartsWith("PLTSOLVD", StringComparison.OrdinalIgnoreCase)
                                 || l.Contains("WARNING", StringComparison.OrdinalIgnoreCase)
                                 || l.Contains("ERROR",   StringComparison.OrdinalIgnoreCase)
                                 || l.Contains("stars",   StringComparison.OrdinalIgnoreCase))
                        .Take(4).ToList();
                    if (relevant.Any())
                        iniDetail = " | ASTAP ini: " + string.Join("; ", relevant);
                }
            }
            catch { /* best-effort */ }

            string detail;
            if (outputLines.Count > 0)
            {
                detail = outputLines.Last() + iniDetail;
            }
            else
            {
                detail = "ASTAP produced no output" + iniDetail;
                SessionLogService.Write(
                    $"[PlateSolve/ASTAP] ⚠  No stdout/stderr from ASTAP — BITPIX was logged above; " +
                    $"possible causes: (1) FITS format not supported by this ASTAP version — " +
                    $"BITPIX=-32 (float) is not handled by all builds; " +
                    $"(2) missing H18 zone file for this declination (does not apply to D80/W08 which are all-sky); " +
                    $"(3) image dimensions or FOV hint too far from actual field; " +
                    $"(4) very dense star field near galactic plane confusing ASTAP's quad matcher.");
            }

            // When ASTAP flagged the image as too small, override the generic "No solution found"
            // detail with an actionable message.  At coarse pixel scales (e.g. 5"/px), star
            // centroids span less than one pixel — quad geometry deviates past ASTAP's 0.007
            // tolerance even though stars and quads are found in abundance.
            if (smallImageWarning)
            {
                detail = $"image too small for ASTAP quad-matching at {config.PixelScaleArcsec}\"/px " +
                         (EffectiveFallback(config) is null
                             ? "— switch to StarFix or Astrometry.net, or set StarFix as the fallback solver in Plate Solve Setup"
                             : "— switch to StarFix or Astrometry.net");
                SessionLogService.Write(
                    $"[PlateSolve/ASTAP] ⚠  'Small image dimensions' — at {config.PixelScaleArcsec}\"/px " +
                    $"star centroids are sub-pixel precise; quad geometry deviates past ASTAP's " +
                    $"0.007 tolerance. StarFix or Astrometry.net is the solver for this dataset (or StarFix as the fallback solver).");
            }

            SessionLogService.Write($"[PlateSolve/ASTAP] ✗  {Path.GetFileName(fitsPath)} — exit code {proc.ExitCode}");
            return new Result(false, $"ASTAP solve failed — {detail}", SmallImageWarning: smallImageWarning);
        }

        // Quad-count guard: ASTAP's minimum is 3 matched quads, but a 3-quad solution can
        // produce a completely wrong CD matrix (wrong scale, wrong orientation).  Require ≥4.
        int quadCount = ParseAstapQuadCount(allOutput);
        if (quadCount >= 0 && quadCount < 4)
        {
            var quadMsg = $"solution rejected — only {quadCount} quad{(quadCount == 1 ? "" : "s")} matched " +
                          "(minimum 4 required for a reliable plate solution)";
            SessionLogService.Write($"[PlateSolve/ASTAP] ✗  {Path.GetFileName(fitsPath)} — {quadMsg}");
            return new Result(false, $"ASTAP plate solve failed — {quadMsg}");
        }

        return new Result(true, "ASTAP plate solve complete — WCS written to FITS.");
    }

    /// <summary>Whether ASTAP itself finds where the telescope pointed: it reads RA and DEC as degrees only
    /// ("165.0", not "11 00 00").</summary>
    private static bool AstapFindsPosition(FitsHeaderService.FitsHeader header)
    {
        bool Degrees(string ra, string dec) => Number(ra) is { } r && Number(dec) is { } d && (r != 0 || d != 0);   // 0, 0 is no position
        double? Number(string key) => double.TryParse(header.Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        return Degrees("CRVAL1", "CRVAL2") || Degrees("RA", "DEC")
            || HeaderPosition(key => key.StartsWith("OBJCT", StringComparison.Ordinal) ? header.Get(key) : "") is not null;
    }

    // ── StarFix (ArtTrail/StarFix, separate app, invoked headlessly) ──────────

    /// <summary>
    /// The Gaia catalog StarFix's GUI downloads into via Tools → Download Gaia Catalog — solve.exe
    /// needs STARFIX_GAIA_CATALOG_DIR pointed at it explicitly, since its own default is relative
    /// to the frozen exe's own folder, not where the catalog actually landed.
    /// </summary>
    private static string StarFixCatalogDir =>
        Path.Combine(StarFixService.StarFixDataDir, "gaia_catalog");

    /// <summary>Gives <paramref name="solve"/> a temporary copy of the frame. StarFix reads compressed
    /// frames itself.</summary>
    private static Task<Result> SolveWithStarFixAsync(string fitsPath, SolverConfig config, Func<string, Task<Result>> solve, CancellationToken ct)
    {
        var solveExe = StarFixService.SolveExePath(config.StarFixExePath);
        if (!File.Exists(solveExe))
        {
            SessionLogService.Write($"[PlateSolve/StarFix] ERROR — StarFix solver not found: {solveExe}");
            return Task.FromResult(new Result(false, $"StarFix not found — install it in Tools → Plate Solve Setup.", SolverUnavailable: true));
        }

        if (!File.Exists(fitsPath))
        {
            SessionLogService.Write($"[PlateSolve/StarFix] ERROR — FITS file not found: {fitsPath}");
            return Task.FromResult(new Result(false, $"FITS file not found: {fitsPath}"));
        }

        return SolveTemporaryCopyAsync(fitsPath, "StarFix", tmp =>
        {
            RemoveOldWcs(tmp);
            return solve(tmp);
        }, ct, readsCompressed: true);
    }

    private static Result StarFixSolved(int matched, int detected, double rmsPixels, double pixelScale, string start = "")
    {
        var quality = $"{matched}/{detected} matched, RMS {rmsPixels:F2}px";
        return new Result(true, $"StarFix plate solve complete — {quality}.", WcsPixelScaleArcsec: pixelScale, Details: quality + start);
    }

    private static async Task<Result> SolveWithStarFixCoreAsync(
        string fitsPath,
        SolverConfig config,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var solveExe = StarFixService.SolveExePath(config.StarFixExePath);
        progress?.Report($"Starting StarFix plate solve for {Path.GetFileName(fitsPath)}…");
        var hint = StarFixHint(fitsPath, config);
        SessionLogService.Write($"[PlateSolve/StarFix] Starting solve: {Path.GetFileName(fitsPath)}  (search starts at: {hint.Text})");

        var psi = new ProcessStartInfo
        {
            FileName               = solveExe,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
        };
        psi.ArgumentList.Add(fitsPath);
        // Starting position: the frame's own header position, else the Target RA/Dec (StarFixHint).
        if (hint.Ra is double ra)   { psi.ArgumentList.Add("--ra");  psi.ArgumentList.Add(ra.ToString("F6", CultureInfo.InvariantCulture)); }
        if (hint.Dec is double dec) { psi.ArgumentList.Add("--dec"); psi.ArgumentList.Add(dec.ToString("F6", CultureInfo.InvariantCulture)); }
        // SearchRadius is stored in arcminutes (shared with ASTAP's own field); solve.exe's -r
        // expects degrees, added as a margin on top of the image's own computed FOV.
        var radiusDeg = (config.SearchRadius / 60.0).ToString("F4", CultureInfo.InvariantCulture);
        psi.ArgumentList.Add("-r"); psi.ArgumentList.Add(radiusDeg);
        psi.ArgumentList.Add("--json");
        // SIP distortion terms (StarFix 2.0.0+; older solvers reject the option). StarFix fits them
        // only when the field measurably needs them. Everything that reads the solution reads SIP:
        // WcsService (#101) and EXOTIC through astropy. Tested 2026-12-24: on a 0.5 m 31′ field
        // and a 16″ RCOS 24′ field StarFix fitted 3rd-order SIP (match RMS 1.23 → 0.66 px and
        // 0.79 → 0.49 px; up to 4.4″ at the corners), and WcsService matched astropy within 0.0001″;
        // MObs and C11 frames stayed linear.
        if (await StarFixServerSession.SupportsTrackModeAsync(solveExe, ct))
            psi.ArgumentList.Add("--sip");
        // No --dry-run: solve.exe writes the WCS back into the file in place by default, same as ASTAP.

        if (Directory.Exists(StarFixCatalogDir))
            psi.Environment["STARFIX_GAIA_CATALOG_DIR"] = StarFixCatalogDir;

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[PlateSolve/StarFix] ERROR — failed to launch {solveExe}: {ex.Message}");
            return new Result(false, $"StarFix couldn't be started ({StartError(ex)}) — reinstall it in Tools → Plate Solve Setup.", SolverUnavailable: true);
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(ct);
            await proc.WaitForExitAsync(ct);
        }
        catch
        {
            await KillAsync(proc);
            throw;
        }

        var stdout = stdoutTask.Result.Trim();
        var stderr = stderrTask.Result.Trim();

        foreach (var line in stderr.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            SessionLogService.Write($"[PlateSolve/StarFix] {line}");

        if (proc.ExitCode != 0 || stdout.Length == 0)
        {
            var detail = ExtractPythonErrorLine(stderr) ?? "no output from StarFix";
            SessionLogService.Write($"[PlateSolve/StarFix] ✗  {Path.GetFileName(fitsPath)} — exit code {proc.ExitCode}: {detail}");
            return new Result(false, $"StarFix solve failed — {detail}");
        }

        try
        {
            var json        = JsonNode.Parse(stdout);
            var summary     = json?["summary"];
            var numDetected = json?["num_detected"]?.GetValue<int>() ?? 0;
            var numMatched  = json?["num_matched"]?.GetValue<int>() ?? 0;
            var rmsPixels   = json?["rms_pixels"]?.GetValue<double>() ?? 0;
            var pixelScale  = summary?["pixel_scale_arcsec"]?.GetValue<double>() ?? 0;

            return StarFixSolved(numMatched, numDetected, rmsPixels, pixelScale);
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[PlateSolve/StarFix] ✗  {Path.GetFileName(fitsPath)} — could not parse output: {ex.Message}");
            return new Result(false, $"StarFix returned unparseable output: {ex.Message}");
        }
    }

    /// <summary>
    /// Pulls the last "SomeException: message"-shaped line out of a Python traceback (the real
    /// error, as opposed to PyInstaller's own generic wrapper line that follows it) — falls back
    /// to the last non-empty line if nothing matches that shape.
    /// </summary>
    private static string? ExtractPythonErrorLine(string stderr)
    {
        var lines = stderr.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) return null;

        for (int i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            var colonIdx = line.IndexOf(':');
            if (colonIdx <= 0) continue;
            var head = line[..colonIdx];
            if (!head.Contains(' ') &&
                (head.EndsWith("Error", StringComparison.Ordinal) || head.EndsWith("Exception", StringComparison.Ordinal)))
                return line;
        }
        return lines[^1];
    }

    /// <summary>
    /// Reads a single integer FITS header keyword from the first 5 blocks of a file
    /// without loading the entire file into memory.
    /// </summary>
    private static int? ReadFitsHeaderInt(string fitsPath, string keyword)
    {
        try
        {
            using var fs = File.OpenRead(fitsPath);
            int maxBytes = (int)Math.Min(fs.Length, 2880L * 5);
            var buf  = new byte[maxBytes];
            int read = fs.Read(buf, 0, maxBytes);
            var cards = ParseFitsHeaderCards(buf[..read]);
            var card  = cards.FirstOrDefault(c =>
                c.Keyword.Equals(keyword, StringComparison.OrdinalIgnoreCase));
            if (card is null) return null;
            // FITS value field: characters 10-29 (0-indexed), followed by optional '/' comment
            var raw        = card.Raw80;
            var valueField = (raw.Length >= 30 ? raw[10..30] : raw[Math.Min(10, raw.Length)..])
                             .Split('/')[0].Trim();
            return int.TryParse(valueField, out var n) ? n : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Parses the number of matched quads from ASTAP's console output.
    /// ASTAP prints: "N of N quads selected matching within 0.007 tolerance"
    /// Returns -1 if the line is absent (not all ASTAP versions print it).
    /// </summary>
    private static int ParseAstapQuadCount(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var t   = line.Trim();
            var idx = t.IndexOf("quads selected matching", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            // The match count is the first token before "of N quads …"
            var tokens = t[..idx].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length >= 1 && int.TryParse(tokens[0], out var n))
                return n;
        }
        return -1;   // line not found
    }

    /// <summary>
    /// Tests whether the ASTAP executable at <paramref name="exePath"/> responds.
    /// Returns (found, version string or error message).
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAstapAsync(
        string exePath, CancellationToken ct = default)
    {
        if (!File.Exists(exePath))
            return (false, $"File not found: {exePath}");

        EnsureExecutableOnUnix(exePath);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName               = exePath,
                Arguments              = "-help",
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
            };
            using var proc = new Process { StartInfo = psi };
            proc.Start();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));

            string output;
            try
            {
                var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
                var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
                await Task.WhenAll(outTask, errTask);
                await proc.WaitForExitAsync(cts.Token);
                output = (outTask.Result + errTask.Result).Trim();
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(); } catch { /* best-effort */ }
                // Still alive after timeout — probably opened a window; exe is present though
                return (true, "ASTAP found (run in CLI mode only)");
            }

            // Try to find version string in output (ASTAP prints e.g. "ASTAP version 0.9.855")
            var versionLine = output
                .Split('\n')
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.Contains("ASTAP", StringComparison.OrdinalIgnoreCase)
                                  && l.Contains("version", StringComparison.OrdinalIgnoreCase));

            return versionLine is not null
                ? (true, $"✓  {versionLine}")
                : (true, "✓  ASTAP responded successfully");
        }
        catch (Exception ex)
        {
            var hint = !OperatingSystem.IsWindows()
                ? " — on Linux/macOS, make sure the file is executable (chmod +x)"
                : "";
            return (false, $"Error running ASTAP: {ex.Message}{hint}");
        }
    }

    /// <summary>Sets the executable bit on Unix if it's missing — a no-op on Windows.</summary>
    private static void EnsureExecutableOnUnix(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.UserExecute) != 0) return;
            File.SetUnixFileMode(path,
                mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            SessionLogService.Write($"[PlateSolve/ASTAP] Set executable bit on: {path}");
        }
        catch (Exception ex)
        {
            // Best-effort — a read-only filesystem or permissions issue here will surface as a
            // clear "Permission denied" from Process.Start immediately after this, which is caught
            // and reported with a chmod hint rather than left as a bare exception.
            SessionLogService.Write($"[PlateSolve/ASTAP] Could not set executable bit on {path}: {ex.Message}");
        }
    }

    /// <summary>
    /// Checks for catalog (.1) files in the same directory as the ASTAP executable.
    /// Returns a human-readable status string.
    /// </summary>
    /// <param name="isCatalogDir">
    /// When true, <paramref name="astapExePath"/> is treated as a directory path directly.
    /// When false (default), the directory is derived from the exe path.
    /// </param>
    public static string CheckAstapCatalog(string astapExePath, bool isCatalogDir = false)
    {
        if (string.IsNullOrEmpty(astapExePath)) return "";
        string? dir = isCatalogDir
            ? (Directory.Exists(astapExePath) ? astapExePath : null)
            : Path.GetDirectoryName(astapExePath);
        if (dir is null || !Directory.Exists(dir))
            return "⚠  Cannot locate ASTAP directory";

        try
        {
            // ASTAP catalogs are named with a known prefix (h17, h18, d80, w08, d05, g17…)
            // followed by a zone number. Extensions vary by catalog type (.1, .290, .360, etc.)
            // so we match by prefix rather than extension.
            string[] knownPrefixes = ["h17", "h18", "h19", "w08", "d05", "d80", "g17", "m17", "v17"];

            var catalogFiles = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .Where(f =>
                {
                    var name = Path.GetFileName(f).ToLowerInvariant();
                    return knownPrefixes.Any(p => name.StartsWith(p));
                })
                .ToArray();

            if (catalogFiles.Length > 0)
            {
                // Identify which catalogs are present by prefix
                var found = knownPrefixes
                    .Where(p => catalogFiles.Any(f => Path.GetFileName(f).StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    .Select(p => p.ToUpperInvariant())
                    .ToArray();
                var catalogNames = string.Join(", ", found);
                return $"✓  Catalog found: {catalogNames}  ({catalogFiles.Length} file{(catalogFiles.Length == 1 ? "" : "s")})";
            }
            return "⚠  No catalog found — download a catalog (H17, D80, etc.) from hnsky.org";
        }
        catch
        {
            return "⚠  Could not read ASTAP directory";
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Derives the pixel scale (arcsec/px) from a WCS FITS byte array.
    /// Tries CDELT1 first (simple WCS), then the CD matrix.
    /// Returns 0 if the scale cannot be determined.
    /// </summary>
    private static double ReadActualPixelScale(byte[] wcsBytes)
    {
        try
        {
            var cards = ParseFitsHeaderCards(wcsBytes);

            // Simple WCS: CDELT1 is degrees/pixel (negative for RA axis)
            var cdelt1Card = cards.FirstOrDefault(c =>
                c.Keyword.Equals("CDELT1", StringComparison.OrdinalIgnoreCase));
            if (cdelt1Card is not null)
            {
                var raw = cdelt1Card.Raw80;
                var valueField = (raw.Length >= 30 ? raw[10..30] : raw[Math.Min(10, raw.Length)..])
                                 .Split('/')[0].Trim();
                if (double.TryParse(valueField,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double d) && d != 0)
                    return Math.Abs(d) * 3600.0; // deg/px → arcsec/px
            }

            // CD matrix WCS: scale = sqrt(CD1_1² + CD1_2²) in deg/px
            var cd11Card = cards.FirstOrDefault(c =>
                c.Keyword.Equals("CD1_1", StringComparison.OrdinalIgnoreCase));
            var cd12Card = cards.FirstOrDefault(c =>
                c.Keyword.Equals("CD1_2", StringComparison.OrdinalIgnoreCase));
            if (cd11Card is not null && cd12Card is not null)
            {
                static double Parse(FitsCard card)
                {
                    var raw = card.Raw80;
                    var vf = (raw.Length >= 30 ? raw[10..30] : raw[Math.Min(10, raw.Length)..])
                             .Split('/')[0].Trim();
                    return double.TryParse(vf,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out double v) ? v : 0;
                }
                double a = Parse(cd11Card), b = Parse(cd12Card);
                if (a != 0 || b != 0)
                    return Math.Sqrt(a * a + b * b) * 3600.0;
            }
        }
        catch { /* best-effort */ }
        return 0;
    }

    private static string? NormalizePythonExe(string pythonExePath)
    {
        if (string.IsNullOrWhiteSpace(pythonExePath)) return null;
        return File.Exists(pythonExePath) && ExoticRuntimeService.LooksLikePython(pythonExePath)
            ? pythonExePath
            : null;
    }

    private static async Task ConsumeStderrAsync(
        StreamReader stderr,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string? line;
        while ((line = await stderr.ReadLineAsync(ct)) is not null)
        {
            // Forward meaningful astrometry.net status lines to both progress and the session log
            if (line.Contains("nova.astrometry") || line.Contains("submission") ||
                line.Contains("Waiting") || line.Contains("success") ||
                line.Contains("Uploading") || line.Contains("job"))
            {
                var trimmed = line.Trim();
                progress?.Report(trimmed);
                SessionLogService.Write($"[PlateSolve] {trimmed}");
            }
        }
    }

    // ── WCS writeback ─────────────────────────────────────────────────────────

    // The cards a solution consists of. A new solution replaces all of them, so nothing of an older
    // one (its PC matrix, CROTA angles, SIP or PV terms) is left to be mixed with it.
    // Whole keywords, because a camera's own cards can begin the same way (B_V, CTYPE3).
    private static readonly System.Text.RegularExpressions.Regex WcsKeyword = new(
        @"^(WCSAXES|(CTYPE|CUNIT|CRPIX|CRVAL|CDELT|CROTA)[12]|(CD|PC)[12]_[12]|PV[12]_\d+|LONPOLE|LATPOLE|RADE(C)?SYS|EQUINOX|PLTSOLVD|[AB]P?_(ORDER|DMAX|\d+_\d+))$");

    /// <summary>Writes a solution into a frame, unless another program has changed the frame since
    /// <paramref name="version"/>, when the solver got it.</summary>
    private static void WriteWcsToFits(string fitsPath, byte[] wcsBytes, (long Length, DateTime Written) version)
    {
        // Issue #97: in a tile-compressed (.fz) file the image's header is the compressed-image
        // extension; the primary header is an empty shell nobody reads the WCS from.
        var wcsCards = ParseFitsHeaderCards(wcsBytes, ImageHeaderStart(wcsBytes))
            .Where(c => WcsKeyword.IsMatch(c.Keyword))
            .ToList();

        if (!wcsCards.Any(c => c.Keyword == "CTYPE1"))
            throw new InvalidDataException("The solver reported a solution, but its answer holds none");

        fitsPath = LinkTarget(fitsPath);
        var bytes = File.ReadAllBytes(fitsPath);
        int header = ImageHeaderStart(bytes);
        if (EndCard(bytes, header) < 0) throw new InvalidDataException($"The header of {Path.GetFileName(fitsPath)} has no END, so no plate solution can be saved in it");
        ReplaceFrame(fitsPath, InsertHeaderCards(bytes, wcsCards, header), version);
    }

    /// <summary>The file itself, when the path is a link to it.</summary>
    private static string LinkTarget(string path) => File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;

    private static (long Length, DateTime Written) FileVersion(string path)
    {
        var file = new FileInfo(LinkTarget(path));
        return (file.Length, file.LastWriteTimeUtc);
    }

    /// <summary>
    /// Gives a frame its new content in one step: a new file is written next to it and then moved into
    /// its place, so that a crash, a full disk or a cancel never leaves half a frame. It isn't replaced
    /// when another program has changed it since <paramref name="version"/> was read.
    /// </summary>
    private static void ReplaceFrame(string path, byte[] content, (long Length, DateTime Written) version)
    {
        if (ReadOnlyMessage(path) is { } readOnly) throw new IOException(readOnly);
        // Not a FITS name, so nothing takes it for a frame. Always the same one, so that one left
        // by a crash doesn't stay.
        var tmp = path + ".transitlab.tmp";
        try
        {
            File.Delete(tmp);
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
            {
                fs.Write(content);
                fs.Flush(flushToDisk: true);
            }
            KeepFileProperties(path, tmp);
            for (int i = 0; ; i++)
            {
                try
                {
                    // The move would also replace a frame that this user may not write, so ask first.
                    File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose();
                    if (FileVersion(path) != version)
                        throw new InvalidOperationException("another program has changed the file meanwhile, so solve it again");
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (i < 20 && ex is (IOException or UnauthorizedAccessException))
                {
                    Thread.Sleep(100);   // the image display or a virus scanner may have it open for a moment
                }
            }
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch { /* best-effort */ }
            throw new IOException($"The plate solution couldn't be saved in {Path.GetFileName(path)} ({ex.Message.TrimEnd('.')})" +
                                  (ex is InvalidOperationException ? "" : " — check that no other program has the file open and that the disk isn't full"), ex);
        }
    }

    /// <summary>Gives the new file what writing into the old one would have kept: its creation time
    /// and attributes.</summary>
    private static void KeepFileProperties(string oldPath, string newPath)
    {
        try
        {
            if (!OperatingSystem.IsLinux())   // which has no way to set a creation time
                File.SetCreationTimeUtc(newPath, File.GetCreationTimeUtc(oldPath));
            if (OperatingSystem.IsWindows())
                File.SetAttributes(newPath, FileAttributes.Archive | (File.GetAttributes(oldPath) &
                    (FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed)));
            else
                File.SetUnixFileMode(newPath, File.GetUnixFileMode(oldPath));
        }
        catch { /* best-effort: the solution matters more */ }
    }

    /// <summary>What to tell the user about a frame no solution can be saved in, or null when it
    /// isn't read-only.</summary>
    private static string? ReadOnlyMessage(string path) =>
        File.Exists(path) && new FileInfo(path).IsReadOnly
            ? $"{Path.GetFileName(path)} is read-only, so no plate solution can be saved in it — clear its read-only setting and solve again"
            : null;

    /// <summary>
    /// Takes an earlier solution out of a solver's temporary copy, so that all that is there afterwards is
    /// the solver's own. The position and its equinox stay: that is where ASTAP starts to search.
    /// </summary>
    private static void RemoveOldWcs(string tmpPath)
    {
        var bytes = File.ReadAllBytes(tmpPath);
        int header = ImageHeaderStart(bytes);
        var old = ParseFitsHeaderCards(bytes, header)
            .Where(c => WcsKeyword.IsMatch(c.Keyword))
            .ToList();
        if (old.Count > 0)
            File.WriteAllBytes(tmpPath, InsertHeaderCards(bytes, old.Where(c => c.Keyword is "CRVAL1" or "CRVAL2" or "EQUINOX").ToList(), header));
    }

    /// <summary>
    /// Byte offset of the header holding the image's own keywords: 0 for an ordinary FITS file,
    /// the compressed-image extension's header for a tile-compressed (.fz) file.
    /// </summary>
    private static int ImageHeaderStart(byte[] bytes)
    {
        var primary = ParseFitsHeaderCards(bytes);
        static string Val(List<FitsCard> cards, string kw) =>
            cards.FirstOrDefault(c => c.Keyword == kw)?.Raw80 is string raw && raw.Length > 10
                ? raw[10..].Split('/')[0].Trim().Trim('\'').Trim() : "";
        if (Val(primary, "NAXIS") != "0") return 0;

        int endPos = EndCard(bytes, 0);
        if (endPos < 0) return 0;
        int next = (endPos / 2880 + 1) * 2880;
        if (next >= bytes.Length) return 0;

        var ext = ParseFitsHeaderCards(bytes, next);
        return Val(ext, "XTENSION") == "BINTABLE" && Val(ext, "ZIMAGE") == "T" ? next : 0;
    }

    /// <summary>
    /// Writes a copy of <paramref name="dataFits"/> to <paramref name="destFits"/> carrying the
    /// WCS cards from <paramref name="wcsSourceFits"/> (pixel data untouched; neither input is
    /// modified). Used to give EXOTIC raw color frames that keep the plate solution TransitLab
    /// wrote into the debayered copies, which share the same pixel grid. With no WCS in the
    /// source it is a plain copy. Either file may be tile-compressed (.fz): the WCS is read from
    /// and written to the image's own header (issue #97; before 3.0.0 a .fz was copied plain).
    /// </summary>
    internal static void CopyWithWcsFrom(string wcsSourceFits, string dataFits, string destFits)
    {
        var src = File.ReadAllBytes(wcsSourceFits);
        var wcsCards = ParseFitsHeaderCards(src, ImageHeaderStart(src))
            .Where(c => WcsKeyword.IsMatch(c.Keyword))
            .ToList();

        if (wcsCards.Count == 0) { File.Copy(dataFits, destFits, overwrite: true); return; }
        var data = File.ReadAllBytes(dataFits);
        File.WriteAllBytes(destFits, InsertHeaderCards(data, wcsCards, ImageHeaderStart(data)));
    }

    private record FitsCard(string Keyword, string Raw80);

    /// <summary>Byte offset of the END card of the header that begins at <paramref name="start"/>, or -1.</summary>
    private static int EndCard(byte[] bytes, int start)
    {
        for (int i = start; i + 79 < bytes.Length; i += 80)
            if (Encoding.ASCII.GetString(bytes, i, 8).TrimEnd() == "END") return i;
        return -1;
    }

    private static List<FitsCard> ParseFitsHeaderCards(byte[] fitsBytes, int start = 0)
    {
        var cards = new List<FitsCard>();
        int pos = start;
        bool hasEnd = EndCard(fitsBytes, start) >= 0;
        while (pos + 79 < fitsBytes.Length)
        {
            var record = Encoding.ASCII.GetString(fitsBytes, pos, 80);
            var kw = record[..8].TrimEnd();
            if (kw == "END") break;
            if (kw.Length > 0) cards.Add(new FitsCard(kw, record));
            pos += 80;
            if (!hasEnd && pos % 2880 == 0 && pos > start)   // with an END, empty blocks before it are reserved space
            {
                bool allSpace = true;
                for (int i = pos; i < Math.Min(pos + 2880, fitsBytes.Length); i++)
                    if (fitsBytes[i] != 0x20) { allSpace = false; break; }
                if (allSpace) break;
            }
        }
        return cards;
    }

    private static byte[] InsertHeaderCards(byte[] original, List<FitsCard> newCards, int headerStart = 0)
    {
        int endPos = EndCard(original, headerStart);
        if (endPos < 0) return original;

        var existingRecords = new List<byte[]>();
        for (int i = headerStart; i < endPos; i += 80)
        {
            var kw = Encoding.ASCII.GetString(original, i, 8).TrimEnd();
            if (!WcsKeyword.IsMatch(kw))
                existingRecords.Add(original[i..(i + 80)]);
        }

        var newCardBytes = newCards.Select(c =>
        {
            var raw = c.Raw80.PadRight(80)[..80];
            return Encoding.ASCII.GetBytes(raw);
        }).ToList();

        using var ms = new MemoryStream();
        ms.Write(original, 0, headerStart);          // HDUs before this header, unchanged
        foreach (var rec in existingRecords) ms.Write(rec);
        foreach (var rec in newCardBytes)    ms.Write(rec);

        var endRec = Encoding.ASCII.GetBytes("END".PadRight(80));
        ms.Write(endRec);

        var headerLen = (int)ms.Length;
        var padLen    = (2880 - headerLen % 2880) % 2880;
        ms.Write(new byte[padLen]);
        if (padLen > 0)
        {
            ms.Seek(-padLen, SeekOrigin.Current);
            for (int i = 0; i < padLen; i++) ms.WriteByte(0x20);
        }

        int origHeaderBlocks = ((endPos - headerStart) / 2880) + 1;
        int origDataStart    = headerStart + origHeaderBlocks * 2880;
        if (origDataStart < original.Length)
            ms.Write(original, origDataStart, original.Length - origDataStart);

        return ms.ToArray();
    }
}
