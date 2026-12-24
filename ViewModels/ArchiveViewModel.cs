using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TransitLab.Services;

namespace TransitLab.ViewModels;

/// <summary>Issue #100 (shared with VariLab #149) — one Archive row: one observing night.</summary>
public partial class ArchiveRow : ObservableObject
{
    [ObservableProperty] private bool   _use = true;
    [ObservableProperty] private string _source = "";
    [ObservableProperty] private string _target = "";
    [ObservableProperty] private string _night = "";
    [ObservableProperty] private string _archiveFolder = "";
    /// <summary>Under the row: what the folder holds (frames, filters, other files, size) and warnings.</summary>
    [ObservableProperty] private string _infoText = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private bool   _nameClash;
    /// <summary>The archive already made from this folder (found by its manifest) once the folder itself is gone.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsArchived))] private string? _archivedName;
    public bool IsArchived => ArchivedName is not null;

    public ArchiveService.NightScan? Scan { get; set; }
    public Action<ArchiveRow, bool>? Changed { get; set; }   // (row, source changed)
    internal bool Loading;

    partial void OnUseChanged(bool value) => Changed?.Invoke(this, false);
    partial void OnSourceChanged(string value) { OnPropertyChanged(nameof(SourceTip)); Changed?.Invoke(this, true); }
    partial void OnTargetChanged(string value) => Changed?.Invoke(this, false);
    partial void OnNightChanged(string value) => Changed?.Invoke(this, false);
    partial void OnArchiveFolderChanged(string value) { OnPropertyChanged(nameof(ArchiveTip)); Changed?.Invoke(this, false); }

    public string? SourceTip => string.IsNullOrWhiteSpace(Source) ? null : Source.Trim();
    public string? ArchiveTip => string.IsNullOrWhiteSpace(ArchiveFolder) ? null : ArchiveFolder.Trim();

    // run status (same symbols as the Automator)
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusIcon), nameof(HasStatus), nameof(IsStatusOk), nameof(IsStatusWarn), nameof(IsStatusFail), nameof(IsStatusRun))]
    private string _statusKind = "";
    [ObservableProperty] private string _statusText = "";
    public bool HasStatus => StatusKind.Length > 0;
    public bool IsStatusOk => StatusKind == "ok";
    public bool IsStatusWarn => StatusKind == "warn";
    public bool IsStatusFail => StatusKind == "fail";
    public bool IsStatusRun => StatusKind == "run";
    public string StatusIcon => StatusKind switch
    {
        "wait" => "◷", "run" => "▶", "ok" => "✓", "warn" => "⚠", "fail" => "✗", "skip" => "–", _ => "",
    };
    public void SetStatus(string kind, string text) => Dispatcher.UIThread.Post(() => { StatusKind = kind; StatusText = text; });
}

/// <summary>
/// Issue #100 (shared with VariLab #149) — Archive tab: one row per night. Run zips each night's FITS frames (verified), copies its results beside the
/// zip as plain files, writes a manifest, and then asks before deleting the originals. See ArchiveService.
/// </summary>
public partial class ArchiveViewModel : ObservableObject
{
    public ObservableCollection<ArchiveRow> Rows { get; } = [];
    [ObservableProperty] private string _pattern = ArchiveService.DefaultPattern;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEdit))] private bool _isRunning;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string _status = "Add a row for each target to archive, then Run.";
    [ObservableProperty] private string _log = "";
    public bool CanEdit => !IsRunning;
    public string TokensHint => "Tokens: " + string.Join("  ", ArchiveService.Tokens);

    /// <summary>Set by the view.</summary>
    public Func<string, string?, Task<string?>>? PickFolderFunc { get; set; }
    /// <summary>(title, message, yes, no) → yes?</summary>
    public Func<string, string, string, string, Task<bool>>? AskFunc { get; set; }
    /// <summary>(title, message, buttons) → index of the button clicked (-1 = closed).</summary>
    public Func<string, string, string[], Task<int>>? ChooseFunc { get; set; }
    /// <summary>(title, message, yes, no, don't-ask text) → (yes?, don't ask again?).</summary>
    public Func<string, string, string, string, string, Task<(bool Yes, bool DontAsk)>>? AskRememberFunc { get; set; }

    /// <summary>After a verified archive: 0 = ask, 1 = delete the originals, 2 = keep them.</summary>
    public string[] OriginalsChoices { get; } = ["Ask me each time", "Delete them without asking", "Keep them without asking"];
    [ObservableProperty] private int _originalsMode;
    partial void OnOriginalsModeChanged(int value) { if (!_loading && _cfg is not null) { _cfg.ArchiveOriginals = value; ConfigService.Save(_cfg); } }

    private CancellationTokenSource? _cts;
    private bool _loading = true;
    private AppConfig? _cfg;

    /// <summary>Loads the saved rows and settings; called once by the main window's view model with its config.</summary>
    public void Init(AppConfig cfg)
    {
        _cfg = cfg;
        _loading = true;
        // {Night} was the date token's first name; show it as {Date} ({Night} still works in BuildName).
        Pattern = string.IsNullOrWhiteSpace(cfg.ArchivePattern) ? ArchiveService.DefaultPattern
                : System.Text.RegularExpressions.Regex.Replace(cfg.ArchivePattern, @"\{Night\}", "{Date}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        OriginalsMode = cfg.ArchiveOriginals is >= 0 and <= 2 ? cfg.ArchiveOriginals : 0;
        foreach (var r in cfg.ArchiveRows ?? [])
            AddRowInternal(new ArchiveRow { Loading = true, Use = r.Use, Source = r.Source, Target = r.Target, Night = r.Night, ArchiveFolder = r.ArchiveFolder });
        if (Rows.Count == 0) AddRowInternal(new ArchiveRow());
        _loading = false;
        foreach (var r in Rows) { r.Loading = false; _ = RescanAsync(r, keepNames: true); }
        UpdateNames();
    }

    partial void OnPatternChanged(string value) { UpdateNames(); Persist(); }

    private void AddRowInternal(ArchiveRow r)
    {
        r.Changed = OnRowChanged;
        Rows.Add(r);
    }

    private void OnRowChanged(ArchiveRow r, bool sourceChanged)
    {
        if (_loading || r.Loading) return;
        if (sourceChanged) _ = RescanAsync(r, keepNames: false);
        else if (r.Scan?.Error is not null) _ = CheckArchivedAsync(r).ContinueWith(_ => Dispatcher.UIThread.Post(UpdateNames));
        UpdateNames();
        Persist();
    }

    /// <summary>Reads the folder: counts, filters, OBJECT and the evening date (fills Target and Night unless keepNames).</summary>
    private async Task RescanAsync(ArchiveRow r, bool keepNames)
    {
        var src = r.Source.Trim();
        if (src.Length == 0) { r.Scan = null; r.InfoText = ""; UpdateNames(); return; }
        r.InfoText = "reading the folder";
        var scan = await Task.Run(() => ArchiveService.Scan(src));
        if (r.Source.Trim() != src) return;   // changed again meanwhile
        r.Scan = scan;
        if (scan.Error is not null) { await CheckArchivedAsync(r); UpdateNames(); return; }
        r.ArchivedName = null;
        if (!keepNames || r.Target.Trim().Length == 0)
            r.Target = scan.Target ?? scan.ParentName;
        if (!keepNames || r.Night.Trim().Length == 0)
            r.Night = scan.Night ?? ArchiveService.DateFromFolderName(scan.FolderName) ?? "";
        UpdateNames();
    }

    /// <summary>When the row's folder is gone, looks in its archive folder for the archive made from it.</summary>
    private static async Task CheckArchivedAsync(ArchiveRow r)
    {
        string src = r.Source.Trim(), arc = r.ArchiveFolder.Trim();
        if (src.Length == 0 || Directory.Exists(src)) { r.ArchivedName = null; return; }
        var found = await Task.Run(() => ArchiveService.FindArchived(src, arc));
        if (r.Source.Trim() == src && r.ArchiveFolder.Trim() == arc) r.ArchivedName = found;
    }

    private void UpdateNames()
    {
        foreach (var r in Rows)
        {
            var s = r.Scan;
            r.Name = r.Source.Trim().Length == 0 ? "" :
                ArchiveService.BuildName(Pattern, r.Target.Trim(), r.Night.Trim(), s?.Filters ?? [], s?.Frames.Count ?? 0, s?.FolderName ?? "");
        }
        var dup = Rows.Where(r => r.Use && r.Name.Length > 0)
            .GroupBy(r => (Path.TrimEndingDirectorySeparator(r.ArchiveFolder.Trim()).ToUpperInvariant(), r.Name.ToUpperInvariant()))
            .Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet();
        foreach (var r in Rows)
        {
            r.NameClash = dup.Contains(r);
            r.InfoText = Info(r);
        }
    }

    private static string Info(ArchiveRow r)
    {
        var s = r.Scan;
        if (r.Source.Trim().Length == 0) return "";
        if (s is null) return "reading the folder";
        if (s.Error is not null)
            return r.ArchivedName is { } a ? $"✓ archived as {a} (this folder was removed after the verified archive)" : $"⚠ {s.Error}";
        var parts = new List<string> { $"→ {r.Name}" };
        parts.Add($"{s.Frames.Count} frame(s){(s.Filters.Count > 0 ? $" ({string.Join(", ", s.Filters)})" : "")} + {s.Others.Count} other file(s), {ArchiveService.FormatBytes(s.FrameBytes + s.OtherBytes)}");
        if (s.Frames.Count == 0) parts.Add("⚠ no FITS frames: only the other files would be copied");
        if (s.MixedTargets) parts.Add($"⚠ the frames name more than one target ({string.Join(", ", s.TargetNames.Take(4))})");
        if (s.Night is null) parts.Add("⚠ no DATE-OBS in the frames: Date is from the folder name, check it (folder dates are often the morning date)");
        if (r.NameClash) parts.Add("⚠ another row has the same archive name");
        return string.Join("   ·   ", parts);
    }

    private void Persist()
    {
        if (_loading || _cfg is null) return;
        var cfg = _cfg;
        cfg.ArchivePattern = Pattern;
        cfg.ArchiveRows = Rows.Select(r => new ArchiveRowConfig { Use = r.Use, Source = r.Source, Target = r.Target, Night = r.Night, ArchiveFolder = r.ArchiveFolder }).ToList();
        ConfigService.Save(cfg);
    }

    // ── row commands ─────────────────────────────────────────────────────────────

    [RelayCommand]
    private void AddRow()
    {
        if (IsRunning) return;
        // a new row starts with the previous row's archive folder
        AddRowInternal(new ArchiveRow { ArchiveFolder = Rows.LastOrDefault()?.ArchiveFolder ?? "" });
        Persist();
    }

    [RelayCommand]
    private void RemoveRow(ArchiveRow? r)
    {
        if (IsRunning || r is null) return;
        Rows.Remove(r);
        if (Rows.Count == 0) AddRowInternal(new ArchiveRow());
        UpdateNames(); Persist();
    }

    [RelayCommand]
    private void MoveRowUp(ArchiveRow? r) { if (IsRunning || r is null) return; int i = Rows.IndexOf(r); if (i > 0) { Rows.Move(i, i - 1); Persist(); } }
    [RelayCommand]
    private void MoveRowDown(ArchiveRow? r) { if (IsRunning || r is null) return; int i = Rows.IndexOf(r); if (i >= 0 && i < Rows.Count - 1) { Rows.Move(i, i + 1); Persist(); } }

    [RelayCommand]
    private async Task ClearRows()
    {
        if (IsRunning) return;
        if (Rows.Count == 1 && Rows[0].Source.Trim().Length == 0) return;
        if (AskFunc is not null && !await AskFunc("Clear All Rows", $"Remove all {Rows.Count} row(s)? Nothing on disk is touched. One empty row is left.", "Clear All Rows", "Cancel"))
            return;
        var keepArchive = Rows.LastOrDefault()?.ArchiveFolder ?? "";
        Rows.Clear();
        AddRowInternal(new ArchiveRow { ArchiveFolder = keepArchive });
        UpdateNames(); Persist();
    }

    [RelayCommand]
    private async Task BrowseSource(ArchiveRow? r)
    {
        if (r is null || PickFolderFunc is null || IsRunning) return;
        var start = r.Source.Trim().Length > 0 ? Path.GetDirectoryName(r.Source.Trim().TrimEnd('\\')) : Rows.Select(x => x.Source).LastOrDefault(x => x.Trim().Length > 0);
        if (await PickFolderFunc("The target's folder to archive (frames and results)", start) is { } p) r.Source = p;
    }

    [RelayCommand]
    private async Task BrowseArchive(ArchiveRow? r)
    {
        if (r is null || PickFolderFunc is null || IsRunning) return;
        if (await PickFolderFunc("Archive folder (each target gets its own folder inside it)", r.ArchiveFolder.Trim().Length > 0 ? r.ArchiveFolder : null) is { } p) r.ArchiveFolder = p;
    }

    // ── run ──────────────────────────────────────────────────────────────────────

    private void AppendLog(string line) => Dispatcher.UIThread.Post(() => Log = Log.Length == 0 ? line : Log + "\n" + line);

    [RelayCommand]
    private void Cancel() { _cts?.Cancel(); Status = "Cancelling: the current row is being cleaned up"; }

    [RelayCommand]
    private async Task Run()
    {
        if (IsRunning) return;
        var ticked = Rows.Where(r => r.Use && r.Source.Trim().Length > 0).ToList();
        // a ticked night that is already archived (its folder gone, its archive found) is skipped, not an error
        var done = ticked.Where(r => r.IsArchived && !Directory.Exists(r.Source.Trim())).ToHashSet();
        var used = ticked.Where(r => !done.Contains(r)).ToList();
        if (used.Count == 0)
        {
            Status = done.Count > 0 ? "✓  The ticked target(s) are already archived: nothing to do." : "⚠  Tick at least one row with a source folder.";
            return;
        }
        // checks before anything is written
        foreach (var r in used)
        {
            string src = Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Source.Trim()));
            if (!Directory.Exists(src)) { Status = $"⚠  {r.Source}: the folder doesn't exist."; return; }
            if (r.ArchiveFolder.Trim().Length == 0) { Status = $"⚠  {r.Name}: choose an archive folder."; return; }
            string arc = Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.ArchiveFolder.Trim()));
            if (IsInside(arc, src) || IsInside(src, arc))
            { Status = $"⚠  {r.Name}: the archive folder can't be inside the source folder (or the other way round)."; return; }
            if (r.Target.Trim().Length == 0 || r.Night.Trim().Length == 0) { Status = $"⚠  {r.Source}: Target and Date are needed for the name."; return; }
            if (r.NameClash) { Status = $"⚠  Two rows would make the same archive ({r.Name}). Change a Target, Date or the filename standard."; return; }
        }

        IsRunning = true;
        ProgressValue = 0;
        Log = "";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        foreach (var r in Rows)
            if (done.Contains(r)) r.SetStatus("ok", "Already archived: skipped");
            else if (r.Use && r.Source.Trim().Length > 0) r.SetStatus("wait", "Waiting");
            else r.SetStatus("skip", "Not ticked");
        int good = 0, idx = 0;
        var summary = new List<string>();
        SessionLogService.Write($"[Archive] Run: {used.Count} row(s), pattern {Pattern}");
        try
        {
            foreach (var r in used)
            {
                if (ct.IsCancellationRequested) { r.SetStatus("skip", "Not run (cancelled)"); continue; }
                string tag = r.Name;
                AppendLog($"══ {tag} ══");
                r.SetStatus("run", "Reading the folder");
                var scan = await Task.Run(() => ArchiveService.Scan(r.Source.Trim(), ct), ct);
                r.Scan = scan;
                if (scan.Error is not null) { Fail(r, scan.Error); summary.Add($"✗ {tag}: {scan.Error}"); idx++; continue; }
                if (scan.Frames.Count + scan.Others.Count == 0) { Fail(r, "the folder is empty"); summary.Add($"✗ {tag}: empty"); idx++; continue; }
                string name = ArchiveService.BuildName(Pattern, r.Target.Trim(), r.Night.Trim(), scan.Filters, scan.Frames.Count, scan.FolderName);
                string root = r.ArchiveFolder.Trim();
                string dir = Path.Combine(root, name);

                // an archive with this name already there: Replace / Save as _2 / Skip
                if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    int choice = ChooseFunc is null ? 2 : await ChooseFunc("Archive already exists",
                        $"{dir}\n\nalready exists. What should happen to this row?\n\nReplace: the existing archive folder is deleted and written again.\nSave as {NextFree(root, name)}: a new archive beside it.\nSkip: this row is left out.",
                        ["Replace", "Save as _2", "Skip"]);
                    if (choice == 0)
                    {
                        AppendLog($"Replacing the existing {dir}");
                        try { Directory.Delete(dir, recursive: true); }
                        catch (Exception ex) { Fail(r, $"the existing archive couldn't be removed: {ex.Message}"); summary.Add($"✗ {tag}"); idx++; continue; }
                    }
                    else if (choice == 1) { name = NextFree(root, name); dir = Path.Combine(root, name); tag = name; AppendLog($"Saving as {name}"); }
                    else { r.SetStatus("skip", "Skipped (an archive with this name exists)"); summary.Add($"– {tag}: skipped (exists)"); AppendLog("Skipped."); idx++; continue; }
                }

                // room for it?
                try
                {
                    var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
                    long need = scan.FrameBytes + scan.OtherBytes;
                    if (drive.IsReady && drive.AvailableFreeSpace < need + (need / 20))
                    { Fail(r, $"not enough space on {drive.Name}: {ArchiveService.FormatBytes(drive.AvailableFreeSpace)} free, {ArchiveService.FormatBytes(need)} needed"); summary.Add($"✗ {tag}: no space"); idx++; continue; }
                }
                catch { /* network paths may not report; the copy itself will fail cleanly if full */ }

                AppendLog($"{scan.Frames.Count} frame(s) → {name}_frames.zip, {scan.Others.Count} other file(s) copied; {ArchiveService.FormatBytes(scan.FrameBytes + scan.OtherBytes)} to {dir}");
                int rowIdx = idx;
                string lastStep = "";
                var prog = new Progress<(string Step, double Fraction)>(p =>
                {
                    ProgressValue = 100.0 * (rowIdx + p.Fraction) / used.Count;
                    r.StatusKind = "run"; r.StatusText = p.Step;
                    var head = p.Step.Split(' ')[0];
                    if (head != lastStep)
                    {
                        lastStep = head;
                        Log += "\n" + head switch
                        {
                            "Zipping" => "Zipping the frames",
                            "Verifying" => "Verifying the zip (every frame's size and checksum)",
                            "Copying" => "Copying the other files (each checked)",
                            _ => p.Step,
                        };
                    }
                });
                var res = await Task.Run(() => ArchiveService.ArchiveAsync(scan, dir, name, r.Target.Trim(), r.Night.Trim(), $"TransitLab v{AppInfo.Version}", prog, ct), CancellationToken.None);
                if (!res.Ok)
                {
                    Fail(r, res.Message);
                    summary.Add($"✗ {tag}: {res.Message}");
                    AppendLog($"✗ {res.Message}. The originals are untouched.");
                    idx++;
                    if (ct.IsCancellationRequested) break;
                    continue;
                }
                AppendLog($"✓ {res.Message}: {dir}");
                SessionLogService.Write($"[Archive] {tag}: {res.Message} → {dir}");

                // only now, the originals: ask, unless "Don't ask again" was ticked earlier
                string kept = "originals kept";
                bool delete;
                if (OriginalsMode == 1) { delete = true; AppendLog("Deleting the originals (set on this tab: delete without asking)."); }
                else if (OriginalsMode == 2) { delete = false; AppendLog("Keeping the originals (set on this tab: keep without asking)."); }
                else if (AskRememberFunc is not null)
                {
                    var (yes, dontAsk) = await AskRememberFunc("Delete the originals?",
                        $"The archive of {name} was verified: every frame in the zip and every copied file matches its original (size and checksum).\n\n{dir}\n\nDelete the {res.Frames + res.Others} original file(s) ({ArchiveService.FormatBytes(res.Bytes)}) in\n{r.Source.Trim()}?\n\nOnly files that were archived are deleted; anything that appeared during the run is kept.",
                        "Delete Originals", "Keep Them",
                        "Don't ask again (do the same after every verified archive; change it on the Archive tab)");
                    delete = yes;
                    if (dontAsk) OriginalsMode = yes ? 1 : 2;
                }
                else delete = false;
                if (delete)
                {
                    var (del, left, failed) = await Task.Run(() => ArchiveService.DeleteOriginals(r.Source.Trim(), res.ArchivedFiles));
                    kept = $"{del} original(s) deleted" + (left > 0 ? $", {left} file(s) left in the folder (not archived)" : "") + (failed > 0 ? $", {failed} couldn't be deleted" : "");
                    AppendLog("Originals: " + kept);
                    SessionLogService.Write($"[Archive] {tag}: {kept}");
                }
                else AppendLog("Originals kept.");
                r.SetStatus(kept.Contains("couldn't") ? "warn" : "ok", $"Archived and verified ({res.Frames} frames, {res.Others} other files); {kept}");
                summary.Add($"✓ {tag}: {kept}");
                good++;
                idx++;
                ProgressValue = 100.0 * idx / used.Count;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppendLog("✗ " + ex.Message); SessionLogService.Write($"[Archive] failed: {ex}"); }
        finally
        {
            IsRunning = false;
            _cts?.Dispose(); _cts = null;
            AppendLog("\n══ Summary ══\n" + string.Join("\n", summary));
            Status = $"{(good == used.Count ? "✓" : "⚠")}  {good} of {used.Count} target(s) archived; see the summary in the log.";
            SessionLogService.Write($"[Archive] {Status}");
        }

        void Fail(ArchiveRow row, string why) => row.SetStatus("fail", why);
    }

    private static bool IsInside(string path, string folder) =>
        (path + Path.DirectorySeparatorChar).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string NextFree(string root, string name)
    {
        for (int n = 2; ; n++)
        {
            var c = $"{name}_{n}";
            if (!Directory.Exists(Path.Combine(root, c))) return c;
        }
    }
}
