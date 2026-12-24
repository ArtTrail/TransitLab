using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using Avalonia.Threading;
using TransitLab.Services;
using TransitLab.ViewModels;

/// <summary>
/// Issue #100, Archive tab: the only copy of a night is never lost, and a night never gets another one's
/// name. Nearly all checks press Run in the tab's view model and answer its questions, on folders made for
/// them in the temp folder. All of them run; the ones that failed are listed at the end.
/// </summary>
static class ArchiveTests
{
    private static string _dir = "";                 // the folder of the check that is running
    private static int _frame;                       // makes every frame's content different
    private static readonly List<string> Asked = []; // the questions of the last run, each with its buttons

    public static void Run()
    {
        Action[] checks =
        [
            FoldersOfTheExoticRun,
            ReplaceKeepsTheOnlyCopy, OnlyAnArchiveCanBeReplaced, ReplaceThatFailsOrIsCancelled, ReplaceWhileAFileInItIsOpen, AnInterruptedRunIsPutRight,
            OnlyItsOwnLeftoversAreRemoved, OnlyWhatIsStillAsArchivedIsDeleted, TwoFilesForOnePlaceInTheArchive, TwoFramesForOnePlaceInTheZip, TheNightItselfByAnotherPath, FramesInSubfolders,
            NightIsTheEveningAtTheTelescope, NamesComeFromTheLights, NamesFollowTheFrames, RunRightAfterChoosingAFolder, LinkedFoldersAreLeftAlone,
            TwoArchivesOfOneNight, OneOfTwoArchivesFails, NothingWhileExoticRuns, AFailedCopyLeavesNothing, ClosingTheApp, NextRunAfterDeleting, TheNewestArchiveOfAFolder, AFolderThatWasMoved,
            SeveralNightsInOneFolder, ADrivesRoot, CancelKeepsTheOriginals, DoNotAskAgain, RowsAfterCancel, AFolderWithoutFrames,
            AFinishedFileIsTaken, TwoWindowsAtOnce, TwoRowsForOneArchive, TheArchiveIsGoneAgain, TheArchiveChangesAgain, OneFolderByTwoPaths, AShortNameThatIsTaken, AnotherProgramReadsTheNewFiles, TheOldArchiveChanges,
            AFrameChangedInTheZip, AnArchiveThatCannotBeRead, FoldersWithTheSameNames, FramesWithoutNames, LinksToNothing,
            NotesInTheArchive, ReadOnlyFoldersInTheArchive, TheNightInsideTheOldArchive, AnArchiveFolderWithoutItsPath,
        ];
        var root = Path.Combine(Path.GetTempPath(), "tl-archive-test-" + Guid.NewGuid().ToString("N")[..8]);
        var failed = new List<string>();
        var context = SynchronizationContext.Current;
        var pcOffset = ArchiveService.PcOffset;
        ArchiveService.PcOffset  = _ => -7;   // the frames are evenings in Arizona: it is night at this PC too then, wherever the tests run
        ArchiveService.WaitScale = 0.02;      // 0.1 s instead of 5 s, and 2.4 s instead of 2 minutes
        // the view model goes on where it is pumped, in Wait
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
        try
        {
            foreach (var check in checks)
            {
                _dir = Path.Combine(root, check.Method.Name);
                try { check(); }
                catch (Exception ex) { failed.Add($"{check.Method.Name}: {ex.Message}"); }
            }
        }
        finally
        {
            ArchiveService.PcOffset  = pcOffset;
            ArchiveService.WaitScale = 1;
            SynchronizationContext.SetSynchronizationContext(context);
            for (int i = 0; i < 3 && Directory.Exists(root); i++)
                try { Directory.Delete(root, true); } catch { }   // with a junction in it, the first try only removes that
        }
        if (failed.Count > 0) throw new Exception($"Archive tab: {failed.Count} of {checks.Length} checks failed\n  " + string.Join("\n  ", failed));
        Console.WriteLine("Archive tab checks passed.");
    }

    // ── an archive that is already there ─────────────────────────────────────────────────────

    static void ReplaceKeepsTheOnlyCopy()
    {
        string src = Night("WASP-12 b/12_20_2026", "WASP-12", "2026-12-20T03:00", 3), made = Full("Archive/WASP-12_2026-12-19");
        var vm = Tab(src);
        Go(vm, delete: true);
        Check(Zipped(made).Length == 3 && !Directory.Exists(src), "the night is archived and its folder removed");

        // later there are new results in the old folder, and a note in the archive
        Write("WASP-12 b/12_20_2026/results/new.csv", "1");
        Write("Archive/WASP-12_2026-12-19/note.txt", "clouds after 3:00");
        Go(vm);
        Check(Zipped(made).Length == 3 && File.Exists(Path.Combine(made, "note.txt")), "the first, highlighted button keeps the only copy of the frames");
        Check(Asked[0].Contains("4 of its files (3 of them frames)") && Asked[0].EndsWith("[Save as _2] [Replace] [Skip]"), "the question says what Replace deletes: " + Asked[0]);
        Check(Files("Archive/WASP-12_2026-12-19_2") is ["archive_manifest.txt", "results/new.csv"], "Save as _2 makes a second archive");

        Go(vm, "Replace");
        Check(Files("Archive/WASP-12_2026-12-19") is ["archive_manifest.txt", "results/new.csv"] && !Directory.Exists(made + ".replaced"), "Replace replaces it");
        Go(vm, "Skip");
        Check(Asked[0].EndsWith("[Replace] [Save as _3] [Skip]"), "Replace comes first when nothing would be lost: " + Asked[0]);
    }

    static void NotesInTheArchive()
    {
        string made = Full("Archive/WASP-12_2026-12-19"), list = Path.Combine(made, "archive_manifest.txt");
        var vm = Tab(Night("night", "WASP-12", "2026-12-20T03:00", 2));
        Write("night/a, b.csv", "1");
        Write("night/empty.txt", "");
        Go(vm);
        File.AppendAllText(list, "# Originals deleted: 2026-12-21 10:00:00\n\n");
        Go(vm, "Skip");
        Check(Asked[0].Contains("Everything in it is also in the source folder."), "a list as the app writes it holds nothing of the user's: " + Asked[0]);
        File.AppendAllText(list, "# Date is right, but clouds from 3:10 on\n");
        Go(vm, "Skip");
        Check(Asked[0].Contains("1 of its files (0 of them frames) aren't in the source folder now: archive_manifest.txt, which somebody added to."), "a note in it does: " + Asked[0]);
        File.WriteAllText(Path.Combine(made, "clouds from 3.10 on.txt"), "");
        Go(vm, "Skip");
        Check(Asked[0].Contains("2 of its files (0 of them frames) aren't in the source folder now, for example "), "so does an empty file with a name of its own: " + Asked[0]);
    }

    static void ReadOnlyFoldersInTheArchive()
    {
        if (!OperatingSystem.IsWindows()) return;   // elsewhere it means that nothing in the folder can be deleted
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 2), made = Full("Archive/WASP-12_2026-12-19");
        Write("night/results/new.csv", "1");
        var vm = Tab(src);
        Go(vm);
        for (int i = 0; i < 2; i++)
        {
            foreach (var dir in new[] { made, Path.Combine(made, "results") }) File.SetAttributes(dir, FileAttributes.ReadOnly);
            Go(vm, "Replace");
            Check(Directory.GetFileSystemEntries(Full("Archive")).Length == 1, $"Replace {i + 1} leaves one archive: {string.Join(", ", Files("Archive"))}: {vm.Rows[0].StatusText}");
        }
    }

    static void TheNightInsideTheOldArchive()
    {
        string made = Full("Archive/WASP-12_2026-12-19"), night = Night("night", "WASP-12", "2026-12-20T03:00", 2);
        Go(Tab(night));
        Directory.Move(night, Path.Combine(made, "Lights"));
        var before = Files("Archive");
        var vm = Tab(Link("Link to Lights", Path.Combine(made, "Lights")));
        Go(vm, "Replace");
        Check(Files("Archive").SequenceEqual(before) && vm.Rows[0].StatusText.Contains("can't be inside the source folder"), $"both are still there: {string.Join(", ", Files("Archive"))}: {vm.Rows[0].StatusText}");
    }

    static void AnArchiveFolderWithoutItsPath()
    {
        Night("night", "WASP-12", "2026-12-20T03:00", 2);
        foreach (var folder in new[] { "", "tl-archive-test" })
        {
            var vm = Tab([(Full("night"), folder)]);
            Go(vm, delete: true);
            Check(Files("night").Length == 2 && !Directory.Exists("tl-archive-test") && vm.Status.Contains("choose an archive folder, with its full path"), $"\"{folder}\" is refused: {vm.Status}");
        }
    }

    static void OnlyAnArchiveCanBeReplaced()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), diary = Write("Archive/WASP-12_2026-12-19/diary.txt", "mine");
        Go(Tab(src));
        Check(File.Exists(diary), "a folder that isn't an archive is left alone");
        Check(Asked[0].EndsWith("[Save as _2] [Skip]"), "it can't be replaced: " + Asked[0]);

        var file = Write("Notes/WASP-12_2026-12-19", "mine");
        var vm = Tab([(src, Full("Notes"))]);
        Go(vm, delete: true);
        Check(Files("Notes").Length == 1 && Files("night").Length == 3 && vm.Rows[0].StatusText.StartsWith($"a file called {file} is in the way"), "nor can a file: " + vm.Rows[0].StatusText);
    }

    static void ReplaceThatFailsOrIsCancelled()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), made = Full("Archive/WASP-12_2026-12-19");
        var vm = Tab(src);
        Go(vm, delete: true);
        Night("night", "WASP-12", "2026-12-20T03:00", 1);
        // still open in another program
        using (new FileStream(Write("night/results/exotic.log", "x"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Go(vm, "Replace");
        Check(vm.Rows[0].IsStatusFail && Zipped(made).Length == 3, "after a failure the old archive is still there: " + vm.Rows[0].StatusText);
        Go(vm, "Replace", meanwhile: () => vm.CancelCommand.Execute(null));
        Check(vm.Rows[0].IsStatusFail && Zipped(made).Length == 3, "after Cancel the old archive is still there: " + vm.Rows[0].StatusText);
        Check(Directory.GetFileSystemEntries(Full("Archive")).Length == 1, "and nothing beside it");
    }

    static void ReplaceWhileAFileInItIsOpen()
    {
        if (!OperatingSystem.IsWindows()) return;   // elsewhere this doesn't stop anything
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), made = Full("Archive/WASP-12_2026-12-19");
        Write("night/results/LightCurve.csv", "1");
        var vm = Tab(src);
        Go(vm);
        using (File.OpenRead(Path.Combine(made, "results", "LightCurve.csv"))) Go(vm, "Replace");
        Check(Files("Archive/WASP-12_2026-12-19").Length == 3 && Zipped(made).Length == 3, "the old archive is still complete");
        Check(Zipped(made + "_2").Length == 3 && vm.Rows[0].StatusText.Contains("saved as WASP-12_2026-12-19_2, because"), "the new one has the next name: " + vm.Rows[0].StatusText);
    }

    static void AnotherProgramReadsTheNewFiles()
    {
        if (!OperatingSystem.IsWindows()) return;   // elsewhere that stops nothing
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), made = Full("Archive/WASP-12_2026-12-19");
        for (int i = 0; i < 30; i++) Write($"night/results/{i}.csv", "1");
        var vm = Tab(src);

        // a sync program opens the new zip as soon as it can, and keeps it open until this is called
        Action Hold(Action whenWaiting)
        {
            FileStream? held = null;
            var stop = false;
            var reader = new Thread(() =>
            {
                while (held is null && !stop)
                    try { held = new FileStream($"{made}.partial/WASP-12_2026-12-19_frames.zip", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); } catch (IOException) { }
            });
            reader.Start();
            void Waiting(object? _, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == "StatusText" && vm.Rows[0].StatusText.StartsWith("Waiting until another program")) whenWaiting(); }
            vm.Rows[0].PropertyChanged += Waiting;
            return () => { stop = true; reader.Join(); held?.Dispose(); vm.Rows[0].PropertyChanged -= Waiting; };
        }

        Action release = () => { };
        release = Hold(() => Task.Delay(400).ContinueWith(_ => release()));   // longer than the few seconds that other steps wait
        Go(vm);
        Check(Zipped(made).Length == 3 && vm.Rows[0].IsStatusOk, "the archive waits until the other program is done: " + vm.Rows[0].StatusText);

        Write("Archive/WASP-12_2026-12-19/note.txt", "only here");
        release = Hold(() => vm.CancelCommand.Execute(null));
        Go(vm, "Replace");
        release();
        Check(Zipped(made).Length == 3 && File.Exists(Path.Combine(made, "note.txt")) && vm.Rows[0].StatusText.StartsWith("cancelled"), "Cancel works meanwhile, and the old archive is still there: " + vm.Rows[0].StatusText);

        Directory.Delete(made, true);
        release = Hold(() => { });
        Go(vm, delete: true);
        release();
        Check(Zipped(made + ".partial").Length == 3 && Files("night").Length == 33 && vm.Rows[0].StatusText.Contains("complete and checked, but it is still called"), "when it takes too long, the finished archive isn't thrown away: " + vm.Rows[0].StatusText);
        Go(vm);
        Check(Zipped(made).Length == 3 && Directory.GetFileSystemEntries(Full("Archive")).Length == 1, "the next run puts it right: " + vm.Rows[0].StatusText);
    }

    static void TheOldArchiveChanges()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), made = Full("Archive/WASP-12_2026-12-19"), aside = made + ".replaced";
        var vm = Tab(src);
        Go(vm);
        var note = Write("Archive/WASP-12_2026-12-19/note.txt", "1");
        Go(vm, "Replace", meanwhile: () => File.WriteAllText(note, "changed after the question"));
        Check(File.Exists(Path.Combine(aside, "note.txt")) && vm.Rows[0].StatusText.Contains($"some of the old archive is still in {aside}: 1 file(s)"), "a file that changed since Replace was chosen stays: " + vm.Rows[0].StatusText);
        Go(vm, "Replace");
        Check(File.Exists(Path.Combine(aside, "note.txt")) && Zipped(made + "_2").Length == 3 && vm.Rows[0].StatusText.Contains("look through it"), "and isn't in the way of the next one: " + vm.Rows[0].StatusText);

        Directory.Delete(aside, true);
        var result = Write("night/results/a.csv", "1");
        Go(vm, "Replace");
        Go(vm, "Replace", meanwhile: () => File.WriteAllText(result, "2"));
        Check(Asked[0].Contains("Everything in it is also in the source folder") && File.ReadAllText(Path.Combine(made, "results", "a.csv")) == "1" && !Directory.Exists(aside) && vm.Rows[0].StatusText.StartsWith("the source folder changed after you chose Replace"),
              "a result that is made again after the question: the old archive keeps the earlier one: " + vm.Rows[0].StatusText);

        Link("Archive/WASP-12_2026-12-19/Darks", Night("Library", "Dark", "2026-06-01T05:00", 2));
        Go(vm, "Replace");
        Check(Files("Library").Length == 2 && vm.Rows[0].StatusText.Contains($"still in {aside}: a linked folder"), "a link in the old archive stays, and the row says so: " + vm.Rows[0].StatusText);

        using (new FileStream(Path.Combine(made, "archive_manifest.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Go(vm, "Replace");
        Check(vm.Rows[0].IsStatusFail && vm.Rows[0].StatusText.Contains("archive_manifest.txt"), "a manifest that is open in another program isn't called missing: " + vm.Rows[0].StatusText);
    }

    static void AFrameChangedInTheZip()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), zipped = Full("Archive/WASP-12_2026-12-19/WASP-12_2026-12-19_frames.zip");
        var vm = Tab(src);
        Go(vm);
        void Put(int bytes)
        {
            using var zip = ZipFile.Open(zipped, ZipArchiveMode.Update);
            zip.GetEntry("WASP-12_001.fits")!.Delete();
            using var frame = zip.CreateEntry("WASP-12_001.fits").Open();
            frame.Write(new byte[bytes]);
        }
        Put(2880);
        Go(vm, "Skip");
        Check(Asked[0].Contains("1 of its files (1 of them frames) aren't in the source folder now"), "a corrected frame of the same size is only in the archive: " + Asked[0]);
        var original = File.ReadAllBytes(Path.Combine(src, "WASP-12_001.fits"));
        File.WriteAllBytes(Path.Combine(src, "WASP-12_001.fits"), new byte[2880]);
        Go(vm, "Skip");
        Check(Asked[0].Contains("Everything in it is also in the source folder."), "until the source folder has it too: " + Asked[0]);
        File.WriteAllBytes(Path.Combine(src, "WASP-12_001.fits"), original);
        File.SetLastWriteTime(zipped, new DateTime(2026, 1, 1));   // as after a copy that doesn't keep the dates
        Go(vm, "Skip");
        Check(Asked[0].Contains("1 of its files (1 of them frames) aren't in the source folder now"), "also when the zip looks older than the list of files: " + Asked[0]);
        Put(5760);
        Go(vm, "Skip");
        Check(Asked[0].Contains("1 of its files (1 of them frames) aren't in the source folder now"), "so is one of another size: " + Asked[0]);
    }

    static void AnArchiveThatCannotBeRead()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), made = Full("Archive/WASP-12_2026-12-19");
        Write("night/results/a.csv", "1");
        var vm = Tab(src);
        Go(vm);
        using (new FileStream(Path.Combine(made, "results", "a.csv"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Go(vm, "Skip");
        Check(string.Concat(Asked).Contains("1 of its files (0 of them frames) aren't in the source folder now"), "a file that is open in another program counts as only there: " + string.Concat(Asked));
        using (var zip = new FileStream(Path.Combine(made, "WASP-12_2026-12-19_frames.zip"), FileMode.Open)) zip.SetLength(zip.Length / 2);
        Go(vm, "Skip");
        Check(string.Concat(Asked).Contains("1 of its files (0 of them frames) aren't in the source folder now"), "so does a zip that was cut short: " + string.Concat(Asked) + vm.Rows[0].StatusText);
    }

    static void FoldersWithTheSameNames()
    {
        // the user's own folders, named like the ones a Replace uses
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), made = Full("Archive/WASP-12_2026-12-19"), aside = made + ".replaced";
        var vm = Tab(src);
        Go(vm);
        Directory.Move(made, aside);
        Go(vm);
        Check(Zipped(made).Length == 3 && Zipped(aside).Length == 3 && Asked.Count == 1, "a copy called .replaced isn't taken for an interrupted Replace: " + vm.Rows[0].StatusText);
        Directory.Delete(aside, true);
        Directory.CreateDirectory(Path.Combine(aside, "to do"));
        Go(vm, "Replace");
        Check(Directory.Exists(Path.Combine(aside, "to do")) && Zipped(made + "_2").Length == 3, "its empty folders stay: " + vm.Rows[0].StatusText);
        Directory.Move(made + "_2", made + "_2.replaced");   // as if the PC had stopped while _2 was being replaced
        Go(vm, "Save as _3");
        Check(Zipped(made + "_3").Length == 3 && Zipped(made + "_2.replaced").Length == 3, "a number whose archive is only there as .replaced is taken: " + string.Concat(Asked));
    }

    static void AShortNameThatIsTaken()
    {
        Write("a long file name.txt", "");
        if (!File.Exists(Full("ALONGF~1.TXT"))) return;   // only some drives have short names
        // the short name that Windows gives the frames' zip
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), results = Write("night/WASP-1~1.ZIP", "the only copy");
        var vm = Tab(src);
        Go(vm, delete: true);
        Check(Files("night").Length == 4 && File.ReadAllText(results) == "the only copy" && vm.Rows[0].StatusText.StartsWith("WASP-1~1.ZIP would overwrite another file"), "it doesn't overwrite the zip: " + vm.Rows[0].StatusText);
    }

    static void AnInterruptedRunIsPutRight()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), made = Full("Archive/WASP-12_2026-12-19");
        var vm = Tab(src);
        Go(vm);
        Directory.Move(made, made + ".replaced");   // as if the PC had stopped in the middle of a Replace
        Write("Archive/WASP-12_2026-12-19.partial/WASP-12_2026-12-19_frames.zip", "half");
        Write("Archive/WASP-12_2026-12-19.partial.0a1b2c3d.tmp", "");
        Go(vm, "Skip");
        Check(Zipped(made).Length == 3, "the old archive has its name back");
        Go(vm, "Replace");
        Check(Zipped(made).Length == 3 && Directory.GetFileSystemEntries(Full("Archive")).Length == 1, "nothing of the interrupted run is left");
    }

    static void OnlyItsOwnLeftoversAreRemoved()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), file = Write("Archive/WASP-12_2026-12-19.partial/file.txt", "x"), same = Write("night/file.txt", "x");
        var vm = Tab(src);
        var other = Write("Archive/WASP-12_2026-12-19.partial.old.tmp", "");
        Go(vm);
        Check(File.Exists(file) && File.Exists(other) && vm.Rows[0].StatusText.Contains("no archive run left it there"), "somebody's folder that has the working folder's name is left alone: " + vm.Rows[0].StatusText);
        var mark = Write("Archive/WASP-12_2026-12-19.partial.0a1b2c3d.tmp", "");
        using (new FileStream(mark, FileMode.Open, FileAccess.Write, FileShare.None)) Go(vm);
        Check(File.Exists(file) && vm.Rows[0].StatusText.EndsWith("another window is making this archive"), "so is another window's: " + vm.Rows[0].StatusText);
        foreach (var (there, here) in new[] { ("y", "x"), ("xy", "x"), ("y", "xy") })
        {
            File.WriteAllText(file, there);
            File.WriteAllText(same, here);
            Go(vm);
            Check(File.Exists(file) && vm.Rows[0].StatusText.Contains("is an unfinished archive, and 1 of its files"), $"so is a file that somebody put into a stopped run's folder ({there}, {here}): {vm.Rows[0].StatusText}");
        }
        File.Delete(same);

        // a run that was stopped while it zipped, or while it copied the other files
        string left = Path.GetDirectoryName(file)!, results = Write("night/results.csv", "1,2,3,4,5");
        File.Delete(file);
        Write("Archive/WASP-12_2026-12-19.partial/WASP-12_2026-12-19_frames.zip", "half a zip");
        Write("Archive/WASP-12_2026-12-19.partial/results.csv", "1,2");
        Go(vm);
        Check(!Directory.Exists(left) && Zipped(Full("Archive/WASP-12_2026-12-19")).Length == 3, "what a stopped run left is removed: " + vm.Rows[0].StatusText);
        Check(!File.Exists(mark), "and its marker: " + mark);
        File.Delete(results);
        File.Delete(Full("Archive/WASP-12_2026-12-19/results.csv"));

        // stopped when the zip was complete, but not yet the rest; meanwhile a frame was deleted by hand
        Directory.Move(Full("Archive/WASP-12_2026-12-19"), left);
        var list = File.ReadAllText(Path.Combine(left, "archive_manifest.txt"));
        File.Delete(Path.Combine(left, "archive_manifest.txt"));
        Write("Archive/WASP-12_2026-12-19.partial.0a1b2c3d.tmp", "");
        var frame = File.ReadAllBytes(Path.Combine(src, "WASP-12_001.fits"));
        File.Delete(Path.Combine(src, "WASP-12_001.fits"));
        Go(vm);
        Check(Zipped(left).Length == 3 && vm.Rows[0].StatusText.Contains("is an unfinished archive, and 1 of its files"), "a complete zip with the only copy of a frame stays: " + vm.Rows[0].StatusText);
        File.WriteAllBytes(Path.Combine(src, "WASP-12_001.fits"), frame);
        File.WriteAllText(Path.Combine(left, "archive_manifest.txt"), list);
        Directory.Move(left, Full("Archive/WASP-12_2026-12-19"));

        // stopped after everything was checked: the previous night of a folder that is used every night
        Directory.Move(Full("Archive/WASP-12_2026-12-19"), Full("Archive/WASP-12_2026-12-19.partial"));
        Write("Archive/WASP-12_2026-12-19.partial.0a1b2c3d.tmp", "");
        File.Delete(Path.Combine(src, "WASP-12_001.fits"));
        Go(vm);
        Check(Zipped(Full("Archive/WASP-12_2026-12-19.partial")).Length == 3 && vm.Rows[0].StatusText.Contains("is a finished archive, and 1 of its files"), "a complete one with the only copy of a frame stays: " + vm.Rows[0].StatusText);
    }

    // ── the originals ────────────────────────────────────────────────────────────────────────

    static void OnlyWhatIsStillAsArchivedIsDeleted()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), notes = Write("night/notes.txt", "version 1"), sheet = Write("night/sheet.xlsx", "x");
        File.SetAttributes(Path.Combine(src, "WASP-12_001.fits"), FileAttributes.ReadOnly);   // doesn't keep it from being deleted
        var vm = Tab(src);
        FileStream? open = null;
        Go(vm, delete: true, meanwhile: () =>
        {
            File.WriteAllText(notes, "version 2");
            Write("night/late.csv", "1");
            if (OperatingSystem.IsWindows()) open = File.OpenRead(sheet);   // elsewhere an open file can be deleted
        });
        open?.Dispose();
        Check(File.Exists(notes) && File.ReadAllText(notes) == "version 2", "a file edited while the question was open is kept");
        Check(vm.Rows[0].StatusText.EndsWith($"; {(open is null ? 4 : 3)} original(s) deleted, 1 kept because they changed after they were archived, 1 new file(s) kept (not archived)"
              + (open is null ? "" : ", 1 couldn't be deleted (open in another program?)")), "the row says what became of each file: " + vm.Rows[0].StatusText);
        Check(vm.Rows[0].InfoText.Contains($"0 frame(s) + {(open is null ? 2 : 3)} other file(s)"), "and what is left: " + vm.Rows[0].InfoText);
        Check(!File.ReadAllText(Full("Archive/WASP-12_2026-12-19/archive_manifest.txt")).Contains("Originals deleted"), "the manifest doesn't say that all of them were deleted");
    }

    static void TheArchiveChangesAgain()
    {
        var written = new DateTime(2026, 12, 20, 8, 0, 0, 500, DateTimeKind.Utc);
        // changed; rounded by the drive to a whole second, or to a hundredth
        foreach (var (later, stays) in new[] { (1.4, true), (0.5, false), (0.004, false) })
        {
            if (Directory.Exists(Full("Archive"))) Directory.Delete(Full("Archive"), true);
            var src = Night("night", "WASP-12", "2026-12-20T03:00", 3);
            File.SetLastWriteTimeUtc(Write("night/notes.txt", "version 1"), written);
            var vm = Tab(src);
            Go(vm, delete: true, meanwhile: () => File.SetLastWriteTimeUtc(Full("Archive/WASP-12_2026-12-19/notes.txt"), written.AddSeconds(later)));
            Check(Files("night").Length == (stays ? 4 : 0), $"a file in the archive is {later} s newer than it was when it was written: {vm.Rows[0].StatusText}");
        }
    }

    static void TwoRowsForOneArchive()
    {
        // both rows' archives get the same name, in one folder given by two paths
        Night("night/Lights", "WASP-12", "2026-12-20T03:00", 3);
        Write("night/results/FinalParams.json", "1");
        Directory.CreateDirectory(Full("Archive"));
        var vm = Tab([(Full("night"), Full("Archive")), (Full("night/Lights"), Link("Link to Archive", Full("Archive")))]);
        Go(vm, "Replace", delete: true);
        Check(Files("night").Length == 4 && vm.Rows[0].StatusText.EndsWith("is no longer the archive that was made (deleted, moved, replaced or changed since)"),
              "one row replaced the other's archive: the originals stay: " + vm.Rows[0].StatusText);
        vm = Tab([(Full("night"), Full("Archive")), (Full("night/Lights"), Full("Archive") + "/../Archive/")]);
        Go(vm, "Replace", delete: true);
        Check(vm.Status.Contains("Two rows would make the same archive"), "the same folder written differently is noticed before: " + vm.Status);
    }

    static void TheArchiveIsGoneAgain()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), made = Full("Archive/WASP-12_2026-12-19");
        File.SetLastWriteTime(Write("night/results/a.csv", "1"), new DateTime(2026, 12, 20, 9, 0, 0));
        var vm = Tab(src);
        Go(vm, delete: true, meanwhile: () => Directory.Delete(made, true));
        Check(Files("night").Length == 4 && vm.Rows[0].IsStatusWarn, "the archive was deleted while the question was open: the originals stay: " + vm.Rows[0].StatusText);
        Go(vm, delete: true, meanwhile: () => File.Delete(Path.Combine(made, "results", "a.csv")));
        Check(Files("night").Length == 4 && vm.Rows[0].IsStatusWarn, "or one file of it: " + vm.Rows[0].StatusText);
        Go(vm, "Replace", delete: true, meanwhile: () => { if (Asked.Count == 2) File.WriteAllText(Path.Combine(made, "results", "a.csv"), "2"); });
        Check(Files("night").Length == 4 && vm.Rows[0].IsStatusWarn, "or one was changed, and has the same size: " + vm.Rows[0].StatusText);
        var list = Path.Combine(made, "archive_manifest.txt");
        Go(vm, "Replace", delete: true, meanwhile: () =>
        {
            if (Asked.Count < 2) return;
            var written = File.GetLastWriteTimeUtc(list);
            File.WriteAllText(list, File.ReadAllText(list).Replace("WASP-12", "WASP-43"));
            File.SetLastWriteTimeUtc(list, written);
        });
        Check(Files("night").Length == 4 && vm.Rows[0].IsStatusWarn, "or another archive with the same file names and sizes took its place: " + vm.Rows[0].StatusText);
        Directory.Delete(made, true);
        Go(vm, delete: true, meanwhile: () => vm.CancelCommand.Execute(null));
        Check(Files("night").Length == 4 && vm.Rows[0].StatusText.EndsWith("originals kept (cancelled)"), "Cancel while the question is open: " + vm.Rows[0].StatusText);
    }

    static void AFinishedFileIsTaken()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), made = Full("Archive/WASP-12_2026-12-19");
        for (int i = 0; i < 60; i++) Write($"night/results/{i:00}.csv", "1");
        var vm = Tab(src);
        void Run(string taken, string button = "", bool cut = false, string? added = null)
        {
            // a virus scanner or a clean-up tool removes a file that was already checked, while the others are copied
            var tool = Task.Run(() =>
            {
                if (!SpinWait.SpinUntil(() => File.Exists($"{made}.partial/results/02.csv"), 5000)) return;
                if (added is not null) File.WriteAllText($"{made}.partial/{added}", "x");
                if (cut) File.WriteAllText($"{made}.partial/{taken}", ""); else File.Delete($"{made}.partial/{taken}");
            });
            Go(vm, button, delete: true);
            tool.Wait();
            Check(Files("night").Length == 63 && vm.Rows[0].IsStatusFail && vm.Rows[0].StatusText.StartsWith(Path.Combine(taken.Split('/')) + " was removed or changed in "), $"without {taken} it isn't an archive, and the originals stay: {vm.Rows[0].StatusText}");
        }
        foreach (var file in new[] { "WASP-12_2026-12-19_frames.zip", "results/00.csv" })
        {
            Run(file);
            Check(!Directory.Exists(Full("Archive")) || Directory.GetFileSystemEntries(Full("Archive")).Length == 0, "nothing is left: " + string.Join(", ", Files("Archive")));
        }
        Run("results/00.csv", cut: true);
        Run("results/00.csv", added: "somebody's.txt");
        Check(Files("Archive") is [var mark, "WASP-12_2026-12-19.partial/somebody's.txt"] && vm.Rows[0].StatusText.Contains("couldn't be removed"), $"only what isn't the run's is left: {string.Join(", ", Files("Archive"))}: {vm.Rows[0].StatusText}");
        Directory.Delete(Full("Archive"), true);
        Go(vm);
        var note = Write("Archive/WASP-12_2026-12-19/note.txt", "only here");
        Run("results/00.csv", "Replace");
        Check(File.Exists(note) && Zipped(made).Length == 3 && Directory.GetFileSystemEntries(Full("Archive")).Length == 1, "the old archive has its name back: " + string.Join(", ", Files("Archive")));
    }

    static void TwoWindowsAtOnce()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 40), made = Full("Archive/WASP-12_2026-12-19");
        for (int i = 0; i < 40; i++) Write($"night/results/{i:00}.csv", new string('x', 5000) + i);
        var scan = ArchiveService.Scan(src);
        Task<ArchiveService.Result> Window(int ms) => Task.Run(async () => { await Task.Delay(ms); return await ArchiveService.ArchiveAsync(scan, made, "WASP-12_2026-12-19", "WASP-12", "2026-12-19", "x", null, default); });
        Check(Window(0).Result.Ok, "one window makes the archive");
        for (int ms = 0; ms < 60; ms += 5)
        {
            // both begin with what a stopped run left: a finished archive without its name
            if (Directory.Exists(made)) Directory.Move(made, made + ".partial");
            Write("Archive/WASP-12_2026-12-19.partial.0a1b2c3d.tmp", "");
            var runs = new[] { Window(0), Window(ms) };
            Task.WaitAll(runs);
            var said = string.Join(" / ", runs.Select(r => r.Result.Message));
            Check(runs.Count(r => r.Result.Ok) <= 1 && runs.All(r => !r.Result.Ok || ArchiveService.IsStillThere(r.Result) && Zipped(made).Length == 40), $"{ms} ms apart, one of them makes a complete archive, or neither does: {said}");
            Check(Directory.GetFileSystemEntries(Full("Archive")).Length == (Directory.Exists(made + ".partial") ? 2 : 1), $"{ms} ms apart: {string.Join(", ", Directory.GetFileSystemEntries(Full("Archive")))}: {said}");
        }
    }

    static void OneFolderByTwoPaths()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), copy = Night("copy", "WASP-12", "2026-12-20T03:00", 3);
        var vm = Tab([(src, Full("Local")), (Link("Link to night", src), Full("NAS"))]);
        Go(vm, delete: true);
        Check(Zipped(Full("Local/WASP-12_2026-12-19")).Length == 3 && Zipped(Full("NAS/WASP-12_2026-12-19")).Length == 3, "both archives have every frame: " + vm.Rows[1].StatusText);
        Check(Asked is [var question] && question.Contains("Delete the 3 original file(s)") && !Directory.Exists(src), "one question for both: " + string.Join("\n", Asked));
        Check(vm.Rows.All(r => r.IsArchived), "both rows are archived: " + vm.Rows[1].InfoText);
        src = Night("night 2", "WASP-12", "2026-12-20T03:00", 3);
        vm = Tab([(src, Full("Local 2")), (copy, Full("NAS 2"))]);
        Go(vm, delete: true);
        Check(Asked.Count == 2 && !Directory.Exists(src) && !Directory.Exists(copy) && Directory.GetFiles(_dir, "*.tmp", SearchOption.AllDirectories).Length == 0, "two folders of the same size are two: " + string.Join("\n", Asked));
    }

    static void LinkedFoldersAreLeftAlone()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 2), library = Night("Library", "Dark", "2026-06-01T05:00", 3);
        Directory.CreateDirectory(Path.Combine(library, "60 s (to do)"));
        Link("night/Darks", library);
        var vm = Tab(src);
        var info = vm.Rows[0].InfoText;
        Go(vm, delete: true);
        Check(Directory.GetFiles(library).Length == 3 && Directory.Exists(Path.Combine(library, "60 s (to do)")), "a linked library isn't emptied");
        Check(Zipped(Full("Archive/WASP-12_2026-12-19")).Length == 2 && info.Contains("⚠ link(s) left out: Darks"), "it isn't archived either, and the row says so: " + info);
    }

    static void LinksToNothing()
    {
        if (OperatingSystem.IsWindows()) return;   // links to files need rights there, and capitals make no difference
        string src = Night("Night", "WASP-12", "2026-12-20T03:00", 2), other = Night("night", "WASP-12", "2026-12-21T03:00", 2);
        File.CreateSymbolicLink(Path.Combine(src, "gone.txt"), Full("nowhere.txt"));
        var vm = Tab([(src, Full("Archive")), (other, Full("Archive"))]);
        var info = vm.Rows[0].InfoText;
        Go(vm, delete: true);
        Check(Zipped(Full("Archive/WASP-12_2026-12-19")).Length == 2 && info.Contains("⚠ link(s) left out: gone.txt"), "a link to a file that is gone stops nothing: " + vm.Rows[0].StatusText);
        Check(Files("Night") is ["gone.txt"] && !Directory.Exists(other) && Asked.Count == 2, "folders that differ in capitals are two folders: " + vm.Rows[1].StatusText);
    }

    static void TwoArchivesOfOneNight()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 3), typed = OperatingSystem.IsWindows() ? src.ToUpperInvariant() : src;
        var vm = Tab([(src, Full("Local")), (typed, Full("NAS"))]);
        Go(vm, delete: true);
        Check(Zipped(Full("Local/WASP-12_2026-12-19")).Length == 3 && Zipped(Full("NAS/WASP-12_2026-12-19")).Length == 3, "both archives have every frame");
        Check(Asked is [var question] && question.Contains("Delete the 3 original file(s)"), "one question, after the last archive: " + string.Join("\n", Asked));
        Check(!Directory.Exists(src) && vm.Rows.All(r => r.IsArchived && r.IsStatusOk && r.StatusText.EndsWith("3 original(s) deleted")), "then the originals are deleted: " + vm.Rows[1].StatusText);
    }

    static void OneOfTwoArchivesFails()
    {
        Night("planet/night 1", "WASP-12", "2026-12-20T03:00", 2);
        Night("planet/night 2", "WASP-12", "2026-12-21T03:00", 2);
        Write("planet/archive_manifest.txt", "");   // so the whole folder can't be archived
        var vm = Tab([(Full("planet/night 1"), Full("NAS")), (Full("planet"), Full("Local"))]);
        Go(vm, delete: true);
        Check(Files("planet").Length == 5 && vm.Rows[0].StatusText.EndsWith("originals kept, because another row with this folder wasn't archived"),
              "nothing is deleted before every row with the folder is archived: " + vm.Rows[0].StatusText);
    }

    static void FoldersOfTheExoticRun()
    {
        var vm = new MainWindowViewModel();
        var ob = vm.Observation;
        var who = vm.Archive.InUseFunc!;
        string lights = Full("night/lights"), next = lights + "2";
        ob.FitsDir = lights;
        ob.DarksDir = Full("darks");
        ob.FlatsDir = Full("flats");
        ob.BiasDir = Full("bias");
        ob.SaveDir = Full("results");
        string[] folders = [lights, ob.DarksDir, ob.FlatsDir, ob.BiasDir, ob.SaveDir];
        foreach (var dir in folders) Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Full("night/lights/Debayered"));
        Directory.CreateDirectory(next);

        Check(who(lights) is null, "before the run the lights are free");
        vm.IsExoticRunning = true;
        foreach (var dir in folders) Check(who(dir) == "EXOTIC", "EXOTIC is working with " + Path.GetFileName(dir));
        Check(who(Full("night/lights/Debayered")) == "EXOTIC", "a folder inside the lights is in use");
        Check(who(Full("night")) == "EXOTIC", "the folder around the lights is in use");
        Check(who(next) is null, "lights2 is beside lights, not in it");
        ob.FitsDir = next;
        Check(who(lights) == "EXOTIC" && who(next) is null, "the run still uses the lights it started with");
        vm.IsExoticRunning = false;
        Check(who(lights) is null, "after the run the lights are free again");

        ob.SaveDir = Full("results");
        ob.BiasDir = "";
        vm.IsExoticRunning = true;
        Check(who(next) == "EXOTIC" && who(lights) is null, "an empty bias folder leaves other folders free");
        vm.IsExoticRunning = false;
    }

    static void NothingWhileExoticRuns()
    {
        string busy = Night("busy", "WASP-12", "2026-12-20T03:00", 2), free = Night("free", "HAT-P-37", "2026-12-20T03:00", 2);
        var vm = Tab([(busy, Full("Archive")), (free, Full("Archive"))]);
        vm.InUseFunc = folder => folder == busy ? "EXOTIC" : null;
        Go(vm, delete: true);
        Check(Files("busy").Length == 2 && vm.Rows[0].StatusText.StartsWith("Not archived: EXOTIC is working"), "the night EXOTIC works on stays as it is: " + vm.Rows[0].StatusText);
        Check(vm.Rows[1].IsStatusOk && !Directory.Exists(free), "the other row goes on: " + vm.Rows[1].StatusText);
        bool started = false;
        vm.InUseFunc = _ => started ? "EXOTIC" : null;
        Go(vm, delete: true, meanwhile: () => started = true);
        Check(Files("busy").Length == 2 && Zipped(Full("Archive/WASP-12_2026-12-19")).Length == 2, "EXOTIC started while the question was open: originals kept: " + vm.Rows[0].StatusText);
        vm.InUseFunc = _ => "a plate solve";
        Go(vm, "Replace", delete: true);
        Check(Files("busy").Length == 2 && vm.Rows[0].StatusText.StartsWith("Not archived: a plate solve is working"), "so does the night whose frames are being solved: " + vm.Rows[0].StatusText);
    }

    static void CancelKeepsTheOriginals()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 2);
        Write("night/results.csv", "1");
        var vm = Tab(src);
        vm.OriginalsMode = 1;   // delete them without asking
        vm.Rows[0].PropertyChanged += (_, e) => { if (e.PropertyName == "StatusText" && vm.Rows[0].StatusText == "Copying file 1 of 1") vm.CancelCommand.Execute(null); };
        Go(vm);
        Check(Files("night").Length == 3 && vm.Rows[0].StatusText.Contains("cancelled"), "Cancel during the last file: " + vm.Rows[0].StatusText);
    }

    static void DoNotAskAgain()
    {
        var vm = Tab(Night("night", "WASP-12", "2026-12-20T03:00", 2));
        Go(vm, remember: true);
        Go(vm, "Replace", delete: true);
        Check(Files("night").Length == 2 && Asked.Count == 1 && vm.Rows[0].StatusText.Contains("keep without asking"), "after \"Keep Them\" the next originals are kept without asking: " + vm.Rows[0].StatusText);
        vm.OriginalsMode = 0;
        Go(vm, "Replace", delete: true, remember: true);
        vm.Rows[0].Source = Night("night 2", "WASP-12", "2026-12-21T03:00", 2);
        Read(vm);
        Go(vm);
        Check(Files("night").Length + Files("night 2").Length + Asked.Count == 0, "after \"Delete Originals\" the next ones are deleted without asking: " + vm.Rows[0].StatusText);
    }

    static void NextRunAfterDeleting()
    {
        var vm = Tab(Night("night 1", "WASP-12", "2026-12-20T03:00", 2));
        Go(vm, delete: true);
        Check(vm.Rows[0].IsArchived && vm.Rows[0].InfoText.StartsWith("✓ archived as WASP-12_2026-12-19"), "the row says that it is archived: " + vm.Rows[0].InfoText);
        Go(vm);
        Check(vm.Status.EndsWith("already archived: nothing to do."), "another Run has nothing to do: " + vm.Status);
        vm.AddRowCommand.Execute(null);
        vm.Rows[1].Source = Night("night 2", "WASP-12", "2026-12-21T03:00", 2);
        Read(vm);
        Go(vm);
        Check(vm.Rows[0].StatusText == "Already archived: skipped" && Zipped(Full("Archive/WASP-12_2026-12-20")).Length == 2, "the next Run skips it and goes on: " + vm.Status);

        // the same folder has the next night, which is lost before it was archived
        vm = Tab(Night("night 1", "WASP-12", "2026-12-22T03:00", 2));
        Directory.Delete(Full("night 1"), true);
        Go(vm);
        Check(!vm.Rows[0].IsArchived && vm.Rows[0].StatusText.StartsWith("Not archived"), "an archive of an earlier night isn't taken for this one's: " + vm.Rows[0].StatusText);
    }

    static void TheNewestArchiveOfAFolder()
    {
        foreach (var (name, day) in new[] { ("a", 20), ("b", 21), ("c", 19), ("d.replaced", 22), ("e.partial", 23) })
            Write($"Archive/{name}/archive_manifest.txt", $"# Archive manifest — {name}\n# Created 2026-12-{day} 10:00:00 by TransitLab\n# Source: {Full("night")}\n");
        Check(ArchiveService.FindArchived(Full("night"), Full("Archive")) == "b", "the last one that is finished and valid: " + ArchiveService.FindArchived(Full("night"), Full("Archive")));
    }

    static void AFolderThatWasMoved()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 2), next = Night("next", "WASP-12", "2026-12-21T03:00", 2);
        Go(Tab(src));
        Directory.Move(src, Full("moved"));   // its originals were kept, and may hold something new by now
        var vm = Tab([(src, Full("Archive")), (next, Full("Archive"))]);
        var info = vm.Rows[0].InfoText;
        Check(!vm.Rows[0].IsArchived && info.StartsWith("⚠ the folder isn't there now") && info.Contains("it was archived as WASP-12_2026-12-19 on 20"), "the row doesn't say it was removed: " + info);
        Go(vm);
        Check(vm.Rows[0].IsStatusWarn && Zipped(Full("Archive/WASP-12_2026-12-20")).Length == 2, "the other row goes on: " + vm.Rows[0].StatusText);
        Check(vm.Log.Contains($"⚠ {src}: Not archived"), "the log names the folder:\n" + vm.Log);
    }

    // ── names ────────────────────────────────────────────────────────────────────────────────

    static void NightIsTheEveningAtTheTelescope()
    {
        var pcOffset = ArchiveService.PcOffset;
        foreach (var (where, ut, card, pc, night, doubt) in new[]
        {
            ("Sydney, 9 pm", "2026-12-20T10:00:00", "SITELONG= 151.2", 11, "2026-12-20", ""),
            ("Tokyo, 6 pm, in degrees, minutes and seconds", "2026-12-20T09:00:00", "LONG-OBS= '+139 45 00'", 9, "2026-12-20", ""),
            ("Auckland, 0:30 am", "2026-12-20T11:30:00", "OBSLONG = '174:46:00'", 13, "2026-12-20", ""),
            ("Hawaii, 2 am", "2026-12-20T12:00:00", "SITELONG= '-155 28 34'", -10, "2026-12-19", ""),
            ("Arizona, 5 am", "2026-12-20T12:10:00", "LONGITUD=              -110.88", -7, "2026-12-19", ""),
            ("Arizona, 8 pm, longitude counted westwards", "2026-12-20T03:00:00", "SITELONG= '110 52 48'", -7, "2026-12-19", ""),
            ("Arizona, midnight, longitude counted westwards", "2026-12-20T07:00:00", "SITELONG= '110 52 48'", -7, "2026-12-19", ""),
            ("Arizona, 8 pm, longitude counted from 0 to 360", "2026-12-20T03:00:00", "SITELONG=               249.12", -7, "2026-12-19", ""),
            ("Sydney, 2 pm: the E is certain, so the time or the place is wrong", "2026-12-20T04:00:00", "SITELONG= '151 12 0 E'", 11, "2026-12-19", "no usable site longitude"),
            ("Germany, no time", "2026-12-20", "SITELONG= 10.5", 1, "2026-12-19", "a date but no time"),
            ("no time and no longitude", "2026-12-20", "SITELAT = 40.7", -7, "2026-12-19", "a date but no time"),
            ("New York, 6 pm, no longitude", "2026-12-19T23:00:00", "SITELAT = 40.7", -5, "2026-12-19", ""),
            ("an offset of its own (MicroObservatory)", "2026-12-15T02:09:21.683-0700", "LONGITUD=              -110.88", -7, "2026-12-14", ""),
            ("Germany, 8 pm, time in TIME-OBS", "2026-12-19", "TIME-OBS= '19:00:00'", 1, "2026-12-19", ""),
            // it is night with either sign: the header counts, not the PC, because the telescope may be far away
            ("Arizona, 2:30 am, seen from Germany", "2026-12-20T09:30:00", "LONGITUD=              -110.88", 1, "2026-12-19", ""),
            ("Siding Spring, 11 pm, seen from Arizona", "2026-12-20T13:00:00", "LONGITUD=             149.0708", -7, "2026-12-20", "2026-12-19 if these headers count"),
            ("Arizona, 2:30 am, longitude counted westwards", "2026-12-20T09:30:00", "SITELONG= '110 52 48'", -7, "2026-12-20", "2026-12-19 if these headers count"),
            ("Arizona, 2:30 am, with a W", "2026-12-20T09:30:00", "SITELONG= '110 52 48 W'", -7, "2026-12-19", ""),
            ("Hawaii, 3 am, no longitude", "2026-12-20T13:00:00", "SITELAT = 19.8", -10, "2026-12-20", "don't say where they were taken"),
            ("Hawaii, 3 am, no longitude, seen from Germany, where it is day", "2026-12-20T13:00:00", "SITELAT = 19.8", 1, "2026-12-20", "don't say where they were taken"),
            ("Sydney, 9 pm, no longitude, seen from Arizona", "2026-12-20T10:00:00", "SITELAT = -33.9", -7, "2026-12-19", "don't say where they were taken"),
        })
        {
            Frame("sites/a.fits", "WASP-12", ut, card);
            ArchiveService.PcOffset = _ => pc;
            var got = ArchiveService.Scan(Full("sites"));
            Check(got.Night == night && (doubt.Length == 0 ? got.NightDoubt is null : got.NightDoubt?.Contains(doubt) == true), $"{where}: {night} ({doubt}), not {got.Night} ({got.NightDoubt})");
        }
        ArchiveService.PcOffset = pcOffset;
        foreach (var hour in new[] { "10", "14" }) Frame($"Japan/{hour}.fits", "WASP-12", $"2026-12-20T{hour}:00:00");
        Check(ArchiveService.Scan(Full("Japan")).Nights is ["2026-12-19"], "without a longitude, a night that goes on past 12 h UT is still one night");

        Frame("no time/a.fits", "WASP-12", "2026-12-20");
        var row = Tab(Full("no time")).Rows[0];
        var info = row.InfoText;
        row.Night = "2026-12-20";
        Check(info.Contains("⚠ check Date: the frames give a date but no time") && !row.InfoText.Contains("check Date"), $"the row asks to look at the date, until one is typed: {info} / {row.InfoText}");
    }

    static void NamesComeFromTheLights()
    {
        // 4 lights among 300 darks from September that only their header gives away, and flats
        // that only their folder does
        Night("night", "m WASP-12", "2026-12-20T03:00", 4, "FILTER  = 'V'");
        for (int i = 0; i < 300; i++) Frame($"night/{(i < 150 ? "a" : "z")}{i}.fits", "WASP-43", "2026-09-05T05:00:00", "IMAGETYP= 'Dark Frame'", "FILTER  = 'Opaque'");
        Night("night/Flats", "FlatWizard", "2026-12-20T00:30", 10, "FILTER  = 'R'");
        Night("night/master_flat", "WASP-12", "2026-12-21T00:30", 2, "FILTER  = 'R'");
        // three more ways to mark a dark
        foreach (var card in new[] { "FRAME   = 'Dark'", "OBSTYPE = 'DARK'", "IMAGETYP= 'zero'" }) Night("night/" + card[..3], "HAT-P-37", "2026-10-05T05:00", 5, card);
        var info = Tab(Full("night")).Rows[0].InfoText;
        Check(info.StartsWith("→ m WASP-12_2026-12-19   ·   3") && info.Contains(" frame(s) (V) + 0") && !info.Contains('⚠'), "only the lights count: " + info);
        info = Tab(Night("darks", "Dark", "2026-09-05T05:00", 3, "IMAGETYP= 'DARK'")).Rows[0].InfoText;
        Check(info.StartsWith("→ Dark_2026-09-04"), "without lights, the other frames do: " + info);
        Night("calibrated/Reduced_flatfielded", "WASP-12", "2026-12-20T03:00", 20);
        info = Tab(Night("calibrated", "Vega", "2026-12-18T03:00", 2)).Rows[0].InfoText;
        Check(info.StartsWith("→ WASP-12_2026-12-17") && info.Contains("more than one target"), "calibrated lights are lights: " + info);
    }

    static void FramesWithoutNames()
    {
        // the same folder every night, and tonight's frames don't say when or of what they are
        var vm = Tab(Night("planet/Tonight", "WASP-12", "2026-12-20T03:00", 2));
        Directory.Delete(Full("planet/Tonight"), true);
        for (int i = 0; i < 2; i++) Frame($"planet/Tonight/{i}.fits", "HAT-P-37", "");
        Go(vm);
        Check(Files("Archive").Length == 0 && vm.Rows[0] is { Target: "HAT-P-37", Night: "" } && vm.Rows[0].InfoText.Contains("fill in Date"), $"not under the previous night's date: {vm.Rows[0].InfoText} {vm.Rows[0].StatusText}");
        for (int i = 0; i < 2; i++) Frame($"planet/Tonight/{i}.fits", "", "2026-12-23T03:00:00");
        Go(vm);
        Check(Zipped(Full("Archive/planet_2026-12-22")).Length == 2 && vm.Rows[0].InfoText.Contains("⚠ no OBJECT in the frames"), "nor under the previous night's target: " + vm.Rows[0].InfoText);
    }

    static void NamesFollowTheFrames()
    {
        // the same folder every night
        var cfg = new AppConfig();
        Tab([(Night("Tonight", "WASP-12", "2026-12-20T03:00", 2), Full("Archive"))], cfg);
        Directory.Delete(Full("Tonight"), true);
        Night("Tonight", "FlatWizard", "2026-12-22T23:30", 2);
        var vm = Tab([], cfg);   // the app is started again, before the first lights are taken
        Directory.Delete(Full("Tonight"), true);
        Night("Tonight", "HAT-P-37", "2026-12-23T03:00", 3);
        Go(vm);
        Check(Zipped(Full("Archive/HAT-P-37_2026-12-22")).Length == 3, "the archive is named after the frames in it: " + string.Join(", ", Files("Archive")));

        vm.Rows[0].Target = "My target";
        vm = Tab([], cfg);
        Check(vm.Rows[0] is { Target: "My target", Night: "2026-12-22" } && vm.Rows[0].InfoText.Contains("⚠ Target: the frames say HAT-P-37"), "what the user typed stays, and the row says what the frames say: " + vm.Rows[0].InfoText);
    }

    static void RunRightAfterChoosingAFolder()
    {
        var vm = Tab(Night("night 1", "WASP-12", "2026-12-20T03:00", 2));
        vm.Rows[0].Source = Night("night 2", "HAT-P-37", "2026-12-21T03:00", 200);
        Check(vm.Rows[0] is { InfoText: "reading the folder", Target: "", Night: "" }, $"the previous folder's names are gone at once: {vm.Rows[0].Target} {vm.Rows[0].InfoText}");
        Go(vm);
        Check(Zipped(Full("Archive/HAT-P-37_2026-12-20")).Length == 200, "Run waits until the folder is read: " + string.Join(", ", Files("Archive")));

        vm.Rows[0].Source = Night("night 3", "WASP-43", "2026-12-22T03:00", 2);
        Thread.Sleep(200);   // it is read by now, but the row doesn't know yet
        vm.Rows[0].Source = Full("night 2");
        Dispatcher.UIThread.RunJobs();
        Check(vm.Rows[0].Target != "WASP-43", "what was read in the folder chosen before doesn't count any more");
        Read(vm);
    }

    static void SeveralNightsInOneFolder()
    {
        for (int i = 0; i < 3; i++) Night($"planet/night {i}", "WASP-12", $"2026-12-2{i}T03:00", 2);
        var info = Tab(Full("planet")).Rows[0].InfoText;
        Check(info.Contains("⚠ the frames are from more than one night (2026-12-19 to 2026-12-21)"), "the row warns: " + info);
    }

    // ── the archive ──────────────────────────────────────────────────────────────────────────

    static void TwoFilesForOnePlaceInTheArchive()
    {
        string src = Night("old archive", "WASP-12", "2026-12-20T03:00", 2);
        var pairs = new List<string[]> { new[] { "WASP-12_2026-12-19_frames.zip" }, new[] { "archive_manifest.txt" } };
        // only where capitals matter
        if (!File.Exists(src + "/WASP-12_000.FITS")) pairs.AddRange([["Report.txt", "report.txt"], ["x.fits", "X.fits"]]);
        foreach (var names in pairs)
        {
            foreach (var n in names) Write("old archive/" + n, "the only copy: " + n);
            var vm = Tab(src);
            Go(vm, delete: true);
            Check(Files("old archive").Length == 2 + names.Length && Files("Archive").Length == 0 && vm.Rows[0].IsStatusFail
                  && vm.Rows[0].StatusText.Contains(names[^1], StringComparison.OrdinalIgnoreCase)
                  && vm.Rows[0].StatusText.Contains(names[0] == "archive_manifest.txt" ? "it is an archive already" : "would overwrite another file of that name"),
                  $"{names[^1]}: refused before anything is written: {vm.Rows[0].StatusText}");
            foreach (var n in names) File.Delete(Path.Combine(src, n));
        }
    }

    static void TwoFramesForOnePlaceInTheZip()
    {
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 1);
        var scan = ArchiveService.Scan(src);
        // Give the scan both names even where the file system won't hold them side by side.
        scan.Frames.Add(Path.Combine(src, "WASP-12_000.FITS"));
        var task = ArchiveService.ArchiveAsync(scan, Full("Archive/WASP-12_2026-12-19"), "WASP-12_2026-12-19",
                                               "WASP-12", "2026-12-19", "x", null, default);
        Wait(task);
        var res = task.Result;
        Check(!res.Ok && res.Message.Contains("WASP-12_000.FITS would overwrite another file of that name")
              && !Directory.Exists(Full("Archive")) && Files("night") is ["WASP-12_000.fits"],
              "two names for one place in the zip are refused before anything is written: " + res.Message);
    }

    static void TheNightItselfByAnotherPath()
    {
        // a MicroObservatory download is named like an archive; the archive folder is a link to the folder it
        // is in, or to the night itself
        string src = Night("MObs/WASP-12_2026-12-19", "WASP-12", "2026-12-20T03:00", 3);
        foreach (var archive in new[] { "MObs", "MObs/WASP-12_2026-12-19/Archive" })
        {
            var vm = Tab([(src, Full(archive))]);
            Go(vm, delete: true);
            Check(Files("MObs").Length == 3 && vm.Status.Contains("can't be inside the source folder"), $"{archive}: refused before anything is done: {vm.Status}");
        }
        foreach (var folder in new[] { "MObs", "MObs/WASP-12_2026-12-19" })
        {
            var vm = Tab([(src, Link("Link to " + Path.GetFileName(folder), Full(folder)))]);
            Go(vm, delete: true);
            Check(Files("MObs").Length == 3 && Directory.GetFileSystemEntries(Full("MObs")).Length == 1 && vm.Rows[0].IsStatusFail,
                  $"{folder}: refused, and the night is still there: {string.Join(", ", Files("MObs"))}: {vm.Rows[0].StatusText}");
        }
    }

    static void FramesInSubfolders()
    {
        Night("night/Lights", "WASP-12", "2026-12-20T03:00", 2);
        Night("night/Darks", "Dark", "2026-12-20T02:00", 1);
        Write("night/results/a, b.csv", "1");
        var vm = Tab(Full("night"));
        Go(vm);
        Check(Zipped(Full("Archive/WASP-12_2026-12-19")) is ["Darks/Dark_000.fits", "Lights/WASP-12_000.fits", "Lights/WASP-12_001.fits"], "every frame is in the zip: " + vm.Rows[0].StatusText);
        Go(vm, "Skip");
        Check(Asked[0].Contains("Everything in it is also in the source folder."), "and is found again: " + Asked[0]);
    }

    static void AFailedCopyLeavesNothing()
    {
        if (!OperatingSystem.IsWindows()) return;   // only there can a program lock a part of a file
        string src = Night("night", "WASP-12", "2026-12-20T03:00", 2);
        using var report = new FileStream(Write("night/results/report.pdf", new string('x', 3 << 20)), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        report.Lock(2 << 20, 1 << 20);
        var vm = Tab(src);
        Go(vm, delete: true);
        Check(vm.Rows[0].IsStatusFail && Files("Archive").Length == 0, "no half file stays: " + string.Join(", ", Files("Archive")));
    }

    static void ClosingTheApp()
    {
        var vm = Tab(Night("night", "WASP-12", "2026-12-20T03:00", 100));
        var run = vm.RunCommand.ExecuteAsync(null);
        var stop = vm.StopAsync();
        bool waits = !stop.IsCompleted;   // the run goes on on this thread, so it can't have ended yet
        Wait(stop);
        Check(waits && run.IsCompleted && Files("night").Length == 100 && Files("Archive").Length == 0, "the app waits until the run has cleaned up");
    }

    static void RowsAfterCancel()
    {
        var vm = Tab([(Night("night 1", "WASP-12", "2026-12-20T03:00", 200), Full("Archive")), (Night("night 2", "WASP-12", "2026-12-21T03:00", 2), Full("Archive"))]);
        var run = vm.RunCommand.ExecuteAsync(null);   // comes back while the first folder is being read
        vm.CancelCommand.Execute(null);
        Wait(run);
        Check(vm.Rows.All(r => r.StatusText == "Not run (cancelled)") && vm.Log.Contains("WASP-12_2026-12-20: Not run (cancelled)"), "no row looks busy: " + string.Join(", ", vm.Rows.Select(r => r.StatusText)));
    }

    static void ADrivesRoot()
    {
        string top = Path.GetPathRoot(_dir)!;
        Check(ArchiveService.FullPath(top) == top && (!OperatingSystem.IsWindows() || ArchiveService.FullPath(top.TrimEnd('\\')) == top), "a drive's root keeps its slash");
        Check(ArchiveService.IsInside(Full("Archive"), top) && !ArchiveService.IsInside(top, Full("Archive")) && !ArchiveService.IsInside(Full("night 2"), Full("night")), "a folder on the drive is inside it");
        Frame("stick/$RECYCLE.BIN/old.fits", "WASP-43", "2026-06-01T03:00:00");
        Check(ArchiveService.Scan(Night("stick", "WASP-12", "2026-12-20T03:00", 2)) is { Frames.Count: 2, Target: "WASP-12" }, "Windows' own folders there are left out");
    }

    static void AFolderWithoutFrames()
    {
        Write("WASP-12 b/12_20_2026/a.csv", "1");
        Go(Tab(Full("WASP-12 b/12_20_2026")));
        var manifest = File.ReadAllText(Full("Archive/WASP-12 b_2026-12-20/archive_manifest.txt"));
        Check(manifest.Contains("# Frames: none (no zip made)") && !manifest.Contains(".zip"), "the manifest names no zip that isn't there:\n" + manifest);
    }

    // ── making a night, and pressing Run ─────────────────────────────────────────────────────

    static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }

    static string Full(string path) => Path.GetFullPath(Path.Combine(_dir, path));

    static string Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
        File.WriteAllText(Full(path), text);
        return Full(path);
    }

    /// <summary>A FITS header without an image. An empty target or time is left out.</summary>
    static void Frame(string path, string target, string dateObs, params string[] cards)
    {
        string[] names = [target.Length > 0 ? $"OBJECT  = '{target}'" : "", dateObs.Length > 0 ? $"DATE-OBS= '{dateObs}'" : ""];
        string[] all = ["SIMPLE  =                    T", "BITPIX  =                    8", "NAXIS   =                    0",
                        .. names.Where(n => n.Length > 0), .. cards, $"FRAMENO = {++_frame}", "END"];
        Write(path, string.Concat(all.Select(c => c.PadRight(80))).PadRight(2880));
    }

    /// <summary>A folder with frames two minutes apart, the first one at this time (UT).</summary>
    static string Night(string folder, string target, string start, int frames, params string[] cards)
    {
        var t = DateTime.Parse(start, CultureInfo.InvariantCulture);
        for (int i = 0; i < frames; i++) Frame($"{folder}/{target}_{i:000}.fits", target, t.AddMinutes(2 * i).ToString("s", CultureInfo.InvariantCulture), cards);
        return Full(folder);
    }

    /// <summary>A link to a folder: a junction on Windows, where that needs no rights.</summary>
    internal static string Link(string path, string folder)
    {
        path = Full(path);
        if (OperatingSystem.IsWindows())
            Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{path}\" \"{folder}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!.WaitForExit();
        else Directory.CreateSymbolicLink(path, folder);
        Check(Directory.Exists(path), "the link is made");
        return path;
    }

    /// <summary>The files in a folder and below it, sorted, with / between folders.</summary>
    static string[] Files(string folder) => !Directory.Exists(Full(folder)) ? [] :
        Directory.GetFiles(Full(folder), "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Full(folder), f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    /// <summary>What an archive's zip of frames holds.</summary>
    static string[] Zipped(string archive)
    {
        if (!Directory.Exists(archive) || Directory.GetFiles(archive, "*_frames.zip") is not [var file]) return [];
        using var zip = ZipFile.OpenRead(file);
        return zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToArray();
    }

    static ArchiveViewModel Tab(string source) => Tab([(source, Full("Archive"))]);

    /// <summary>The tab with a row for each night, once the folders are read. No rows: the ones saved
    /// in the settings.</summary>
    static ArchiveViewModel Tab((string Source, string Archive)[] rows, AppConfig? cfg = null)
    {
        var vm = new ArchiveViewModel();
        vm.Init(cfg ?? new AppConfig());
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0) vm.AddRowCommand.Execute(null);
            vm.Rows[i].ArchiveFolder = rows[i].Archive; vm.Rows[i].Source = rows[i].Source;
        }
        Read(vm);
        return vm;
    }

    static void Read(ArchiveViewModel vm) => Wait(Task.WhenAll(vm.Rows.Select(r => r.Reading)));

    /// <summary>Presses Run. When the archive exists, presses the button that starts with this text, or else
    /// the first one.</summary>
    static void Go(ArchiveViewModel vm, string button = "", bool delete = false, Action? meanwhile = null, bool remember = false)
    {
        Asked.Clear();
        vm.ChooseFunc = (_, text, buttons) =>
        {
            Asked.Add($"{text} {string.Join(" ", buttons.Select(b => $"[{b}]"))}");
            meanwhile?.Invoke();
            return Task.FromResult(Array.FindIndex(buttons, b => b.StartsWith(button)));
        };
        vm.AskRememberFunc = (_, text, _, _, _) => { Asked.Add(text); meanwhile?.Invoke(); return Task.FromResult((delete, remember)); };
        Wait(vm.RunCommand.ExecuteAsync(null));
        Read(vm);
    }

    static void Wait(Task task)
    {
        var clock = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            if (clock.Elapsed.TotalSeconds > 30) throw new TimeoutException("still not finished after 30 s");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }
        Dispatcher.UIThread.RunJobs();   // what was posted last: status texts
        task.GetAwaiter().GetResult();
    }
}
