using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Archive tab (VariLab #149, TransitLab #100): one observing night per call. Every FITS frame in the source
/// folder goes into one zip (.fz stored as is, other FITS compressed); every other file (results, reports,
/// uploads) is copied beside the zip as plain files, keeping its folders. Everything is verified (size and
/// SHA-256) before the zip gets its final name, and a manifest lists it all. Deleting the originals is a
/// separate step the caller runs only after asking.
/// This file is shared with TransitLab: it has no app-specific dependencies (it reads the FITS headers it
/// needs, .fz included, itself). Only the namespace line differs between the two copies.
/// </summary>
public static class ArchiveService
{
    public static readonly string[] FrameExtensions = [".fits", ".fit", ".fts", ".fz"];

    public static bool IsFrame(string path) =>
        FrameExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>What a night folder holds, and the names worked out from its frames.</summary>
    public sealed class NightScan
    {
        public string Source = "";
        public List<string> Frames = [];
        public List<string> Others = [];
        public long FrameBytes, OtherBytes;
        public string? Target;            // most common OBJECT, else null
        public bool MixedTargets;         // the frames name more than one OBJECT
        public List<string> TargetNames = [];
        public string? Night;             // yyyy-MM-dd evening date from the earliest DATE-OBS, else null
        public List<string> Filters = [];
        public string ParentName = "";    // the source folder's parent (often the target)
        public string FolderName = "";
        public string? Error;
    }

    /// <summary>Lists the folder and reads OBJECT / DATE-OBS / FILTER from a sample of frames (the first frame of
    /// every folder holding frames, plus up to 40 spread through the rest), so it stays quick on a big night.</summary>
    public static NightScan Scan(string source, CancellationToken ct = default)
    {
        var s = new NightScan { Source = source };
        try
        {
            var trimmed = source.Trim().TrimEnd('\\', '/');
            s.FolderName = Path.GetFileName(trimmed);
            s.ParentName = Path.GetFileName(Path.GetDirectoryName(trimmed) ?? "") ?? "";
            if (!Directory.Exists(trimmed)) { s.Error = "folder not found"; return s; }
            foreach (var f in Directory.EnumerateFiles(trimmed, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                long len = new FileInfo(f).Length;
                if (IsFrame(f)) { s.Frames.Add(f); s.FrameBytes += len; }
                else { s.Others.Add(f); s.OtherBytes += len; }
            }
            s.Frames.Sort(StringComparer.OrdinalIgnoreCase);
            s.Others.Sort(StringComparer.OrdinalIgnoreCase);

            var sample = s.Frames.GroupBy(f => Path.GetDirectoryName(f) ?? "").Select(g => g.First()).ToList();
            int step = Math.Max(1, s.Frames.Count / 40);
            for (int i = 0; i < s.Frames.Count; i += step) sample.Add(s.Frames[i]);
            sample = sample.Distinct().ToList();

            var objects = new List<string>();
            var filters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DateTime? earliest = null;
            foreach (var f in sample)
            {
                ct.ThrowIfCancellationRequested();
                var h = ReadHeader(f);
                if (h.TryGetValue("OBJECT", out var o) && o.Length > 0) objects.Add(o);
                if (h.TryGetValue("FILTER", out var fl) && fl.Length > 0) filters.Add(fl);
                if (h.TryGetValue("DATE-OBS", out var d) &&
                    DateTime.TryParse(d, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                    if (earliest is null || dt < earliest) earliest = dt;
            }
            var byName = objects.GroupBy(o => o, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ToList();
            s.TargetNames = byName.Select(g => g.Key).ToList();
            s.Target = byName.FirstOrDefault()?.Key;
            s.MixedTargets = byName.Count > 1;
            // the evening date: UT shifted back 12 h, as VariLab names its results folders
            if (earliest is { } e) s.Night = e.AddHours(-12).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            s.Filters = filters.OrderBy(FilterOrder).ThenBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { s.Error = ex.Message; }
        return s;
    }

    private static int FilterOrder(string f) => f.ToUpperInvariant() switch
    {
        "B" => 0, "SG" => 1, "V" => 2, "R" => 3, "SR" => 4, "I" => 5, "SI" => 6, "SZ" => 7, "L" => 8, _ => 9,
    };

    /// <summary>The night folder name a date-only folder name stands for, when no frame has a DATE-OBS
    /// (e.g. "12_20_2026" or "2026-12-20"): returned as yyyy-MM-dd, as written (folder names may be morning dates).</summary>
    public static string? DateFromFolderName(string name)
    {
        string[] fmts = ["MM_dd_yyyy", "M_d_yyyy", "MM-dd-yyyy", "M-d-yyyy", "yyyy-MM-dd", "yyyy_MM_dd", "yyyyMMdd"];
        return DateTime.TryParseExact(name.Trim(), fmts, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
    }

    // ── naming ─────────────────────────────────────────────────────────────────────────

    public const string DefaultPattern = "{Target}_{Date}";
    public static readonly string[] Tokens = ["{Target}", "{Date}", "{Filters}", "{Frames}", "{Folder}", "{Today}"];

    /// <summary>The archive name from the pattern; characters not allowed in a file name become "_".</summary>
    public static string BuildName(string pattern, string target, string night, IReadOnlyList<string> filters, int frames, string folder)
    {
        if (string.IsNullOrWhiteSpace(pattern)) pattern = DefaultPattern;
        var name = pattern
            .Replace("{Target}", target, StringComparison.OrdinalIgnoreCase)
            .Replace("{Date}", night, StringComparison.OrdinalIgnoreCase)
            .Replace("{Night}", night, StringComparison.OrdinalIgnoreCase)   // the token's earlier name
            .Replace("{Filters}", string.Join("-", filters), StringComparison.OrdinalIgnoreCase)
            .Replace("{Frames}", frames.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{Folder}", folder, StringComparison.OrdinalIgnoreCase)
            .Replace("{Today}", DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
        var bad = Path.GetInvalidFileNameChars();
        name = string.Concat(name.Select(c => bad.Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        return name.Length == 0 ? "archive" : name;
    }

    // ── archiving ──────────────────────────────────────────────────────────────────────

    public sealed record Result(bool Ok, string ArchiveDir, string? ZipPath, int Frames, int Others, long Bytes,
                                List<string> ArchivedFiles, string Message);

    /// <summary>
    /// Archives one night: zip of the frames (as <c>.partial</c> until verified), the other files copied, a manifest.
    /// <paramref name="archiveDir"/> is the night's own folder (Archive folder \ Name); it must not exist yet or be
    /// empty of a previous archive (the caller asks Replace / _2 / Skip first). On failure or cancel the partial zip
    /// and anything copied are removed, and the source is never touched.
    /// </summary>
    public static async Task<Result> ArchiveAsync(NightScan scan, string archiveDir, string name, string target, string night,
        string appName, IProgress<(string Step, double Fraction)>? progress, CancellationToken ct)
    {
        var src = scan.Source.Trim().TrimEnd('\\', '/');
        string zipFinal = Path.Combine(archiveDir, name + "_frames.zip");
        string zipPartial = zipFinal + ".partial";
        var copied = new List<string>();
        bool createdDir = !Directory.Exists(archiveDir);
        long total = scan.FrameBytes + scan.OtherBytes, done = 0;
        void Report(string step, long add = 0) { done += add; progress?.Report((step, total > 0 ? (double)done / total : 0)); }
        var manifest = new StringBuilder();
        try
        {
            Directory.CreateDirectory(archiveDir);
            if (File.Exists(zipPartial)) File.Delete(zipPartial);
            var hashes = new Dictionary<string, (long Len, string Sha)>(StringComparer.OrdinalIgnoreCase);

            // 1. frames → zip (hash while reading)
            if (scan.Frames.Count > 0)
            {
                await using (var fs = new FileStream(zipPartial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20, useAsync: true))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
                {
                    int k = 0;
                    foreach (var f in scan.Frames)
                    {
                        ct.ThrowIfCancellationRequested();
                        k++;
                        var rel = Rel(src, f);
                        var level = f.EndsWith(".fz", StringComparison.OrdinalIgnoreCase) ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
                        if (!File.Exists(f)) throw new FileNotFoundException($"{rel} disappeared from the source folder during the archive", f);
                        var entry = zip.CreateEntry(rel.Replace('\\', '/'), level);
                        // a zip can't hold dates before 1980 (a camera with an unset clock): keep the zip's own default then
                        var mtime = File.GetLastWriteTime(f);
                        if (mtime.Year >= 1980 && mtime.Year <= 2107) entry.LastWriteTime = mtime;
                        using var sha = SHA256.Create();
                        long len = 0;
                        await using (var input = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                        await using (var output = entry.Open())
                        {
                            var buf = new byte[1 << 20];
                            int n;
                            while ((n = await input.ReadAsync(buf, ct)) > 0)
                            {
                                sha.TransformBlock(buf, 0, n, null, 0);
                                await output.WriteAsync(buf.AsMemory(0, n), ct);
                                len += n;
                            }
                            sha.TransformFinalBlock([], 0, 0);
                        }
                        hashes[rel] = (len, Convert.ToHexString(sha.Hash!));
                        Report($"Zipping frame {k} of {scan.Frames.Count}", len);
                    }
                }

                // 2. verify the zip: every entry's size and SHA-256 against the original
                done = 0;
                using (var zip = ZipFile.OpenRead(zipPartial))
                {
                    var entries = zip.Entries.ToDictionary(e => e.FullName.Replace('/', '\\'), StringComparer.OrdinalIgnoreCase);
                    if (entries.Count != scan.Frames.Count)
                        throw new InvalidDataException($"the zip holds {entries.Count} frames, expected {scan.Frames.Count}");
                    int k = 0;
                    foreach (var (rel, want) in hashes)
                    {
                        ct.ThrowIfCancellationRequested();
                        k++;
                        if (!entries.TryGetValue(rel, out var e)) throw new InvalidDataException($"{rel} is missing from the zip");
                        if (e.Length != want.Len) throw new InvalidDataException($"{rel}: {e.Length} bytes in the zip, {want.Len} in the original");
                        string got;
                        await using (var es = e.Open()) got = Convert.ToHexString(await SHA256.HashDataAsync(es, ct));
                        if (got != want.Sha) throw new InvalidDataException($"{rel}: the copy in the zip differs from the original (checksum)");
                        Report($"Verifying frame {k} of {hashes.Count}", want.Len);
                    }
                }
            }

            // 3. other files → copied beside the zip, each checked
            int j = 0;
            foreach (var f in scan.Others)
            {
                ct.ThrowIfCancellationRequested();
                j++;
                var rel = Rel(src, f);
                var dest = Path.Combine(archiveDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                string shaSrc;
                await using (var input = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                await using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                using (var sha = SHA256.Create())
                {
                    var buf = new byte[1 << 20];
                    int n;
                    while ((n = await input.ReadAsync(buf, ct)) > 0)
                    {
                        sha.TransformBlock(buf, 0, n, null, 0);
                        await output.WriteAsync(buf.AsMemory(0, n), ct);
                    }
                    sha.TransformFinalBlock([], 0, 0);
                    shaSrc = Convert.ToHexString(sha.Hash!);
                }
                copied.Add(dest);
                File.SetLastWriteTime(dest, File.GetLastWriteTime(f));
                string shaDest;
                await using (var check = new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                    shaDest = Convert.ToHexString(await SHA256.HashDataAsync(check, ct));
                long len = new FileInfo(f).Length;
                if (shaDest != shaSrc || new FileInfo(dest).Length != len) throw new InvalidDataException($"{rel}: the copy differs from the original (checksum)");
                hashes[rel] = (len, shaSrc);
                Report($"Copying file {j} of {scan.Others.Count}", len);
            }

            // 4. manifest, then the zip's final name
            var inv = CultureInfo.InvariantCulture;
            manifest.AppendLine($"# Archive manifest — {name}");
            manifest.AppendLine($"# Created {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", inv)} by {appName}");
            manifest.AppendLine($"# Source: {src}");
            manifest.AppendLine($"# Target: {target}");
            manifest.AppendLine($"# Date (evening): {night}");
            manifest.AppendLine($"# Frames: {scan.Frames.Count} in {Path.GetFileName(zipFinal)} (verified: size and SHA-256 of every frame)");
            manifest.AppendLine($"# Other files: {scan.Others.Count}, copied beside the zip (verified the same way)");
            manifest.AppendLine("Where,Path,Bytes,SHA256");
            foreach (var f in scan.Frames) { var r = Rel(src, f); manifest.AppendLine($"zip,{Csv(r)},{hashes[r].Len.ToString(inv)},{hashes[r].Sha}"); }
            foreach (var f in scan.Others) { var r = Rel(src, f); manifest.AppendLine($"copy,{Csv(r)},{hashes[r].Len.ToString(inv)},{hashes[r].Sha}"); }
            File.WriteAllText(Path.Combine(archiveDir, "archive_manifest.txt"), manifest.ToString());
            if (scan.Frames.Count > 0)
            {
                if (File.Exists(zipFinal)) File.Delete(zipFinal);
                File.Move(zipPartial, zipFinal);
            }
            var archived = scan.Frames.Concat(scan.Others).ToList();
            return new Result(true, archiveDir, scan.Frames.Count > 0 ? zipFinal : null, scan.Frames.Count, scan.Others.Count, total, archived,
                $"archived {scan.Frames.Count} frame(s) and {scan.Others.Count} other file(s), {FormatBytes(total)}, verified");
        }
        catch (Exception ex)
        {
            // clean up: never leave a half archive behind; the source is never touched here
            try { if (File.Exists(zipPartial)) File.Delete(zipPartial); } catch { }
            foreach (var c in copied) try { File.Delete(c); } catch { }
            try { var mf = Path.Combine(archiveDir, "archive_manifest.txt"); if (!File.Exists(zipFinal) && File.Exists(mf)) File.Delete(mf); } catch { }
            try { if (createdDir) DeleteEmptyDirs(archiveDir, removeRoot: true); } catch { }
            return new Result(false, archiveDir, null, 0, 0, 0, [], ex is OperationCanceledException ? "cancelled; nothing was kept and the originals are untouched" : ex.Message);
        }
    }

    /// <summary>Deletes exactly the archived files (not files that appeared later), then empty folders.
    /// Returns (deleted, kept-because-new, failed) counts.</summary>
    public static (int Deleted, int Kept, int Failed) DeleteOriginals(string source, IReadOnlyCollection<string> archivedFiles)
    {
        int del = 0, failed = 0;
        foreach (var f in archivedFiles)
        {
            try { if (File.Exists(f)) { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); del++; } }
            catch { failed++; }
        }
        var src = source.Trim().TrimEnd('\\', '/');
        int kept = Directory.Exists(src) ? Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories).Count() : 0;
        try { DeleteEmptyDirs(src, removeRoot: true); } catch { }
        return (del, kept, failed);
    }

    private static void DeleteEmptyDirs(string dir, bool removeRoot)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var d in Directory.GetDirectories(dir)) DeleteEmptyDirs(d, true);
        if (removeRoot && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
    }

    private static string Rel(string root, string path) => Path.GetRelativePath(root, path);
    private static string Csv(string s) => s.IndexOfAny([',', '"']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    /// <summary>
    /// The archive already made from this source folder: the name of the folder inside archiveRoot whose
    /// archive_manifest.txt has "# Source: &lt;source&gt;" (the manifest is written only after a verified archive); null when none.
    /// </summary>
    public static string? FindArchived(string source, string archiveRoot)
    {
        try
        {
            if (source.Trim().Length == 0 || archiveRoot.Trim().Length == 0 || !Directory.Exists(archiveRoot.Trim())) return null;
            string src = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Trim()));
            foreach (var dir in Directory.EnumerateDirectories(archiveRoot.Trim()))
            {
                var mf = Path.Combine(dir, "archive_manifest.txt");
                if (!File.Exists(mf)) continue;
                foreach (var line in File.ReadLines(mf).Take(8))
                {
                    if (!line.StartsWith("# Source: ", StringComparison.Ordinal)) continue;
                    string s = Path.TrimEndingDirectorySeparator(line["# Source: ".Length..].Trim());
                    string name = Path.GetFileName(dir);
                    if (string.Equals(s, src, StringComparison.OrdinalIgnoreCase)) return name;
                    break;
                }
            }
        }
        catch { }
        return null;
    }

    public static string FormatBytes(long b) =>
        b >= 1L << 30 ? $"{b / (double)(1L << 30):0.00} GB" : b >= 1L << 20 ? $"{b / (double)(1L << 20):0.0} MB" : $"{b / 1024.0:0} KB";

    // ── FITS header (own minimal reader, so this file has no app dependencies) ───────────

    /// <summary>Keyword → value (strings unquoted) from the primary header, and for a compressed .fz file (or any
    /// file whose primary HDU has no image) also from the first extension, where NINA/fpack put OBJECT etc.</summary>
    public static Dictionary<string, string> ReadHeader(string path)
    {
        var res = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            for (int hdu = 0; hdu < 2; hdu++)
            {
                var block = new byte[2880];
                bool end = false;
                long naxisProduct = 1; int bitpix = 0, naxis = 0; long pcount = 0, gcount = 1;
                var axes = new Dictionary<int, long>();
                while (!end)
                {
                    if (fs.Read(block, 0, 2880) < 2880) return res;
                    for (int i = 0; i < 36; i++)
                    {
                        var card = Encoding.ASCII.GetString(block, i * 80, 80);
                        var key = card[..8].Trim();
                        if (key == "END") { end = true; break; }
                        if (card.Length < 10 || card[8] != '=') continue;
                        var val = ParseValue(card[10..]);
                        // the extension (where .fz files keep them) wins for the keywords we use
                        if (!res.ContainsKey(key) || (hdu > 0 && key is "OBJECT" or "DATE-OBS" or "FILTER")) res[key] = val;
                        if (key == "BITPIX") int.TryParse(val, out bitpix);
                        else if (key == "NAXIS") int.TryParse(val, out naxis);
                        else if (key.StartsWith("NAXIS") && int.TryParse(key[5..], out var ax) && long.TryParse(val, out var n)) axes[ax] = n;
                        else if (key == "PCOUNT") long.TryParse(val, out pcount);
                        else if (key == "GCOUNT") long.TryParse(val, out gcount);
                    }
                }
                bool haveTarget = res.ContainsKey("OBJECT") && res.ContainsKey("DATE-OBS");
                if (hdu == 0 && (naxis > 0 || haveTarget)) return res;   // an ordinary image: done
                if (hdu > 0) return res;
                // skip the primary data (normally none for .fz) and read the first extension's header
                for (int a = 1; a <= naxis; a++) naxisProduct *= axes.TryGetValue(a, out var v) ? v : 0;
                long dataBytes = naxis == 0 ? 0 : Math.Abs(bitpix) / 8 * gcount * (pcount + naxisProduct);
                long pad = (dataBytes + 2879) / 2880 * 2880;
                fs.Seek(pad, SeekOrigin.Current);
            }
        }
        catch { }
        return res;
    }

    private static string ParseValue(string v)
    {
        v = v.Trim();
        if (v.StartsWith('\''))
        {
            var sb = new StringBuilder();
            for (int i = 1; i < v.Length; i++)
            {
                if (v[i] == '\'') { if (i + 1 < v.Length && v[i + 1] == '\'') { sb.Append('\''); i++; continue; } break; }
                sb.Append(v[i]);
            }
            return sb.ToString().Trim();
        }
        int slash = v.IndexOf('/');
        return (slash >= 0 ? v[..slash] : v).Trim();
    }
}
