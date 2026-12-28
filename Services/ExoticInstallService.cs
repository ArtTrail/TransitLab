using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

public record PythonInfo(string Version, string ExePath)
{
    public static bool IsCompatible(string version, int minMinor = 10, int maxMinor = int.MaxValue)
    {
        var parts = version.Split('.');
        if (parts.Length < 2) return false;
        return int.TryParse(parts[0], out var maj) &&
               int.TryParse(parts[1], out var min) &&
               maj == 3 && min >= minMinor && min <= maxMinor;
    }

    public static bool IsOutOfSupportedRange(string version)
    {
        var parts = version.Split('.');
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], out var maj) || !int.TryParse(parts[1], out var min)) return false;
        return maj != 3 || min < 10 || min > 12;
    }

    /// <summary>The Python versions the EXOTIC pre-release installs on. Two of its requirements,
    /// colour-demosaicing 0.2.7 and colour-science 0.4.7, don't allow 3.15 yet. When newer releases of
    /// both do, the upper end has to follow.</summary>
    public const int PrereleaseMinMinor = 12, PrereleaseMaxMinor = 14;
    public static bool SupportsPrerelease(string? version) =>
        version is not null && IsCompatible(version, PrereleaseMinMinor, PrereleaseMaxMinor);
}

public static class ExoticInstallService
{
    public const  string PyVersion       = "3.10.11";
    public const  string PyUrl           = "https://www.python.org/ftp/python/3.10.11/python-3.10.11-amd64.exe";
    public const  string PyInstallerName = "python-3.10.11-amd64.exe";

    // Embeddable zip — no Windows Installer, no registry; used as fallback when the MSI fails
    public const  string PyEmbedUrl      = "https://www.python.org/ftp/python/3.10.11/python-3.10.11-embed-amd64.zip";
    public const  string PyEmbedName     = "python-3.10.11-embed-amd64.zip";
    public static string PyEmbedPath     => Path.Combine(Path.GetTempPath(), PyEmbedName);

    // Pre-release environment base interpreter — some EXOTIC branches now declare
    // Requires-Python >=3.12, which the Stable-oriented 3.10.11 interpreter above can't
    // satisfy. Kept fully separate from PyVersion/PyUrl/PyInstallerName so Stable's
    // install is completely unaffected.
    public const  string PyVersion312       = "3.12.10";
    public const  string PyUrl312           = "https://www.python.org/ftp/python/3.12.10/python-3.12.10-amd64.exe";
    public const  string PyInstallerName312 = "python-3.12.10-amd64.exe";
    public static string PyInstallerPath312 =>
        Path.Combine(Path.GetTempPath(), PyInstallerName312);

    private const string PrereleaseBranch = "michael_fitzgeralds_wonderful_branch_of_magic";
    public  const string PrereleaseBranchName = PrereleaseBranch;   // issue #96: the update check compares against this branch
    private const string PrereleaseRepository = "git+https://github.com/rzellem/EXOTIC";
    internal const string DefaultPrereleaseUrl = PrereleaseRepository + ".git@" + PrereleaseBranch;
    private const string PrereleaseWheelhouseUrl =
        "https://api.github.com/repos/rzellem/EXOTIC/contents/wheelhouse?ref=" + PrereleaseBranch;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(15),
        DefaultRequestHeaders = { { "User-Agent", "Mozilla/5.0" } },
    };

    // ── Python detection ──────────────────────────────────────────────────────

    /// <param name="maxMinor">
    /// Upper bound on Python's minor version. When set (Stable passes 12, EXOTIC 4.3.1's
    /// supported ceiling; Pre-release passes 14), an in-range interpreter is preferred; only if
    /// NONE exists does the search fall back to a newer one so Check System can still detect it
    /// and warn. The generic callers leave this unbounded.
    /// </param>
    public static async Task<PythonInfo?> FindPythonAsync(
        CancellationToken ct = default, int minMinor = 10, int maxMinor = int.MaxValue)
    {
        // Prefer an interpreter inside the supported range. Fall back to an unbounded search
        // only when a ceiling was requested and nothing in-range turned up — that returns a
        // too-new interpreter (e.g. 3.13) which the caller flags via IsOutOfSupportedRange.
        var inRange = await FindInRangeAsync(ct, minMinor, maxMinor);
        if (inRange != null || maxMinor == int.MaxValue) return inRange;
        return await FindInRangeAsync(ct, minMinor, int.MaxValue);
    }

    private static async Task<PythonInfo?> FindInRangeAsync(CancellationToken ct, int minMinor, int maxMinor)
    {
        // 1. py launcher lists all installed versions
        var fromLauncher = await FindViaPyLauncherAsync(ct, minMinor, maxMinor);
        if (fromLauncher != null) return fromLauncher;

        // 2. macOS absolute paths first — app bundles don't inherit shell PATH,
        //    so Xcode's python3 (3.9) would otherwise win over a newer Python.org install.
        //    Listed newest-first so a minMinor:12 search prefers a real 3.12 install.
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var macosPaths = new[]
            {
                "/Library/Frameworks/Python.framework/Versions/3.12/bin/python3.12",
                "/usr/local/bin/python3.12",
                "/opt/homebrew/bin/python3.12",
                Path.Combine(home, ".pyenv", "shims", "python3.12"),
                "/Library/Frameworks/Python.framework/Versions/3.10/bin/python3.10",
                "/usr/local/bin/python3.10",
                "/opt/homebrew/bin/python3.10",
                "/Library/Frameworks/Python.framework/Versions/3.9/bin/python3.9",
                "/usr/local/bin/python3.9",
                "/opt/homebrew/bin/python3.9",
                "/Library/Frameworks/Python.framework/Versions/3.8/bin/python3.8",
                "/usr/local/bin/python3.8",
                Path.Combine(home, ".pyenv", "shims", "python3.10"),
                Path.Combine(home, ".pyenv", "shims", "python3"),
            };
            foreach (var absPath in macosPaths)
            {
                if (!File.Exists(absPath)) continue;
                var p = await ProbeExeAsync(absPath, ct, minMinor, maxMinor);
                if (p != null) return p;
            }
        }

        // 3. python3.12 / python3.10 / python3 / python on PATH (newest-first)
        foreach (var cmd in new[] { "python3.12", "python3.11", "python3.10", "python3.9", "python3", "python" })
        {
            var p = await ProbeExeAsync(cmd, ct, minMinor, maxMinor);
            if (p != null) return p;
        }

        // 4. Common install paths (Windows)
        var fromScan = ScanCommonPaths(minMinor, maxMinor);
        if (fromScan != null) return fromScan;

        // 4. Derive python.exe from exotic.exe — covers conda envs and pip --user installs
        //    that the above steps miss (e.g. miniconda3\envs\exotic_env\python.exe)
        var exoticExe = ExoticFinder.Find("");
        if (!string.IsNullOrEmpty(exoticExe))
        {
            var scriptsDir = Path.GetDirectoryName(exoticExe);
            var envDir     = scriptsDir is not null ? Path.GetDirectoryName(scriptsDir) : null;
            if (envDir is not null)
            {
                foreach (var name in new[] { "python.exe", "python3.exe" })
                {
                    var candidate = Path.Combine(envDir, name);
                    if (!File.Exists(candidate)) continue;
                    var ver = await GetVersionAsync(candidate, ct);
                    if (ver is not null && PythonInfo.IsCompatible(ver, minMinor, maxMinor))
                        return new PythonInfo(ver, candidate);
                }
            }
        }

        // 5. python3.13 and python3.14 by name, then the py launcher's lines that step 1 doesn't read. Last,
        //    so that a Python found without them stays the choice: it may be the one that has EXOTIC.
        foreach (var cmd in NewerPythonCommands(OperatingSystem.IsMacOS()))
        {
            var p = await ProbeExeAsync(cmd, ct, minMinor, maxMinor);
            if (p != null) return p;
        }
        return await FindViaPyLauncherAsync(ct, minMinor, maxMinor, PyLauncherLine64);
    }

    // On a Mac also by absolute path (see step 2).
    private static IEnumerable<string> NewerPythonCommands(bool mac)
    {
        string[] commands = ["python3.13", "python3.14"];
        string[] macPaths =
        [
            "/Library/Frameworks/Python.framework/Versions/3.13/bin/python3.13",
            "/usr/local/bin/python3.13",
            "/opt/homebrew/bin/python3.13",
            "/Library/Frameworks/Python.framework/Versions/3.14/bin/python3.14",
            "/usr/local/bin/python3.14",
            "/opt/homebrew/bin/python3.14",
        ];
        return mac ? commands.Concat(macPaths) : commands;
    }

    // Each line of "py -0p": " -V:3.11 *        C:\...\Python311\python.exe"
    private const string PyLauncherLine = @"-V:(\d+\.\d+)\s+\*?\s+(.+python\.exe)";
    // Launchers before Python 3.11 write " -3.10-64 *", the Python Install Manager " -V:3.14[-64] *".
    private const string PyLauncherLine64 = @"^-(?:V:)?(\d+\.\d+)(?:-64|\[-64\])\s+\*?\s*(\S.*python\.exe)";

    private static async Task<PythonInfo?> FindViaPyLauncherAsync(CancellationToken ct, int minMinor, int maxMinor = int.MaxValue, string pattern = PyLauncherLine)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var output = await RunCaptureAsync("py", "-0p", ct);
            foreach (var line in output.Split('\n'))
            {
                var m = Regex.Match(line.Trim(), pattern, RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                var verShort = m.Groups[1].Value;
                var path     = m.Groups[2].Value.Trim();
                if (!File.Exists(path)) continue;
                var full = await GetVersionAsync(path, ct) ?? verShort;
                if (PythonInfo.IsCompatible(full, minMinor, maxMinor)) return new PythonInfo(full, path);
            }
        }
        catch { }
        return null;
    }

    private static async Task<PythonInfo?> ProbeExeAsync(string exe, CancellationToken ct, int minMinor, int maxMinor = int.MaxValue)
    {
        try
        {
            var ver = await GetVersionAsync(exe, ct);
            if (ver == null || !PythonInfo.IsCompatible(ver, minMinor, maxMinor)) return null;
            var path = await RunCaptureAsync(exe, "-c \"import sys; print(sys.executable)\"", ct);
            path = path.Trim();
            return File.Exists(path) ? new PythonInfo(ver, path) : null;
        }
        catch { return null; }
    }

    /// <summary>Runs "&lt;exe&gt; --version" and parses the result — public so callers can check an
    /// already-existing venv's own interpreter version (e.g. to detect a stale venv built from
    /// an older base Python before rebuilding it).</summary>
    public static async Task<string?> GetVersionAsync(string exe, CancellationToken ct)
    {
        try
        {
            var out1 = await RunCaptureAsync(exe, "--version", ct);
            var m = Regex.Match(out1, @"Python (\d+\.\d+\.\d+)");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch { return null; }
    }

    private static PythonInfo? ScanCommonPaths(int minMinor, int maxMinor = int.MaxValue)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new[]
        {
            Path.Combine(local, "Programs", "Python"),
            @"C:\Python312", @"C:\Python311", @"C:\Python310", @"C:\Python39", @"C:\Python38",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Python312"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Python310"),
        };
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            var dirs = new[] { root }.Concat(
                Directory.GetDirectories(root, "Python3*", SearchOption.TopDirectoryOnly));
            foreach (var dir in dirs)
            {
                var exe = Path.Combine(dir, "python.exe");
                if (!File.Exists(exe)) continue;
                var dm = Regex.Match(Path.GetFileName(dir), @"Python(\d)(\d+)");
                if (!dm.Success) continue;
                var ver = $"{dm.Groups[1].Value}.{dm.Groups[2].Value}";
                if (PythonInfo.IsCompatible(ver, minMinor, maxMinor)) return new PythonInfo(ver, exe);
            }
        }
        return null;
    }

    // ── Validation ───────────────────────────────────────────────────────────

    /// <summary>
    /// Returns true if the Python exe can actually import core modules.
    /// A Python installation whose files were deleted/moved without uninstalling
    /// can pass a --version check but fail immediately when importing anything.
    /// </summary>
    public static async Task<bool> ValidatePythonAsync(string exePath, CancellationToken ct = default)
    {
        try
        {
            var result = await RunCaptureAsync(exePath, "-c \"import encodings, os; print('ok')\"", ct);
            return result.Trim() == "ok";
        }
        catch { return false; }
    }

    // ── Download ──────────────────────────────────────────────────────────────

    public static async Task DownloadFileAsync(
        string url, string dest,
        IProgress<(long done, long total)>? progress,
        CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? -1L;
        await using var src  = await response.Content.ReadAsStreamAsync(ct);
        await using var file = new FileStream(dest, FileMode.Create, FileAccess.Write);
        var buf = new byte[81920];
        long done = 0;
        int  read;
        while ((read = await src.ReadAsync(buf, ct)) > 0)
        {
            await file.WriteAsync(buf.AsMemory(0, read), ct);
            done += read;
            progress?.Report((done, total));
        }
    }

    // ── Install Python ────────────────────────────────────────────────────────

    public static Task<string?> InstallPythonAsync(
        string installerPath, IProgress<string>? log, CancellationToken ct) =>
        InstallPythonAsync(installerPath, PyVersion, "Python310", log, ct);

    /// <param name="versionLabel">Used only for log text and to decide whether the embeddable
    /// 1603 fallback (3.10-only today) applies — it never affects which installer actually runs.</param>
    /// <param name="dirName">Expected install-dir leaf name (e.g. "Python312") used to locate the
    /// interpreter after a successful MSI install, since Windows installer version-numbers the
    /// default install path and there's no other reliable way to know it from the exit code alone.</param>
    public static async Task<string?> InstallPythonAsync(
        string installerPath, string versionLabel, string dirName, IProgress<string>? log, CancellationToken ct)
    {
        // Pre-flight: remove any stale Windows registry entry for this Python version.
        // If files were deleted manually without uninstalling, the MSI database still
        // has a product record and the fresh installer will fail with exit code 1603.
        // Running /uninstall first clears that record; it's a no-op if nothing is registered.
        Report(log,"Removing any existing Python registration…");
        using (var uninst = Process.Start(new ProcessStartInfo(installerPath, "/uninstall /quiet")
               { UseShellExecute = true }))
        {
            if (uninst is not null) await uninst.WaitForExitAsync(ct);
        }

        Report(log,"Launching Python installer…");
        Report(log,"  A UAC prompt may appear — please click Yes to allow the installation.");

        var msiLog = Path.Combine(Path.GetTempPath(), "python_install_msi.log");
        if (File.Exists(msiLog)) File.Delete(msiLog);

        // InstallAllUsers=1: system-wide install (Program Files).  Uses HKLM instead of HKCU
        // for MSI registration, bypassing any corrupted per-user MSI entries left behind
        // when a previous install was deleted manually rather than through the uninstaller.
        // Include_launcher=0: skip py.exe launcher to avoid conflicts with existing system launcher.
        // PrependPath=0: every caller below resolves this interpreter via its known fixed
        // install path (see knownPaths below), never via a bare "python"/"pip" PATH lookup —
        // so there's no reason to touch the user's system-wide PATH at all. Prepending it would
        // silently make "python"/"pip" resolve to this 3.10.11 install everywhere else on the
        // machine too, ahead of whatever the user already had (their own venvs, IDE configs,
        // other scripts) — a real, unforced side effect this app has no need to cause.
        // /log: write verbose MSI log so failures can be diagnosed.
        var args = $"/quiet InstallAllUsers=1 PrependPath=0 Include_pip=1 Include_launcher=0 Include_test=0 /log \"{msiLog}\"";
        using var proc = Process.Start(new ProcessStartInfo(installerPath, args)
        {
            UseShellExecute = true,
        }) ?? throw new InvalidOperationException("Cannot start Python installer.");

        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            if (File.Exists(msiLog))
            {
                var lines = await File.ReadAllLinesAsync(msiLog, ct);
                var relevant = lines
                    .Where(l => l.Contains("Error", StringComparison.OrdinalIgnoreCase)
                             || l.Contains("failed", StringComparison.OrdinalIgnoreCase)
                             || l.Contains("return value 3", StringComparison.OrdinalIgnoreCase))
                    .Take(20);
                foreach (var l in relevant) Report(log,"  MSI: " + l);
            }

            if (proc.ExitCode == 1603)
            {
                Report(log,"Windows Installer (MSI) is not usable on this machine (exit 1603).");
                if (versionLabel == PyVersion)
                {
                    Report(log,"Falling back to embeddable package — no Windows Installer required…");
                    return await InstallPythonEmbeddableAsync(log, ct);
                }
                throw new InvalidOperationException(
                    $"Python {versionLabel} installer failed (exit code 1603) and no embeddable fallback is available for this version.");
            }

            throw new InvalidOperationException($"Python installer failed (exit code {proc.ExitCode}). See MSI details above.");
        }

        Report(log,$"Python {versionLabel} installed (MSI).");

        // Check both system-wide (InstallAllUsers=1) and per-user install paths
        var knownPaths = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                dirName, "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "Python", dirName, "python.exe"),
        };
        foreach (var p in knownPaths)
            if (File.Exists(p)) return p;
        return (await FindPythonAsync(ct))?.ExePath;
    }

    // ── Install Python (embeddable fallback) ──────────────────────────────────

    /// <summary>
    /// Installs Python via the embeddable zip package — no Windows Installer, no registry.
    /// Used automatically when the MSI installer fails with exit code 1603.
    /// </summary>
    private static async Task<string?> InstallPythonEmbeddableAsync(
        IProgress<string>? log, CancellationToken ct)
    {
        var destDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Python", "Python310");

        // Download embeddable zip
        Report(log,$"Downloading Python {PyVersion} embeddable package…");
        await DownloadFileAsync(PyEmbedUrl, PyEmbedPath, null, ct);

        // Extract (overwrite any prior attempt)
        Report(log,$"Extracting to {destDir}…");
        if (Directory.Exists(destDir)) Directory.Delete(destDir, true);
        Directory.CreateDirectory(destDir);
        await Task.Run(() => ZipFile.ExtractToDirectory(PyEmbedPath, destDir), ct);

        // The embeddable package has import site disabled by default.
        // Uncomment '#import site' in python310._pth so pip and site-packages work.
        var pthFile = Path.Combine(destDir, "python310._pth");
        if (File.Exists(pthFile))
        {
            var content = await File.ReadAllTextAsync(pthFile, ct);
            content = content.Replace("#import site", "import site");
            await File.WriteAllTextAsync(pthFile, content, ct);
            Report(log,"Enabled site-packages.");
        }

        var pythonExe = Path.Combine(destDir, "python.exe");

        // Bootstrap pip via get-pip.py
        var getPipPath = Path.Combine(Path.GetTempPath(), "get-pip.py");
        Report(log,"Downloading pip bootstrap…");
        await DownloadFileAsync("https://bootstrap.pypa.io/get-pip.py", getPipPath, null, ct);
        Report(log,"Installing pip…");
        await RunStreamAsync(pythonExe, $"\"{getPipPath}\" --no-warn-script-location", log, ct);

        Report(log,$"Python {PyVersion} installed (embeddable).");
        return File.Exists(pythonExe) ? pythonExe : null;
    }

    // ── Isolated environments (venvs, v2.8.0+) ─────────────────────────────────
    // Each ExoticEnvironment gets its own venv so stable and pre-release EXOTIC installs
    // can coexist without reinstalling — see ConfigService.ExoticEnvironment.

    /// <summary>Creates a new Python venv at <paramref name="destPath"/> using <paramref name="basePythonExe"/>.</summary>
    public static async Task CreateVenvAsync(
        string basePythonExe, string destPath, IProgress<string>? log, CancellationToken ct)
    {
        Report(log, $"Creating environment at {destPath}…");
        Directory.CreateDirectory(Path.GetDirectoryName(destPath) ?? ".");
        await RunStreamAsync(basePythonExe, $"-m venv \"{destPath}\"", log, ct);
    }

    /// <summary>Resolves the venv's own python executable path (platform-specific layout).</summary>
    public static string GetVenvPythonExe(string venvPath) =>
        OperatingSystem.IsWindows()
            ? Path.Combine(venvPath, "Scripts", "python.exe")
            : Path.Combine(venvPath, "bin", "python");

    // ── Install EXOTIC ────────────────────────────────────────────────────────

    /// <param name="targetVenv">
    /// True when <paramref name="pythonExe"/> is a managed venv's own interpreter — pip's
    /// --user flag errors inside a venv ("User site-packages are not visible in this
    /// virtualenv"), and --force-reinstall's downgrade workaround is unnecessary since a
    /// venv can never already have a conflicting version installed.
    /// </param>
    public static async Task InstallExoticAsync(
        string pythonExe, IProgress<string>? log, CancellationToken ct, bool targetVenv = false)
    {
        var userFlag = targetVenv ? "" : " --user";

        Report(log,"Upgrading pip…");
        await RunStreamAsync(pythonExe, $"-m pip install --upgrade pip{userFlag} --no-warn-script-location", log, ct);

        Report(log,"\nInstalling prerequisite packages…");
        await RunStreamAsync(pythonExe,
            $"-m pip install{userFlag} --no-warn-script-location " +
            "\"setuptools>=62.6\" \"setuptools_scm[toml]>=6.4.2\" \"wheel>=0.37.1\"",
            log, ct);

        Report(log,"\nInstalling EXOTIC (this may take several minutes)…");
        // Always --force-reinstall so a click genuinely REPAIRS a corrupted EXOTIC install
        // (a plain --upgrade skips a same-version package, so corruption would never be fixed),
        // and, on the legacy base-Python path, replaces a dev build with the stable release.
        // pip reuses its wheel cache, so this overwrites without re-downloading unnecessarily.
        await RunStreamAsync(pythonExe, $"-m pip install --upgrade --force-reinstall exotic{userFlag} --no-warn-script-location", log, ct);
    }

    // ── Git detection and install ─────────────────────────────────────────────

    public static async Task<bool> IsGitAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            var result = await RunCaptureAsync("git", "--version", ct);
            return result.Contains("git version", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// Ensures Git is available. If not found, installs it silently via winget
    /// and patches the current process PATH so pip can use git immediately.
    /// </summary>
    public static async Task EnsureGitAsync(IProgress<string>? log, CancellationToken ct)
    {
        if (await IsGitAvailableAsync(ct))
        {
            Report(log,"Git is available.\n");
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            // On macOS, git may be PRESENT (Apple's /usr/bin/git) but refuse to run until the
            // Xcode / Command Line Tools license is accepted — a plain `git --version` then fails
            // and looks identical to "git not found". Capture stderr to tell the two apart.
            var diag = await RunCaptureBothAsync("git", "--version", ct);
            if (diag.Contains("xcodebuild -license", StringComparison.OrdinalIgnoreCase) ||
                (diag.Contains("Xcode", StringComparison.OrdinalIgnoreCase) &&
                 diag.Contains("license", StringComparison.OrdinalIgnoreCase)))
            {
                Report(log,"Git is installed but blocked by the Xcode license agreement.");
                Report(log,"Open Terminal and run:  sudo xcodebuild -license accept   then click Install Environment again.");
                throw new InvalidOperationException("Git is blocked by the un-accepted Xcode license. In Terminal run: sudo xcodebuild -license accept");
            }
            Report(log,"Git not found. In Terminal run:  xcode-select --install   (installs Apple's Command Line Tools, which include git) — or  brew install git  — then click Install Environment again.");
            throw new InvalidOperationException("Git is required. In Terminal run: xcode-select --install");
        }

        if (!OperatingSystem.IsWindows())   // Linux
        {
            Report(log,"Git not found. Install it with your package manager (e.g.  sudo apt install git ), then try again.");
            throw new InvalidOperationException("Git is required. Install it with: sudo apt install git");
        }

        Report(log,"Git not found — installing Git for Windows automatically…");
        Report(log,"  (A UAC prompt may appear — click Yes to allow)\n");

        try
        {
            await RunStreamAsync("winget",
                "install --id Git.Git -e --source winget " +
                "--accept-package-agreements --accept-source-agreements --silent",
                log, ct);
        }
        catch (Exception ex)
        {
            Report(log,$"winget install failed: {ex.Message}");
            Report(log,"Please install Git manually from https://git-scm.com and try again.\n");
            throw;
        }

        // Patch this process's PATH so pip can find git without a restart
        foreach (var candidate in new[]
        {
            @"C:\Program Files\Git\cmd\git.exe",
            @"C:\Program Files (x86)\Git\cmd\git.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                         "Programs", "Git", "cmd", "git.exe"),
        })
        {
            if (!File.Exists(candidate)) continue;
            var dir = Path.GetDirectoryName(candidate)!;
            var current = Environment.GetEnvironmentVariable("PATH") ?? "";
            if (!current.Contains(dir, StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable("PATH", dir + ";" + current);
            Report(log,"Git installed and ready.\n");
            return;
        }

        Report(log,"Git installed. If the next step fails, restart TransitLab and try again.\n");
    }

    public sealed record BranchVersionCheckResult(string? RemoteVersion, string? Error);

    /// <summary>
    /// Resolves the exact version a "repoUrl@branch" reference (same format InstallExoticFromBranchAsync
    /// accepts) would install, via `pip install --dry-run --report &lt;file&gt;` — this runs pip's real
    /// dependency resolution and asks the build backend (setuptools_scm) to compute the version, the
    /// same way an actual install would, but writes nothing to site-packages. Slower than a plain
    /// `git ls-remote` (it does shallow-clone the repo to run the build backend, and with the flags
    /// below, re-resolves the full dependency tree too) but gives back the exact same
    /// "4.3.2.devN+g&lt;hash&gt;.d&lt;date&gt;" string the installed version is displayed with, instead of
    /// just a bare commit hash — directly comparable, and directly displayable to the user.
    /// Requires --upgrade --force-reinstall: without them, pip sees "exotic" already satisfied by
    /// whatever's currently installed and reports zero install items — it never even looks at the
    /// branch's current state at all, so the dry-run would silently check nothing.
    /// </summary>
    public static async Task<BranchVersionCheckResult> CheckBranchVersionAsync(string pythonExe, string repoUrlWithRef, CancellationToken ct)
    {
        var tempReport = Path.Combine(Path.GetTempPath(), $"pip_report_{Guid.NewGuid():N}.json");
        try
        {
            if (!await IsGitAvailableAsync(ct))
                return new BranchVersionCheckResult(null, "Git is not installed — install it via Install Environment first.");

            var trimmed = repoUrlWithRef.Trim();
            var pipUrl = trimmed.StartsWith("git+", StringComparison.OrdinalIgnoreCase) ? trimmed : "git+" + trimmed;

            await RunCaptureAsync(pythonExe,
                $"-m pip install --upgrade --force-reinstall --dry-run --quiet --disable-pip-version-check --report \"{tempReport}\" \"{pipUrl}\"", ct);

            if (!File.Exists(tempReport))
                return new BranchVersionCheckResult(null, "pip did not produce a report — the branch or URL may be invalid.");

            var json = await File.ReadAllTextAsync(tempReport, ct);
            using var doc = JsonDocument.Parse(json);
            foreach (var item in doc.RootElement.GetProperty("install").EnumerateArray())
            {
                var name = item.GetProperty("metadata").GetProperty("name").GetString();
                if (!string.Equals(name, "exotic", StringComparison.OrdinalIgnoreCase)) continue;
                var version = item.GetProperty("metadata").GetProperty("version").GetString();
                return new BranchVersionCheckResult(version, null);
            }
            return new BranchVersionCheckResult(null, "exotic package not found in the resolved install report.");
        }
        catch (Exception ex)
        {
            return new BranchVersionCheckResult(null, ex.Message);
        }
        finally
        {
            try { File.Delete(tempReport); } catch { }
        }
    }

    // ── Install EXOTIC from GitHub branch ────────────────────────────────────

    public static async Task InstallExoticFromBranchAsync(
        string pythonExe, string repoUrl, IProgress<string>? log, CancellationToken ct, bool targetVenv = false)
    {
        var userFlag = targetVenv ? "" : " --user";

        // Normalise: pip requires the git+ scheme prefix
        var pipUrl = repoUrl.Trim();
        if (!pipUrl.StartsWith("git+", StringComparison.OrdinalIgnoreCase))
            pipUrl = "git+" + pipUrl;

        // Ensure Git is present — auto-install if missing
        await EnsureGitAsync(log, ct);

        Report(log,"Upgrading pip…");
        await RunStreamAsync(pythonExe, $"-m pip install --upgrade pip{userFlag} --no-warn-script-location", log, ct);

        DirectoryInfo? wheelhouse = null;
        try
        {
            if (OperatingSystem.IsWindows() &&
                (string.Equals(pipUrl, DefaultPrereleaseUrl, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(pipUrl, PrereleaseRepository + "@" + PrereleaseBranch, StringComparison.OrdinalIgnoreCase)))
            {
                var pythonTag = await RunCaptureAsync(pythonExe,
                    "-c \"import sys, sysconfig; " +
                    "print(sys.implementation.cache_tag if sysconfig.get_platform() == 'win-amd64' " +
                    "and not sysconfig.get_config_var('Py_GIL_DISABLED') else '')\"", ct);
                var wheelTag = pythonTag.Trim() switch
                {
                    "cpython-312" => "cp312",
                    "cpython-313" => "cp313",
                    "cpython-314" => "cp314",
                    _ => null,
                };
                if (wheelTag is not null)
                {
                    wheelhouse = Directory.CreateTempSubdirectory("transitlab-wheelhouse-");
                    await DownloadPrereleaseWheelsAsync(wheelhouse, wheelTag, log, ct);
                }
            }

            var wheelArgs = wheelhouse is null ? "" :
                $" --find-links \"{wheelhouse.FullName}\" --only-binary=ultranest,sep";
            Report(log,$"\nInstalling EXOTIC pre-release from branch…");
            Report(log,$"  {pipUrl}\n");
            // --force-reinstall pulls the latest commit and repairs an existing install.
            await RunStreamAsync(pythonExe,
                $"-m pip install --upgrade --force-reinstall{wheelArgs} \"{pipUrl}\"{userFlag} --no-warn-script-location",
                log, ct, stopOnCancellation: wheelhouse is not null);
        }
        finally
        {
            try { wheelhouse?.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task DownloadPrereleaseWheelsAsync(
        DirectoryInfo wheelhouse, string wheelTag, IProgress<string>? log, CancellationToken ct)
    {
        // Read the branch's current wheel filenames so TransitLab can pick up replacement builds.
        Report(log, "Checking EXOTIC's Windows wheelhouse…");
        await using var stream = await Http.GetStreamAsync(PrereleaseWheelhouseUrl, ct);
        using var listing = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        foreach (var entry in listing.RootElement.EnumerateArray())
        {
            var name = entry.GetProperty("name").GetString()!;
            if (name != Path.GetFileName(name) ||
                !name.EndsWith($"-{wheelTag}-{wheelTag}-win_amd64.whl", StringComparison.Ordinal) ||
                !(name.StartsWith("ultranest-", StringComparison.Ordinal) || name.StartsWith("sep-", StringComparison.Ordinal)))
                continue;

            Report(log, $"  Downloading {name}");
            await DownloadFileAsync(entry.GetProperty("download_url").GetString()!,
                Path.Combine(wheelhouse.FullName, name), null, ct);
        }
    }

    // ── Uninstall EXOTIC ─────────────────────────────────────────────────────

    public static async Task UninstallExoticAsync(string pythonExe, IProgress<string>? log, CancellationToken ct)
    {
        Report(log, "Uninstalling EXOTIC…");
        // pip uninstall -y exits 0 whether or not anything was removed, so we can't
        // use the exit code to break the loop.  Instead, check whether pip actually
        // removed something by looking for "Successfully uninstalled" in the output.
        int passes = 0;
        while (true)
        {
            bool removed = false;
            var trackingLog = new Progress<string>(msg =>
            {
                if (msg.Contains("Successfully uninstalled", StringComparison.OrdinalIgnoreCase))
                    removed = true;
                log?.Report(msg);
            });
            await RunStreamAsync(pythonExe, "-m pip uninstall exotic -y", trackingLog, ct);
            if (!removed) break;
            passes++;
        }
        Report(log, passes > 0 ? "EXOTIC uninstalled." : "EXOTIC was not installed.");
    }

    // ── Repair EXOTIC scripts ─────────────────────────────────────────────────

    /// <summary>
    /// Force-reinstalls only the exotic package (no dependencies) to ensure
    /// exotic.exe is created in the user Scripts folder.  Fast: ~5 seconds.
    /// </summary>
    public static async Task RepairExoticScriptsAsync(
        string pythonExe, IProgress<string>? log, CancellationToken ct)
    {
        Report(log,"\nRepairing EXOTIC script entry (force-reinstall, no deps)…");
        await RunStreamAsync(pythonExe,
            "-m pip install --force-reinstall --no-deps exotic --user --no-warn-script-location",
            log, ct);
    }

    // ── Locate exotic.exe ─────────────────────────────────────────────────────

    public static async Task<string?> FindExoticExeAsync(string pythonExe, CancellationToken ct = default)
    {
        var isWin      = OperatingSystem.IsWindows();
        var exoticName = isWin ? "exotic.exe" : "exotic";
        var scriptsDir = isWin ? "Scripts" : "bin";

        // 1. Derive from exotic package location — works for user AND system installs.
        //    Windows user:  …\AppData\Roaming\Python\Python310\site-packages\exotic\ → …\Scripts\exotic.exe
        //    Linux user:    ~/.local/lib/python3.10/site-packages/exotic\            → ~/.local/bin/exotic
        //    NOTE: take the last non-empty line of stdout to skip any import-time messages.
        try
        {
            var raw = (await RunCaptureAsync(pythonExe,
                "-c \"import exotic; print(exotic.__file__)\"", ct));
            var pkgFile = raw.Split('\n')
                             .Select(l => l.Trim())
                             .LastOrDefault(l => l.Length > 0) ?? "";
            if (!string.IsNullOrEmpty(pkgFile))
            {
                var sitePackages = Path.GetDirectoryName(Path.GetDirectoryName(pkgFile));
                if (sitePackages is not null)
                {
                    foreach (var dir in new[] {
                        Path.GetDirectoryName(sitePackages),
                        Path.GetDirectoryName(Path.GetDirectoryName(sitePackages))
                    })
                    {
                        if (dir is null) continue;
                        var candidate = Path.Combine(dir, scriptsDir, exoticName);
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
        }
        catch { }

        // 2. Ask Python via sysconfig where user scripts live
        try
        {
            var script = "import sysconfig,os; print(sysconfig.get_path('scripts',f'{os.name}_user'))";
            var dir = (await RunCaptureAsync(pythonExe, $"-c \"{script}\"", ct)).Trim();
            var candidate = Path.Combine(dir, exoticName);
            if (File.Exists(candidate)) return candidate;
        }
        catch { }

        // 3. Scripts/bin folder alongside python executable (conda / system install)
        var sibling = Path.Combine(Path.GetDirectoryName(pythonExe)!, scriptsDir, exoticName);
        if (File.Exists(sibling)) return sibling;

        // 4. ExoticFinder (conda envs, pip --user dirs, PATH)
        return ExoticFinder.Find("");
    }

    public static async Task<string?> GetExoticVersionAsync(string pythonExe, CancellationToken ct = default)
    {
        try
        {
            var out1 = await RunCaptureAsync(pythonExe,
                "-c \"import exotic; print(getattr(exotic,'__version__','?'))\"", ct);
            var ver = out1.Trim();
            return string.IsNullOrEmpty(ver) ? null : ver;
        }
        catch { return null; }
    }

    /// <summary>
    /// Confirms the exotic package is actually importable — distinct from GetExoticVersionAsync
    /// returning null, which is ambiguous (could mean "not installed" or "installed but the
    /// version string couldn't be read"). Uses find_spec + exit code rather than trying to
    /// interpret captured output, so it can't be confused by a truly-missing package.
    /// </summary>
    public static async Task<bool> IsExoticInstalledAsync(string pythonExe, CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo(pythonExe,
                "-c \"import importlib.util,sys; sys.exit(0 if importlib.util.find_spec('exotic.exotic') else 1)\"")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false,       CreateNoWindow        = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync(ct);
            return proc.ExitCode == 0;
        }
        catch { return false; }
    }

    // ── Clear ldtk limb-darkening cache ─────────────────────────────────────

    /// <summary>
    /// Deletes EXOTIC's ldtk limb-darkening model cache (~/.ldtk). ldtk auto-recreates
    /// this directory and re-downloads any needed files on the next EXOTIC run, so this
    /// is always safe. Fixes crashes caused by a truncated/corrupted cache file left
    /// behind by an interrupted download (ldtk itself doesn't reliably detect these).
    /// </summary>
    public static Task<bool> ClearLdtkCacheAsync(IProgress<string>? log = null)
    {
        if (!Directory.Exists(LdtkRoot))
        {
            Report(log, "No ldtk cache found — nothing to clear.");
            return Task.FromResult(false);
        }

        Report(log, $"Clearing ldtk cache: {LdtkRoot}");
        // (Only what ldtk puts there: LDTK_ROOT can be any folder of the user's.)
        foreach (var dir in Directory.GetDirectories(LdtkRoot, "cache_*")) Directory.Delete(dir, recursive: true);
        foreach (var list in Directory.GetFiles(LdtkRoot, "server_file_list_*.pkl")) File.Delete(list);
        Report(log, "ldtk cache cleared. It will be re-downloaded automatically on the next EXOTIC run.");
        return Task.FromResult(true);
    }

    // ── ldtk HTTPS mirrors (fallback when the phoenix.astro.physik.uni-goettingen.de
    //    FTP server is unreachable — same mirrors EXOTIC 4.3.2+'s own ldtk fallback uses) ──

    public static readonly (string Label, string BaseUrl)[] LdtkHttpMirrors =
    {
        ("GWDG (Göttingen)", "https://ftp.gwdg.de/pub/misc/phoenix"),
        ("NextAstronomy",    "https://downloads.nextastro.org/PHOENIX"),
    };

    // ldtk's "vis-lowres" dataset — the one EXOTIC/gael_ld.py uses by default.
    private const string LdtkEdir = "SpecInt50FITS/PHOENIX-ACES-AGSS-COND-SPECINT-2011";

    // ldtk's own rule for where its files go.
    private static string LdtkRoot => Environment.GetEnvironmentVariable("LDTK_ROOT") is { Length: > 0 } root
        ? root : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ldtk");

    private static string LdtkCacheDir => Path.Combine(LdtkRoot, "cache_vis-lowres");

    private static string LdtkServerFileListPath => Path.Combine(LdtkRoot, "server_file_list_vis-lowres.pkl");

    private sealed record LdtkIndexEntry(string Name, bool IsDirectory, long Size);

    /// <summary>
    /// Crawls an ldtk HTTPS mirror's directory index (Apache/nginx autoindex-style HTML)
    /// and returns every metallicity directory's file list with sizes. Tries each mirror
    /// in <see cref="LdtkHttpMirrors"/> in order.
    /// </summary>
    public static async Task<(Dictionary<string, List<(string Name, long Size)>> Listing, long TotalBytes, string MirrorLabel)>
        CrawlLdtkMirrorAsync(IProgress<string>? log = null, CancellationToken ct = default)
    {
        Exception? lastError = null;
        foreach (var (label, baseUrl) in LdtkHttpMirrors)
        {
            try
            {
                Report(log, $"Indexing {label} mirror…");
                var rootHtml = await Http.GetStringAsync($"{baseUrl}/{LdtkEdir}/", ct);
                var zdirs = ParseLdtkIndex(rootHtml)
                    .Where(e => e.IsDirectory)
                    .Select(e => e.Name)
                    .OrderBy(z => z, StringComparer.Ordinal)
                    .ToList();
                if (zdirs.Count == 0)
                    throw new InvalidOperationException("No metallicity directories found in mirror index.");

                var listing = new Dictionary<string, List<(string, long)>>();
                long total = 0;
                foreach (var zdir in zdirs)
                {
                    ct.ThrowIfCancellationRequested();
                    var zHtml = await Http.GetStringAsync($"{baseUrl}/{LdtkEdir}/{zdir}/", ct);
                    var files = ParseLdtkIndex(zHtml)
                        .Where(e => !e.IsDirectory)
                        .OrderBy(e => e.Name, StringComparer.Ordinal)
                        .Select(e => (e.Name, e.Size))
                        .ToList();
                    listing[zdir] = files;
                    total += files.Sum(f => f.Size);
                }
                Report(log, $"{label} index complete: {listing.Count} directories, " +
                            $"{listing.Sum(kv => kv.Value.Count)} files, {total / 1024.0 / 1024.0:F0} MB.");
                return (listing, total, label);
            }
            catch (Exception ex)
            {
                lastError = ex;
                Report(log, $"{label} mirror indexing failed: {ex.Message}");
            }
        }
        throw new InvalidOperationException("All ldtk HTTPS mirrors failed to index.", lastError);
    }

    /// <summary>
    /// Parses an Apache/nginx-style autoindex HTML page: extracts each anchor's target
    /// name and, for files, the trailing byte-size text that Apache prints after the link
    /// on the same line. Filters out "..", the parent-dir link, and any ".txt" metadata files
    /// — mirroring EXOTIC's own <c>_http_index_names</c> filtering exactly.
    /// </summary>
    private static List<LdtkIndexEntry> ParseLdtkIndex(string html)
    {
        var doc = new HtmlAgilityPack.HtmlDocument();
        doc.LoadHtml(html);
        var result = new List<LdtkIndexEntry>();

        var anchors = doc.DocumentNode.SelectNodes("//a[@href]");
        if (anchors is null) return result;

        foreach (var a in anchors)
        {
            var rawHref = a.GetAttributeValue("href", "");
            var isDirHref = rawHref.EndsWith('/');
            var name = System.Net.WebUtility.UrlDecode(rawHref.Split('?')[0].Split('#')[0]).Trim('/');
            if (string.IsNullOrEmpty(name) || name is "." or ".." || name.Contains('/'))
                continue;
            if (name.ToLowerInvariant().Contains(".txt"))
                continue;

            long size = 0;
            var trailing = a.NextSibling?.InnerText ?? "";
            var match = Regex.Match(trailing, @"(\d+)\s*$");
            if (match.Success) long.TryParse(match.Groups[1].Value, out size);

            result.Add(new LdtkIndexEntry(name, isDirHref, size));
        }
        return result;
    }

    /// <summary>
    /// Downloads every file in <paramref name="listing"/> into ~/.ldtk/cache_vis-lowres/,
    /// skipping files that already exist locally (safe to re-run/resume). Falls back to the
    /// next mirror in <see cref="LdtkHttpMirrors"/> if the current one fails partway through.
    /// </summary>
    public static async Task<int> DownloadLdtkFilesAsync(
        Dictionary<string, List<(string Name, long Size)>> listing,
        string mirrorLabel,
        IProgress<(int done, int total, string currentFile)>? progress = null,
        IProgress<string>? log = null,
        int maxConcurrency = 8,
        CancellationToken ct = default)
    {
        var toDownload = new List<(string ZDir, string Name)>();
        foreach (var (zdir, files) in listing)
        {
            var zdirPath = Path.Combine(LdtkCacheDir, zdir);
            foreach (var (name, _) in files)
            {
                if (!File.Exists(Path.Combine(zdirPath, name)))
                    toDownload.Add((zdir, name));
            }
        }

        Report(log, $"{toDownload.Count} file(s) to download ({listing.Sum(kv => kv.Value.Count) - toDownload.Count} already cached).");
        if (toDownload.Count == 0) return 0;

        var mirrors = LdtkHttpMirrors.SkipWhile(m => m.Label != mirrorLabel).ToArray();
        if (mirrors.Length == 0) mirrors = LdtkHttpMirrors;

        var remaining = toDownload;
        var doneCount = 0;
        Exception? lastError = null;

        foreach (var (label, baseUrl) in mirrors)
        {
            if (remaining.Count == 0) break;
            var stillMissing = new System.Collections.Concurrent.ConcurrentBag<(string ZDir, string Name)>();
            var unreachable = false;
            using var gate = new SemaphoreSlim(maxConcurrency);
            var tasks = remaining.Select(async item =>
            {
                await gate.WaitAsync(ct);
                var dest = Path.Combine(LdtkCacheDir, item.ZDir, item.Name);
                var part = dest + ".part";   // ldtk takes every file under its final name for a whole one
                try
                {
                    if (unreachable) { stillMissing.Add(item); return; }
                    var url  = $"{baseUrl}/{LdtkEdir}/{item.ZDir}/{Uri.EscapeDataString(item.Name)}";
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    await DownloadFileAsync(url, part, null, ct);
                    File.Move(part, dest, overwrite: true);
                    var newDone = Interlocked.Increment(ref doneCount);
                    progress?.Report((newDone, toDownload.Count, item.Name));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    lastError = ex;
                    unreachable |= doneCount == 0 && ex is HttpRequestException { StatusCode: null };   // don't wait for each file
                    stillMissing.Add(item);
                }
                finally
                {
                    try { File.Delete(part); } catch { }
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
            remaining = stillMissing.ToList();
            if (remaining.Count > 0)
                Report(log, $"{label} mirror: {remaining.Count} file(s) failed, trying next mirror if available…");
        }

        if (remaining.Count > 0)
            throw new InvalidOperationException(
                $"{remaining.Count} file(s) could not be downloaded from any ldtk mirror.", lastError);

        Report(log, $"Downloaded {doneCount} file(s) successfully.");
        return doneCount;
    }

    /// <summary>
    /// Writes (or merges into an existing) ~/.ldtk/server_file_list_vis-lowres.pkl so ldtk's
    /// Client.__init__ skips its own FTP directory listing entirely. Shells out to the
    /// already-managed Python interpreter for the actual pickle serialization, since the
    /// pickle format must be readable by ldtk's own Python <c>pickle.load()</c> call.
    /// </summary>
    public static async Task WriteLdtkServerFileListAsync(
        string pythonExe,
        Dictionary<string, List<(string Name, long Size)>> listing,
        IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LdtkServerFileListPath)!);

        var tempJson = Path.Combine(Path.GetTempPath(), $"ldtk_listing_{Guid.NewGuid():N}.json");
        var tempScript = Path.Combine(Path.GetTempPath(), $"ldtk_pickle_{Guid.NewGuid():N}.py");
        try
        {
            var jsonObj = listing.ToDictionary(
                kv => kv.Key,
                kv => (object)kv.Value.Select(f => f.Name).OrderBy(n => n, StringComparer.Ordinal).ToList());
            await File.WriteAllTextAsync(tempJson, System.Text.Json.JsonSerializer.Serialize(jsonObj), ct);

            var script =
                "import json, pickle, sys\n" +
                "new_json, pkl_path = sys.argv[1], sys.argv[2]\n" +
                "with open(new_json, 'r') as f:\n" +
                "    new_data = json.load(f)\n" +
                "existing = {}\n" +
                "try:\n" +
                "    with open(pkl_path, 'rb') as f:\n" +
                "        existing = pickle.load(f)\n" +
                "except Exception:\n" +
                "    existing = {}\n" +
                "for zdir, names in new_data.items():\n" +
                "    merged = sorted(set(existing.get(zdir, [])) | set(names))\n" +
                "    existing[zdir] = merged\n" +
                "with open(pkl_path, 'wb') as f:\n" +
                "    pickle.dump(existing, f)\n" +
                "print(f'Wrote {sum(len(v) for v in existing.values())} total filenames across {len(existing)} directories.')\n";
            await File.WriteAllTextAsync(tempScript, script, ct);

            Report(log, "Writing ldtk server file listing…");
            var output = await RunCaptureAsync(
                pythonExe, $"\"{tempScript}\" \"{tempJson}\" \"{LdtkServerFileListPath}\"", ct);
            Report(log, output.Trim());
        }
        finally
        {
            try { File.Delete(tempJson); } catch { }
            try { File.Delete(tempScript); } catch { }
        }
    }

    private static long MinimumListLength => LdtkServerFiles.All.Sum(z => z.Value.Sum(f => (long)f.Name.Length));

    // Python can exit without having written the list. Check the file after either kind of repair.
    private static void CheckLdtkServerFileList(FileInfo list, IProgress<string>? log)
    {
        list.Refresh();
        if (!list.Exists || list.Length < MinimumListLength) Report(log, "Could not complete ldtk's file list.");
    }

    /// <summary>
    /// Completes a saved server file list that isn't the whole one. TransitLab before 3.0 saved lists
    /// holding one target's files only, and ldtk trusts the list for every later target: the run then
    /// crashed, or quietly used fewer models.
    /// </summary>
    public static async Task CompleteLdtkServerFileListAsync(string pythonExe, IProgress<string>? log = null, CancellationToken ct = default)
    {
        try
        {
            var list = new FileInfo(LdtkServerFileListPath);
            if (!list.Exists) return;
            if (list.Length >= MinimumListLength) return;
            Report(log, "ldtk's saved list of limb-darkening files is incomplete; completing it.");
            await WriteLdtkServerFileListAsync(pythonExe, LdtkServerFiles.All, log, ct);
            CheckLdtkServerFileList(list, log);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Report(log, $"Could not complete ldtk's file list: {ex.Message}"); }
    }

    // ── Per-target ldtk grid selection (C# port of ldtk's own TEFF/LOGG/Z grid math) ──
    //    Verified line-for-line against ldtk.core's a_lims()/is_inside() with real values.

    internal static readonly double[] LdtkTeffPoints = BuildLdtkTeffPoints();
    private static readonly double[] LdtkLoggPoints  = Enumerable.Range(0, 13).Select(i => i * 0.5).ToArray();
    private static readonly double[] LdtkZPoints     = { -4.0, -3.0, -2.0, -1.5, -1.0, -0.0, 0.5, 1.0 };

    private static double[] BuildLdtkTeffPoints()
    {
        var pts = new List<double>();
        for (var t = 2300; t <= 7000; t += 100) pts.Add(t);
        for (var t = 7200; t <= 12000; t += 200) pts.Add(t);
        pts.Remove(5000); // the 5000 K models are missing from the PHOENIX grid
        return pts.ToArray();
    }

    /// <summary>numpy-style searchsorted(side='left'): first index i where a[i] &gt;= v.</summary>
    private static int SearchSortedLeft(double[] a, double v)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (a[mid] < v) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>Port of ldtk.core.a_lims(a, v, e, s=3): expands ±s·e out to the nearest enclosing grid points.</summary>
    private static (double Lo, double Hi) LdtkALims(double[] a, double v, double e, double s = 3)
    {
        var loIdx = Math.Max(0, SearchSortedLeft(a, v - s * e) - 1);
        var hiIdx = Math.Min(a.Length - 1, SearchSortedLeft(a, v + s * e));
        return (a[loIdx], a[hiIdx]);
    }

    private static List<double> LdtkIsInside(double[] a, double lo, double hi) =>
        a.Where(x => x >= lo && x <= hi).ToList();

    // Invariant: with a decimal comma these would name files the server doesn't have.
    private static string LdtkZDirName(double z) =>
        FormattableString.Invariant($"Z{(double.IsNegative(z) ? "-" : "+")}{Math.Abs(z):F1}");

    private static string LdtkFileName(int teff, double logg, double z) =>
        FormattableString.Invariant($"lte{teff:D5}-{logg:F2}{(double.IsNegative(z) ? "-" : "+")}{Math.Abs(z):F1}") +
        ".PHOENIX-ACES-AGSS-COND-SPECINT-2011.fits";

    /// <summary>
    /// Computes exactly which (Z-directory, filename) grid points ldtk's own
    /// LDPSetCreator would request for a given target's stellar parameters —
    /// mirrors <c>LDPSetCreator.__init__</c> → <c>Client.set_limits</c> in ldtk 1.8.6.
    /// </summary>
    public static List<(string ZDir, string FileName)> ComputeNeededLdtkFiles(
        double teff, double teffErr, double logg, double loggErr, double z, double zErr)
    {
        var (teffLo, teffHi) = LdtkALims(LdtkTeffPoints, teff, Math.Max(teffErr, 1));
        var (loggLo, loggHi) = LdtkALims(LdtkLoggPoints, logg, Math.Max(loggErr, 0.01));
        var (zLo, zHi)       = LdtkALims(LdtkZPoints, z, Math.Max(zErr, 0.01));

        var teffs = LdtkIsInside(LdtkTeffPoints, teffLo, teffHi);
        var loggs = LdtkIsInside(LdtkLoggPoints, loggLo, loggHi);
        var zs    = LdtkIsInside(LdtkZPoints, zLo, zHi);

        var result = new List<(string, string)>();
        foreach (var t in teffs)
            foreach (var g in loggs)
                foreach (var zz in zs)
                    result.Add((LdtkZDirName(zz), LdtkFileName((int)t, g, zz)));
        return result;
    }

    /// <summary>The files a target needs, out of the ones the server has: the PHOENIX grid has gaps,
    /// and ldtk itself leaves out what isn't on the server's list.</summary>
    public static Dictionary<string, List<(string Name, long Size)>> LdtkFilesOnServer(
        IEnumerable<(string ZDir, string FileName)> needed,
        Dictionary<string, List<(string Name, long Size)>> serverListing) =>
        needed.GroupBy(f => f.ZDir)
            .Where(g => serverListing.ContainsKey(g.Key))
            .Select(g => (ZDir: g.Key, Files: serverListing[g.Key].Where(s => g.Any(f => f.FileName == s.Name)).ToList()))
            .Where(g => g.Files.Count > 0)
            .ToDictionary(g => g.ZDir, g => g.Files);

    /// <summary>
    /// Fetches just the grid files a specific target needs (via the HTTPS mirrors) and
    /// writes the whole list to server_file_list_vis-lowres.pkl in the ldtk folder —
    /// the lightweight counterpart to <see cref="DownloadLdtkFilesAsync"/> for the
    /// reactive mid-run fallback, rather than the full ~2 GB library.
    /// </summary>
    public static async Task<int> FetchLdtkFilesForTargetAsync(
        string pythonExe,
        double teff, double teffErr, double logg, double loggErr, double z, double zErr,
        IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        var wanted = LdtkFilesOnServer(ComputeNeededLdtkFiles(teff, teffErr, logg, loggErr, z, zErr), LdtkServerFiles.All);
        if (wanted.Count == 0)
            throw new InvalidOperationException("The PHOENIX grid has no limb-darkening models for this star.");
        Report(log, $"Target needs {wanted.Sum(kv => kv.Value.Count)} limb-darkening grid file(s).");

        var downloaded = await DownloadLdtkFilesAsync(wanted, LdtkHttpMirrors[0].Label, log: log, ct: ct);
        await WriteLdtkServerFileListAsync(pythonExe, LdtkServerFiles.All, log, ct);
        CheckLdtkServerFileList(new FileInfo(LdtkServerFileListPath), log);
        return downloaded;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Sends a message to both the Setup window's progress log and the session diagnostics log.
    /// </summary>
    private static void Report(IProgress<string>? log, string message)
    {
        if (log is not null)
            log.Report(message);
        else
            SessionLogService.Write($"[Setup] {message}");
    }

    private static async Task RunStreamAsync(
        string exe, string args, IProgress<string>? log, CancellationToken ct, bool stopOnCancellation = false)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,       CreateNoWindow        = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Cannot start {exe}.");
        var outTask = DrainAsync(proc.StandardOutput, log, ct);
        var errTask = DrainAsync(proc.StandardError,  log, ct);
        await Task.WhenAll(outTask, errTask);
        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException) when (stopOnCancellation)
        {
            // Pip may still need its temporary wheelhouse until its process exits.
            try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await proc.WaitForExitAsync();
            throw;
        }
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(exe)} exited with code {proc.ExitCode}.");
    }

    private static async Task DrainAsync(StreamReader reader, IProgress<string>? log, CancellationToken ct)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) is not null)
            {
                // Strip trailing \r and skip winget/console spinner frames (-, \, |, /)
                var clean = line.TrimEnd('\r', ' ');
                if (clean.Length == 0 || clean is "-" or "\\" or "|" or "/")
                    continue;
                Report(log, clean);
            }
        }
        catch (OperationCanceledException) { }
    }

    // Runs a program and returns its stdout. The tests put a stand-in here, so that they start no Python.
    private static Func<string, string, CancellationToken, Task<string>> RunCaptureAsync = StartAndReadAsync;

    private static async Task<string> StartAndReadAsync(string exe, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,       CreateNoWindow        = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Cannot start {exe}.");
        // Read both: a program waits forever once the pipe that nobody reads is full.
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        await stderr;
        await proc.WaitForExitAsync(ct);
        return stdout;
    }

    /// <summary>Runs a command and returns stdout + stderr combined — used to diagnose a tool
    /// that is present but failing (e.g. macOS git blocked by the un-accepted Xcode license,
    /// whose message goes to stderr). Never throws.</summary>
    private static async Task<string> RunCaptureBothAsync(string exe, string args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false,       CreateNoWindow        = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return "";
            var so = proc.StandardOutput.ReadToEndAsync(ct);
            var se = proc.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(so, se);
            await proc.WaitForExitAsync(ct);
            return so.Result + "\n" + se.Result;
        }
        catch { return ""; }
    }

    public static string PyInstallerPath =>
        Path.Combine(Path.GetTempPath(), PyInstallerName);
}
