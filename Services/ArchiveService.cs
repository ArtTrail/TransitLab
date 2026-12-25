using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Archive tab (VariLab #149, TransitLab #100): one observing night per call. Every FITS frame in the source
/// folder goes into one zip (.fz stored as is, other FITS compressed); every other file (results, reports,
/// uploads) is copied beside the zip as plain files, keeping its folders. Everything is verified (size and
/// SHA-256) before the archive gets its final name, and a manifest lists it all. Replacing an archive that is
/// already there is up to the caller, who asks first. The originals are never deleted: the caller renames the
/// source folder ARCHIVED_<name> (MarkArchivedAsync), and the user deletes it when ready.
/// This file is shared with VariLab: it has no app-specific dependencies (it reads the FITS headers it
/// needs, .fz included, itself), so only the namespace line needs to differ. A change here belongs in both copies.
/// </summary>
public static class ArchiveService
{
    public static readonly string[] FrameExtensions = [".fits", ".fit", ".fts", ".fz"];

    public static bool IsFrame(string path) =>
        FrameExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>An archive's list of files. A folder without one isn't an archive.</summary>
    public const string ManifestName = "archive_manifest.txt";
    public const string NestedMessage = "the archive folder can't be inside the source folder (or the other way round)";

    // ── folders ────────────────────────────────────────────────────────────────────────

    /// <summary>The full path without a separator at the end, except a drive's own ("E:" alone would mean the
    /// program's current folder there).</summary>
    public static string FullPath(string path)
    {
        path = path.Trim();
        if (OperatingSystem.IsWindows() && path.EndsWith(':')) path += '\\';
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    /// <summary>Capitals make a difference in a path on Linux only.</summary>
    public static readonly StringComparer PathNames = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>Whether a path is this folder or something in it (both as FullPath gives them).</summary>
    public static bool IsInside(string path, string folder)
    {
        static string Sep(string p) => Path.EndsInDirectorySeparator(p) ? p : p + Path.DirectorySeparatorChar;
        string inner = Sep(path), outer = Sep(folder);
        return inner.Length >= outer.Length && PathNames.Equals(inner[..outer.Length], outer);
    }

    /// <summary>Whether two folders are one place reached by two paths (a link, a mapped drive): a file made
    /// in one turns up in the other. With <paramref name="orIn"/>, also whether b is somewhere in a. False
    /// when no file can be made there; then nothing can be deleted there either.</summary>
    public static bool SamePlace(string a, string b, bool orIn = false)
    {
        if (PathNames.Equals(a, b) || orIn && IsInside(b, a)) return true;
        var name = $"{Guid.NewGuid():N}.tmp";
        try
        {
            using var mark = new FileStream(Path.Combine(a, name), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            for (string? d = b; d is not null; d = orIn ? Path.GetDirectoryName(d) : null)
                if (File.Exists(Path.Combine(d, name))) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>The folder and every folder below it. A linked folder (junction or symlink) is never entered,
    /// because what is in it belongs somewhere else (OneDrive's online-only folders are not links); nor are
    /// the ones Windows keeps at a drive's root.</summary>
    private static IEnumerable<string> FoldersIn(string dir, List<string>? links = null)
    {
        yield return dir;
        foreach (var d in Directory.EnumerateDirectories(dir))
            if (new DirectoryInfo(d).LinkTarget is not null) links?.Add(d);
            else if (Path.GetFileName(d) is not ("System Volume Information" or "$RECYCLE.BIN"))
                foreach (var sub in FoldersIn(d, links)) yield return sub;
    }

    private static IEnumerable<string> FilesIn(string dir, List<string>? links = null) =>
        FoldersIn(dir, links).SelectMany(d => Directory.EnumerateFiles(d));

    /// <summary>Whether this is a link to a file that is gone.</summary>
    private static bool LeadsNowhere(FileInfo f)
    {
        try { return f.LinkTarget is not null && f.ResolveLinkTarget(true) is not { Exists: true }; }
        catch (IOException) { return true; }   // links that lead to each other
    }

    /// <summary>What a night folder holds, and the names worked out from its frames.</summary>
    public sealed class NightScan
    {
        public string Source = "";
        public List<string> Frames = [];
        public List<string> Others = [];
        // linked folders in it, and links to files that are gone: left out of the archive, and never emptied
        public List<string> Links = [];
        public bool Gone;                 // the folder isn't there, or no file is left in it
        public long FrameBytes, OtherBytes;
        public string? Target;            // most common OBJECT, else null
        public bool MixedTargets;         // the frames name more than one OBJECT
        public List<string> TargetNames = [];
        public string? Night;             // yyyy-MM-dd evening date from the earliest DATE-OBS, else null
        public List<string> Nights = [];  // every evening date the frames were taken on
        public string? NightDoubt;        // why Night could be a day off, else null
        public List<string> Filters = [];
        public string ParentName = "";    // the source folder's parent (often the target)
        public string FolderName = "";
        public string? Error;
    }

    /// <summary>Lists the folder and reads OBJECT / DATE-OBS / FILTER from a sample of frames (the first
    /// and last frame of every folder holding frames, plus others until 40 lights are read), so it stays
    /// quick on a big night.</summary>
    public static NightScan Scan(string source, CancellationToken ct = default)
    {
        var s = new NightScan { Source = source };
        try
        {
            var trimmed = FullPath(source);
            s.FolderName = Path.GetFileName(trimmed);
            s.ParentName = Path.GetFileName(Path.GetDirectoryName(trimmed) ?? "") ?? "";
            if (!Directory.Exists(trimmed)) { s.Gone = true; s.Error = "folder not found"; return s; }
            foreach (var f in FilesIn(trimmed, s.Links))
            {
                ct.ThrowIfCancellationRequested();
                var info = new FileInfo(f);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) && LeadsNowhere(info)) { s.Links.Add(f); continue; }
                long len = info.Length;
                if (IsFrame(f)) { s.Frames.Add(f); s.FrameBytes += len; }
                else { s.Others.Add(f); s.OtherBytes += len; }
            }
            s.Gone = s.Frames.Count + s.Others.Count == 0;
            s.Frames.Sort(StringComparer.OrdinalIgnoreCase);
            s.Others.Sort(StringComparer.OrdinalIgnoreCase);

            // The names come from the lights. Darks, flats and the like are often from another night, so they
            // only count when there is nothing else. Rank 0 is a light, 1 a frame that only its folder's name
            // calls a dark (or flat, ...), 2 one that its own header does.
            var read = new List<(int Rank, Dictionary<string, string> Header)>();
            foreach (bool named in new[] { false, true })   // folders called Darks, Flats, ... are read last, if at all
            {
                var frames = s.Frames.Where(f => CalibrationFolder.IsMatch(Rel(trimmed, Path.GetDirectoryName(f)!)) == named).ToArray();
                var ends = frames.GroupBy(f => Path.GetDirectoryName(f)).SelectMany(g => new[] { g.First(), g.Last() }).Distinct().ToList();
                new Random(1).Shuffle(frames);   // so the lights turn up wherever they are; the same order every time
                int n = 0;
                foreach (var f in ends.Concat(frames).Distinct())
                {
                    ct.ThrowIfCancellationRequested();
                    if (++n > ends.Count && read.Count(x => x.Rank < 2) >= 40) break;
                    var h = ReadHeader(f);
                    read.Add((IsCalibration(h) ? 2 : named ? 1 : 0, h));
                }
                if (read.Any(x => x.Rank == 0)) break;
            }

            int best = read.Count == 0 ? 0 : read.Min(x => x.Rank);
            var objects = new List<string>();
            var filters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var times = new List<DateTime>();
            (double Degrees, bool Sure) site = default;
            foreach (var (_, h) in read.Where(x => x.Rank == best))
            {
                if (h.TryGetValue("OBJECT", out var o) && o.Length > 0) objects.Add(o);
                if (h.TryGetValue("FILTER", out var fl) && fl.Length > 0) filters.Add(fl);
                if (TimeUt(h) is { } t) times.Add(t);
                if (site.Degrees == 0) site = Longitude(h);
            }
            var byName = objects.GroupBy(o => o, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ToList();
            s.TargetNames = byName.Select(g => g.Key).ToList();
            s.Target = byName.FirstOrDefault()?.Key;
            s.MixedTargets = byName.Count > 1;
            if (times.Count > 0) SetNight(s, times, site.Degrees, site.Sure);
            s.Filters = filters.OrderBy(FilterOrder).ThenBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (OperationCanceledException) { throw; }
        // a link to a folder that is gone
        catch (DirectoryNotFoundException) when (s.Frames.Count + s.Others.Count == 0) { s.Gone = true; s.Error = "folder not found"; }
        catch (Exception ex) { s.Error = ex.Message; }
        return s;
    }

    /// <summary>How many hours this PC's clock is ahead of UT. (The tests set their own.)</summary>
    public static Func<DateTime, double> PcOffset = ut => TimeZoneInfo.Local.GetUtcOffset(DateTime.SpecifyKind(ut, DateTimeKind.Utc)).TotalHours;

    /// <summary>
    /// The evening date where the telescope is: UT + longitude/15 h - 12 h, so a whole night keeps one date.
    /// East is positive in FITS headers, but some programs count westwards, so without an E or W
    /// (<paramref name="sure"/>) the sign that puts more frames between 15 h and 9 h local time is used. When
    /// none is, or there is no longitude, the date is UT - 12 h, which changes in the middle of the night
    /// around the Pacific. This PC's own place decides nothing, because many frames come from telescopes far
    /// away; it only shows when the date should be looked at.
    /// </summary>
    private static void SetNight(NightScan s, List<DateTime> times, double longitude, bool sure)
    {
        times.Sort();
        int AtNight(double hours) => times.Count(t => t.AddHours(hours).Hour is >= 15 or < 9);
        List<string> Dates(double hours) => times.Select(t => t.AddHours(hours - 12).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Distinct().ToList();
        double east = longitude / 15, pc = PcOffset(times[0]);
        if (!sure && AtNight(-east) > AtNight(east)) east = -east;
        bool known = longitude != 0 && AtNight(east) > 0;
        if (!known) east = 0;
        s.Nights = Dates(east);
        s.Night = s.Nights[0];
        if (times.All(t => t.TimeOfDay == TimeSpan.Zero)) s.NightDoubt = "the frames give a date but no time";
        else if (known)
        {
            string other = Dates(-east)[0];
            if (!sure && other != s.Night && AtNight(-east) == AtNight(east) && Math.Abs(-east - pc) <= 4 && Math.Abs(east - pc) > 4)
                s.NightDoubt = $"it is {other} if these headers count the site's longitude westwards, which would fit this PC's time zone";
        }
        // the telescope isn't here, if it is day here
        else if (times[0].Hour is >= 6 and < 12 || times[0].AddHours(pc).Hour is >= 7 and < 17 || Dates(pc)[0] != s.Night)
            s.NightDoubt = "the frames don't say where they were taken (no usable site longitude)";
        if (!known && times[^1] - times[0] < TimeSpan.FromHours(16)) s.Nights = [s.Night];   // one night, on whichever side of 12 h UT
    }

    /// <summary>When the frame was taken, in UT: DATE-OBS, with TIME-OBS or UT-OBS when it is only a date.</summary>
    private static DateTime? TimeUt(Dictionary<string, string> h)
    {
        if (!h.TryGetValue("DATE-OBS", out var d)) return null;
        if (!d.Contains(':') && new[] { "TIME-OBS", "UT-OBS" }.Select(k => h.GetValueOrDefault(k, "")).FirstOrDefault(t => t.Contains(':')) is { } time)
            d = time.IndexOf(':') > 2 ? time : d + " " + time;   // UT-OBS may hold the date as well
        return DateTime.TryParse(d, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
               && dt.Year > 1 ? dt : null;
    }

    private static readonly string[] LongitudeKeys = ["SITELONG", "SITELON", "LONGITUD", "LONGITUDE", "LON", "OBSLONG", "LONG-OBS"];

    /// <summary>The site's longitude, -180 to 180, from decimal degrees or degrees, minutes and seconds; 0
    /// when the header has none. Sure: it says E or W, so its sign is certain.</summary>
    private static (double Degrees, bool Sure) Longitude(Dictionary<string, string> h)
    {
        foreach (var key in LongitudeKeys)
        {
            if (!h.TryGetValue(key, out var v)) continue;
            if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var deg))
            {
                deg = Regex.Matches(v, @"\d+(\.\d+)?").Take(3).Select((m, i) => double.Parse(m.Value, CultureInfo.InvariantCulture) / Math.Pow(60, i)).Sum();
                if (v.StartsWith('-') || v.Contains('W', StringComparison.OrdinalIgnoreCase)) deg = -deg;
            }
            if (Math.Abs(deg) is > 0 and <= 360)
                return (Math.IEEERemainder(deg, 360), Regex.IsMatch(v, "(?<![a-z])(E|W|East|West)(?![a-z])", RegexOptions.IgnoreCase));
        }
        return default;
    }

    /// <summary>Whether a frame's header calls it a dark, flat, bias or the like: in the frame type (three
    /// programs, three keywords) or in OBJECT.</summary>
    private static bool IsCalibration(Dictionary<string, string> h) =>
        new[] { "IMAGETYP", "OBSTYPE", "FRAME" }.Any(k => Regex.IsMatch(h.GetValueOrDefault(k, ""), "dark|flat|bias|offset|zero", RegexOptions.IgnoreCase))
        || Regex.IsMatch(h.GetValueOrDefault("OBJECT", ""), "^(dark|flat|bias|offset)", RegexOptions.IgnoreCase);

    /// <summary>A folder of calibration frames by its name: Darks, Flat_V, MasterBias, DarkFlats; not
    /// Reduced_flatfielded.</summary>
    private static readonly Regex CalibrationFolder =
        new("(?<![a-z])(master)?[ _-]?(darks?|flats?|bias(es)?|offsets?|zeros?)+[ _-]?(frames?|fields?|library)?(?![a-z])", RegexOptions.IgnoreCase);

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

    /// <summary>The first free name after this one: name_2, name_3, ...</summary>
    public static string NextFree(string root, string name)
    {
        for (int n = 2; ; n++)
        {
            var c = Path.Combine(root, $"{name}_{n}");
            if (!Path.Exists(c) && !Directory.Exists(c + ".replaced")) return $"{name}_{n}";
        }
    }

    // ── archiving ──────────────────────────────────────────────────────────────────────

    /// <summary>A file as it was right before it was read. It may only be deleted later while it
    /// still is the same.</summary>
    public sealed record ArchivedFile(string Path, long Bytes, DateTime Written)
    {
        public static ArchivedFile Of(string path) { var f = new FileInfo(path); return new(path, f.Length, f.LastWriteTimeUtc); }
    }

    /// <summary>Note: what the user should know about a finished archive (it got another name, the
    /// old one is partly there), or empty. Holds and Manifest: the archive's own files and its list,
    /// for IsStillThere.</summary>
    public sealed record Result(bool Ok, string ArchiveDir, string? ZipPath, int Frames, int Others, long Bytes,
                                List<ArchivedFile> ArchivedFiles, string Message, string Note = "", List<ArchivedFile>? Holds = null, string Manifest = "");

    /// <summary>Whether an archive is still as its run left it. Asked right before the source folder is renamed
    /// ARCHIVED_: another row may have replaced it, or somebody may have tidied up or corrected a file in it.</summary>
    public static bool IsStillThere(Result r)
    {
        try
        {
            return r.Holds is { } files && File.ReadAllText(Path.Combine(r.ArchiveDir, ManifestName)) == r.Manifest
                   && files.Select(f => (Was: f, Is: ArchivedFile.Of(f.Path))).All(f => f.Is.Bytes == f.Was.Bytes && SameDate(f.Is.Written, f.Was.Written));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }

        // Some drives keep the date in whole seconds or hundredths of one, and round it after a while.
        static bool SameDate(DateTime now, DateTime was)
        {
            double s = (now - was).Duration().TotalSeconds;
            return s <= 0.01 || s <= 2 && now.Ticks % TimeSpan.TicksPerSecond == 0;
        }
    }

    /// <summary>
    /// Archives one night: zip of the frames, the other files copied, a manifest.
    /// <paramref name="archiveDir"/> is the night's own folder (Archive folder \ Name).
    /// Everything is made and verified in a working folder beside it, Name.partial, which only
    /// gets that name when it is complete. An archive that is already there is replaced only
    /// with <paramref name="replace"/> (what ExistingAsync found; the caller asks first), and
    /// only then. On failure or cancel the working folder is removed, and neither the source
    /// nor the archive that was there is touched.
    /// </summary>
    public static async Task<Result> ArchiveAsync(NightScan scan, string archiveDir, string name, string target, string night,
        string appName, IProgress<(string Step, double Fraction)>? progress, CancellationToken ct, Existing? replace = null)
    {
        var src = FullPath(scan.Source);
        archiveDir = FullPath(archiveDir);
        string root = Path.GetDirectoryName(archiveDir)!, work = archiveDir + ".partial", note = "";
        string zipName = name + "_frames.zip", zipPath = Path.Combine(work, zipName);
        FileStream? marker = null;
        bool ours = false;       // the working folder is this run's
        bool complete = false;   // it is a finished, checked archive that only needs its name
        var wrote = new List<ArchivedFile>();   // the files in it, each as it was when it was written
        var archived = new List<ArchivedFile>();
        long total = scan.FrameBytes + scan.OtherBytes, done = 0;
        void Report(string step, long add = 0) { done += add; progress?.Report((step, total > 0 ? (double)done / total : 0)); }
        var manifest = new StringBuilder();
        try
        {
            // two files that would end up as one in the archive: nothing is written
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestName };
            if (scan.Frames.Count > 0) taken.Add(zipName);
            var zipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var clash = scan.Others.Select(f => Rel(src, f)).FirstOrDefault(r => !taken.Add(r))
                        ?? scan.Frames.Select(f => Rel(src, f)).FirstOrDefault(r => !zipped.Add(EntryName(r)));
            if (clash is not null)
                throw new IOException(clash.Equals(ManifestName, StringComparison.OrdinalIgnoreCase)
                    ? $"the folder holds an {ManifestName}, so it is an archive already: copy the whole folder instead, or rename that file first"
                    : $"{clash} would overwrite another file of that name in the archive (capitals make no difference): rename it in the source folder first");

            // A marker file beside the working folder shows that a run made it. It stays open, so no other
            // window takes the folder for a leftover; it comes first, so that of two windows that start
            // together at least one gives up. If it also turns up in or around the source folder, both are
            // the same place reached by two paths (a mapped drive, a link).
            Directory.CreateDirectory(root);
            string mark = $".{Guid.NewGuid().ToString("N")[..8]}.tmp";
            marker = new FileStream(work + mark, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var stopped = Markers(work, mark);
            for (var d = src; d is not null; d = Path.GetDirectoryName(d))
                if ((d == src ? FoldersIn(d) : [d]).Any(x => File.Exists(Path.Combine(x, Path.GetFileName(work) + mark)))) throw new IOException(NestedMessage);
            if (File.Exists(archiveDir)) throw new IOException($"a file called {archiveDir} is in the way: rename or move it first");
            if (replace is null && Directory.Exists(archiveDir) && Directory.EnumerateFileSystemEntries(archiveDir).Any())
                throw new IOException($"{archiveDir} already exists");
            if (Directory.Exists(work)) Report("Looking through what a stopped run left behind");
            await RemoveLeftoverAsync(work, stopped, scan, ct);
            ours = true;
            Directory.CreateDirectory(work);
            var hashes = new Dictionary<string, (long Len, string Sha)>(StringComparer.OrdinalIgnoreCase);

            // 1. frames → zip (hash while reading)
            if (scan.Frames.Count > 0)
            {
                wrote.Add(new ArchivedFile(zipPath, -1, default));
                await using var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20, useAsync: true);
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8))
                {
                    int k = 0;
                    foreach (var f in scan.Frames)
                    {
                        ct.ThrowIfCancellationRequested();
                        k++;
                        var rel = Rel(src, f);
                        var level = f.EndsWith(".fz", StringComparison.OrdinalIgnoreCase) ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
                        if (!File.Exists(f)) throw new FileNotFoundException($"{rel} disappeared from the source folder during the archive", f);
                        archived.Add(ArchivedFile.Of(f));
                        var entry = zip.CreateEntry(EntryName(rel), level);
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
                ToDisk(fs);
                await fs.DisposeAsync();
                wrote[^1] = ArchivedFile.Of(zipPath);

                // 2. verify the zip: every entry's size and SHA-256 against the original
                done = 0;
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    var entries = zip.Entries.ToDictionary(e => e.FullName, StringComparer.OrdinalIgnoreCase);
                    if (entries.Count != scan.Frames.Count)
                        throw new InvalidDataException($"the zip holds {entries.Count} frames, expected {scan.Frames.Count}");
                    int k = 0;
                    foreach (var (rel, want) in hashes)
                    {
                        ct.ThrowIfCancellationRequested();
                        k++;
                        if (!entries.TryGetValue(EntryName(rel), out var e)) throw new InvalidDataException($"{rel} is missing from the zip");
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
                var dest = Path.Combine(work, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (File.Exists(dest)) throw new IOException($"{rel} would overwrite another file in the archive, because Windows uses that name for it too: rename it in the source folder first");
                archived.Add(ArchivedFile.Of(f));
                wrote.Add(new ArchivedFile(dest, -1, default));
                string shaSrc;
                long len = 0;
                await using (var input = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                await using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                using (var sha = SHA256.Create())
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
                    shaSrc = Convert.ToHexString(sha.Hash!);
                    ToDisk(output);
                }
                File.SetLastWriteTime(dest, File.GetLastWriteTime(f));
                wrote[^1] = ArchivedFile.Of(dest);
                string shaDest;
                await using (var check = new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                    shaDest = Convert.ToHexString(await SHA256.HashDataAsync(check, ct));
                if (shaDest != shaSrc || new FileInfo(dest).Length != len) throw new InvalidDataException($"{rel}: the copy differs from the original (checksum)");
                hashes[rel] = (len, shaSrc);
                Report($"Copying file {j} of {scan.Others.Count}", len);
            }

            // Replace deletes nothing that it didn't announce: what was in the source folder too has
            // to be in the new archive
            if (replace?.AlsoInSource.Except(hashes.Values.Select(h => h.Sha)).Any() == true)
                throw new IOException("the source folder changed after you chose Replace, and the old archive holds the earlier version of a file: run this row again");

            // 4. manifest
            var inv = CultureInfo.InvariantCulture;
            manifest.AppendLine($"# Archive manifest — {name}");
            manifest.AppendLine($"# Created {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", inv)} by {appName}");
            manifest.AppendLine($"# Source: {src}");
            manifest.AppendLine($"# Target: {target}");
            manifest.AppendLine($"# Date (evening): {night}");
            manifest.AppendLine(scan.Frames.Count == 0 ? "# Frames: none (no zip made)"
                : $"# Frames: {scan.Frames.Count} in {zipName} (verified: size and SHA-256 of every frame)");
            manifest.AppendLine($"# Other files: {scan.Others.Count}, copied beside the zip (verified the same way)");
            manifest.AppendLine("Where,Path,Bytes,SHA256");
            foreach (var f in scan.Frames) { var r = Rel(src, f); manifest.AppendLine($"zip,{Csv(r)},{hashes[r].Len.ToString(inv)},{hashes[r].Sha}"); }
            foreach (var f in scan.Others) { var r = Rel(src, f); manifest.AppendLine($"copy,{Csv(r)},{hashes[r].Len.ToString(inv)},{hashes[r].Sha}"); }
            string list = Path.Combine(work, ManifestName);
            wrote.Add(new ArchivedFile(list, -1, default));
            await using (var fs = new FileStream(list, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(new UTF8Encoding(false).GetBytes(manifest.ToString()), ct);
                ToDisk(fs);
            }
            wrote[^1] = ArchivedFile.Of(list);
            complete = true;

            // 5. the finished folder gets its name. An archive to replace steps aside first and is deleted
            // last, so one of the two is always there
            string aside = archiveDir + ".replaced";
            if (replace is not null)
            {
                if (Directory.Exists(aside) && !Directory.EnumerateFileSystemEntries(aside).Any()) Directory.Delete(aside);
                string? why = Directory.Exists(aside) ? $"{aside} is in the way: look through it, then delete it" : null;
                if (why is null)
                    try { await RetryAsync(() => Directory.Move(archiveDir, aside), ct); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { why = "is a file in it open in another program?"; }
                // they went with it: the source folder is in there, by another path
                if (why is null && !archived.Exists(f => File.Exists(f.Path)))
                {
                    await RetryAsync(() => Directory.Move(aside, archiveDir));
                    throw new InvalidDataException(NestedMessage);
                }
                if (why is not null)
                {
                    replace = null;
                    archiveDir = Path.Combine(root, NextFree(root, Path.GetFileName(archiveDir)));
                    note = $"saved as {Path.GetFileName(archiveDir)}, because the archive that is already there couldn't be replaced ({why})";
                }
            }
            else if (Directory.Exists(archiveDir)) Directory.Delete(archiveDir);   // an empty one
            // Windows doesn't rename a folder while a file in it is open. A sync program or virus scanner may
            // be reading the new files, for minutes if they are big. Either could also have taken one away
            // since it was checked, so each has to be there still
            void Finish()
            {
                if (wrote.Find(f => !(new FileInfo(f.Path) is { Exists: true } now && now.Length == f.Bytes)) is { } gone)
                    throw new InvalidDataException($"{Rel(work, gone.Path)} was removed or changed in {work} before the archive was finished (by a virus scanner or a clean-up tool?)");
                Directory.Move(work, archiveDir);
            }
            try { await RetryAsync(Finish, ct, 120, () => Report("Waiting until another program lets go of the new files")); }
            catch when (replace is not null) { await RetryAsync(() => Directory.Move(aside, archiveDir)); throw; }
            var holds = wrote.Select(f => f with { Path = Path.Combine(archiveDir, Rel(work, f.Path)) }).ToList();
            if (replace is not null)
            {
                var old = DeleteArchivedFiles(aside, replace.Files.Select(f => f with { Path = Path.Combine(aside, Rel(archiveDir, f.Path)) }));
                int left = old.Changed + old.New + old.Failed;
                if (Directory.Exists(aside))
                    note = $"some of the old archive is still in {aside}: {(left > 0 ? $"{left} file(s) that are open in another program or changed since you chose Replace" : "a linked folder, or one that is open in another program")}";
            }
            return new Result(true, archiveDir, scan.Frames.Count > 0 ? Path.Combine(archiveDir, zipName) : null, scan.Frames.Count, scan.Others.Count, total, archived,
                $"archived {scan.Frames.Count} frame(s) and {scan.Others.Count} other file(s), {FormatBytes(total)}, verified", note, holds, manifest.ToString());
        }
        catch (Exception ex) when (complete && ex is not (OperationCanceledException or InvalidDataException) && Directory.Exists(work))
        {
            return new Result(false, archiveDir, null, 0, 0, 0, [], $"the archive is complete and checked, but it is still called {work}, because another program keeps a file in it open. "
                + "Rename that folder yourself, or run this row again later");
        }
        catch (Exception ex)
        {
            // clean up: never leave a half archive behind; the source, an archive that was there and files
            // that somebody else put into the working folder are never touched here
            string left = "";
            if (ours)
                try
                {
                    await RetryAsync(() =>
                    {
                        foreach (var f in wrote) if (File.Exists(f.Path)) File.Delete(f.Path);
                        DeleteEmptyDirs(work);
                        if (Directory.Exists(work)) Directory.Delete(work);
                    });
                }
                catch { left = $" ({work} couldn't be removed; the next run with this name tries again)"; }
            return new Result(false, archiveDir, null, 0, 0, 0, [], (ex is OperationCanceledException ? "cancelled; nothing was kept and the originals are untouched" : ex.Message) + left);
        }
        finally
        {
            marker?.Dispose();
            try { if (marker is not null && !(ours && Directory.Exists(work))) File.Delete(marker.Name); } catch { }
        }
    }

    /// <summary>Writes a new file out of the system's memory, so that a power cut or a pulled cable right
    /// after the archive is finished can't cut it short.</summary>
    private static void ToDisk(FileStream file)
    {
        try { file.Flush(flushToDisk: true); }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 1 or 50) { }   // a network or cloud drive that doesn't know the request
    }

    /// <summary>The marker files (Name.partial.1a2b3c4d.tmp) of stopped runs that made this working folder,
    /// without this run's <paramref name="own"/>. One that is still open is another window's.</summary>
    private static List<string> Markers(string work, string? own = null)
    {
        var dir = Path.GetDirectoryName(work)!;
        if (!Directory.Exists(dir)) return [];
        var marks = Directory.GetFiles(dir, Path.GetFileName(work) + ".*.tmp").Where(m => (own is null || !m.EndsWith(own)) && Regex.IsMatch(m[work.Length..], @"^\.[0-9a-f]{8}\.tmp$")).ToList();
        foreach (var m in marks)
            try { new FileStream(m, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(); }
            catch (IOException) { throw new IOException($"{work} is in use: another window is making this archive"); }
        return marks;
    }

    /// <summary>Removes what a run of this name left behind when it was stopped, but only when everything
    /// in it is also in the source folder. It can be a complete archive that was only missing its name,
    /// or a complete zip.</summary>
    private static async Task RemoveLeftoverAsync(string work, List<string> marks, NightScan scan, CancellationToken ct)
    {
        if (Directory.Exists(work))
        {
            if (marks.Count == 0) throw new IOException($"{work} is in the way, and no archive run left it there: rename or move it first");
            if (await CompareAsync(scan, work, ct, leftover: true) is { OnlyThere: > 0 } old)
                throw new IOException($"{work} is {(old.Created is null ? "an unfinished" : "a finished")} archive, and {old.OnlyThere} of its files aren't in the source folder now: rename it to keep it, or delete it");
            await RetryAsync(() => Directory.Delete(work, recursive: true));
        }
        foreach (var m in marks) File.Delete(m);
    }

    /// <summary>Makes the waits for other programs shorter, for the tests.</summary>
    public static double WaitScale = 1;

    /// <summary>Renames and deletes fail while another program has a file open: tries again for that many
    /// seconds. Calls waiting when it takes longer than one.</summary>
    internal static async Task RetryAsync(Action act, CancellationToken ct = default, double seconds = 5, Action? waiting = null)
    {
        for (var clock = Stopwatch.StartNew(); ;)
        {
            ct.ThrowIfCancellationRequested();
            try { act(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && clock.Elapsed.TotalSeconds < seconds * WaitScale)
            {
                if (clock.Elapsed.TotalSeconds > WaitScale) waiting?.Invoke();
                await Task.Delay(TimeSpan.FromSeconds(0.25 * WaitScale), ct);
            }
        }
    }

    /// <summary>What is already in an archive's place. Created is null when it has no manifest: it isn't
    /// an archive, and can't be replaced. OnlyThere counts the files, and FramesOnlyThere the frames
    /// among them, that aren't in the source folder now, and Example names one; AlsoInSource has the
    /// others' SHA-256.</summary>
    public sealed record Existing(string? Created, string Source, int OnlyThere, int FramesOnlyThere, string Example, List<ArchivedFile> Files, List<string> AlsoInSource);

    /// <summary>
    /// Looks at what is already in <paramref name="archiveDir"/> (null: nothing) and compares it, file by
    /// file and by content, with what the source folder holds now. What was added to the archive later counts
    /// too. First puts back an archive whose replacement was interrupted.
    /// </summary>
    public static async Task<Existing?> ExistingAsync(NightScan scan, string archiveDir, CancellationToken ct)
    {
        archiveDir = FullPath(archiveDir);
        string aside = archiveDir + ".replaced";
        if (!Directory.Exists(archiveDir) && File.Exists(Path.Combine(aside, ManifestName)) && Markers(archiveDir + ".partial").Count > 0)
            await RetryAsync(() => Directory.Move(aside, archiveDir), ct);
        return Directory.Exists(archiveDir) && Directory.EnumerateFileSystemEntries(archiveDir).Any() ? await CompareAsync(scan, archiveDir, ct) : null;
    }

    /// <summary>Compares what is in an archive with the source folder. A leftover is a stopped run's working
    /// folder: without a manifest, it can hold a zip that was never finished, or a copy that was cut off.
    /// Those are worth nothing, and aren't counted.</summary>
    private static async Task<Existing> CompareAsync(NightScan scan, string archiveDir, CancellationToken ct, bool leftover = false)
    {
        string list = Path.Combine(archiveDir, ManifestName);
        // says so when another program has it open; without it this wouldn't be an archive
        if (File.Exists(list)) using (File.OpenRead(list)) { }
        var m = ReadManifest(archiveDir);
        if (m is null && !leftover) return new Existing(null, "", 0, 0, "", [], []);

        // the manifest's checksums, so that the frames needn't be unzipped
        var listed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (m is not null)
            foreach (var line in File.ReadLines(list))
                if (Regex.Match(line, "^zip,(.+),[0-9]+,([0-9A-F]{64})$") is { Success: true } x)
                    listed[EntryName(x.Groups[1].Value.Trim('"').Replace("\"\"", "\""))] = x.Groups[2].Value;

        // the source folder's files of a certain size, by content
        var bySize = scan.Frames.Concat(scan.Others).ToLookup(f => new FileInfo(f).Length);
        var read = new Dictionary<long, List<(string Sha, uint Crc)>>();
        async Task<List<(string Sha, uint Crc)>> SourceAsync(long bytes)
        {
            if (read.TryGetValue(bytes, out var known)) return known;
            var found = read[bytes] = [];
            foreach (var f in bySize[bytes]) if (await HashAsync(f, ct) is { } h) found.Add(h);
            return found;
        }

        var files = new List<ArchivedFile>();
        var inSource = new List<string>();
        int only = 0, framesOnly = 0;
        string? example = null;
        void Missing(string name, bool frame) { only++; if (frame) framesOnly++; example ??= name; }
        foreach (var f in FilesIn(archiveDir))
        {
            files.Add(ArchivedFile.Of(f));
            var rel = Rel(archiveDir, f);
            if (rel == ManifestName)
            {
                if (!leftover && File.ReadLines(f).Any(l => !OwnLine.IsMatch(l))) Missing($"{rel}, which somebody added to", frame: false);
                continue;
            }
            var same = await SourceAsync(files[^1].Bytes);
            // an empty file says something by its name only
            if (files[^1].Bytes == 0 && !bySize[0].Any(s => PathNames.Equals(Path.GetFileName(s), Path.GetFileName(f)))) same = [];
            if (same.Count > 0 && await HashAsync(f, ct) is { } hash && same.Contains(hash)) { inSource.Add(hash.Sha); continue; }
            if (rel.EndsWith("_frames.zip", StringComparison.OrdinalIgnoreCase))
                try
                {
                    using var zip = ZipFile.OpenRead(f);
                    var there = new List<string>();
                    var gone = new List<string>();
                    foreach (var e in zip.Entries)
                    {
                        // the CRC a zip keeps of each file shows whether the frame was corrected later, so
                        // hardly any has to be unzipped
                        var alike = (await SourceAsync(e.Length)).Where(s => s.Crc == e.Crc32).Select(s => s.Sha).ToList();
                        string? sha = null;
                        if (alike.Count > 0 && (!listed.TryGetValue(e.FullName, out sha) || !alike.Contains(sha)))
                            await using (var es = e.Open()) sha = Convert.ToHexString(await SHA256.HashDataAsync(es, ct));
                        if (sha is not null && alike.Contains(sha)) there.Add(sha); else gone.Add(e.FullName);
                    }
                    inSource.AddRange(there);
                    foreach (var name in gone) Missing(name, frame: true);
                    continue;
                }
                catch (InvalidDataException)   // damaged: counts as one file
                {
                    if (m is null) continue;
                }
            else if (m is null && IsStartOf(f, Path.Combine(FullPath(scan.Source), rel))) continue;
            Missing(rel, IsFrame(f));
        }
        return new Existing(m?.Created, m?.Source ?? "", only, framesOnly, example ?? "", files, inSource);
    }

    /// <summary>Whether a file is the beginning of another one: a copy that was cut off.</summary>
    private static bool IsStartOf(string part, string whole)
    {
        if (!File.Exists(whole)) return false;
        using FileStream a = File.OpenRead(part), b = File.OpenRead(whole);
        if (a.Length >= b.Length) return false;
        byte[] x = new byte[1 << 16], y = new byte[1 << 16];
        for (int n; (n = a.Read(x)) > 0;)
        {
            b.ReadExactly(y, 0, n);
            if (!x.AsSpan(0, n).SequenceEqual(y.AsSpan(0, n))) return false;
        }
        return true;
    }

    /// <summary>A file's SHA-256 and its CRC-32, which zips use; null when it can't be read.</summary>
    private static async Task<(string Sha, uint Crc)?> HashAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, useAsync: true);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[1 << 20];
            uint crc = uint.MaxValue;
            for (int n; (n = await fs.ReadAsync(buf, ct)) > 0;)
            {
                sha.AppendData(buf, 0, n);
                crc = Crc(crc, buf.AsSpan(0, n));
            }
            return (Convert.ToHexString(sha.GetHashAndReset()), ~crc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint c = (uint)i;
        for (int k = 0; k < 8; k++) c = (c & 1) == 1 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc(uint crc, ReadOnlySpan<byte> bytes)
    {
        var table = CrcTable;
        foreach (byte b in bytes) crc = table[(byte)crc ^ b] ^ (crc >> 8);
        return crc;
    }

    /// <summary>The prefix an archived source folder gets (TransitLab #100). The app never deletes the
    /// originals: the user deletes an ARCHIVED_ folder when ready.</summary>
    public const string MarkPrefix = "ARCHIVED_";

    /// <summary>True when the folder, or a folder it lies in, has the ARCHIVED_ prefix.</summary>
    public static bool IsMarked(string path)
    {
        try
        {
            for (var d = new DirectoryInfo(FullPath(path)); d?.Parent is not null; d = d.Parent)
                if (d.Name.StartsWith(MarkPrefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or System.Security.SecurityException) { }
        return false;
    }

    /// <summary>Renames an archived source folder to ARCHIVED_&lt;its name&gt; beside it, trying again for a few
    /// seconds while another program has a file in it open. Returns the new path; throws with the reason
    /// when it can't be renamed.</summary>
    public static async Task<string> MarkArchivedAsync(string folder, CancellationToken ct = default)
    {
        var src = FullPath(folder);
        var parent = Path.GetDirectoryName(src) ?? throw new IOException("a drive's top folder can't be renamed");
        var to = Path.Combine(parent, MarkPrefix + Path.GetFileName(src));
        if (Directory.Exists(to) || File.Exists(to)) throw new IOException($"{Path.GetFileName(to)} already exists there");
        await RetryAsync(() => Directory.Move(src, to), ct);
        return to;
    }

    /// <summary>Replace (TransitLab #100): clears the old archive that was set aside. Deletes exactly the archived files that are still as they were when they were read (from several
    /// archives of one folder: in all of them), then empty folders. Linked folders are left alone. When nothing is
    /// left, the manifests in <paramref name="archiveDirs"/> say so.
    /// Returns (deleted, kept-because-changed-since, kept-because-new, failed) counts.</summary>
    private static (int Deleted, int Changed, int New, int Failed) DeleteArchivedFiles(string source, IEnumerable<ArchivedFile> archivedFiles, params string[] archiveDirs)
    {
        int del = 0, changed = 0, failed = 0;
        var byPath = archivedFiles.GroupBy(f => f.Path, PathNames).ToList();
        foreach (var g in byPath)
        {
            try
            {
                if (!File.Exists(g.Key)) continue;
                var now = ArchivedFile.Of(g.Key);
                if (g.Any(f => f with { Path = now.Path } != now)) { changed++; continue; }
                File.SetAttributes(g.Key, FileAttributes.Normal); File.Delete(g.Key); del++;
            }
            catch { failed++; }
        }
        var src = FullPath(source);
        int left = -1;   // unknown, when the folder can't be read
        try { left = Directory.Exists(src) ? FilesIn(src).Count() : 0; DeleteEmptyDirs(src); } catch { }
        if (left == 0 && del == byPath.Count)
            foreach (var dir in archiveDirs)
                try { File.AppendAllText(Path.Combine(dir, ManifestName), $"{DeletedLine}{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}{Environment.NewLine}"); } catch { }
        return (del, changed, Math.Max(0, left - changed - failed), failed);
    }

    private static void DeleteEmptyDirs(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var d in FoldersIn(dir).Reverse())   // the deepest first
            try
            {
                if (Directory.EnumerateFileSystemEntries(d).Any()) continue;
                File.SetAttributes(d, FileAttributes.Normal);   // Windows doesn't delete a read-only one
                Directory.Delete(d);
            }
            catch { }
    }

    private static string Rel(string root, string path) => Path.GetRelativePath(root, path);
    private static string EntryName(string rel) => rel.Replace('\\', '/');   // as a zip writes it
    private static string Csv(string s) => s.IndexOfAny([',', '"']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private const string DeletedLine = "# Originals deleted: ";

    /// <summary>The lines that the app writes into a manifest. Any other is a note that somebody added.</summary>
    private static readonly Regex OwnLine = new($@"^((# Archive manifest |# Created |# Source: |# Target: |# (Date|Night) \((evening|evening date)\): |# Frames: |# Other files: |{DeletedLine}).*"
        + @"|Where,Path,Bytes,SHA256|(zip|copy),.+,[0-9]+,[0-9A-F]{64}|\s*)$");

    /// <summary>When and from which folder an archive was made, and whether its originals were all
    /// deleted afterwards.</summary>
    public sealed record ManifestInfo(string Created, string Source, string Night, bool OriginalsDeleted);

    /// <summary>What an archive's manifest says about it; null when there is none, so the folder
    /// isn't an archive.</summary>
    public static ManifestInfo? ReadManifest(string archiveDir)
    {
        try
        {
            string created = "", source = "", night = "";
            bool deleted = false;
            foreach (var line in File.ReadLines(Path.Combine(archiveDir, ManifestName)))
                if (line.StartsWith("# Created ", StringComparison.Ordinal)) created = line["# Created ".Length..].Split(" by ")[0];
                else if (line.StartsWith("# Source: ", StringComparison.Ordinal)) source = line["# Source: ".Length..].Trim();
                // its earlier name
                else if (line.StartsWith("# Date (evening): ", StringComparison.Ordinal) || line.StartsWith("# Night (evening date): ", StringComparison.Ordinal))
                    night = line.Split(": ", 2)[1].Trim();
                else if (line.StartsWith(DeletedLine, StringComparison.Ordinal)) deleted = true;
            return source.Length == 0 ? null : new ManifestInfo(created, source, night, deleted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The archive already made from this source folder: the name of the folder inside archiveRoot whose
    /// archive_manifest.txt has "# Source: &lt;source&gt;" (the manifest is written only after a verified archive); null when none.
    /// The newest one, if there are several.
    /// </summary>
    public static string? FindArchived(string source, string archiveRoot)
    {
        string? newest = null;
        try
        {
            if (source.Trim().Length == 0 || archiveRoot.Trim().Length == 0 || !Directory.Exists(archiveRoot.Trim())) return null;
            string src = FullPath(source), created = "";
            foreach (var dir in Directory.EnumerateDirectories(archiveRoot.Trim()))
            {
                if (Path.GetExtension(dir) is ".partial" or ".replaced") continue;   // not finished, or no longer valid
                var mf = Path.Combine(dir, ManifestName);
                if (!File.Exists(mf)) continue;
                string date = "";
                foreach (var line in File.ReadLines(mf).Take(8))
                {
                    if (line.StartsWith("# Created ", StringComparison.Ordinal)) date = line;
                    if (!line.StartsWith("# Source: ", StringComparison.Ordinal)) continue;
                    string s = Path.TrimEndingDirectorySeparator(line["# Source: ".Length..].Trim());
                    if (PathNames.Equals(s, src) && string.CompareOrdinal(date, created) >= 0)
                    {
                        newest  = Path.GetFileName(dir);
                        created = date;
                    }
                    break;
                }
            }
        }
        catch { }
        return newest;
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
