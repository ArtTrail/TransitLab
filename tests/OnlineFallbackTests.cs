using TransitLab.Services;
using TransitLab.ViewModels;

// Issue #94: the online solvers as fallbacks, and what a failed online service is reported as. These run the
// app's own helper script on a real Python, with a stand-in for EXOTIC's plate_solution module that answers as
// EXOTIC 4.3.1 does (it only prints the step that failed) or as the pre-release does (last_error_type).
static partial class PlateSolveTests
{
    private const string StandInExotic = """
import os, pathlib
LOG  = os.environ["TL_FAKE_EXOTIC_LOG"]
PLAN = dict(p.split("=", 1) for p in os.environ["TL_FAKE_EXOTIC_PLAN"].split())

def _card(key, value): return f"{key:<8}= {value:>20}".ljust(80)

def _go(kind, ps):
    import sys
    sys.stdout.isatty(), sys.stdout.encoding, sys.stdout.fileno()   # as libraries that print do
    with open(LOG, "a") as f: f.write(f"{kind} {pathlib.Path(ps.file).name}\n")
    how = PLAN.get(kind, "solve")
    if how == "login431":   # as EXOTIC 4.3.1 says it, word for word
        print("WARNING: After multiple attempts, EXOTIC could not retrieve a plate solution from nova.astrometry.net"
              " due to Login. EXOTIC will continue reducing data without a plate solution.")
        return False
    if how.startswith("step:"):   # as the pre-release notes it
        ps.last_error_type = how[5:]
        return False
    cards = [_card("SIMPLE", "T"), _card("BITPIX", "8"), _card("NAXIS", "0"), _card("CTYPE1", "'RA---TAN'"), _card("CTYPE2", "'DEC--TAN'"),
             _card("CRVAL1", "444"), _card("CRVAL2", "20"), _card("CRPIX1", "20.5"), _card("CRPIX2", "20.5"),
             _card("CD1_1", "-0.0014"), _card("CD1_2", "0"), _card("CD2_1", "0"), _card("CD2_2", "0.0014"), "END".ljust(80)]
    header = "".join(cards)
    out = pathlib.Path(ps.directory, "temp", "wcs.fits")
    out.write_bytes(header.ljust((len(header) + 2879) // 2880 * 2880).encode())
    return str(out)

class PlateSolution:
    def __init__(self, file=None, directory=None): self.file, self.directory = file, directory
    def plate_solution(self): return _go("astrometrynet", self)

class NextAstroPlateSolution:
    def __init__(self, file=None, directory=None, **hints): self.file, self.directory = file, directory
    def plate_solution(self): return _go("nextastro", self)
""";

    private static string? _realPython;

    // A real Python, and EXOTIC's module played by StandInExotic: "astrometrynet=login431 nextastro=solve".
    private static async Task<(string Python, Func<string, int> Calls, IDisposable Undo)> OnlineServices(string plan)
    {
        _realPython ??= (await ExoticInstallService.FindPythonAsync(CancellationToken.None))?.ExePath;
        Check(_realPython is not null, "these checks need a Python on this computer");
        var dir = Directory.CreateDirectory(Path.Combine(Work, Guid.NewGuid().ToString("N"), "exotic", "api")).FullName;
        File.WriteAllText(Path.Combine(dir, "..", "__init__.py"), "");
        File.WriteAllText(Path.Combine(dir, "__init__.py"), "");
        File.WriteAllText(Path.Combine(dir, "plate_solution.py"), StandInExotic);
        var log = Path.Combine(dir, "calls.txt");
        File.WriteAllText(log, "");
        var before = (Environment.GetEnvironmentVariable("PYTHONPATH"), Environment.GetEnvironmentVariable("TL_FAKE_EXOTIC_LOG"), Environment.GetEnvironmentVariable("TL_FAKE_EXOTIC_PLAN"));
        Environment.SetEnvironmentVariable("PYTHONPATH", Path.GetFullPath(Path.Combine(dir, "..", "..")));
        Environment.SetEnvironmentVariable("TL_FAKE_EXOTIC_LOG", log);
        Environment.SetEnvironmentVariable("TL_FAKE_EXOTIC_PLAN", plan);
        int Calls(string kind) => File.ReadAllLines(log).Count(l => l.StartsWith(kind + " "));
        return (_realPython!, Calls, new Undo(() =>
        {
            Environment.SetEnvironmentVariable("PYTHONPATH", before.Item1);
            Environment.SetEnvironmentVariable("TL_FAKE_EXOTIC_LOG", before.Item2);
            Environment.SetEnvironmentVariable("TL_FAKE_EXOTIC_PLAN", before.Item3);
        }));
    }

    private static Task<PlateSolveService.Result> SolveWith(string python, string frame, PlateSolveService.SolverConfig config) =>
        PlateSolveService.SolveAsync(frame, Path.GetDirectoryName(frame)!, "", config, pythonExePath: python);

    // opusbuilds' night: nova.astrometry.net doesn't answer, and EXOTIC 4.3.1 says why only in its own output.
    private static async Task AstrometryNetDown()
    {
        var (python, calls, undo) = await OnlineServices("astrometrynet=login431");
        using var _ = undo;
        var frames = Frames("f1");
        var r = await SolveWith(python, frames[0], Config("AstrometryNet", all: false));
        Check(!r.Success && r.Message.Contains("nova.astrometry.net didn't answer (its Login step failed after several tries)"), $"the result is \"{r.Message}\"");
        Check(r.Message.Contains("Choose another solver in Tools → Plate Solve Setup (NextAstro with the EXOTIC pre-release, StarFix Online, ASTAP or StarFix)"), $"no other solver is named: \"{r.Message}\"");
        Check(!r.Message.Contains("returned no file"), $"the reason is hidden: \"{r.Message}\"");
    }

    // With NextAstro as the fallback the night is solved, and the service that is down is asked only once.
    private static async Task NextAstroAfterAstrometryNet()
    {
        var (python, calls, undo) = await OnlineServices("astrometrynet=login431 nextastro=solve");
        using var _ = undo;
        var frames = Frames("f1", "f2", "f3");
        var r = await SolveWith(python, frames[0], Config("AstrometryNet", fallback: "NextAstro"));
        Check(r.Success && r.Message.StartsWith("All 3 frames solved (Astrometry.net 0, NextAstro 3)"), $"the result is \"{r.Message}\"");
        Check(frames.All(f => SolvedBy(f) == OnlineRa), "a frame has no solution");
        Check(calls("astrometrynet") == 1 && calls("nextastro") == 3, $"Astrometry.net {calls("astrometrynet")} times, NextAstro {calls("nextastro")} times");
    }

    // A later step that fails (the pre-release names it) is the frame's failure: the next frame still goes to the service.
    private static async Task LaterStepFails()
    {
        var (python, calls, undo) = await OnlineServices("nextastro=step:Upload");
        using var _ = undo;
        var frames = Frames("f1", "f2");
        int from = LogPosition();
        var r = await SolveWith(python, frames[0], Config("NextAstro"));
        Check(!r.Success && calls("nextastro") == 2, $"NextAstro {calls("nextastro")} times: \"{r.Message}\"");
        Check(LoggedSince(from).Any(l => l.Contains("NextAstro gave no solution: its Upload step failed after several tries")), "the step isn't in the session log");
        Check(r.Message.Contains("Choose another solver in Tools → Plate Solve Setup (Astrometry.net, StarFix Online, ASTAP or StarFix)"), $"no other solver is named: \"{r.Message}\"");
    }

    // A local solver with an online fallback: EXOTIC's Python is found for the fallback alone.
    private static async Task OnlineFallbackForAstap()
    {
        var (python, calls, undo) = await OnlineServices("astrometrynet=solve");
        using var _ = undo;
        var astap = new StandIn("astap_cli", "f2=solve *=fail");
        var frames = Frames("f1", "f2", "f3");
        var r = await SolveWith(python, frames[0], Config("ASTAP", astap, fallback: "AstrometryNet"));
        Check(r.Success && r.Message.StartsWith("All 3 frames solved (ASTAP 1, Astrometry.net 2)"), $"the result is \"{r.Message}\"");
        Check(SolvedBy(frames[0]) == OnlineRa && SolvedBy(frames[1]) == AstapRa && SolvedBy(frames[2]) == OnlineRa, "the frames weren't solved by the right solvers");
    }

    // Plate Solve Setup offers the online solvers as fallbacks, NextAstro only when the EXOTIC in use has it.
    private static Task OnlineFallbackChoices()
    {
        string saved = "";
        var vm = new PlateSolveSetupViewModel { SaveCallback = (_, _, _, _, _, _, _, fallback) => saved = fallback };
        vm.LoadFromConfig("AstrometryNet", "", "", 60, 0, fallbackSolver: "NextAstro");
        Check(!vm.FallbackChoices.Contains("NextAstro") && vm.SelectedFallback == "None", $"without the pre-release: {string.Join(",", vm.FallbackChoices)}, {vm.SelectedFallback}");
        vm.IsNextAstroSupported = true;
        Check(vm.FallbackChoices.Contains("NextAstro") && vm.SelectedFallback == "NextAstro", $"with it: {string.Join(",", vm.FallbackChoices)}, {vm.SelectedFallback}");
        Check(!vm.FallbackChoices.Contains("Astrometry.net") && !vm.FallbackChoices.Contains("AstrometryNet"), "the active solver is its own fallback");
        vm.SaveCommand.Execute(null);
        Check(saved == "NextAstro", $"saved \"{saved}\"");

        vm = new PlateSolveSetupViewModel { SaveCallback = (_, _, _, _, _, _, _, fallback) => saved = fallback };
        vm.LoadFromConfig("NextAstro", "", "", 60, 0, fallbackSolver: "AstrometryNet");
        Check(vm.FallbackChoices.Contains("Astrometry.net") && vm.SelectedFallback == "Astrometry.net", $"shown as {vm.SelectedFallback} in {string.Join(",", vm.FallbackChoices)}");
        vm.SaveCommand.Execute(null);
        Check(saved == "AstrometryNet", $"saved \"{saved}\"");
        return Task.CompletedTask;
    }
}
