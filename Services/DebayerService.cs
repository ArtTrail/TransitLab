using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Detects raw one-shot-color (OSC) FITS frames (e.g. Unistellar eVscope data — confirmed
/// via a real BAYERPAT='GBRG' header) and debayers them to a sibling folder before Image
/// Analysis, Plate Solve, or Stone comp-star scoring ever touch the mosaic pixels. Uses the
/// same colour_demosaicing library EXOTIC itself depends on (confirmed in exotic.py's own
/// demosaic_img()), so results are consistent with EXOTIC's own bilinear algorithm.
/// </summary>
public static class DebayerService
{
    public record DetectResult(bool IsOsc, string BayerPattern, string CameraName);
    public record DebayerResult(bool Success, string Message, string OutputDir, int FilesWritten);

    private static readonly string[] FitsExtensions = [".fits", ".fit", ".fts", ".fz"];

    /// <summary>True when EXOTIC would take calibration frames from here: a folder with at least one FITS
    /// file, or, with the 4.3.2 pre-release, a single FITS file such as a ready-made master.</summary>
    public static bool HasCalibrationFrames(string? path, bool prerelease)
    {
        static bool IsFits(string f) => FitsExtensions.Append(".fits.gz").Append(".fit.gz").Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        try
        {
            return !string.IsNullOrWhiteSpace(path) &&
                   (Directory.Exists(path) ? Directory.EnumerateFiles(path).Any(IsFits) : prerelease && IsFits(path) && File.Exists(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // ── Fast, Python-free detection — checks one representative file ──────────
    public static DetectResult Detect(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return new DetectResult(false, "", "");

        var first = Directory.GetFiles(dir, "*.*", SearchOption.TopDirectoryOnly)
            .Where(f => FitsExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (first is null) return new DetectResult(false, "", "");

        try
        {
            var hdr = FitsHeaderService.Read(first);
            var bayerPat = hdr.Get("BAYERPAT");
            if (string.IsNullOrWhiteSpace(bayerPat)) return new DetectResult(false, "", "");
            var camera = hdr.Get("TELESCOP");
            if (string.IsNullOrWhiteSpace(camera)) camera = hdr.Get("INSTRUME");
            return new DetectResult(true, bayerPat, camera);
        }
        catch { return new DetectResult(false, "", ""); }
    }

    /// <summary>Progress callback: how many files done so far, the total, and the last file's outcome.</summary>
    public record Progress(int Done, int Total, string LastMessage);

    // Embedded Python script — called by the conda Python that has EXOTIC (and therefore
    // colour_demosaicing + astropy) installed. Processes every FITS file in a directory,
    // writing green-channel-only, BAYERPAT-stripped copies to a sibling Debayered\ folder.
    // Original raw files are never modified or deleted. Prints TOTAL:<n> up front so the
    // caller can drive a determinate progress bar rather than an indeterminate spinner.
    private const string PythonScript = """
import sys, os
from pathlib import Path
try:
    from astropy.io import fits
    from colour_demosaicing import demosaicing_CFA_Bayer_bilinear
except ImportError as e:
    print(f"MISSING:{e.name or ''}|{e}")
    sys.exit(3)

src_dir = sys.argv[1]
out_dir = sys.argv[2]
# Issue #95: the pattern TransitLab decided for this folder (header keywords + pixel check);
# empty = each file's own BAYERPAT.
forced = sys.argv[3].strip().upper() if len(sys.argv) > 3 else ""

Path(out_dir).mkdir(parents=True, exist_ok=True)

# Upper or lower case, as in EXOTIC: Linux tells .FITS and .fits apart. (A name that starts with a dot is a Mac's side file.)
files = sorted(os.path.join(src_dir, n) for n in os.listdir(src_dir)
               if n.lower().endswith((".fits", ".fit", ".fts", ".fz")) and not n.startswith("."))

print(f"TOTAL:{len(files)}", file=sys.stderr)

written = 0
for f in files:
    name = os.path.basename(f)
    try:
        with fits.open(f) as hdul:
            # Issue #97: a tile-compressed .fz keeps its image in the first extension (the
            # primary HDU is an empty shell), so use the first HDU that has pixels, as EXOTIC does.
            hdu = next((h for h in hdul if h.data is not None), hdul[0])
            hdr = hdu.header
            data = hdu.data
            compressed = isinstance(hdu, fits.CompImageHDU)
            bayerpat = str(hdr.get("BAYERPAT", "")).strip()
            if not bayerpat:
                print(f"SKIP: {name} (no BAYERPAT)", file=sys.stderr)
                continue

            debayered = demosaicing_CFA_Bayer_bilinear(data, forced or bayerpat.upper())
            green = debayered[:, :, 1].astype(data.dtype)

            new_hdr = hdr.copy()
            if "BAYERPAT" in new_hdr:
                del new_hdr["BAYERPAT"]
            new_hdr["HISTORY"] = f"Debayered by TransitLab (green channel, bilinear, pattern {forced or bayerpat.upper()})"

            out_path = os.path.join(out_dir, name)
            if compressed:
                # Same file name as the raw frame (TransitLab pairs them by name), so it must
                # stay a real .fz: integer data keeps the input's compression (lossless);
                # float data is written as lossless GZIP_2 (no quantization).
                ctype = str(getattr(hdu, "compression_type", None) or "RICE_1")
                if green.dtype.kind == "f":
                    out_hdu = fits.CompImageHDU(data=green, header=new_hdr, compression_type="GZIP_2", quantize_level=0.0)
                else:
                    out_hdu = fits.CompImageHDU(data=green, header=new_hdr, compression_type=ctype)
                fits.HDUList([fits.PrimaryHDU(), out_hdu]).writeto(out_path, overwrite=True)
            else:
                fits.PrimaryHDU(data=green, header=new_hdr).writeto(out_path, overwrite=True)
            written += 1
            print(f"OK: {name}", file=sys.stderr)
    except Exception as e:
        print(f"FAILFILE: {name} -- {e}", file=sys.stderr)

print(f"DONE:{written}")
""";

    /// <summary>
    /// Debayers every FITS file in <paramref name="sourceDir"/> into a sibling "Debayered"
    /// subfolder. Skips files with no BAYERPAT keyword (logged, not treated as an error).
    /// </summary>
    public static async Task<DebayerResult> DebayerDirectoryAsync(
        string sourceDir,
        string exoticExePath,
        string pythonExePath,
        IProgress<Progress>? progress = null,
        CancellationToken ct = default,
        BayerPatternService.Decision? pattern = null)
    {
        if (!Directory.Exists(sourceDir))
            return new DebayerResult(false, $"Directory not found: {sourceDir}", "", 0);
        pattern ??= BayerPatternService.ResolveFolder(sourceDir);

        var pythonExe = NormalizePythonExe(pythonExePath) ?? DerivePythonExe(exoticExePath);
        if (pythonExe is null)
            return new DebayerResult(false,
                "Python not found — install Python and EXOTIC using the EXOTIC Setup tab first.", "", 0);

        var outDir = Path.Combine(sourceDir.TrimEnd('\\', '/'), "Debayered");
        var scriptPath = Path.Combine(Path.GetTempPath(), $"debayer_helper_{Guid.NewGuid():N}.py");

        try
        {
            await File.WriteAllTextAsync(scriptPath, PythonScript, ct);

            // A frame that is there already is written anew when it was made from the same raw one. Others
            // would be taken for these frames, or lost: another night's, which was in the same raw folder,
            // and files of other programs under a raw frame's name.
            bool IsAnother(string file)
            {
                var raw = Path.Combine(sourceDir, Path.GetFileName(file));
                return File.Exists(raw) ? !IsOurs(file) || FitsHeaderService.Taken(file) != FitsHeaderService.Taken(raw) : IsOurs(file);
            }
            string[] Made() => Directory.Exists(outDir) ? FitsHeaderService.ListFits(outDir) : [];
            await Task.Run(() => SetAsideAsync([.. Made().Where(IsAnother)], outDir, ct), ct);
            var before = Made().ToDictionary(f => f, File.GetLastWriteTimeUtc);
            progress?.Report(new Progress(0, 0, $"Starting {Path.GetFileName(sourceDir)}…"));
            SessionLogService.Write($"[Debayer] Starting: {sourceDir} -> {outDir}");
            if (pattern is not null)
                SessionLogService.Write($"[Debayer] Bayer pattern {pattern.Pattern} — {pattern.Source}");
            if (pattern?.Warning is not null)
                SessionLogService.Write($"[Debayer] ⚠  {pattern.Warning}");

            var psi = new ProcessStartInfo
            {
                FileName               = pythonExe,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
            };
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add(sourceDir);
            psi.ArgumentList.Add(outDir);
            psi.ArgumentList.Add(pattern?.Pattern ?? "");

            using var proc = new Process { StartInfo = psi };
            proc.Start();

            var otherStderr = new System.Collections.Generic.List<string>();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = ConsumeStderrAsync(proc.StandardError, progress, otherStderr, ct);
            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync(ct);

            var output   = stdoutTask.Result.Trim();
            var lastLine = output.Split('\n').LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "";

            if (lastLine.StartsWith("DONE:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(lastLine[5..].Trim(), out var count);
                if (count > 0) await Task.Run(() => SetAsideAsync([.. before.Where(f => File.GetLastWriteTimeUtc(f.Key) == f.Value && IsOurs(f.Key)).Select(f => f.Key)], outDir, ct), ct);
                SessionLogService.Write($"[Debayer] ✓  {count} file(s) written to {outDir}");
                return new DebayerResult(true, $"Debayered {count} file(s).", outDir, count);
            }

            var failure = DescribeFailure(pythonExe, proc.ExitCode, output, otherStderr);
            SessionLogService.Write($"[Debayer] ✗  {failure}");
            return new DebayerResult(false, $"Debayering failed — {failure}", outDir, 0);
        }
        catch (IOException ex)
        {
            SessionLogService.Write($"[Debayer] ✗  {outDir}: {ex.Message}");
            return new DebayerResult(false, ex.Message, outDir, 0);
        }
        finally
        {
            try { File.Delete(scriptPath); } catch { /* best-effort */ }
        }
    }

    private static bool IsOurs(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = new byte[Math.Min(stream.Length, 100 * 2880)];   // the header, which can be the second one
        stream.ReadExactly(start);
        return System.Text.Encoding.ASCII.GetString(start).Contains("Debayered by TransitLab");
    }

    /// <summary>Moves files that aren't of these frames out of the Debayered folder. They may be all that is
    /// left of another night, so they aren't deleted but get a folder of their own.</summary>
    private static async Task SetAsideAsync(string[] files, string outDir, CancellationToken ct)
    {
        if (files.Length == 0) return;
        var aside = Directory.CreateDirectory(Path.Combine(outDir, $"_earlier_{DateTime.Now:yyyyMMdd_HHmmss_fff}")).FullName;
        foreach (var file in files)
            try { await ArchiveService.RetryAsync(() => File.Move(file, Path.Combine(aside, Path.GetFileName(file))), ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!Directory.EnumerateFileSystemEntries(aside).Any()) Directory.Delete(aside);
                throw new IOException($"{Path.GetFileName(file)} in the Debayered folder is of earlier frames and can't be moved away. If another program has it open, close it there and try again.", ex);
            }
        SessionLogService.Write($"[Debayer] {files.Length} debayered file(s) of earlier frames moved to {aside}");
    }

    /// <summary>
    /// Turns a run that didn't end in DONE into a message that names the cause: a missing
    /// Python library (with the command that installs it), or else Python's own error text
    /// and exit code, which used to be thrown away.
    /// </summary>
    internal static string DescribeFailure(string pythonExe, int exitCode, string stdout,
        System.Collections.Generic.IReadOnlyList<string> otherStderr)
    {
        var missing = stdout.Split('\n').Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("MISSING:", StringComparison.Ordinal));
        if (missing is not null)
        {
            var body   = missing[8..];
            var bar    = body.IndexOf('|');
            var module = (bar >= 0 ? body[..bar] : body).Trim();
            var detail = bar >= 0 ? body[(bar + 1)..].Trim() : "";
            var top    = module.Split('.')[0];
            var package = top switch
            {
                "colour_demosaicing" => "colour-demosaicing",
                "colour"             => "colour-science",
                ""                   => "",
                _                    => top,
            };
            if (package.Length == 0)
                return $"the Python at {pythonExe} could not load a library it needs ({detail}).";
            return $"the Python at {pythonExe} is missing the \"{package}\" library ({detail}). " +
                   $"Install it with: \"{pythonExe}\" -m pip install {package}";
        }

        // Keep the end of Python's error output: a traceback's last lines name the error.
        var tail = otherStderr.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(12).ToList();
        var parts = new System.Collections.Generic.List<string> { $"Python exited with code {exitCode}" };
        if (tail.Count > 0) parts.Add("Python reported:\n" + string.Join("\n", tail));
        if (!string.IsNullOrWhiteSpace(stdout)) parts.Add("output: " + stdout);
        if (tail.Count == 0 && string.IsNullOrWhiteSpace(stdout)) parts.Add("no output");
        return string.Join(". ", parts);
    }

    private static async Task ConsumeStderrAsync(StreamReader stderr, IProgress<Progress>? progress,
        System.Collections.Generic.List<string> otherLines, CancellationToken ct)
    {
        int total = 0, done = 0;
        string? line;
        while ((line = await stderr.ReadLineAsync(ct)) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("TOTAL:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(trimmed[6..].Trim(), out total);
                progress?.Report(new Progress(0, total, total == 0 ? "No FITS files found." : $"0 of {total}…"));
            }
            else if (trimmed.StartsWith("OK:") || trimmed.StartsWith("SKIP:") || trimmed.StartsWith("FAILFILE:"))
            {
                done++;
                progress?.Report(new Progress(done, total, trimmed));
                SessionLogService.Write($"[Debayer] {trimmed}");
            }
            else
            {
                otherLines.Add(line.TrimEnd());
            }
        }
    }

    // ── Python resolution — mirrors PlateSolveService's identical private helpers ──
    private static string? DerivePythonExe(string exoticExePath)
    {
        if (string.IsNullOrEmpty(exoticExePath)) return null;
        var directPython = NormalizePythonExe(exoticExePath);
        if (directPython is not null) return directPython;
        var scriptsDir = Path.GetDirectoryName(exoticExePath);
        if (scriptsDir is null) return null;
        var envDir = Path.GetDirectoryName(scriptsDir);
        if (envDir is null) return null;
        var python = Path.Combine(envDir, "python.exe");
        return File.Exists(python) ? python : null;
    }

    private static string? NormalizePythonExe(string pythonExePath)
    {
        if (string.IsNullOrWhiteSpace(pythonExePath)) return null;
        return File.Exists(pythonExePath) && ExoticRuntimeService.LooksLikePython(pythonExePath)
            ? pythonExePath
            : null;
    }
}
