using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Checks for, downloads, and installs StarFix (ArtTrail/StarFix — a separate, standalone
/// plate-solving app with its own Gaia DR3 catalog). TransitLab never bundles or manages
/// StarFix's catalog itself — that stays entirely inside StarFix's own UI.
///
/// Platforms (#70): Windows uses the Inno Setup installer (the user runs the wizard). macOS
/// (Apple Silicon) and Linux (x64) are installed by TransitLab itself from the release's
/// .dmg / .tar.gz. StarFix publishes no Intel-Mac or ARM-Linux build.
///
/// Install root = the folder holding the StarFix executable and PySolver/solve/:
///   Windows: the Inno install folder (StarFix.exe, PySolver\solve\solve.exe)
///   macOS:   StarFix.app/Contents/MacOS (StarFix, PySolver/solve/solve)
///   Linux:   the extracted tarball folder (StarFix, PySolver/solve/solve) — flat, no top folder
/// </summary>
public static class StarFixService
{
    private const string ApiUrl = "https://api.github.com/repos/ArtTrail/StarFix/releases/latest";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", "TransitLab-StarFixInstaller" } },
    };

    public record ReleaseInfo(string Version, string AssetName, string DownloadUrl);

    // ── Platform ──────────────────────────────────────────────────────────────

    private static string AppExeName => OperatingSystem.IsWindows() ? "StarFix.exe" : "StarFix";
    private static string SolverName => OperatingSystem.IsWindows() ? "solve.exe"   : "solve";

    /// <summary>The release asset for this computer, or null when StarFix publishes none for it.</summary>
    private static Func<string, bool>? AssetMatcher()
    {
        var arch = RuntimeInformation.OSArchitecture;
        if (OperatingSystem.IsWindows())
            return n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);              // Inno installer
        if (OperatingSystem.IsMacOS() && arch == Architecture.Arm64)
            return n => n.EndsWith("-osx-arm64.dmg", StringComparison.OrdinalIgnoreCase);
        if (OperatingSystem.IsLinux() && arch == Architecture.X64)
            return n => n.EndsWith("-linux-x64.tar.gz", StringComparison.OrdinalIgnoreCase);
        return null;
    }

    /// <summary>True when StarFix publishes a build for this computer (Windows; Apple Silicon Macs; x64 Linux).</summary>
    public static bool IsPlatformSupported => AssetMatcher() is not null;

    /// <summary>Why StarFix can't be used here, for the setup window (empty when supported).</summary>
    public static string UnsupportedReason =>
        IsPlatformSupported ? "" :
        OperatingSystem.IsMacOS() ? "StarFix has no build for Intel Macs yet (Apple Silicon only). Use ASTAP, NextAstro or Astrometry.net." :
        OperatingSystem.IsLinux() ? $"StarFix has no Linux build for {RuntimeInformation.OSArchitecture} yet (x64 only). Use ASTAP, NextAstro or Astrometry.net." :
        "StarFix has no build for this system. Use ASTAP, NextAstro or Astrometry.net.";

    /// <summary>Where TransitLab installs StarFix on Linux (the tarball is extracted here).</summary>
    public static string LinuxInstallDir => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
        "StarFix");

    /// <summary>
    /// StarFix's own settings folder (StarFix.ConfigService.AppDataDir): ApplicationData\StarFix,
    /// falling back to $HOME/.config/StarFix where ApplicationData is empty (seen on Linux).
    /// </summary>
    public static string StarFixDataDir
    {
        get
        {
            var path = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(path)) return Path.Combine(path, "StarFix");
            var home = Environment.GetEnvironmentVariable("HOME");
            return string.IsNullOrEmpty(home) ? "" : Path.Combine(home, ".config", "StarFix");
        }
    }

    /// <summary>Finds this platform's StarFix asset in the latest release (Windows: the Inno Setup
    /// installer, not the portable .zip; macOS: the arm64 .dmg; Linux: the x64 .tar.gz).</summary>
    public static async Task<ReleaseInfo?> CheckLatestAsync(CancellationToken ct = default)
    {
        try
        {
            var json = await Http.GetStringAsync(ApiUrl, ct);
            var root = JsonNode.Parse(json);

            var tag = root?["tag_name"]?.GetValue<string>();
            if (tag is null) return null;
            var version = tag.TrimStart('v');

            var assets = root?["assets"]?.AsArray();
            var match  = AssetMatcher();
            if (assets is null || match is null) return null;

            foreach (var asset in assets)
            {
                var name = asset?["name"]?.GetValue<string>() ?? "";
                var url  = asset?["browser_download_url"]?.GetValue<string>() ?? "";
                if (match(name))
                    return new ReleaseInfo(version, name, url);
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Finds an existing StarFix install. Windows: via its uninstall registry entry (Inno Setup
    /// writes one automatically) — not a fixed path, since the installer lets the user pick any
    /// install location. macOS: StarFix.app in /Applications or ~/Applications. Linux: TransitLab's
    /// install folder, or ~/StarFix. Returns the install root, or null if not found.
    /// </summary>
    public static string? DetectInstalledPath()
    {
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var app in new[] { "/Applications/StarFix.app", Path.Combine(home, "Applications", "StarFix.app") })
            {
                var root = Path.Combine(app, "Contents", "MacOS");
                if (IsValidInstall(root)) return root;
            }
            return null;
        }
        if (OperatingSystem.IsLinux())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var root in new[] { LinuxInstallDir, Path.Combine(home, "StarFix") })
                if (IsValidInstall(root)) return root;
            return null;
        }
        if (!OperatingSystem.IsWindows()) return null;

        string[] roots =
        [
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        ];

        foreach (var root in roots)
        {
            using var baseKey = OpenBaseKey(root);
            if (baseKey is null) continue;

            foreach (var subKeyName in baseKey.GetSubKeyNames())
            {
                using var subKey = baseKey.OpenSubKey(subKeyName);
                var displayName = subKey?.GetValue("DisplayName") as string;
                if (displayName is null || !displayName.StartsWith("StarFix", StringComparison.OrdinalIgnoreCase))
                    continue;

                var installLocation = subKey?.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation))
                    return installLocation.TrimEnd('\\', '/');
            }
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static Microsoft.Win32.RegistryKey? OpenBaseKey(string root)
    {
        var parts = root.Split('\\', 2);
        var hive = parts[0] switch
        {
            "HKEY_LOCAL_MACHINE" => Microsoft.Win32.Registry.LocalMachine,
            "HKEY_CURRENT_USER"  => Microsoft.Win32.Registry.CurrentUser,
            _ => null,
        };
        return hive?.OpenSubKey(parts[1]);
    }

    /// <summary>Path to StarFix's headless solve CLI, given its install root — verified layout
    /// (StarFix's own SolverRuntimeService: PySolver/solve/solve.exe on Windows, …/solve elsewhere).</summary>
    public static string SolveExePath(string installRoot) =>
        Path.Combine(installRoot, "PySolver", "solve", SolverName);

    public static bool IsValidInstall(string installRoot) =>
        !string.IsNullOrWhiteSpace(installRoot) &&
        File.Exists(Path.Combine(installRoot, AppExeName)) &&
        File.Exists(SolveExePath(installRoot));

    /// <summary>
    /// Turns what the user picked in Browse into an install root. On macOS a folder picker may
    /// return StarFix.app itself, its Contents folder, or the folder holding StarFix.app
    /// (e.g. /Applications); all of those resolve to StarFix.app/Contents/MacOS.
    /// </summary>
    public static string NormalizeInstallRoot(string picked)
    {
        if (string.IsNullOrWhiteSpace(picked) || IsValidInstall(picked)) return picked;
        var p = picked.TrimEnd('/', '\\');
        string[] candidates =
        [
            Path.Combine(p, "Contents", "MacOS"),                    // …/StarFix.app
            Path.Combine(p, "MacOS"),                                // …/StarFix.app/Contents
            Path.Combine(p, "StarFix.app", "Contents", "MacOS"),     // …/Applications
        ];
        return candidates.FirstOrDefault(IsValidInstall) ?? picked;
    }

    /// <summary>
    /// Downloads this platform's StarFix and installs it. Windows: launches the installer (the
    /// user completes the wizard; returns null). macOS / Linux: installs it directly and returns
    /// the install root.
    /// </summary>
    public static async Task<string?> DownloadAndInstallAsync(
        ReleaseInfo release, string downloadDir, IProgress<(long done, long total)>? progress,
        IProgress<string>? status, CancellationToken ct)
    {
        var dest = Path.Combine(downloadDir, release.AssetName);
        if (OperatingSystem.IsWindows())
        {
            await DownloadAndLaunchInstallerAsync(release.DownloadUrl, dest, progress, ct);
            return null;
        }

        await ExoticInstallService.DownloadFileAsync(release.DownloadUrl, dest, progress, ct);
        try
        {
            if (OperatingSystem.IsLinux()) { status?.Report("Installing StarFix…"); return InstallFromTarball(dest); }
            if (OperatingSystem.IsMacOS()) { status?.Report("Installing StarFix…"); return await InstallFromDmgAsync(dest, ct); }
            throw new PlatformNotSupportedException(UnsupportedReason);
        }
        finally
        {
            try { File.Delete(dest); } catch { }
        }
    }

    /// <summary>Linux: extracts the release tarball (flat — StarFix and PySolver/ at its root)
    /// into LinuxInstallDir, replacing any earlier copy, and makes both programs executable.</summary>
    [UnsupportedOSPlatform("windows")]
    private static string InstallFromTarball(string tarGz)
    {
        var root    = LinuxInstallDir;
        var staging = root + ".new";
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        using (var fs = File.OpenRead(tarGz))
        using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            TarFile.ExtractToDirectory(gz, staging, overwriteFiles: true);

        foreach (var exe in new[] { Path.Combine(staging, AppExeName), SolveExePath(staging) })
            if (File.Exists(exe))
                File.SetUnixFileMode(exe, File.GetUnixFileMode(exe)
                    | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        if (!IsValidInstall(staging))
            throw new InvalidOperationException("The StarFix download didn't contain the expected StarFix and PySolver/solve/solve files.");

        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.Move(staging, root);
        SessionLogService.Write($"[StarFix] Installed to {root}");
        return root;
    }

    /// <summary>
    /// macOS: mounts the release DMG (hidden, read-only), copies StarFix.app into /Applications
    /// (or ~/Applications when /Applications isn't writable) with ditto, then unmounts it.
    /// TransitLab downloads the DMG itself, so the copy carries no browser quarantine flag and
    /// StarFix's solver can be run in the background without a Gatekeeper prompt.
    /// </summary>
    private static async Task<string> InstallFromDmgAsync(string dmg, CancellationToken ct, string? appsDirOverride = null)
    {
        var mount = Path.Combine(Path.GetTempPath(), "transitlab-starfix-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(mount);
        await RunToolAsync("/usr/bin/hdiutil", ["attach", dmg, "-nobrowse", "-readonly", "-noautoopen", "-mountpoint", mount], ct);
        try
        {
            var src = Path.Combine(mount, "StarFix.app");
            if (!Directory.Exists(src))
                throw new InvalidOperationException("The StarFix disk image doesn't contain StarFix.app.");

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // appsDirOverride: test harnesses only, so a test never replaces a real installed StarFix.
            string appsDir = appsDirOverride
                ?? (IsWritableDir("/Applications") ? "/Applications" : Path.Combine(home, "Applications"));
            Directory.CreateDirectory(appsDir);
            var dest = Path.Combine(appsDir, "StarFix.app");
            if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
            await RunToolAsync("/usr/bin/ditto", [src, dest], ct);

            var root = Path.Combine(dest, "Contents", "MacOS");
            if (!IsValidInstall(root))
                throw new InvalidOperationException($"StarFix was copied to {dest} but its solver wasn't found inside it.");
            SessionLogService.Write($"[StarFix] Installed to {dest}");
            return root;
        }
        finally
        {
            try { await RunToolAsync("/usr/bin/hdiutil", ["detach", mount, "-quiet"], CancellationToken.None); } catch { }
            try { Directory.Delete(mount); } catch { }
        }
    }

    private static bool IsWritableDir(string dir)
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

    private static async Task RunToolAsync(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {exe}.");
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        _ = proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(exe)} failed (exit {proc.ExitCode}): {(await errTask).Trim()}");
    }

    /// <summary>Downloads the installer with progress, then launches it — the user completes the wizard themselves.</summary>
    public static async Task DownloadAndLaunchInstallerAsync(
        string url, string destPath,
        IProgress<(long done, long total)>? progress,
        CancellationToken ct)
    {
        await ExoticInstallService.DownloadFileAsync(url, destPath, progress, ct);
        Process.Start(new ProcessStartInfo
        {
            FileName        = destPath,
            UseShellExecute = true,   // lets Windows handle any UAC elevation the installer needs
        });
    }
}
