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
    /// <summary>The archive already made from this folder (found by its manifest) once its originals were deleted.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsArchived))] private string? _archivedName;
    public bool IsArchived => ArchivedName is not null;
    /// <summary>The archive made from this folder, with its date, when the folder is only missing: nothing
    /// says its originals were deleted.</summary>
    public string? LastArchive { get; set; }

    public ArchiveService.NightScan? Scan { get; set; }      // null while the folder is being read
    /// <summary>The reading of the folder that is under way, or the last one.</summary>
    public Task Reading { get; set; } = Task.CompletedTask;
    internal CancellationTokenSource? ReadCts;
    public Action<ArchiveRow, bool>? Changed { get; set; }   // (row, source changed)
    internal bool Loading;                                   // the app fills the fields in, not the user
    /// <summary>The user typed this field, so what the frames say doesn't replace it. An emptied field is
    /// filled in again.</summary>
    public bool TargetEdited { get; set; }
    public bool NightEdited { get; set; }

    partial void OnUseChanged(bool value) => Changed?.Invoke(this, false);
    partial void OnSourceChanged(string value) { OnPropertyChanged(nameof(SourceTip)); Changed?.Invoke(this, true); }
    partial void OnTargetChanged(string value) { if (!Loading) TargetEdited = value.Trim().Length > 0; Changed?.Invoke(this, false); }
    partial void OnNightChanged(string value) { if (!Loading) NightEdited = value.Trim().Length > 0; Changed?.Invoke(this, false); }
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
    public string StatusIcon => Icon(StatusKind);
    public static string Icon(string kind) => kind switch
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
    /// <summary>Set by the main window's view model: what is working with this folder, or with one in it or
    /// around it, or null.</summary>
    public Func<string, string?>? InUseFunc { get; set; }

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
            AddRowInternal(new ArchiveRow { Loading = true, Use = r.Use, Source = r.Source, Target = r.Target, Night = r.Night, ArchiveFolder = r.ArchiveFolder,
                                            TargetEdited = r.TargetEdited, NightEdited = r.NightEdited });
        if (Rows.Count == 0) AddRowInternal(new ArchiveRow());
        _loading = false;
        foreach (var r in Rows) { r.Loading = false; r.Reading = RescanAsync(r); }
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
        if (sourceChanged)
        {
            r.TargetEdited = r.NightEdited = false;   // another folder: nothing of the previous one's names stays
            Fill(r, "", "");
            r.Reading = RescanAsync(r);
        }
        else if (r.Scan is { Gone: true }) _ = CheckArchivedAsync(r).ContinueWith(_ => Dispatcher.UIThread.Post(UpdateNames));
        UpdateNames();
        Persist();
    }

    /// <summary>Reads the folder: counts, filters, OBJECT and the evening date.</summary>
    private async Task RescanAsync(ArchiveRow r)
    {
        r.ReadCts?.Cancel();   // of the folder chosen before
        var ct = (r.ReadCts = new CancellationTokenSource()).Token;
        r.Scan = null;
        r.ArchivedName = null;
        UpdateNames();
        var src = r.Source.Trim();
        if (src.Length == 0) return;
        try
        {
            var scan = await Task.Run(() => ArchiveService.Scan(src, ct));
            if (!ct.IsCancellationRequested) await TakeScanAsync(r, scan);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Takes over what a reading of the row's folder found: Target and Night, unless the user typed
    /// them, and when the folder is gone the archive made from it.</summary>
    private async Task TakeScanAsync(ArchiveRow r, ArchiveService.NightScan scan)
    {
        r.Scan = scan;
        r.ArchivedName = null;
        if (scan.Gone) await CheckArchivedAsync(r);
        else FillNames(r, scan);
        UpdateNames();
    }

    /// <summary>Target and Night as the frames say, where the user typed nothing. A folder without frames
    /// keeps the names it had; frames that don't give a name or date get the folder's, because the ones the
    /// row had may be of the night that was there before.</summary>
    private void FillNames(ArchiveRow r, ArchiveService.NightScan s)
    {
        string? Kept(string now, bool edited) => now.Trim().Length > 0 && (edited || s.Frames.Count == 0) ? now : null;
        Fill(r, (r.TargetEdited ? Kept(r.Target, true) : null) ?? s.Target ?? Kept(r.Target, false) ?? s.ParentName,
                (r.NightEdited ? Kept(r.Night, true) : null) ?? s.Night ?? Kept(r.Night, false) ?? ArchiveService.DateFromFolderName(s.FolderName) ?? "");
    }

    private void Fill(ArchiveRow r, string target, string night)
    {
        if (r.Target == target && r.Night == night) return;
        r.Loading = true;
        r.Target = target; r.Night = night;
        r.Loading = false;
        Persist();
    }

    /// <summary>When the row's folder is gone, looks in its archive folder for the archive made from it.</summary>
    private static async Task CheckArchivedAsync(ArchiveRow r)
    {
        string src = r.Source.Trim(), arc = r.ArchiveFolder.Trim();
        var (name, m) = await Task.Run(() =>
        {
            var found = ArchiveService.FindArchived(src, arc);
            return (found, found is null ? null : ArchiveService.ReadManifest(Path.Combine(arc, found)));
        });
        if (r.Source.Trim() != src || r.ArchiveFolder.Trim() != arc) return;
        // the same folder may have held another night since
        bool deleted = m is { OriginalsDeleted: true } && (r.Night.Trim().Length == 0 || r.Night.Trim() == m.Night);
        r.ArchivedName = deleted ? name : null;
        r.LastArchive = m is null ? null : $"{name} on {m.Created.Split(' ')[0]}";
    }

    private void UpdateNames()
    {
        foreach (var r in Rows)
        {
            var s = r.Scan;
            r.Name = r.Source.Trim().Length == 0 || s is null ? "" :
                ArchiveService.BuildName(Pattern, r.Target.Trim(), r.Night.Trim(), s.Filters, s.Frames.Count, s.FolderName);
        }
        static string Folder(string typed) { try { return ArchiveService.FullPath(typed); } catch (ArgumentException) { return ""; } }
        var dup = Rows.Where(r => r.Use && r.Name.Length > 0 && r.Scan is { Gone: false })
            .GroupBy(r => Path.Combine(Folder(r.ArchiveFolder), r.Name), ArchiveService.PathNames)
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
        if (r.ArchivedName is { } a) return $"✓ archived as {a} (the originals were deleted after the verified archive)";
        if (s.Gone) return "⚠ " + GoneText(r);
        if (s.Error is not null) return $"⚠ {s.Error}";
        var parts = new List<string> { $"→ {r.Name}" };
        parts.Add($"{s.Frames.Count} frame(s){(s.Filters.Count > 0 ? $" ({string.Join(", ", s.Filters)})" : "")} + {s.Others.Count} other file(s), {ArchiveService.FormatBytes(s.FrameBytes + s.OtherBytes)}");
        if (s.Frames.Count == 0) parts.Add("⚠ no FITS frames: only the other files would be copied");
        if (s.Links.Count > 0) parts.Add($"⚠ link(s) left out: {string.Join(", ", s.Links.Take(4).Select(Path.GetFileName))}");
        if (s.MixedTargets) parts.Add($"⚠ the frames name more than one target ({string.Join(", ", s.TargetNames.Take(4))})");
        if (s.Target is { } t && !t.Equals(r.Target.Trim(), StringComparison.OrdinalIgnoreCase)) parts.Add($"⚠ Target: the frames say {t}");
        if (s.Target is null && s.Frames.Count > 0 && !r.TargetEdited) parts.Add("⚠ no OBJECT in the frames: Target is the parent folder's name, check it");
        if (s.Night is null)
        {
            if (r.Night.Trim().Length == 0) parts.Add("⚠ no DATE-OBS in the frames, and no date in the folder's name: fill in Date");
            else if (r.Night.Trim() == ArchiveService.DateFromFolderName(s.FolderName))
                parts.Add("⚠ no DATE-OBS in the frames: Date is from the folder name, check it (folder dates are often the morning date)");
        }
        else if (s.Night != r.Night.Trim()) parts.Add($"⚠ Date: the frames say {s.Night}");
        else if (s.NightDoubt is not null && !r.NightEdited) parts.Add($"⚠ check Date: {s.NightDoubt}");
        if (s.Nights.Count > 1) parts.Add($"⚠ the frames are from more than one night ({s.Nights[0]} to {s.Nights[^1]})");
        if (r.NameClash) parts.Add("⚠ another row has the same archive name");
        return string.Join("   ·   ", parts);
    }

    private static string GoneText(ArchiveRow r) =>
        (r.Scan?.Error is null ? "the folder is empty" : "the folder isn't there now (moved, renamed or not connected?)")
        + (r.LastArchive is { } l ? $"; it was archived as {l}" : "");

    private void Persist()
    {
        if (_loading || _cfg is null) return;
        var cfg = _cfg;
        cfg.ArchivePattern = Pattern;
        cfg.ArchiveRows = Rows.Select(r => new ArchiveRowConfig { Use = r.Use, Source = r.Source, Target = r.Target, Night = r.Night, ArchiveFolder = r.ArchiveFolder,
                                                                 TargetEdited = r.TargetEdited, NightEdited = r.NightEdited }).ToList();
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

    /// <summary>For closing the app: cancels the run and waits until it has cleaned up, or has finished
    /// deleting originals.</summary>
    public async Task StopAsync()
    {
        if (!IsRunning) return;
        Cancel();
        if (RunCommand.ExecutionTask is { } run) await run;
    }

    [RelayCommand]
    private async Task Run()
    {
        if (IsRunning) return;
        var ticked = Rows.Where(r => r.Use && r.Source.Trim().Length > 0).ToList();
        foreach (var r in ticked.Where(r => r.Reading.IsCompleted && (r.Target.Trim().Length == 0 || r.Night.Trim().Length == 0)))
            r.Reading = RescanAsync(r);   // the folder may hold frames by now that give the missing name
        if (ticked.Any(r => !r.Reading.IsCompleted))
        {
            IsRunning = true;
            _cts = new CancellationTokenSource();
            Status = "Waiting until the folders of the ticked rows are read";
            try { await Task.WhenAll(ticked.Select(r => r.Reading)).WaitAsync(_cts.Token); }
            catch (OperationCanceledException) { Status = "Cancelled: nothing was archived."; return; }
            finally { IsRunning = false; _cts.Dispose(); _cts = null; }
        }
        // a ticked night that is already archived (its folder gone, its archive found) is skipped, not an error
        var done = ticked.Where(r => r.IsArchived && !Directory.Exists(r.Source.Trim())).ToHashSet();
        var used = ticked.Where(r => !done.Contains(r)).ToList();
        if (used.Count == 0)
        {
            Status = done.Count > 0 ? "✓  The ticked target(s) are already archived: nothing to do." : "⚠  Tick at least one row with a source folder.";
            return;
        }
        // checks before anything is written
        UpdateNames();   // {Today} in the filename standard may be another day by now
        foreach (var r in used)
        {
            string src = Src(r);
            if (!Directory.Exists(src)) continue;   // said in its turn; the other rows go on
            if (!Path.IsPathFullyQualified(r.ArchiveFolder.Trim())) { Status = $"⚠  {r.Name}: choose an archive folder, with its full path."; return; }
            string arc = ArchiveService.FullPath(r.ArchiveFolder);
            if (ArchiveService.IsInside(arc, src) || ArchiveService.IsInside(src, arc))
            { Status = $"⚠  {r.Name}: {ArchiveService.NestedMessage}."; return; }
            if (r.Target.Trim().Length == 0 || r.Night.Trim().Length == 0) { Status = $"⚠  {r.Source}: Target and Date are needed for the name."; return; }
            if (r.NameClash) { Status = $"⚠  Two rows would make the same archive ({r.Name}). Change a Target, Date or the filename standard."; return; }
        }

        IsRunning = true;
        ProgressValue = 0;
        Status = $"Archiving {used.Count} target(s)";
        Log = "";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        foreach (var r in Rows)
            if (done.Contains(r)) r.SetStatus("ok", "Already archived: skipped");
            else if (r.Use && r.Source.Trim().Length > 0) r.SetStatus("wait", "Waiting");
            else r.SetStatus("skip", "Not ticked");
        int good = 0;
        var made = new Dictionary<ArchiveRow, ArchiveService.Result>();
        var ended = new Dictionary<ArchiveRow, string>();   // each row's line in the summary
        // each row's folder, by one path if several rows have it by different ones (a link, a mapped drive)
        var place = used.ToDictionary(r => r, Src);
        SessionLogService.Write($"[Archive] Run: {used.Count} row(s), pattern {Pattern}");
        try
        {
            await Task.Run(() =>
            {
                for (int i = 1; i < used.Count; i++)
                    if (used.Take(i).FirstOrDefault(o => SameFiles(o.Scan, used[i].Scan) && ArchiveService.SamePlace(Src(o), Src(used[i]))) is { } first) place[used[i]] = place[first];
            });
            foreach (var r in used)
            {
                if (ct.IsCancellationRequested) break;
                int rowIdx = used.IndexOf(r);
                ProgressValue = 100.0 * rowIdx / used.Count;
                r.SetStatus("run", "Reading the folder");
                var scan = await Task.Run(() => ArchiveService.Scan(r.Source.Trim(), ct), ct);
                await TakeScanAsync(r, scan);
                AppendLog($"══ {Tag(r)} ══");
                if (r.IsArchived) { good++; End(r, "ok", "Already archived: skipped"); continue; }
                if (scan.Gone) { End(r, "warn", "Not archived: " + GoneText(r)); continue; }
                if (scan.Error is not null) { End(r, "fail", scan.Error); continue; }
                if (r.Target.Trim().Length == 0 || r.Night.Trim().Length == 0) { End(r, "fail", "Target and Date are needed for the name"); continue; }
                if (InUseFunc?.Invoke(Src(r)) is { } who) { End(r, "warn", $"Not archived: {who} is working with this folder. Run it again afterwards"); continue; }
                string name = r.Name;
                string root = ArchiveService.FullPath(r.ArchiveFolder);
                string dir = Path.Combine(root, name);

                // something with this name already there: Replace / Save as _2 / Skip
                r.SetStatus("run", "Looking at what is already in the archive folder");
                ArchiveService.Existing? old;
                try { old = await Task.Run(() => ArchiveService.ExistingAsync(scan, dir, ct), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { End(r, "fail", $"{dir} couldn't be read: {ex.Message}"); continue; }
                if (old is not null)
                {
                    string next = ArchiveService.NextFree(root, name), choice = await AskExistingAsync(dir, next, old);
                    if (choice == "Replace") AppendLog($"Replacing the existing {dir} when the new archive is checked");
                    else if (choice == "Skip") { End(r, "skip", $"Skipped ({name} already exists)"); AppendLog("Skipped."); continue; }
                    else { old = null; name = next; dir = Path.Combine(root, name); AppendLog($"Saving as {name}"); }
                }

                // room for it? (beside an archive it replaces, which is deleted last)
                try
                {
                    // on Mac and Linux every path's root is "/", so ask the folder itself, or the
                    // nearest one that is there
                    string at = root;
                    if (OperatingSystem.IsWindows()) at = Path.GetPathRoot(at)!;
                    else while (!Directory.Exists(at)) at = Path.GetDirectoryName(at)!;
                    var drive = new DriveInfo(at);
                    long need = scan.FrameBytes + scan.OtherBytes;
                    if (drive.IsReady && drive.AvailableFreeSpace < need + (need / 20))
                    { End(r, "fail", $"not enough space on {drive.Name}: {ArchiveService.FormatBytes(drive.AvailableFreeSpace)} free, {ArchiveService.FormatBytes(need)} needed{(old is null ? "" : " beside the existing archive, which is deleted last")}"); continue; }
                }
                catch { /* network paths may not report; the copy itself will fail cleanly if full */ }

                AppendLog($"{(scan.Frames.Count > 0 ? $"{scan.Frames.Count} frame(s) → {name}_frames.zip" : "no frames")}, {scan.Others.Count} other file(s) copied; {ArchiveService.FormatBytes(scan.FrameBytes + scan.OtherBytes)} to {dir}");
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
                var res = await Task.Run(() => ArchiveService.ArchiveAsync(scan, dir, name, r.Target.Trim(), r.Night.Trim(), $"TransitLab v{AppInfo.Version}", prog, ct, old), CancellationToken.None);
                if (!res.Ok)
                {
                    End(r, "fail", res.Message);
                    AppendLog($"✗ {res.Message.TrimEnd('.')}. The originals{(old is null ? "" : " and the existing archive")} are untouched.");
                    continue;
                }
                good++;
                made[r] = res;
                AppendLog($"✓ {res.Message}: {res.ArchiveDir}");
                if (res.Note.Length > 0) AppendLog($"⚠ {res.Note}");
                SessionLogService.Write($"[Archive] {r.Name}: {res.Message} → {res.ArchiveDir} {res.Note}");

                // only now, the originals; rows that share them have to wait for the last one
                if (Sharing(r).Count == 1) await FinishAsync([r]);
                else r.SetStatus("ok", Done(r, "originals kept for now, because another row uses this folder too"));
            }
            foreach (var rows in used.Select(Sharing).Where(g => g.Count > 1).DistinctBy(g => g[0])) await FinishAsync(rows);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppendLog("✗ " + ex.Message); SessionLogService.Write($"[Archive] failed: {ex}"); }
        finally
        {
            foreach (var r in used.Where(r => !ended.ContainsKey(r)))
                if (made.ContainsKey(r)) End(r, "warn", Done(r, "originals kept"));
                else End(r, "skip", ct.IsCancellationRequested ? "Not run (cancelled)" : "Not run (an error stopped the run, see the log)");
            IsRunning = false;
            _cts?.Dispose(); _cts = null;
            AppendLog("\n══ Summary ══\n" + string.Join("\n", used.Select(r => ended[r])));
            Status = $"{(good == used.Count ? "✓" : "⚠")}  {good} of {used.Count} target(s) archived; see the summary in the log.";
            SessionLogService.Write($"[Archive] {Status}");
        }

        // a row in the log: its archive's name, or its folder while it has no Target and Night
        static string Tag(ArchiveRow r) => (r.Target + r.Night).Trim().Length > 0 ? r.Name : r.Source.Trim();

        void End(ArchiveRow r, string kind, string text)
        {
            r.SetStatus(kind, text);
            ended[r] = $"{ArchiveRow.Icon(kind)} {Tag(r)}: {text}";
        }

        string Done(ArchiveRow r, string originals)
        {
            var res = made[r];
            string name = Path.GetFileName(res.ArchiveDir), saved = res.Note.Length > 0 ? "; " + res.Note : name != r.Name ? " as " + name : "";
            return $"Archived and verified ({res.Frames} frames, {res.Others} other files){saved}; {originals}";
        }

        // the rows whose folder is the same as this row's, or lies in the same outer one: they share the originals
        List<ArchiveRow> Sharing(ArchiveRow r)
        {
            string outer = used.Select(o => place[o]).Where(s => ArchiveService.IsInside(place[r], s)).MinBy(s => s.Length)!;
            return used.Where(o => ArchiveService.IsInside(place[o], outer)).ToList();
        }

        static bool SameFiles(ArchiveService.NightScan? a, ArchiveService.NightScan? b) => a is not null && b is not null
            && a.Frames.Count == b.Frames.Count && a.Others.Count == b.Others.Count
            && a.FrameBytes == b.FrameBytes && a.OtherBytes == b.OtherBytes;

        // a row's archive, with its originals' paths as the rows that share the folder have them
        ArchiveService.Result Shared(ArchiveRow r) => place[r] == Src(r) ? made[r]
            : made[r] with { ArchivedFiles = made[r].ArchivedFiles.Select(f => f with { Path = Path.Combine(place[r], Path.GetRelativePath(Src(r), f.Path)) }).ToList() };

        async Task FinishAsync(List<ArchiveRow> rows)
        {
            var ok = rows.Where(made.ContainsKey).ToList();
            if (ok.Count == 0) return;
            var (tried, fine, originals) = ok.Count < rows.Count ? (false, true, "originals kept, because another row with this folder wasn't archived")
                : await OriginalsAsync(rows.Select(r => place[r]).MinBy(p => p.Length)!, ok.Select(Shared).ToList(), ct);
            AppendLog($"→ {originals}");
            foreach (var r in ok)
            {
                SessionLogService.Write($"[Archive] {r.Name}: {originals}");
                End(r, fine && made[r].Note.Length == 0 ? "ok" : "warn", Done(r, originals));
                if (tried) await (r.Reading = RescanAsync(r));   // the row shows what is left, or that it is archived
            }
        }
    }

    /// <summary>The question when something with the archive's name is already there; returns the button's
    /// text. Replace is offered only for an archive, and is the first button only when everything in it is
    /// also in the source folder.</summary>
    private async Task<string> AskExistingAsync(string dir, string next, ArchiveService.Existing old)
    {
        string save = "Save as " + next[Path.GetFileName(dir).Length..];
        string[] buttons = old.Created is null ? [save, "Skip"] : old.OnlyThere > 0 ? [save, "Replace", "Skip"] : ["Replace", save, "Skip"];
        string what = old.Created is null ? "already exists, but it isn't an archive (it has no archive_manifest.txt), so it can't be replaced."
            : $"already exists. It was made on {old.Created} from\n{old.Source}\n\n" + (old.OnlyThere == 0 ? "Everything in it is also in the source folder."
                : $"⚠ {old.OnlyThere} of its files ({old.FramesOnlyThere} of them frames) aren't in the source folder now{(old.OnlyThere == 1 ? ":" : ", for example")} {old.Example}. If you replace it, they are deleted for good.");
        string message = $"{dir}\n\n{what}\n\nWhat should happen to this row?\n\n" + string.Join("\n", buttons.Select(b => b switch
        {
            "Replace" => "Replace: the new archive is made and checked first, then the existing one is deleted.",
            "Skip" => "Skip: this row is left out.",
            _ => $"{b}: a new archive beside it, {next}.",
        }));
        int i = ChooseFunc is null ? -1 : await ChooseFunc("Archive already exists", message, buttons);
        return i < 0 ? "Skip" : buttons[i];
    }

    /// <summary>After the verified archive(s) of a folder: asks about the originals, unless "Don't ask again"
    /// was ticked earlier, and deletes them or not. Returns whether it tried to delete them, whether all is
    /// well, and what became of them.</summary>
    private async Task<(bool Tried, bool Fine, string Text)> OriginalsAsync(string folder, List<ArchiveService.Result> made, CancellationToken ct)
    {
        const string cancelled = "originals kept (cancelled)";
        if (ct.IsCancellationRequested) return (false, true, cancelled);
        var files = made.SelectMany(m => m.ArchivedFiles).ToList();
        if (OriginalsMode == 1) AppendLog("Deleting the originals (set on this tab: delete without asking).");
        else if (OriginalsMode == 2) return (false, true, "originals kept (set on this tab: keep without asking)");
        else
        {
            if (AskRememberFunc is null) return (false, true, "originals kept");
            var once = files.DistinctBy(f => f.Path, ArchiveService.PathNames).ToList();
            var (yes, dontAsk) = await AskRememberFunc("Delete the originals?",
                $"{(made.Count == 1 ? $"The archive of {Path.GetFileName(made[0].ArchiveDir)} was" : $"The {made.Count} archives of this folder were")} verified: every frame in the zip and every copied file matched its original (size and checksum).\n\n{string.Join("\n", made.Select(m => m.ArchiveDir))}\n\nDelete the {once.Count} original file(s) ({ArchiveService.FormatBytes(once.Sum(f => f.Bytes))}) in\n{folder}?\n\nOnly files that were archived are deleted; anything that appeared or changed since is kept.",
                "Delete Originals", "Keep Them",
                "Don't ask again (do the same after every verified archive; change it on the Archive tab)");
            if (dontAsk) OriginalsMode = yes ? 1 : 2;
            if (!yes) return (false, true, "originals kept");
            if (ct.IsCancellationRequested) return (false, true, cancelled);
        }
        // all of this may have changed since the archive was made
        if (InUseFunc?.Invoke(folder) is { } who) return (false, false, $"originals kept, because {who} is working with this folder");
        if (await Task.Run(() => made.Find(m => !ArchiveService.IsStillThere(m))) is { } gone)
            return (false, false, $"originals kept, because {gone.ArchiveDir} is no longer the archive that was made (deleted, moved, replaced or changed since)");
        var d = await Task.Run(() => ArchiveService.DeleteOriginals(folder, files, made.Select(m => m.ArchiveDir).ToArray()));
        return (true, d.Changed + d.Failed == 0, $"{d.Deleted} original(s) deleted"
            + (d.Changed > 0 ? $", {d.Changed} kept because they changed after they were archived" : "")
            + (d.New > 0 ? $", {d.New} new file(s) kept (not archived)" : "")
            + (d.Failed > 0 ? $", {d.Failed} couldn't be deleted (open in another program?)" : ""));
    }

    private static string Src(ArchiveRow r) => ArchiveService.FullPath(r.Source);
}
