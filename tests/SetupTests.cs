using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using TransitLab.Services;
using TransitLab.ViewModels;

// Python & EXOTIC Setup: which Python the pre-release gets, and which EXOTIC counts as one with its options. No
// Python is started or looked for on this PC, and nothing is installed: Programs answers in place of every program the
// setup service starts. The two checks that start one use the plate-solver ones' stand-ins, so these are a part of
// that class too, with a list of their own.
static partial class PlateSolveTests
{
    private static async Task SetupAsync()
    {
        Task Run(string behavior, Func<Task> test) => PlateSolveTests.Run(behavior, test, SetupFailures);
        await Run("The pre-release gets a Python 3.12, 3.13 or 3.14, and no other", PrereleasePython);
        await Run("Its environment is built again when it is on another Python", PrereleaseEnvironment);
        await Run("The Pythons an older py launcher or the Python Install Manager lists are found", LauncherLists);
        await Run("But a Python that is found without them stays the choice", LauncherListsLast);
        await Run("Python 3.13 and 3.14 are looked for by their own names", NewerPythonNames);
        await Run("But the Python of an exotic.exe comes before both", PythonOfExoticFirst);
        await Run("exotic.exe leads to its Python, in a virtual environment too", PythonOfExotic);
        await Run("Plate solving uses it", SolveWithPythonOfExotic);
        await Run("So does debayering", DebayerWithPythonOfExotic);
        await Run("Check Dev Version knows the build that is installed, whatever day it was built", SameBuild);
        await Run("EXOTIC 4.3.2 and later have the pre-release's options", PrereleaseOptions);
        await Run("A program that writes a lot of errors doesn't stop the setup", ManyErrors);
    }

    // Answers for every program the setup service starts: (program, arguments) → its output. Null is a program that
    // isn't there.
    private static IDisposable Programs(Func<string, string, string?> answer)
    {
        var field = typeof(ExoticInstallService).GetField("RunCaptureAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var before = field.GetValue(null);
        Func<string, string, CancellationToken, Task<string>> standIn = (exe, args, _) =>
            answer(exe, args) is { } output ? Task.FromResult(output) : Task.FromException<string>(new FileNotFoundException(exe));
        field.SetValue(null, standIn);
        return new Undo(() => field.SetValue(null, before));
    }

    private static void Set(object owner, string field, object? value) => owner.GetType().GetField(field, Private)!.SetValue(owner, value);
    private static object? Get(object owner, string field) => owner.GetType().GetField(field, Private)!.GetValue(owner);

    // The Python of an environment, where only its answers count: one that can't be started, whatever goes wrong.
    private static string NoPython => Path.Combine(Work, "no such python");

    private static string NewFile(params string[] parts)
    {
        var file = Path.Combine([Work, Guid.NewGuid().ToString("N"), .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");
        return file;
    }

    private static Task PrereleasePython() => UiThread.Run(async () =>
    {
        using var programs = Programs((_, args) => args.Contains("import encodings") ? "ok" : null);
        foreach (var (version, ok) in new[] { ("3.12.10", true), ("3.13.1", true), ("3.14.2", true), ("3.15.0", false), ("3.16.0", false), ("4.0.0", false), ("3", false), ("", false) })
        {
            (int, int) asked = default;
            var setup = new ExoticSetupViewModel { BranchUrl = "x", FindPythonFunc = (min, max, _) => { asked = (min, max); return Task.FromResult<PythonInfo?>(new(version, "found")); } };
            Set(setup, "_prereleasePythonBaseExe", "saved by an earlier version");
            await setup.CheckPrereleasePythonCommand.ExecuteAsync(null);
            Check(asked is (12, 14), $"it looks for {asked}");
            Check(setup.CanInstallBranch == ok && setup.PrereleaseCanInstall == ok && setup.PrereleasePythonStatusIcon == (ok ? "✓" : "✗"), $"Python {version}: {setup.PrereleasePythonStatus}, {setup.CanInstallBranch}, {setup.PrereleaseCanInstall}");
            Check((string?)Get(setup, "_prereleasePythonBaseExe") == (ok ? "found" : null), $"Python {version}: the environment would be made with {Get(setup, "_prereleasePythonBaseExe")}");
            Check(ok || (setup.PrereleasePythonStatus == $"Python {version} is too new for EXOTIC   found" && setup.LogText.Contains($"Found only Python {version}")), $"Python {version}: it says \"{setup.PrereleasePythonStatus}\"");
        }
        var none = new ExoticSetupViewModel { BranchUrl = "x", FindPythonFunc = (_, _, _) => Task.FromResult<PythonInfo?>(null) };
        Set(none, "_prereleasePythonBaseExe", "saved");
        await none.CheckPrereleasePythonCommand.ExecuteAsync(null);
        Check(none.PrereleasePythonStatus == "Not found" && none.CanInstallBranch, $"without any Python it says \"{none.PrereleasePythonStatus}\", and the saved one: {none.CanInstallBranch}");
    });

    private static Task PrereleaseEnvironment() => UiThread.Run(async () =>
    {
        foreach (var (output, stays) in new[] { ("Python 3.12.10", true), ("Python 3.14.2\r\n", true), ("Python 3.11.9", false), ("Python 3.15.0", false), ("Python 3.15.0rc1", false),
                                                ("Python 99999999999.1.1", false), ("", false), (null, false) })
        {
            var folder = Path.Combine(Work, Guid.NewGuid().ToString("N"));
            var python = ExoticInstallService.GetVenvPythonExe(folder);
            Directory.CreateDirectory(Path.GetDirectoryName(python)!);
            File.WriteAllText(python, "");
            using var programs = Programs((exe, args) => exe == python && args == "--version" ? output : null);
            var setup = new ExoticSetupViewModel();
            Set(setup, "_prereleaseVenvPath", folder);
            Set(setup, "_prereleasePythonBaseExe", NoPython);   // so no new one is made
            var error = await ErrorOf((Task)typeof(ExoticSetupViewModel).GetMethod("EnsureSlotVenvAsync", Private)!.Invoke(setup, [false, CancellationToken.None])!);
            Check(File.Exists(python) == stays && error is null == stays, $"\"{output}\": the environment {(File.Exists(python) ? "stays" : "goes")}; {error?.Message}");
        }
    });

    // The searches run with version numbers no Python has, so that nothing installed on this PC can be the answer.
    private static async Task<string?> Find(int min, int max)
    {
        var found = await new ExoticSetupViewModel().FindPythonFunc(min, max, CancellationToken.None);
        return found is null ? null : $"{found.Version} {found.ExePath}";
    }

    private static async Task LauncherLists()
    {
        if (!OperatingSystem.IsWindows()) return;
        var a = NewFile("Python 77", "python.exe"); var b = NewFile("pythoncore-3.78-64", "python.exe");
        foreach (var (list, min, max, expected) in new[]
        {
            // the launcher of Python 3.10 and the Python Install Manager 26.5, with other versions and paths
            ($"Installed Pythons found by C:\\Windows\\py.exe Launcher for Windows *\r\n\r\n -3.79-64       {b}\r\n -3.77-64        {a}", 77, 78, $"3.77 {a}"),
            ($" -3.78-64 *      {b}\n -3.77-64        {a}", 77, 79, $"3.78 {b}"),
            ($" -V:3.78[-64] *   {b}\r\n -V:3.77          {a}\r\n", 78, 79, $"3.78 {b}"),
            ($" -V:3.79[-64] *   {b}\r\n", 77, 78, $"3.79 {b}"),              // too new, but the caller can say so
            ($" -V:3.77 *        {a}\r\n", 77, 78, $"3.77 {a}"),
            ($" -V:3.77-32       {a}\r\n -3.77-32        {a}\r\n -V:3.77-arm64    {a}\r\n", 77, 78, null),     // EXOTIC has no packages for these
            ($" -3.77-64        {a}.gone\\python.exe\r\n", 77, 78, null),
            ("", 77, 78, null), (" \r\n -\r\n -64\r\n -V:[-64] *\r\n -3.-64 python.exe\r\n", 77, 78, null),
            ($" -99999999999.77-64 {a}\r\n -3.99999999999-64 {a}\r\n -3.77-64{new string(' ', 5000)}\r\n\0\uFFFD", 77, 78, null),
        })
        {
            using var programs = Programs((exe, args) => exe == "py" && args == "-0p" ? list : null);
            var found = await Find(min, max);
            Check(found == expected, $"{list}\n      gives {found ?? "none"}");
        }
    }

    private static async Task LauncherListsLast()
    {
        if (!OperatingSystem.IsWindows()) return;
        var listed = NewFile("listed", "python.exe"); var plain = NewFile("plain", "python.exe"); var onPath = NewFile("on PATH", "python.exe");
        using (Programs((exe, _) => exe == "py" ? $" -V:3.78[-64] *   {listed}\r\n -V:3.77          {plain}" : null))
            Check(await Find(77, 78) == $"3.77 {plain}", $"the list alone gives {await Find(77, 78)}");
        using (Programs((exe, args) => exe == "py" ? $" -3.78-64 *      {listed}" : exe == "python" ? (args == "--version" ? "Python 3.77.1" : onPath) : null))
            Check(await Find(77, 78) == $"3.77.1 {onPath}", $"beside one on PATH it gives {await Find(77, 78)}");
    }

    private static async Task NewerPythonNames()
    {
        var file = NewFile("python");
        foreach (var name in new[] { "python3.13", "python3.14" })
        {
            using var programs = Programs((exe, args) => exe != name ? null : args == "--version" ? "Python 3.77.1" : file + "\n");
            Check(await Find(77, 78) == $"3.77.1 {file}", $"{name} isn't found");
        }
        // This PC's system decides about the paths a Mac has, so they are only read here.
        var commands = ((IEnumerable<string>)typeof(ExoticInstallService).GetMethod("NewerPythonCommands", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [true])!).ToList();
        foreach (var version in new[] { "3.13", "3.14" })
            foreach (var place in new[] { $"/Library/Frameworks/Python.framework/Versions/{version}/bin/", "/usr/local/bin/", "/opt/homebrew/bin/" })
                Check(commands.Contains($"{place}python{version}"), $"a Mac doesn't look for {place}python{version}");
    }

    // The folder scan before it reads this PC's own folders, so the last of the older steps stands for all of them.
    private static async Task PythonOfExoticFirst()
    {
        if (!OperatingSystem.IsWindows()) return;
        var package = NewFile("miniconda3", "envs", "exotic_env", "Lib", "site-packages", "exotic", "__init__.py");
        var environment = Path.GetFullPath(Path.Combine(package, "..", "..", "..", ".."));
        Directory.CreateDirectory(Path.Combine(environment, "Scripts"));
        foreach (var file in new[] { "python.exe", Path.Combine("Scripts", "exotic.exe") }) File.WriteAllText(Path.Combine(environment, file), "");
        var other = NewFile("other", "python.exe");
        var before = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.GetFullPath(Path.Combine(environment, "..", "..", "..")));
        try
        {
            // An EXOTIC installed on this PC is found before the one made here, and then its Python is the one to expect.
            var expected = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ExoticFinder.Find(""))!)!, "python.exe");
            foreach (var name in new[] { "py", "python3.13", "python3.14" })
            {
                using var programs = Programs((exe, args) => exe == expected || (exe == name && args == "--version") ? "Python 3.77.1"
                                                           : exe == name ? (name == "py" ? $" -V:3.77[-64] *   {other}" : other) : null);
                Check(await Find(77, 78) == $"3.77.1 {expected}", $"{name} comes first: {await Find(77, 78)}");
            }
        }
        finally { Environment.SetEnvironmentVariable("LOCALAPPDATA", before); }
    }

    private static Task PythonOfExotic()
    {
        string Beside(string file, params string[] parts)
        {
            var other = Path.Combine([Path.GetDirectoryName(file)!, .. parts]);
            File.WriteAllText(other, "");
            return other;
        }
        var bin = OperatingSystem.IsWindows() ? "Scripts" : "bin";
        var venv = NewFile("venv", bin, "exotic" + Exe);
        var python = Beside(venv, OperatingSystem.IsWindows() ? "python.exe" : "python3");
        Check(ExoticRuntimeService.DerivePythonExe(venv) == python, $"in a virtual environment: {ExoticRuntimeService.DerivePythonExe(venv)}");
        Check(ExoticRuntimeService.DerivePythonExe(python) == python, "a Python itself");
        File.Delete(venv);   // after Uninstall EXOTIC
        Check(ExoticRuntimeService.DerivePythonExe(venv) == python, "the environment's Python when EXOTIC was uninstalled");
        if (OperatingSystem.IsWindows())
        {
            var conda = Beside(python, "..", "python.exe");
            Check(Path.GetFullPath(ExoticRuntimeService.DerivePythonExe(venv)!) == Path.GetFullPath(conda), $"in a conda environment: {ExoticRuntimeService.DerivePythonExe(venv)}");
        }
        foreach (var path in new[] { null, "", " ", "exotic.exe", "python.exe", "C:\\", "/", "\\\\?\\", "a\0b", "|<>", new string('x', 40000), Path.Combine(Work, "none", "Scripts", "exotic.exe") })
            Check(ExoticRuntimeService.DerivePythonExe(path) is null, $"\"{path}\" leads to {ExoticRuntimeService.DerivePythonExe(path)}");
        return Task.CompletedTask;
    }

    private static string ExoticBeside(StandIn python)
    {
        var exotic = Path.Combine(python.Dir, "exotic" + Exe);
        File.WriteAllText(exotic, "");
        return exotic;
    }

    private static async Task SolveWithPythonOfExotic()
    {
        var python = new StandIn("python", "*=solve"); var other = new StandIn("python", "*=fail");
        var exotic = ExoticBeside(python);
        Check(ExoticRuntimeService.DerivePythonExe(exotic) == python.Exe, "it isn't found, so the solve isn't tried");
        // Should the solver search for a Python after all, it finds the other stand-in and none of this PC's.
        using var programs = Programs((_, args) => args == "--version" ? "Python 3.12.1" : other.Exe);
        var frame = Frames("f1")[0];
        var solved = await PlateSolveService.SolveAsync(frame, Path.GetDirectoryName(frame)!, exotic, Config("AstrometryNet", all: false));
        Check(solved.Success && SolvedBy(frame) == OnlineRa && python.Did("FRAME"), $"the result is \"{solved.Message}\"");
    }

    private static async Task DebayerWithPythonOfExotic()
    {
        var python = new StandIn("python", "*=nothing debayer=fails");
        var exotic = ExoticBeside(python);
        Check(ExoticRuntimeService.DerivePythonExe(exotic) == python.Exe, "it isn't found, so nothing is debayered");
        var debayered = await DebayerService.DebayerDirectoryAsync(Folder("WASP-43"), exotic, "");
        Check(debayered.Message.Contains("No space left on device"), $"the stand-in isn't asked: \"{debayered.Message}\"");
    }

    private static Task SameBuild() => UiThread.Run(async () =>
    {
        const string installed = "4.3.2.dev266+g139833d6b.d20261223";
        foreach (var (branch, have, says) in new[]
        {
            (installed, installed, "✓  Up to date"),
            ("4.3.2.dev266+g139833d6b.d20261224", installed, "✓  Up to date"),      // the same commit, built on another day
            ("4.3.2.dev266+g139833d6b", installed, "✓  Up to date"),
            ("4.3.2.dev266+G139833D6B.d20261224", "4.3.2.dev266+g139833d6b", "✓  Up to date"),
            ("4.3.2+d20261224", "4.3.2", "✓  Up to date"),
            ("4.3.2.dev270+g0a1b2c3d4.d20261223", installed, "⚠  New version available"),
            ("4.3.2.dev267+g139833d6b.d20261223", installed, "⚠  New version available"),
            ("4.3.3", "4.3.2", "⚠  New version available"),
            ("4.3.2.dev266+g0a1b2c3d4.d20261223", installed, "⚠  New version available"),       // another commit
            ("4.3.2.d2026122", "4.3.2", "⚠  New version available"),                           // not a day
            ("", installed, "⚠  New version available"), ("d20261223", ".d2026122", "⚠  New version available"),
            (installed, "", "ℹ  Not installed yet"),
        })
        {
            var asked = "";
            using var programs = Programs((exe, args) =>
            {
                if (exe == "git") return "git version 2.50.0";
                asked = args;
                File.WriteAllText(Regex.Match(args, "--report \"([^\"]+)\"").Groups[1].Value,
                    JsonSerializer.Serialize(new { install = new[] { new { metadata = new { name = "exotic", version = branch } } } }));
                return "";
            });
            var setup = new ExoticSetupViewModel { BranchUrl = "https://github.com/rzellem/EXOTIC.git@another" };
            Set(setup, "_prereleasePythonExe", NoPython); Set(setup, "_prereleaseCachedVersion", have);
            await setup.CheckPrereleaseVersionCommand.ExecuteAsync(null);
            Check(asked.Contains("--dry-run"), $"pip would install: {asked}");
            Check(setup.PrereleaseVersionCheckStatus.StartsWith(says), $"{branch} on the branch, {have} installed: \"{setup.PrereleaseVersionCheckStatus}\"");
        }
    });

    private static Task PrereleaseOptions() => UiThread.Run(async () =>
    {
        foreach (var (version, has) in new[] { ("4.3.1", false), ("4.3.2.dev266+g139833d6b.d20261223", true), ("4.3.2", true), ("4.3.3.dev1+gabcdef12", true), ("4.4", true), ("5.0.0", true),
                                               ("4.3.1.dev9", false), ("4.3", false), ("?", false), ("", false), ("99999999999.1.1", false), ("dev", false) })
        {
            using var programs = Programs((_, args) => args.Contains("__version__") ? version : null);
            var solver = new PlateSolveSetupViewModel { IsNextAstroSupported = !has };
            await solver.CheckNextAstroSupportAsync(NoPython);
            Check(solver.IsNextAstroSupported == has, $"NextAstro with EXOTIC {version}: {solver.IsNextAstroSupported}");

            var app = new App(new AppConfig { HasSeenWbomFeaturesAlert = true });
            app.Config.ExoticEnvironments = [new ExoticEnvironment { Name = app.Config.ActiveEnvironmentName, PythonExePath = NoPython }];
            app.Main.IsPrereleaseActive = !has;
            await (Task)app.Call("RefreshPrereleaseGatingAsync")!;
            Check(app.Main.IsPrereleaseActive == has, $"Quick Look with EXOTIC {version}: {app.Main.IsPrereleaseActive}");
        }
    });

    private static async Task ManyErrors()
    {
        var start = typeof(ExoticInstallService).GetMethod("StartAndReadAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var (exe, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", "/d /c \"(for /L %i in (1,1,2000) do @echo a line of about forty characters, no. %i 1>&2) & echo done\"")
            : ("/bin/sh", "-c \"i=0; while [ $i -lt 4000 ]; do echo a line of about forty characters 1>&2; i=$((i+1)); done; echo done\"");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));   // it never ends when nobody reads the errors
        Check((await (Task<string>)start.Invoke(null, [exe, args, limit.Token])!).Trim() == "done", "its output isn't read");
    }
}
