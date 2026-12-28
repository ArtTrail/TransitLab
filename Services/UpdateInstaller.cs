using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>What Update Now does next: run the Windows installer, or run the restart script that swaps in the
/// new macOS/Linux app once TransitLab has quit.</summary>
public sealed record UpdateOutcome(bool Ok, string Reason, string? InstallerPath = null, string? RestartScript = null,
                                   string? WorkDir = null);

/// <summary>Downloads and checks an update, then gets it ready to install (#125; StarFix 2.0.1 is the model).
/// Used by Update Now (MainWindowViewModel) and the headless self-test (--selftest-update), so both run the same
/// code. Nothing is installed unless the download is signed and is the TransitLab version the release announces.
/// - Windows: the signed Inno Setup installer; MainWindowViewModel starts it and quits.
/// - macOS: the DMG is mounted read-only (hdiutil attach -nobrowse), TransitLab.app is copied out (ditto) and
///   checked; a script waits for TransitLab to quit, swaps the bundle (the old one kept until the new one is in
///   place) and reopens it. ditto keeps the ad-hoc signature, and a copy made this way has no quarantine flag.
/// - Linux: the tar.gz is unpacked (tar -xzf) and checked; a script waits for TransitLab to quit, swaps the app
///   folder the same way and starts it again.
/// A folder TransitLab can't replace (an admin-owned /Applications, say) is refused before the download, with the
/// release page as the way to update.</summary>
public static class UpdateInstaller
{
    public static async Task<UpdateOutcome> PrepareAsync(UpdateInfo info, IProgress<(long done, long total)>? progress,
                                                         bool relaunch = true, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(info.DownloadUrl))
            return new(false, "this release has no download for this system");
        string? work = null;
        try
        {
            string? target = null;
            if (!OperatingSystem.IsWindows())
            {
                target = OperatingSystem.IsMacOS() ? MacBundlePath() : AppDir();
                if (target is null)
                    return new(false, "TransitLab is not running from its TransitLab.app");
                var refusal = CheckTarget(target);
                if (refusal is not null) return new(false, refusal);
            }

            work = Path.Combine(Path.GetTempPath(), "TransitLab-update-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(work);
            var download = Path.Combine(work, info.AssetName);
            await ExoticInstallService.DownloadFileAsync(info.DownloadUrl, download, progress, ct);

            if (OperatingSystem.IsWindows())
            {
                var w = await UpdateService.VerifyInstallerAsync(download, info.SignatureUrl, info.Version, ct);
                if (!w.Ok) return Fail(work, w.Reason);
                return new(true, "ok", InstallerPath: download, WorkDir: work);
            }

            var signed = await UpdateService.VerifySignatureAsync(download, info.SignatureUrl, ct);
            if (!signed.Ok) return Fail(work, signed.Reason);

            string staged, dll;
            if (OperatingSystem.IsMacOS())
            {
                var mnt = Path.Combine(work, "mnt");
                Directory.CreateDirectory(mnt);
                Run("hdiutil", "attach", "-nobrowse", "-readonly", "-noautoopen", "-mountpoint", mnt, download);
                try
                {
                    staged = Path.Combine(work, "TransitLab.app");
                    Run("ditto", Path.Combine(mnt, "TransitLab.app"), staged);
                }
                finally { TryRun("hdiutil", "detach", mnt, "-force"); }
                dll = Path.Combine(staged, "Contents", "MacOS", "TransitLab.dll");
            }
            else
            {
                staged = Path.Combine(work, "app");
                Directory.CreateDirectory(staged);
                Run("tar", "-xzf", download, "-C", staged);
                dll = Path.Combine(staged, "TransitLab.dll");
            }

            var id = UpdateService.CheckAppIdentity(dll, info.Version);
            if (!id.Ok) return Fail(work, id.Reason);

            var script = Path.Combine(work, "install.sh");
            File.WriteAllText(script, Script(Environment.ProcessId, target!, staged, work, relaunch, LockTool()!));
            return new(true, "ok", RestartScript: script, WorkDir: work);
        }
        catch (Exception ex)
        {
            return Fail(work, ex.Message);
        }
    }

    /// <summary>Why the folder TransitLab runs from can't be swapped for the new one, or null. The swap replaces
    /// the whole folder (macOS: TransitLab.app; Linux: the folder the tar.gz was unpacked into), so its parent must
    /// be writable, it must hold only TransitLab's own files (unpacked straight into ~/Downloads, the "app folder"
    /// is ~/Downloads), and TransitLab's settings must not be inside it (TRANSITLAB_DATA_DIR can put them there).</summary>
    public static string? CheckTarget(string target)
    {
        if (!OperatingSystem.IsWindows() && LockTool() is null)
            return OperatingSystem.IsMacOS() ? "this Mac has no lockf" : "this system has no flock (util-linux)";
        if (!OperatingSystem.IsWindows() && OtherWindowsOpen() > 0)
            return "another TransitLab window is open; close the other TransitLab windows first";
        var parent = Path.GetDirectoryName(target);
        if (parent is null || !CanWrite(parent))
            return $"TransitLab can't write to {parent}";
        var sep = Path.DirectorySeparatorChar;
        var data = Path.GetFullPath(ConfigService.AppDataDir).TrimEnd(sep) + sep;
        if (data.StartsWith(Path.GetFullPath(target).TrimEnd(sep) + sep, ArchiveService.PathNames.Equals("a", "A") ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return "TransitLab keeps its settings inside its own folder";
        if (!OperatingSystem.IsMacOS())
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(target))
            {
                var name = Path.GetFileName(entry);
                if (!IsTransitLabFile(entry, name))
                    return $"TransitLab's folder {target} also holds other files ({name})";
            }
        }
        return null;
    }

    /// <summary>Top-level names in TransitLab's Linux release folder (publish output + LICENSE + README.txt): the
    /// .NET/Avalonia libraries, the TransitLab program, and folders of translated library messages
    /// (*.resources.dll only, such as "de"). The only .json files are TransitLab's own two: any other (an EXOTIC
    /// inits file, or settings an old version kept there) is the user's, and the swap would delete it.</summary>
    static bool IsTransitLabFile(string path, string name)
    {
        if (Directory.Exists(path))
            return Directory.EnumerateFileSystemEntries(path).All(f => f.EndsWith(".resources.dll", StringComparison.Ordinal));
        return name is "TransitLab" or "createdump" or "LICENSE" or "README.txt"
            || name.EndsWith(".dll", StringComparison.Ordinal) || name.EndsWith(".so", StringComparison.Ordinal)
            || name is "TransitLab.deps.json" or "TransitLab.runtimeconfig.json" || name.EndsWith(".pdb", StringComparison.Ordinal);
    }

    /// <summary>Starts the restart script detached (nohup, backgrounded), so it outlives TransitLab, which must
    /// quit next for the script to go ahead. Throws if it could not be started.</summary>
    public static void StartRestartScript(string script)
    {
        var psi = new ProcessStartInfo("/bin/bash") { UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"nohup /bin/bash {Q(script)} >/dev/null 2>&1 &");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("bash did not start");
        // bash -c "... &" only forks the script and returns at once. A timeout means it may still
        // start: the caller then keeps the download (the script cleans up after itself).
        if (!p.WaitForExit(5000))
            throw new TimeoutException("the install step did not start in time");
        if (p.ExitCode != 0)
            throw new InvalidOperationException("the install step did not start");
    }

    /// <summary>Removes a prepared update that won't be installed.</summary>
    public static void Discard(UpdateOutcome outcome)
    {
        try { if (outcome.WorkDir is not null) Directory.Delete(outcome.WorkDir, true); } catch { }
    }

    /// <summary>For an install step whose start timed out: it may still start, so leave a mark that makes it
    /// install nothing (it checks once TransitLab has quit) and clean up.</summary>
    public static void Cancel(UpdateOutcome outcome)
    {
        try { if (outcome.WorkDir is not null) File.WriteAllText(Path.Combine(outcome.WorkDir, "cancel"), ""); }
        catch { Discard(outcome); }   // no mark: remove the update itself, so there is nothing to install
    }

    /// <summary>Where the restart script writes what it did, for Diagnostics.</summary>
    public static string LogPath => Path.Combine(ConfigService.AppDataDir, "logs", "update.log");

    /// <summary>The system file lock the install step runs under: flock (util-linux) on Linux, lockf on macOS.
    /// The kernel releases it when its holder exits, however it exits.</summary>
    static string? LockTool() => _lockTool ??= FindLockTool();   // only a found tool is remembered
    static string? _lockTool;

    /// <summary>Runs the lock tool once with the exact options the script uses, on a scratch file (-n / -t 0 only
    /// so the probe never waits): a flock without -o (busybox) fails this.</summary>
    static string? FindLockTool()
    {
        var candidates = OperatingSystem.IsMacOS()
            ? new[] { ("/usr/bin/lockf", new[] { "-k", "-t", "0" }) }
            : new[] { ("/usr/bin/flock", new[] { "-o", "-n" }),
                      ("/bin/flock",     new[] { "-o", "-n" }) };
        foreach (var (tool, opts) in candidates)
        {
            if (!File.Exists(tool)) continue;
            var probe = Path.Combine(Path.GetTempPath(), "TransitLab-lockprobe-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var psi = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var o in opts) psi.ArgumentList.Add(o);
                psi.ArgumentList.Add(probe);
                psi.ArgumentList.Add("/bin/sh");     // every system has /bin/sh (Debian 11 has no /usr/bin/true)
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(":");
                using var p = Process.Start(psi);
                if (p is not null && p.WaitForExit(5000) && p.ExitCode == 0) return tool;
            }
            catch { }
            finally { try { File.Delete(probe); } catch { } }
        }
        return null;
    }

    /// <summary>Other TransitLab windows running from this install (macOS/Linux), found by their program file;
    /// the update replaces that folder, so they must be closed first.</summary>
    static int OtherWindowsOpen()
    {
        int n = 0;
        var me = Environment.ProcessPath;
        if (me is null) return 0;
        foreach (var p in Process.GetProcessesByName("TransitLab"))
        {
            try { if (p.Id != Environment.ProcessId && p.MainModule?.FileName == me) n++; }
            catch { }
            finally { p.Dispose(); }
        }
        return n;
    }

    /// <summary>The restart script (bash; macOS and Linux). In order:
    /// 1. wait up to 5 min for this TransitLab to quit, else install nothing; stop if TransitLab cancelled the
    ///    update or its files are gone;
    /// 2. run steps 3-6 under the system file lock "&lt;app&gt;.update.lock" (one per install), so two updates of
    ///    the same TransitLab run one at a time. The wait has no limit, so every start of TransitLab happens under
    ///    the lock: step 4 gives up after 5 min and the kernel frees the lock if the holder dies. Known limit: if
    ///    the holder's copy hangs (a stalled network drive), a second queued update waits with it and TransitLab
    ///    stays closed;
    /// 3. if the installed copy is already identical to this update (another update installed it), start
    ///    TransitLab unless it is open, and stop;
    /// 4. wait up to 5 min for every other program running from the folder to quit, else install nothing;
    /// 5. copy the new app next to the old one, then swap; the old one stays until the new one is in place and is
    ///    put back if any step fails;
    /// 6. start TransitLab again (the new one, or the old one) unless one is already open, and keep the lock until
    ///    it shows as running, so a waiting update sees it.
    /// The started TransitLab never holds the lock: flock -o closes it before running the script, and macOS
    /// open(1) has TransitLab launched by the system, not by the script.</summary>
    static string Script(int pid, string target, string staged, string work, bool relaunch, string lockTool)
    {
        bool mac = OperatingSystem.IsMacOS();
        // Programs running from the folder: macOS ps comm= is the executable's full path (-ww: not cut to a
        // terminal width); Linux /proc/<pid>/exe links to it (other users' are skipped).
        string busy = mac
            ? """busy() { ps -ww -axo comm= | awk -v d="$T/" 'index($0,d)==1{f=1} END{exit !f}'; }"""
            : """busy() { for e in /proc/[0-9]*/exe; do case "$(readlink "$e" 2>/dev/null)" in "$T"/*) return 0;; esac; done; return 1; }""";
        // A TransitLab window running from the folder.
        string appRunning = mac
            ? """app_running() { ps -ww -axo comm= | grep -Fxq "$T/Contents/MacOS/TransitLab"; }"""
            : """app_running() { for e in /proc/[0-9]*/exe; do [ "$(readlink "$e" 2>/dev/null)" = "$T/TransitLab" ] && return 0; done; return 1; }""";
        // Run the locked part, waiting for the lock as long as it takes.
        // lockf(1): waits by default; "-k" keeps the lock file after. Without it lockf removes the file, and an update
        // waiting on the removed file and one that makes a new file could both hold "the" lock and swap at once.
        // flock(1): waits by default; "-o" closes the lock's file descriptor before running the command (flock
        // itself keeps the lock until the command ends).
        string locked = mac
            ? $"""{Q(lockTool)} -k "$LOCK" /bin/bash "$0" locked"""
            : $"""{Q(lockTool)} -o "$LOCK" /bin/bash "$0" locked""";
        string copy = mac
            ? """ditto "$S" "$T.new" """
            : """cp -a "$S" "$T.new" && chmod 755 "$T.new/TransitLab" """;
        string start = !relaunch ? """echo "relaunch skipped" """
            : (mac ? """open "$T" """ : """(cd "$T" && nohup ./TransitLab >/dev/null 2>&1 &)""")
              + """; for i in $(seq 1 80); do app_running && break; sleep 0.25; done""";
        // bash needs LF line endings. A raw string keeps this source file's, which are CRLF in a Windows checkout
        // (core.autocrlf), and the Linux and macOS builds are made from such checkouts.
        return ($$"""
            #!/bin/bash
            mkdir -p {{Q(Path.GetDirectoryName(LogPath)!)}}
            exec >> {{Q(LogPath)}} 2>&1
            T={{Q(target)}}; S={{Q(staged)}}; W={{Q(work)}}; LOCK="$T.update.lock"
            start_app() { {{start}}; }
            {{busy}}
            {{appRunning}}
            if [ "$1" = locked ]; then
                # Exit codes for the outer part: 0 installed, 10 already this version,
                # 11 swap failed (old TransitLab kept), 12 other programs still running.
                if diff -rq "$S" "$T" >/dev/null 2>&1; then echo "$(date) $T is already this version"; app_running || start_app; exit 10; fi
                for i in $(seq 1 1200); do busy || break; sleep 0.25; done
                if busy; then echo "$(date) another program is still running from $T; update not installed"; app_running || start_app; exit 12; fi
                rm -rf "$T.new" "$T.old"
                if {{copy}} && mv "$T" "$T.old" && mv "$T.new" "$T"; then
                    rm -rf "$T.old"; echo "$(date) installed $T"; app_running || start_app; exit 0
                fi
                [ -d "$T" ] || mv "$T.old" "$T"; rm -rf "$T.new"; echo "$(date) FAILED; kept the old TransitLab"; app_running || start_app; exit 11
            fi
            echo "$(date) TransitLab update: waiting for process {{pid}}"
            for i in $(seq 1 1200); do kill -0 {{pid}} 2>/dev/null || break; sleep 0.25; done
            if kill -0 {{pid}} 2>/dev/null; then echo "$(date) TransitLab did not quit; update not installed"; rm -rf "$W"; exit 1; fi
            if [ -e "$W/cancel" ] || [ ! -d "$S" ]; then echo "$(date) update cancelled by TransitLab"; rm -rf "$W"; exit 1; fi
            {{locked}}
            rc=$?
            case $rc in
                0|10|11|12) ;;
                # The lock step itself failed (the locked part never ran): start TransitLab again.
                *) echo "$(date) the install step failed (exit $rc); update not installed"; app_running || start_app ;;
            esac
            rm -rf "$W"
            exit $rc
            """).ReplaceLineEndings("\n");
    }

    /// <summary>The .app bundle TransitLab runs from: .../TransitLab.app/Contents/MacOS/ → .../TransitLab.app.</summary>
    internal static string? MacBundlePath()
    {
        var macos = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd('/'));
        var bundle = macos.Parent?.Parent;
        return bundle is not null && macos.Name == "MacOS" && bundle.Name.EndsWith(".app", StringComparison.Ordinal)
            ? bundle.FullName : null;
    }

    static string AppDir() => AppContext.BaseDirectory.TrimEnd('/');

    static bool CanWrite(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".transitlab-write-test-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    static UpdateOutcome Fail(string? work, string reason)
    {
        try { if (work is not null) Directory.Delete(work, true); } catch { }
        return new(false, reason);
    }

    static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{file} did not start");
        var err = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{file} failed ({p.ExitCode}): {err.Result.Trim()}");
    }

    static void TryRun(string file, params string[] args) { try { Run(file, args); } catch { } }

    /// <summary>Single-quotes a path for bash.</summary>
    static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";
}
