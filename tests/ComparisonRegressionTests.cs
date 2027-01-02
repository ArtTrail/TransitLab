using System.Collections;
using System.Reflection;
using TransitLab.Services;
using TransitLab.ViewModels;

// This program also plays the programs TransitLab starts, so the tests need none of them installed. The run
// tests give TransitLab this program in place of Python, so it is started as EXOTIC, and again as EXOTIC's
// processes (the lines below). A copy with a plan.txt beside it is StarFix or ASTAP, and with
// TL_SOLVER_TEST_APP set it is the app that is closed while it solves: PlateSolveTests.PlayStandIn sees to
// those two before anything in this file runs.
if (args is ["-u", "-m", "exotic.exotic", _, var initsPath, ..]) { PlayExotic(initsPath); return; }
if (args is ["real-python", var launcherPid]) { PlayRealPython(int.Parse(launcherPid)); return; }
if (args is ["worker"]) { Thread.Sleep(60_000); return; }
if (args is ["-c", var code]) { if (code.Contains("__version__")) Console.Write(Environment.GetEnvironmentVariable("TL_TEST_EXOTIC_VERSION")); return; }
// ldtk's file list, as JSON
if (args is [var pickler, var namesJson, var pickle] && pickler.EndsWith(".py"))
{
    if (File.Exists(pickle + ".fail")) { Environment.ExitCode = 1; return; }
    if (File.Exists(pickle + ".remove")) { File.Delete(pickle); return; }
    if (File.Exists(pickle + ".wait"))
    {
        File.WriteAllText(pickle + ".started", "");
        SpinWait.SpinUntil(() => !File.Exists(pickle + ".wait"), TimeSpan.FromSeconds(10));
        File.WriteAllText(pickle + ".done", "");
        return;
    }
    File.Copy(namesJson, pickle, true);
    return;
}

// A failed check ends the program with its message and exit code 1, not as a crash that Windows reports.
AppDomain.CurrentDomain.UnhandledException += (_, e) => { Console.Error.WriteLine(e.ExceptionObject); Environment.Exit(1); };

// Waits for something that runs on the app's UI thread.
static void Finish(Task task, Action? meanwhile = null, string what = "It", MainWindowViewModel? run = null, bool expectsPrompt = false)
{
    string Pending()
    {
        if (run is null) return "";
        var process = (System.Diagnostics.Process?)typeof(MainWindowViewModel)
            .GetField("_exoticProcess", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(run);
        string state;
        try { state = process is null ? "none" : process.HasExited ? "exited" : "alive"; }
        catch (InvalidOperationException) { state = "unavailable"; }
        var view = run.Results;
        var question = view.IsPromptActive ? view.PromptLabel : "none";
        return $"\nStand-in: {state}\nQuestion: {question}\nResults:\n" +
               string.Join("\n", view.LogLines.Select(l => l.Text).Where(l => l.Length > 0).TakeLast(5));
    }

    for (var clock = System.Diagnostics.Stopwatch.StartNew(); !task.IsCompleted && clock.Elapsed.TotalSeconds < 30; Thread.Sleep(5))
    {
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        if (!expectsPrompt && run?.Results.IsPromptActive == true)
            throw new Exception($"{what}: unexpected question{Pending()}");
        meanwhile?.Invoke();
    }
    if (!task.IsCompleted) throw new Exception($"{what}: still waiting after 30 seconds{Pending()}");
    Check(task.IsCompletedSuccessfully, $"{what} ends ({task.Exception?.InnerException})");
}

// Prints what EXOTIC prints on Windows; the inits file's name, or TL_TEST_EXOTIC_RUN, says which run to play.
static void PlayExotic(string inits)
{
    var utf8 = new System.Text.UTF8Encoding(false);
    var stdout = Console.OpenStandardOutput();
    void Print(string s) { stdout.Write(utf8.GetBytes(s)); stdout.Flush(); }
    string? Ask(string question) { Print(question); return new StreamReader(Console.OpenStandardInput(), utf8).ReadLine(); }
    void RunLog(string s)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(inits)!, "QuickLook", "Diagnostics"));
        File.WriteAllText(Path.Combine(dir.FullName, "EXOTIC_RunLog_1.log"), "2026-12-23T17:08:18.795 [MainThread  ] DEBUG  log_info:9889 - [17:08] Error: Could not create the seeing plot.\r\n" + s);
    }
    const string crash = "2026-12-23T17:08:19.001 [MainThread  ] ERROR  _log_exception_with_fallback:10361 - Unhandled exception during EXOTIC run\r\n" +
                         "Traceback (most recent call last):\r\n  File \"exotic.py\", line 42600, in main\r\n    return _main_impl()\r\n           ^^^^^^^^^^^^\r\n";
    switch (Environment.GetEnvironmentVariable("TL_TEST_EXOTIC_RUN") ?? Path.GetFileNameWithoutExtension(inits))
    {
        case "steps":   // the inits file has this run's steps
            foreach (var step in File.ReadAllLines(inits))
                if (step.StartsWith("write ")) File.WriteAllText(step[6..], "");
                else if (step.StartsWith("fits ")) WriteFits(step[5..]);
                else if (step.StartsWith("list ")) Print($"In the folder: {string.Join(", ", Directory.GetFiles(step[5..]).Select(Path.GetFileName))}.\r\n");
                else if (step == "wait") Ask("Waiting for Cancel: ");
                else if (step.StartsWith("ask ")) Print($"Answer: {Ask(step[4..])}\r\n");
                else if (step.StartsWith("exit ")) Environment.Exit(int.Parse(step[5..]));
                else Print(step + "\r\n");
            break;
        case "twice":
            var attempts = inits + ".tries";
            File.AppendAllText(attempts, "x");
            if (File.ReadAllText(attempts).Length > 2) break;
            Print("  File \"C:\\env\\ldtk\\client.py\", line 1\r\nTimeoutError: timed out\r\n");
            Environment.Exit(1);
            break;
        case "no-ftp":   // ldtk asks its FTP server for the list of files when there is no saved one
            if (File.Exists(Path.Combine(Environment.GetEnvironmentVariable("LDTK_ROOT")!, "server_file_list_vis-lowres.pkl"))) { Print("Limb darkening done\r\n"); break; }
            Print("Traceback (most recent call last):\r\n  File \"C:\\env\\Lib\\site-packages\\ldtk\\client.py\", line 1, in __init__\r\nTimeoutError: timed out\r\n");
            Environment.Exit(1);
            break;
        case "stop-4.3.1" or "crash-4.3.1":   // Python prints the reason; the log has none, but numba's own text with "ValueError:" in it
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(inits)!, "exotic.log"), "DEBUG:numba.core.ssa:on stmt: $230load_global.0 = global(ValueError: <class 'ValueError'>)\n" +
                                                                                         "    $102load_global.0 = global(ZeroDivisionError: <class 'ZeroDivisionError'>) ['$102load_global.0']\n");
            if (inits.Contains("crash"))
                Console.Error.Write("Traceback (most recent call last):\r\n  File \"exotic.py\", line 2172, in main\r\n    imageData = hdul[extension].data\r\n                ^^^^^^^^^^^^^^^^^^^^\r\n" +
                                    "ValueError: cannot reshape array of size 161280 into shape (500,650)\r\n" +
                                    "Exception ignored in: <function Pool.__del__ at 0x000001>\r\nTraceback (most recent call last):\r\n  File \"pool.py\", line 271, in __del__\r\nOSError: [WinError 6] The handle is invalid\r\n");
            Environment.Exit(1);
            break;
        case "talk":
            Print("Line one\r\n\x1b[33mWarning: line two\x1b[0m\r\n");
            foreach (var c in "|/-") { Print($"\rThinking {c} ... \r"); Thread.Sleep(110); }
            Print("\rThinking ... DONE!\r\n");
            Print($"Answer: {Ask("Your notes: ")}\r\n");
            break;
        case "late":
            // One pipeful fits before exit. The reader is still logging the short lines
            // when it reaches EOF on stdout, with the exception at the very end of stderr.
            Console.Error.Write(string.Concat(Enumerable.Repeat("x\n", 1500)) + "Traceback (most recent call last):\nValueError: late\n");
            Environment.Exit(1);
            break;
        case "switches":
            Print(string.Join(" ", Environment.GetCommandLineArgs()) + "\r\n");
            break;
        case "two-streams":
            Parallel.Invoke(
                () => { for (int i = 0; i < 3000; i++) Print($"stdout {i}\r\n"); },
                () => { for (int i = 0; i < 3000; i++) Console.Error.WriteLine($"stderr {i}"); });
            break;
        case "log-only" or "no-result":
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(inits)!, "exotic.log"), "Error: from log\n");
            if (Path.GetFileNameWithoutExtension(inits) == "log-only") Environment.Exit(1);
            Console.Error.WriteLine("Traceback (most recent call last):\nValueError: from stderr");
            break;
        case "both":
            RunLog(crash + "ValueError: from log\r\n");
            Console.Error.WriteLine("Traceback (most recent call last):\nValueError: from stderr");
            Environment.Exit(1);
            break;
        case "idle":
            Print("\x1b[33mIdle spinner\x1b[0m\r");
            SpinWait.SpinUntil(() => File.Exists(inits + ".seen"), TimeSpan.FromSeconds(10));
            Print("Next line\r\n");
            break;
        case "last":
            Print("Last spinner\r");
            break;
        case "folders":
            foreach (var kind in new[] { "Darks", "Flats", "Bias" })
                Print($"Answer for {kind}: {Ask($"Enter the directory path where {kind} files are located: ")}\r\n");
            break;
        case "apart" or "close" or "manual":   // as EXOTIC 4.3.1 prints them, which gives whole numbers
            Print("\x1b[33m \r\nWarning: The X Pixel Coordinate entered does not match the target's Right Ascension.\x1b[0m\r\n");
            Print("Your input pixel coordinates: [445, 232]\r\n");
            Print($"EXOTIC's calculated pixel coordinates: [{(inits.Contains("apart") ? "378, 229" : "446, 233")}]\r\n");
            Print($"Answer: {Ask("Would you like to re-enter the pixel coordinates? (y/n): ")}\r\n");
            break;
        case "pool":   RunLog(crash + "concurrent.futures.process.BrokenProcessPool: A process ended abruptly\r\n"); Environment.Exit(1); break;
        case "memory": RunLog(crash + "MemoryError\r\n"); Environment.Exit(1); break;
        case "stop":   RunLog("2026-12-23T17:08:19.001 [MainThread  ] DEBUG  log_info:9889 - Error: every comparison star was rejected.\r\n"); break;
        case "damaged-image":
            Print("Corrupted file night1.FITS (Empty or corrupt FITS file) --removed from reduction\r\n");
            break;
        case "damaged-cache":
            Print("Traceback (most recent call last):\r\n  File \"C:\\env\\Lib\\site-packages\\ldtk\\ldtk.py\", line 1, in __init__\r\nOSError: Empty or corrupt FITS file\r\n");
            break;
        case "workers":   // like a virtual environment's python.exe: only a launcher for the real Python
            using (var python = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, $"real-python {Environment.ProcessId}") { UseShellExecute = false })!)
                python.WaitForExit();
            break;
    }
}

// Ends the moment its launcher does, and leaves its worker behind.
static void PlayRealPython(int launcherPid)
{
    using var launcher = System.Diagnostics.Process.GetProcessById(launcherPid);
    using var worker = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "worker") { UseShellExecute = false })!;
    Console.WriteLine($"worker {worker.Id}");
    launcher.WaitForExit();
    System.Diagnostics.Process.GetCurrentProcess().Kill();
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static FitsHeaderService.FitsHeader Header(params (string Key, string Value)[] cards) =>
    new(cards.ToDictionary(card => card.Key, card => card.Value));

// No test touches the user's own settings and logs, nor ldtk's files: they are in a folder of this run's own,
// unless the harness has already set TRANSITLAB_DATA_DIR for the settings.
var testData = Path.Combine(Path.GetTempPath(), "tl_test_data_" + Guid.NewGuid().ToString("N"));
AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(testData, true); } catch { } };
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TRANSITLAB_DATA_DIR")))
    Environment.SetEnvironmentVariable("TRANSITLAB_DATA_DIR", Path.Combine(testData, "settings"));
Environment.SetEnvironmentVariable("LDTK_ROOT", Path.Combine(testData, "ldtk"));
CannedWeb.NoNetwork();

Check(PsfService.EstimateSaturation(Header(("SATURATE", "12000"))) == 12000, "Read detector saturation from SATURATE");
Check(PsfService.EstimateSaturation(Header(("TELESCOP", " Cecilia "), ("BITPIX", "16"))) == 4096, "Recognize Cecilia's 12-bit detector");
Check(PsfService.EstimateSaturation(Header(("TELESCOP", "cecilia"), ("SATURATE", "65535"))) == 4096, "Match EXOTIC's Cecilia convention");
Check(PsfService.EstimateSaturation(Header(("TELESCOP", "Cecilia"), ("EXOBIN", "2x2"), ("SATURATE", "16384"))) == 16384, "Preserve EXOTIC's summed-pixel saturation");
Check(PsfService.EstimateSaturation(Header(("BITPIX", "16"))) == 32767, "Keep storage estimate for an unknown detector");
// Calibrated float frames carry no saturation level: infer a 16-bit camera from the pixels.
Check(PsfService.EstimateSaturation(Header(("BITPIX", "-32")), new float[] { 100f, 67073f }) == 65535, "Float frame with 16-bit data saturates at 65535");
Check(PsfService.EstimateSaturation(Header(("BITPIX", "-32")), new float[] { 100f, 250000f }) == 1e9, "Float frame beyond 16-bit range keeps the header estimate");
Check(PsfService.EstimateSaturation(Header(("BITPIX", "-32"), ("SATURATE", "50000")), new float[] { 100f, 67073f }) == 50000, "A SATURATE card still wins on a float frame");
Check(PsfService.EstimateSaturation(Header(("BITPIX", "16"), ("BZERO", "32768")), new float[] { 100f, 65504f }) == 65535, "Integer frames are unchanged");
Check(PsfService.GetGain(Header(("TELESCOP", "Cecilia"))) == 53.6, "Use EXOTIC's Cecilia gain default");
Check(PsfService.GetGain(Header(("TELESCOP", "Cecilia"), ("EGAIN", "60"))) == 60, "Preserve a valid header gain above the old arbitrary ceiling");
Check(PsfService.GetGain(Header(("GAIN", "100"))) == 1.0, "Ignore a bare GAIN that is a camera gain setting, not e-/ADU");
Check(PsfService.GetGain(Header(("GAIN", "1.5"))) == 1.5, "Accept a plausible bare GAIN in e-/ADU");
Check(PsfService.GetGain(Header(("GAIN", "139"), ("EGAIN", "0.25"))) == 0.25, "Prefer EGAIN over a gain setting");
Check(PsfService.GetGain(Header(("TELESCOP", "Cecilia"), ("GAIN", "100"))) == 53.6, "Cecilia default beats an implausible bare GAIN");
var image = new float[80, 80];
for (int y = 0; y < 80; y++)
    for (int x = 0; x < 80; x++)
        image[y, x] = (float)(10 + 3000 * Math.Exp(-((x - 40) * (x - 40) + (y - 40) * (y - 40)) / 8.0));
image[40, 40] = 4095;
Check(PsfService.Measure(image, 40, 40, 4096, 1).Saturated, "Reject clipped 4095 ADU pixels");
image[40, 40] = 3600;
Check(!PsfService.Measure(image, 40, 40, 4096, 1).Saturated, "Allow pixels below EXOTIC's existing 90% threshold");

// Exercise the actual selection method with catalogue/network work omitted.
var candidateType = typeof(GaiaCompService).GetNestedType("GaiaCandidate", BindingFlags.NonPublic)!;
var listType = typeof(List<>).MakeGenericType(candidateType);
IList NewList(params object[] values)
{
    var list = (IList)Activator.CreateInstance(listType)!;
    foreach (var value in values) list.Add(value);
    return list;
}
object Candidate(int x, int y, string source = "Gaia")
{
    var candidate = Activator.CreateInstance(candidateType, nonPublic: true)!;
    candidateType.GetProperty("XPixel")!.SetValue(candidate, x);
    candidateType.GetProperty("YPixel")!.SetValue(candidate, y);
    candidateType.GetProperty("Source")!.SetValue(candidate, source);
    return candidate;
}
var replace = typeof(GaiaCompService).GetMethod("ReplaceRejectedComparisons", BindingFlags.NonPublic | BindingFlags.Static)!;
var rejected = Candidate(100, 100, "VSP");
var survivor = Candidate(300, 300);
var gaia = Candidate(200, 200);
var vsp = Candidate(101, 101, "VSP");
var selected = NewList(rejected, survivor);
var pool = NewList(gaia, vsp, rejected);
replace.Invoke(null, [selected, pool, NewList(rejected), true]);
Check(selected.Contains(vsp) && !selected.Contains(rejected) && !pool.Contains(rejected), "Prefer VSP, remove rejects permanently, and free rejected coordinates");
replace.Invoke(null, [selected, pool, NewList(vsp), true]);
Check(selected.Contains(gaia) && !selected.Contains(vsp), "Test and replace the next failed candidate");
replace.Invoke(null, [selected, pool, NewList(gaia), true]);
Check(selected.Count == 1 && selected.Contains(survivor) && pool.Count == 0, "Exhaustion must not resurrect any reject");
var lastCandidate = Candidate(500, 500);
pool.Add(lastCandidate);
replace.Invoke(null, [selected, pool, NewList(survivor), false]);
Check(selected.Count == 1 && selected.Contains(lastCandidate), "Allow the last candidate in the replacement pool");
if (args.Length > 0)
{
    var header = FitsHeaderService.Read(args[0]);
    var pixels = PsfService.ReadFitsPixels(args[0])!;
    double saturation = PsfService.EstimateSaturation(header);
    double gain = PsfService.GetGain(header);
    Check(saturation == 4096 && gain == 53.6, "Recognize the supplied Cecilia science frame");
    Check(PsfService.Measure(pixels, 391, 345, saturation, gain).Saturated, "Reject the dataset's clipped comparison 1");
    Check(!PsfService.Measure(pixels, 431, 346, saturation, gain).Saturated, "Keep the dataset's unsaturated comparison 3");
    Console.WriteLine($"HAT-P-32 frame verified: detector saturation={saturation}, gain={gain}, saturated comp 1 rejected; unsaturated comp 3 permitted.");
}
var resultDir = Path.Combine(Path.GetTempPath(), "codex-ensemble-results-" + Guid.NewGuid());
Directory.CreateDirectory(resultDir);
File.WriteAllText(Path.Combine(resultDir, "ComparisonEnsemble.json"),
    """{"partial":true,"warning":"Partial comparison ensemble: using 2 of 3; omitted Comp 1 (overexposed in every frame)."}""");
var results = new ResultsViewModel();
results.ScanOutputFiles(resultDir);
Check(results.HasEnsembleWarning && results.EnsembleWarning.Contains("omitted Comp 1"), "Display the saved omission in Results");
results.ClearOutputImages();
Check(!results.HasEnsembleWarning, "Clear the old run's warning when starting a new run");
Console.WriteLine("Detector saturation and comparison replacement regressions passed.");


// Main-branch compatibility: exercise the actual initialization builder without
// running the desktop constructor, which starts unrelated app services.
var vmType = typeof(MainWindowViewModel);
var mainVm = (MainWindowViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(vmType);
const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
vmType.GetField("<Observation>k__BackingField", fields)!.SetValue(mainVm, new ObservationViewModel());
vmType.GetField("<EquipmentTarget>k__BackingField", fields)!.SetValue(mainVm, new EquipmentTargetViewModel());
var config = new AppConfig { UseEnsemblePhotometry = true, UseExactlyTheCompsProvided = true, AllowPartialComparisonEnsemble = true };
vmType.GetField("_cfg", fields)!.SetValue(mainVm, config);
var versionField = vmType.GetField("_detectedExoticVersion", fields)!;
var buildInits = vmType.GetMethod("BuildInits", fields)!;
foreach (var version in new string?[] { "4.3.1", null, "4.3.2.dev199+g4ec846c61.d20261104", "4.3.2", "4.4.0.dev1" })
{
    versionField.SetValue(mainVm, version);
    var init = (System.Text.Json.Nodes.JsonObject)buildInits.Invoke(mainVm, new object?[] { null })!;
    var optional = init["optional_info"]!.AsObject();
    bool prerelease = version is not (null or "4.3.1");
    foreach (var key in new[] { "use_ensemble_photometry_rather_than_single_comp", "use_exactly_the_comps_provided", "allow_partial_comparison_ensemble" })
        Check(optional.ContainsKey(key) == prerelease, $"Version {version ?? "unknown"}: gate {key} correctly");
    if (prerelease) Check(optional["allow_partial_comparison_ensemble"]!.GetValue<bool>(), "Send partial ensemble opt-in to updated prerelease");
    Console.WriteLine($"Main checkout initialization verified for EXOTIC {version ?? "unknown version"}: prerelease ensemble options {(prerelease ? "included" : "omitted")}.");
}
// Issue #88: new pre-release options are sent with EXOTIC's defaults, gated to the pre-release.
versionField.SetValue(mainVm, "4.3.2.dev199+g4ec846c61.d20261104");
var opt88 = ((System.Text.Json.Nodes.JsonObject)buildInits.Invoke(mainVm, new object?[] { null })!)["optional_info"]!.AsObject();
Check(opt88["ultranest_cpu_gate"]!.GetValue<bool>() && opt88["ultranest_cpu_threshold"]!.GetValue<double>() == 50, "Send CPU gate defaults");
Check(opt88["restrict_baseline_to_an_hour"]!.GetValue<bool>() && opt88["detect_bad_pixels_from_darks"]!.GetValue<bool>()
      && opt88["detect_low_pixels_before_photometry"]!.GetValue<bool>() && opt88["inflate_uncertainties_to_unit_reduced_chi2"]!.GetValue<bool>(), "Send on-by-default options");
Check(!opt88["do_heavy_final_ultranest_fit"]!.GetValue<bool>() && !opt88["force_fit_inclination"]!.GetValue<bool>(), "Send off-by-default options");
Check(!opt88.ContainsKey("use_nextastro_candidate_estimator") && !opt88.ContainsKey("bad_pixel_map"), "Ask and blank map leave keys out");
config.NextAstroCandidateEstimator = "Off";
config.BadPixelMapPath = Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid() + ".fits");
opt88 = ((System.Text.Json.Nodes.JsonObject)buildInits.Invoke(mainVm, new object?[] { null })!)["optional_info"]!.AsObject();
Check(opt88["use_nextastro_candidate_estimator"]!.GetValue<bool>() == false, "Off sends false");
Check(!opt88.ContainsKey("bad_pixel_map"), "Missing bad pixel map is not sent");
versionField.SetValue(mainVm, "4.3.1");
opt88 = ((System.Text.Json.Nodes.JsonObject)buildInits.Invoke(mainVm, new object?[] { null })!)["optional_info"]!.AsObject();
Check(!opt88.ContainsKey("ultranest_cpu_gate") && !opt88.ContainsKey("use_nextastro_candidate_estimator"), "Stable gets none of the #88 options");
config.NextAstroCandidateEstimator = "Ask";
config.BadPixelMapPath = "";
versionField.SetValue(mainVm, "4.3.2.dev199+g4ec846c61.d20261104");
Console.WriteLine("Issue #88 pre-release option checks passed.");

// Advanced settings round-trip through the view model.
var advVm = new AdvancedSettingsViewModel();
advVm.LoadFrom(new AppConfig { UltranestCpuThreshold = 70, NextAstroCandidateEstimator = "On", ForceFitInclination = true });
Check(advVm.UltranestCpuThresholdText == "70" && advVm.CandidateEstimatorIndex == 1 && advVm.ForceFitInclination, "LoadFrom maps config");
advVm.UltranestCpuThresholdText = "150";   // out of range: keep previous
advVm.MultiprocessLightcurveFitsText = "4";
var round = new AppConfig { UltranestCpuThreshold = 70 };
advVm.ApplyTo(round);
Check(round.UltranestCpuThreshold == 70 && round.MultiprocessLightcurveFits == 4 && round.NextAstroCandidateEstimator == "On" && round.ForceFitInclination, "ApplyTo maps and validates");
Console.WriteLine("Advanced settings round-trip checks passed.");

// What's New popup: a short list for the current version, every item brief.
{
    var wn = WhatsNewData.For(TransitLab.AppInfo.Version);
    Check(wn is not null && wn.Highlights.Length > 0, $"What's New has highlights for {TransitLab.AppInfo.Version}");
    foreach (var item in wn!.Highlights.Concat(wn.Other))
        Check(item.Length <= 70, $"What's New item is brief ({item.Length} chars): {item}");
    Console.WriteLine("What's New checks passed.");
}

// StarFix starting position: the frame's header first, the Target fields only as a fallback.
{
    Func<string, string> HintH(params (string K, string V)[] kv) => k => kv.FirstOrDefault(p => p.K == k).V ?? "";
    var numeric = PlateSolveService.HeaderPosition(HintH(("RA", "60.67166"), ("DEC", "-20.379497")));
    Check(numeric is { } n1 && Math.Abs(n1.Ra - 60.67166) < 1e-9 && Math.Abs(n1.Dec + 20.379497) < 1e-9 && n1.Keywords == "RA/DEC", "Header RA/DEC in degrees");
    var sexRa = PlateSolveService.HeaderPosition(HintH(("RA", "04 02 41.2"), ("DEC", "-20 22 46")));
    Check(sexRa is { } n2 && Math.Abs(n2.Ra - 60.671667) < 1e-5 && Math.Abs(n2.Dec + 20.379444) < 1e-5, $"Header RA/DEC as sexagesimal text ({sexRa})");
    var objct = PlateSolveService.HeaderPosition(HintH(("OBJCTRA", "04:02:41.2"), ("OBJCTDEC", "-20:22:46")));
    Check(objct is { } n3 && Math.Abs(n3.Ra - 60.671667) < 1e-5 && Math.Abs(n3.Dec + 20.379444) < 1e-5 && n3.Keywords == "OBJCTRA/OBJCTDEC", $"Header OBJCTRA/OBJCTDEC ({objct})");
    var negZero = PlateSolveService.HeaderPosition(HintH(("OBJCTRA", "12 00 00"), ("OBJCTDEC", "-00 30 00")));
    Check(negZero is { } n4 && Math.Abs(n4.Ra - 180) < 1e-9 && Math.Abs(n4.Dec + 0.5) < 1e-9, $"Dec of -00 30 keeps its sign ({negZero})");
    Check(PlateSolveService.HeaderPosition(HintH()) is null, "No header position when the keywords are missing");
    Check(PlateSolveService.HeaderPosition(HintH(("RA", "400"), ("DEC", "10"))) is null, "An out-of-range RA is not used");

    var dir = Path.Combine(Path.GetTempPath(), "tl_hint_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string HintCard(string k, string v) => (k.PadRight(8) + "= " + v).PadRight(80);
        string WriteHintFits(string name, params string[] cards)
        {
            var hdr = string.Concat(new[] { HintCard("SIMPLE", "T"), HintCard("BITPIX", "16"), HintCard("NAXIS", "0") }.Concat(cards)) + "END".PadRight(80);
            hdr = hdr.PadRight((hdr.Length + 2879) / 2880 * 2880);
            var path = Path.Combine(dir, name);
            File.WriteAllText(path, hdr, System.Text.Encoding.ASCII);
            return path;
        }
        var wasp36 = new PlateSolveService.SolverConfig("StarFix", "") { Ra = 131.898214, Dec = -8.122781 };
        var withPos = WriteHintFits("with.fits", HintCard("RA", "60.67166"), HintCard("DEC", "-20.379497"));
        var h1 = PlateSolveService.StarFixHint(withPos, wasp36);
        Check(h1.Ra is double r1 && Math.Abs(r1 - 60.67166) < 1e-9 && h1.Text.StartsWith("header"), $"Header position wins over a stale Target ({h1.Text})");
        var noPos = WriteHintFits("without.fits");
        var h2 = PlateSolveService.StarFixHint(noPos, wasp36);
        Check(h2.Ra is double r2 && Math.Abs(r2 - 131.898214) < 1e-9 && h2.Text.StartsWith("Target"), $"Target RA/Dec used when the header has no position ({h2.Text})");
        var h3 = PlateSolveService.StarFixHint(noPos, new PlateSolveService.SolverConfig("StarFix", ""));
        Check(h3.Ra is null && h3.Text.StartsWith("none"), $"No hint at all ({h3.Text})");
    }
    finally { try { Directory.Delete(dir, true); } catch { } }
    Console.WriteLine("StarFix starting-position checks passed.");
}

config.AllowPartialComparisonEnsemble = false;
var strictInit = (System.Text.Json.Nodes.JsonObject)buildInits.Invoke(mainVm, new object?[] { null })!;
Check(!strictInit["optional_info"]!["allow_partial_comparison_ensemble"]!.GetValue<bool>(), "Preserve strict ensemble opt-out");
Console.WriteLine("Stable/pre-release compatibility checks passed.");

// ── Files written by EXOTIC 4.3.2, and TransitLab's own read back ────────────────────────────
{
    var et = mainVm.EquipmentTarget;
    var ob = mainVm.Observation;
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    var applyInits = vmType.GetMethod("ApplyInits", fields)!;
    void Load(string json) => applyInits.Invoke(mainVm, [System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject()]);
    string Build() => ((System.Text.Json.Nodes.JsonObject)buildInits.Invoke(mainVm, new object?[] { null })!).ToJsonString();

    // What TransitLab writes, it can load again.
    ob.Latitude = "31.6751"; ob.Longitude = "-110.9522"; ob.Elevation = "1285";
    et.CameraType = "CCD"; et.Binning = "1x1"; et.Filter = "V"; et.PixelScale = "5.21 arcsec/pix";
    et.PlanetName = "WASP-43 b"; et.TargetRa = "154.9081869"; et.TargetDec = "-9.8064431";
    et.OrbitalPeriod = "0.813474057"; et.MidTransitTime = "2457650.409087"; et.MidTransitTimeUnc = "2.7e-05";
    et.TargetXY = "[424, 286]"; et.CompXY = "[[465, 183], [512, 263]]";
    var written = Build();
    Check((string?)System.Text.Json.Nodes.JsonNode.Parse(written)!["optional_info"]!["Pixel Scale (Ex: 5.21 arcsecs/pixel)"] == "5.21 arcsec/pix",
          "The first write keeps the pixel scale's unit");
    Check(written.Contains("\"Obs. Latitude\":\"\\u002B31.6751\"") && written.Contains("\"Obs. Longitude\":\"-110.9522\""),
        "Latitude and longitude go out with a sign: EXOTIC stops and asks when one is missing");
    ob.Latitude = ob.Longitude = ob.Elevation = et.TargetRa = et.TargetDec = et.TargetXY = et.CompXY = et.MidTransitTime = "";
    Load(written);
    Check(ob.Latitude == "+31.6751" && ob.Longitude == "-110.9522", $"Reload keeps the site: \"{ob.Latitude}\", \"{ob.Longitude}\"");
    Check(et.TargetXY == "[424, 286]" && et.CompXY == "[[465, 183], [512, 263]]", $"Reload keeps the star positions: \"{et.TargetXY}\", \"{et.CompXY}\"");
    Check(Build() == written, "Loading and writing again changes nothing");

    // A longitude without a sign can be a western one that lost its minus: only the user knows, so EXOTIC gets to ask.
    Load("""{"user_info": {"Obs. Latitude": 31.68, "Obs. Longitude": "110:52:42"}}""");
    Check(ob.Latitude == "31.68" && ob.Longitude == "110.878333333", $"Loading adds no sign: \"{ob.Latitude}\", \"{ob.Longitude}\"");
    var unsigned = Build();
    Check(unsigned.Contains("\"Obs. Latitude\":\"\\u002B31.68\"") && unsigned.Contains("\"Obs. Longitude\":\"110.878333333\""), "Writing adds none to a longitude");

    // EXOTIC's own sample inits.json (4.3.2, shortened): other names, sexagesimal coordinates, no filter range.
    et.Filter = "V";
    Load("""
    {"user_info": {"AAVSO Observer Code (N/A if none)": "ABC", "Secondary Observer Codes (N/A if none)": "DEF",
       "Obs. Latitude": "+32.41638889", "Obs. Longitude": "-110:44:04", "Obs. Elevation (meters)": 2616,
       "Camera Type (CCD or DSLR)": "CCD", "Pixel Binning": "1x1", "Filter Name (aavso.org/filters)": "R",
       "Target Star X & Y Pixel": [424, 286], "Comparison Star(s) X & Y Pixel": [[465, 183], [512, 263]]},
     "planetary_parameters": {"Planet Name": "HAT-P-32 b", "Host Star Name": "HAT-P-32",
       "Target Star RA": "02:04:10", "Target Star Dec": "+46:41:23", "Orbital Period (days)": 2.1500082,
       "Published Mid-Transit Time": 2455867.402743, "Published Mid-Transit Time Standard": "UNKNOWN",
       "Mid-Transit Time Uncertainty": 4.9e-05},
     "optional_info": {"Filter Minimum Wavelength (nm)": null, "Filter Maximum Wavelength (nm)": null,
       "Image Scale (Ex: 5.21 arcsecs/pixel)": "5.21 arcsecs/pixel", "stellar_variability_only": "y"}}
    """);
    Check(ob.AavsoCode == "ABC" && ob.SecondaryCode == "DEF", "Observer codes under the Colab notebooks' names");
    Check(ob.Latitude == "+32.41638889" && ob.Longitude == "-110.734444444" && ob.Elevation == "2616", $"EXOTIC's site: {ob.Latitude} {ob.Longitude} {ob.Elevation}");
    Check(et.TargetRa == "31.041666667" && et.TargetDec == "46.689722222", $"Sexagesimal RA is hours, Dec degrees: {et.TargetRa} {et.TargetDec}");
    Check(et.TargetXY == "[424, 286]" && et.CompXY == "[[465, 183], [512, 263]]", $"Star positions as JSON lists: {et.TargetXY} {et.CompXY}");
    Check(et.MidTransitTime == "2455867.402743" && et.MidTransitTimeStandard.Length == 0, $"Mid-transit time under its current name: {et.MidTransitTime} \"{et.MidTransitTimeStandard}\"");
    Check(et.FilterMin == "561.7" && et.FilterMax == "719.7", $"A file without a filter range gets the filter's own: {et.FilterMin}-{et.FilterMax}");
    Check(et.PixelScale == "5.21 arcsecs/pixel" && et.StellarVariabilityOnly, "Image scale and a y/n flag");
    et.StellarVariabilityOnly = false;

    Load("""
    {"user_info": {"AAVSO Observer Code (blank if none)": "  ", "AAVSO Observer Code (N/A if none)": "GHI",
       "Target Star X & Y Pixel": [1, null, 3], "Directory of Darks": "darks", "Directory of Flats": "flats", "Directory of Biases": "bias",
       "Filter Name (aavso.org/filters)": "R"},
     "planetary_parameters": {"Host Star Name": "  WASP-43  ", "Orbital Period (days)": "bad", "Orbital Eccentricity": "0.01",
       "Rp/R*": "0.15", "Rp/R* Uncertainty": 0.01, "a/Rs": 4.86, "a/Rs Uncertainty": 0.02, "Orbital Inclination Uncertainty": 0.3},
     "optional_info": {"Pixel Scale (arsec/pixel)": "0.63", "Filter Minimum Wavelength (nm)": 570, "Filter Maximum Wavelength (nm)": 700}}
    """);
    Check(ob.AavsoCode == "GHI" && et.HostStarName == "WASP-43" && et.TargetXY == "[1, null, 3]", "Skip a blank name, trim text and keep null list positions");
    Check(ob is { DarksDir: "", FlatsDir: "", BiasDir: "" }, "Relative calibration folders stay blank");
    Check(et.OrbitalPeriod.Length == 0 && et.Eccentricity == "0.01", "An unreadable period leaves the next values to load");
    Check(et is { PixelScale: "0.63", RpRs: "0.15", RpRsUnc: "0.01", ARs: "4.86", ARsUnc: "0.02", InclinationUnc: "0.3" },
          "Pixel scale, radius ratios and inclination uncertainty under their short names");
    // EXOTIC uses its own range for a filter it knows, whatever the file says (#122).
    Check(et.FilterMin == "561.7" && et.FilterMax == "719.7", $"EXOTIC's R range, not the file's: {et.FilterMin}-{et.FilterMax}");
    Load("""{"user_info": {"Filter Name (aavso.org/filters)": "Unknown"}, "planetary_parameters": {"a/R* Uncertainty": 0.04}}""");
    Check(et.FilterMin.Length == 0 && et.FilterMax.Length == 0, "An unknown filter doesn't keep the last range");
    Check(et.ARsUnc == "0.04", "a/R* Uncertainty on its own");

    foreach (var (angle, degrees) in new[] { ("+10 30 00", "10.5"), ("10  30", "10.5"), ("10:30", "10.5"), ("10:00:01.5", "10.000416667"),
                                            ("10:20:30:40", ""), ("10:60", ""), ("10:00:60", ""), ("10:", ""), ("10:-30", "") })
    {
        Load("{\"planetary_parameters\": {\"Target Star Dec\": \"" + angle + "\"}}");
        Check(et.TargetDec == degrees, $"Declination {angle} read as \"{et.TargetDec}\"");
    }
    foreach (bool enabled in new[] { true, false })
        foreach (var flag in enabled ? new[] { "true", "1", "\"true\"", "\"1\"", "\"y\"", "\"yes\"", "\"on\"", "\"YES\"" }
                                     : ["false", "0", "\"n\"", "\"no\"", "\"off\"", "\"other\"", "null"])
        {
            Load("{\"optional_info\": {\"stellar_variability_only\": " + flag + "}}");
            Check(et.StellarVariabilityOnly == enabled, $"Stellar variability only: {flag}");
        }

    // A file from EXOTIC's Colab notebook: NaN, N/A, folders of another computer, and the short
    // names EXOTIC also takes.
    var messages = new List<string>();
    mainVm.ShowErrorFunc = (title, text) => { messages.Add($"{title}: {text}"); return Task.CompletedTask; };
    var folder = Directory.CreateTempSubdirectory("tl-load-").FullName;
    var picked = Path.Combine(folder, "inits.json");
    string? choice = picked;
    var suggested = "";
    mainVm.OpenFilePickerFunc = dir => { suggested = dir; return Task.FromResult<string?>(choice); };
    try
    {
        // Older EXOTIC samples repeat Comments in the guide, outside the settings we read.
        File.WriteAllText(picked, """{"inits_guide":{"Comments":"one","Comments":"two"},"user_info":{"Obs. Latitude":"+31.68","Obs. Longitude":"-110.88"}}""");
        mainVm.LoadInitsCommand.ExecuteAsync(null).Wait();
        Check(messages.Count == 0 && ob.Latitude == "+31.68" && ob.Longitude == "-110.88", $"Repeated guide comments: {string.Join("; ", messages)}");

        ob.Latitude = "33 51 00"; ob.Longitude = "-110 44 04";
        File.WriteAllText(picked, Build());
        var site = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(picked))!["user_info"]!;
        Check((string?)site["Obs. Latitude"] == "+33.85" && (string?)site["Obs. Longitude"] == "-110.734444444",
              "The file gives the site in signed decimal degrees");
        mainVm.LoadInitsCommand.ExecuteAsync(null).Wait();
        Check(messages.Count == 0 && ob.Latitude == "+33.85" && ob.Longitude == "-110.734444444",
              $"Reload a site in degrees, minutes and seconds: {ob.Latitude}, {ob.Longitude}");

        File.WriteAllText(picked, """{"user_info": {"Obs. Latitude": "+-33 51 00"}}""");
        mainVm.LoadInitsCommand.ExecuteAsync(null).Wait();
        Check(messages.Count == 0 && ob.Latitude.Length == 0, $"A latitude with two signs loaded as \"{ob.Latitude}\"");

        File.WriteAllText(picked, """{"planetary_parameters": {"Planet Name": "HAT-P-32 b"}}""");
        mainVm.LoadInitsCommand.ExecuteAsync(null).Wait();
        Check(messages.Count == 0 && et.PlanetName == "HAT-P-32 b", "A file with only planetary_parameters");
        File.WriteAllText(picked, """{"user_info": {"Obs. Latitude": "+31:30"}}""");
        mainVm.LoadInitsCommand.ExecuteAsync(null).Wait();
        Check(messages.Count == 0 && ob.Latitude == "+31.5", "A file with only user_info keeps the site's plus sign");

        File.WriteAllText(picked, """
        {"user_info": {"Directory with FITS files": "OTHER_PC", "Directory to Save Plots": "EXOTIC_output", "Directory of Darks": null,
           "AAVSO Observer Code (N/A if none)": "N/A", "Secondary Observer Codes (N/A if none)": "n/a", "Observing Notes": "N/A", "Camera Type (e.g., CCD or DSLR)": "DSLR"},
         "planetary_parameters": {"Planet Name": "WASP-43 b", "Host Star Name": "\"NaN\" star", "Orbital Period (days)": 0.813474, "Orbital Period Uncertainty": NaN,
           "Rp/Rs": 0.1594, "Rp/Rs Uncertainty": 0.0004, "a/R*": 4.867, "a/R* Uncertainty": -Infinity, "Orbital Inclination (deg)": 82.11,
           "Orbital Inclination (deg) Uncertainity": 0.1, "Orbital Eccentricity": 0.0035, "Star Metallicity [FE/H]": -0.05}}
        """.Replace("OTHER_PC", OperatingSystem.IsWindows() ? "/content/drive/MyDrive/WASP-43" : @"D:\\nights\\WASP-43"));
        mainVm.LoadInitsCommand.ExecuteAsync(null).Wait();
        Check(messages.Count == 0 && et.PlanetName == "WASP-43 b" && et.HostStarName == "\"NaN\" star" && et.OrbitalPeriod == "0.813474" && et.OrbitalPeriodUnc.Length == 0,
            $"A file with NaN loads, and the NaN is blank: {string.Join("; ", messages)} {et.PlanetName}, {et.HostStarName}, {et.OrbitalPeriodUnc}");
        Check(ob.FitsDir.Length == 0 && ob.SaveDir.Length == 0, $"Folders this computer can't have stay blank: \"{ob.FitsDir}\", \"{ob.SaveDir}\"");
        Check(ob.AavsoCode.Length == 0 && ob.SecondaryCode.Length == 0 && et.Notes.Length == 0 && et.CameraType == "DSLR", $"N/A is blank: {ob.AavsoCode}, {ob.SecondaryCode}, {et.Notes}; {et.CameraType}");
        Check(et.RpRs == "0.1594" && et.RpRsUnc == "0.0004" && et.ARs == "4.867" && et.ARsUnc.Length == 0 && et.Inclination == "82.11" && et.InclinationUnc == "0.1"
              && et.Eccentricity == "0.0035" && et.Metallicity == "-0.05",
            $"EXOTIC's other names: {et.RpRs} {et.RpRsUnc} {et.ARs} {et.ARsUnc} {et.Inclination} {et.InclinationUnc} {et.Eccentricity} {et.Metallicity}");

        // A bad file in another folder changes neither the form nor the next picker's folder.
        SessionLogService.Initialize("test");
        var bad = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "other")).FullName, "bad.json");
        choice = bad;
        var before = Build();
        const string missing = "This is not an EXOTIC inits file: it has no \"user_info\" or \"planetary_parameters\" section.";
        foreach (var (content, why) in new[] { ("{\"user_info\": {", "a damaged file"), ("{\"rows\": []}", "some other JSON file"), ("[]", "a list"),
            ("""{"user_info":{"Obs. Latitude":50},"planetary_parameters":{"Planet Name":"a","Planet Name":"b"}}""", "a repeated planet name"),
            ("""{"user_info":{},"optional_info":{"a":1,"a":2}}""", "a repeated option"),
            ("""{"user_info":{"Comments":"one","Comments":"two","Obs. Latitude":"+31.68","Obs. Longitude":"-110.88"}}""", "a repeated user setting"),
            ("""{"user_info":{"other":[{"nested":{"a":1,"a":2}}]}}""", "a repeated name inside a list"),
            ("""{"user_info":{"Obs. Latitude":50,"Observing Notes":"\ud800"}}""", "an unreadable string") })
        {
            messages.Clear();
            File.WriteAllText(bad, content);
            mainVm.LoadInitsCommand.ExecuteAsync(null).Wait();
            var prefix = $"Can't Load This File: {bad}\n\n";
            Check(messages.Count == 1 && messages[0].StartsWith(prefix) && messages[0].Length > prefix.Length && et.PlanetName == "WASP-43 b" && Build() == before,
                  $"Say so for {why}, and leave the form alone: {string.Join("; ", messages)}");
            if (why == "some other JSON file")
            {
                Check(messages[0] == prefix + missing, "Name the missing sections: " + messages[0]);
                Check(SessionLogService.ReadAll().Contains($"[Inits] ERROR loading bad.json: {missing}"), "Log the file and the reason");
            }
            Check(suggested == folder && config.LastInitsDir == folder, $"After {why} the picker starts in {config.LastInitsDir}");
        }
        messages.Clear();
        choice = null;
        mainVm.LoadInitsCommand.ExecuteAsync(null).Wait();
        Check(suggested == folder && config.LastInitsDir == folder && messages.Count == 0 && Build() == before, "Cancelling keeps the folder and the form");
        mainVm.LoadRecentSessionCommand.ExecuteAsync(null).Wait();
        Check(messages.Count == 0 && Build() == before, "No recent session selected does nothing");
        mainVm.LoadRecentSessionCommand.ExecuteAsync(new SessionRecord { Label = "x", Path = picked + ".gone" }).Wait();
        Check(messages.Count == 1, "Say so when a recent session's file is gone");
    }
    finally { Directory.Delete(folder, true); }

    // Only the old BJD-UTC name says nothing about the time standard.
    void LoadTime(string settings) => Load("{\"planetary_parameters\": {" + settings + "}}");
    foreach (var frame in new[] { "BJD", "HJD", "JD", "MJD" })
        foreach (var scale in new[] { "TDB", "UTC", "TT", "TAI", "TCB" })
            foreach (var separator in new[] { "_", "-" })
            {
                var standard = frame + separator + scale;
                LoadTime($"\"Published Mid-Transit Time ({standard})\": 2454963.6568");
                Check(et.MidTransitTime == "2454963.6568" && et.MidTransitTimeStandard == (standard == "BJD-UTC" ? "" : standard),
                      $"{standard} read as {et.MidTransitTime} {et.MidTransitTimeStandard}");
            }
    LoadTime("\"Published Mid-Transit Time (BJD-UTC)\": 2454963, \"Published Mid-Transit Time (HJD_UTC)\": 2454964");
    Check(et.MidTransitTime == "2454964" && et.MidTransitTimeStandard == "HJD_UTC", "The old name comes last");
    LoadTime("\"Published Mid-Transit Time\": \"bad\", \"Published Mid-Transit Time (HJD_UTC)\": 2454965");
    Check(et.MidTransitTime == "2454965" && et.MidTransitTimeStandard == "HJD_UTC", "Skip an unreadable time");
    bool notified = false;
    void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(et.MidTransitTimeLabel)) notified = true;
    }
    et.PropertyChanged += Changed;
    LoadTime("\"Published Mid-Transit Time (HJD_UTC)\": 2454965, \"Published Mid-Transit Time Standard\": \"JD_TT\"");
    et.PropertyChanged -= Changed;
    Check(et.MidTransitTimeStandard == "JD_TT" && et.MidTransitTimeLabel.Contains("JD_TT") && notified, "The declared standard wins and the label changes");
    LoadTime("\"Published Mid-Transit Time Standard\": \"JD_TT\", \"Published Mid-Transit Time Reference\": \"Smith 2009\"");
    Check(et is { MidTransitTime: "", MidTransitTimeStandard: "", MidTransitTimeReference: "" }, "No standard or reference without a time");
    foreach (var placeholder in new[] { "NONE", "NULL", "NAN", "unknown", "None", "Null", "NaN", "UnKnOwN" })
    {
        LoadTime($"\"Published Mid-Transit Time\": 2454965, \"Published Mid-Transit Time Standard\": \"{placeholder}\"");
        Check(et.MidTransitTime == "2454965" && et.MidTransitTimeStandard.Length == 0, $"{placeholder} isn't a standard");
    }

    // A declared time standard stays with its value, and only with that value.
    foreach (var declared in new[] { "\"Published Mid-Transit Time\": 2454963.6568, \"Published Mid-Transit Time Standard\": \"HJD_UTC\"",
                                     "\"Published Mid-Transit Time (HJD_UTC)\": 2454963.6568" })
    {
        Load("{\"planetary_parameters\": {" + declared + ", \"Published Mid-Transit Time Reference\": \"Smith 2009\"}}");
        var pp = System.Text.Json.Nodes.JsonNode.Parse(Build())!["planetary_parameters"]!;
        Check((double?)pp["Published Mid-Transit Time (BJD-UTC)"] == 2454963.6568 && (string?)pp["Published Mid-Transit Time Standard"] == "HJD_UTC"
              && (string?)pp["Published Mid-Transit Time Reference"] == "Smith 2009", "Send the time standard on: " + pp.ToJsonString());
        Check(et.MidTransitTimeLabel.Contains("HJD_UTC"), "Show the time standard next to the value");
    }
    et.MidTransitTime = "2455867.402743";
    Check(et.MidTransitTimeReference.Length == 0, "Another time drops the previous reference");
    var times = System.Text.Json.Nodes.JsonNode.Parse(Build())!["planetary_parameters"]!.AsObject();
    Check(!times.ContainsKey("Published Mid-Transit Time Standard") && !times.ContainsKey("Published Mid-Transit Time Reference"),
          "Without a standard neither setting is written");
    Check(!Build().Contains("HJD_UTC") && et.MidTransitTimeLabel.Contains("BJD_TDB"), "Another value drops the old one's standard");

    // The archive's transit time keeps every digit.
    var archiveNumber = typeof(NeaService).GetMethod("F", BindingFlags.NonPublic | BindingFlags.Static)!;
    var tranmid = (string)archiveNumber.Invoke(null, [System.Text.Json.Nodes.JsonNode.Parse("2457202.184881")])!;
    Check(tranmid == "2457202.184881", "Archive mid-transit time is not rounded: " + tranmid);

    // The archive gives the transit depth in percent; it stands in for a missing or impossible Rp/Rs.
    // (Shortened rows. The archive has no TIC candidate, only ExoFOP does, and "55 Cnc e" has no transit time here.)
    string? Archive(string url)
    {
        string planet = System.Text.RegularExpressions.Regex.Match(url, @"\('([^']+)'\)|pl_name='([^']+)'").Value.Trim('(', ')').Replace("pl_name=", "").Trim('\'');
        if (url.Contains("exofop")) return """{"coordinates":{"ra":"154.9","dec":"-9.8"}}""";
        if (planet.StartsWith("TIC", StringComparison.OrdinalIgnoreCase)) return "[]";
        var values = planet switch
        {
            "55 Cnc e" => "\"pl_orbper\":0.7365,\"pl_ratror\":null,\"pl_trandep\":0.036,\"pl_trandeperr1\":0.002",
            "HATS-3 b" => "\"pl_orbper\":3.5479,\"pl_ratror\":10.1,\"pl_trandep\":1.02,\"pl_tranmid\":2456155.96734",
            _          => "\"pl_orbper\":0.8135,\"pl_ratror\":0.1594,\"pl_tranmid\":2457650.409087",
        };
        return $"[{{\"pl_name\":\"{planet}\",{values}}}]";
    }
    new CannedWeb(Archive).InPlaceOf(typeof(NeaService), typeof(ExoFopService));
    var fromDepth = NeaService.FetchAsync("55 Cnc e").Result!;
    Check(Math.Abs(double.Parse(fromDepth.RpRs, inv) - 0.018974) < 1e-6 && Math.Abs(double.Parse(fromDepth.RpRsUnc, inv) - 0.000527) < 1e-6 && fromDepth.RpRsWarning.Length == 0, $"Rp/Rs from a depth of 0.036 ± 0.002%: {fromDepth.RpRs} ± {fromDepth.RpRsUnc} ({fromDepth.RpRsWarning})");
    fromDepth = NeaService.FetchAsync("HATS-3 b").Result!;
    Check(Math.Abs(double.Parse(fromDepth.RpRs, inv) - 0.10100) < 1e-5 && fromDepth.RpRsWarning.Contains("transit depth"), $"Rp/Rs 10.1 is replaced from a depth of 1.02%: {fromDepth.RpRs} ({fromDepth.RpRsWarning})");

    // A report's published transit time, not the night's own fit; and its filter range.
    var report = Path.GetTempFileName();
    string[] common = ["#TYPE=EXOPLANET", "#EXOPLANET_NAME=WASP-43 b", "#STAR_NAME=WASP-43", "#FILTER=L"];
    const string priors = "\"Period\":{\"value\":\"0.813474057\",\"uncertainty\":\"0.000000014\"},\"Rp/R*\":{\"value\":\"0.15940\",\"uncertainty\":\"0.00040\"}," +
                          "\"a/R*\":{\"value\":\"4.867\",\"uncertainty\":\"0.023\"},\"inc\":{\"value\":\"82.11\",\"uncertainty\":\"0.10\"},\"ecc\":{\"value\":\"0.0\",\"uncertainty\":null}";
    const string fitted = "#RESULTS-XC={\"Tc\":{\"value\":\"2461389.94992\",\"uncertainty\":\"0.00095\",\"units\":\"BJD_TDB\"}}";
    try
    {
        File.WriteAllLines(report, [.. common, "#PRIORS-XC={" + priors + ",\"Tc\":{\"value\":\"2457650.40909\",\"uncertainty\":\"0.000027\"}}", fitted,
            "#TIMING-XC={\"ephemeris\":{\"source_epoch\":2457650.409087,\"source_standard\":\"HJD_UTC\",\"source_reference\":\"Smith 2016\",\"model_epoch\":2457650.41,\"model_standard\":\"BJD_TDB\",\"status\":\"verified\"}}",
            "#FILTER-XC={\"name\":\"L\",\"desc\":\"Luminance\",\"filter_width\":{\"left_side_wavelength\":{\"value\":\"402.5\",\"units\":\"nm\"},\"right_side_wavelength\":{\"value\":\"698.5\",\"units\":\"nm\"}}}"]);
        var now = AavsoReportImportService.Parse(report);
        Check(now.Tc == 2457650.409087 && now.TcUnc == 0.000027 && now.TcStandard == "HJD_UTC" && now.TcReference == "Smith 2016", $"Published transit time in full, with its standard: {now.Tc} {now.TcStandard}");
        Check(now.WlMin == 402.5 && now.WlMax == 698.5, $"Filter range from filter_width: {now.WlMin}-{now.WlMax}");

        // Importing fills the form. EXOTIC 4.3.1 knows no time standards: it gets the time as the
        // report has it in BJD_TDB.
        var applyReport = vmType.GetMethod("ApplyReportAsync", fields)!;
        foreach (var (prerelease, time) in new[] { (true, ("2457650.409087", "HJD_UTC", "Smith 2016")), (false, ("2457650.41", "", "")) })
        {
            vmType.GetField("_isPrereleaseActive", fields)!.SetValue(mainVm, prerelease);
            Check(((Task<bool>)applyReport.Invoke(mainVm, [now])!).Result && (et.MidTransitTime, et.MidTransitTimeStandard, et.MidTransitTimeReference) == time && et.MidTransitTimeUnc == "2.7E-05",
                $"Transit time from a report, for the {(prerelease ? "pre-release" : "stable version")}: {et.MidTransitTime} \"{et.MidTransitTimeStandard}\" \"{et.MidTransitTimeReference}\" ± {et.MidTransitTimeUnc}");
            Check(et.FilterMin == "402.5" && et.FilterMax == "698.5" && et.RpRs == "0.1594", $"And its filter range and radius ratio: {et.FilterMin}-{et.FilterMax}, {et.RpRs}");
        }

        // What the form gets from other reports, with the pre-release and with the stable version: time, standard, reference.
        // EXOTIC marks a time it couldn't convert, and still calls it BJD_TDB; the archive's is 2457650.409….
        const string prior = "\"Tc\":{\"value\":\"2457650.40909\",\"uncertainty\":\"0.000027\"}";
        static string Ephemeris(string standard, double model, string status) => "#TIMING-XC={\"ephemeris\":{\"source_epoch\":2457650.5,\"source_standard\":\"" + standard +
            "\",\"source_reference\":\"Smith 2016\",\"model_epoch\":" + model.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"model_standard\":\"BJD_TDB\",\"status\":\"" + status + "\"}}";
        foreach (var (what, timing, published, converted) in new[]
        {
            ("a time EXOTIC couldn't convert",  Ephemeris("HJD", 2457650.5, "unverified_assumed_model_standard"),     "2457650.5 HJD Smith 2016",     "the archive's"),
            ("a time without a known standard", Ephemeris("UNKNOWN", 2457650.5, "unverified_assumed_model_standard"), "2457650.5  Smith 2016",        "the archive's"),
            ("a time that was in BJD_TDB",      Ephemeris("BJD_TDB", 2457650.50001, "verified"),                      "2457650.5 BJD_TDB Smith 2016", "2457650.5 BJD_TDB Smith 2016"),
        })
        {
            File.WriteAllLines(report, [.. common, "#PRIORS-XC={" + priors + "," + prior + "}", fitted, timing]);
            var other = AavsoReportImportService.Parse(report);
            foreach (var (prerelease, expected) in new[] { (true, published), (false, converted) })
            {
                vmType.GetField("_isPrereleaseActive", fields)!.SetValue(mainVm, prerelease);
                Check(((Task<bool>)applyReport.Invoke(mainVm, [other])!).Result, "The report is taken");
                var got = $"{et.MidTransitTime} {et.MidTransitTimeStandard} {et.MidTransitTimeReference}";
                Check(got == expected || expected == "the archive's" && got.StartsWith("2457650.409") && got != published, $"{(prerelease ? "Pre-release" : "Stable version")}, {what}: {got}");
            }
            if (converted != "the archive's") continue;
            Check(((Task<bool>)applyReport.Invoke(mainVm, [other with { PlanetName = "55 Cnc e" }])!).Result && et.MidTransitTime == "2461389.94992", $"Stable version, {what}, and none in the archive: the night's own: {et.MidTransitTime}");
        }

        // A report with the archive's own time, rounded: the archive's stays, with its uncertainty, when the report's
        // standard is unknown or it has no uncertainty. What the form gets with the pre-release and with the stable
        // version: time, uncertainty, standard, reference. (The first two are real reports'
        // numbers. The PC's number format has a decimal comma here.)
        var pcNumbers = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new("de-DE");
        const string unknown = "UNKNOWN", half = "2458584.1425 0.00017";
        foreach (var (what, archiveTime, archiveUnc, time, unc, standard, converted, prereleaseGets, stableGets) in new[]
        {
            ("Qatar-9 b, no standard and no uncertainty: the archive's", "2459275.4837", "0.00012", "2459275.484", "null", unknown, "", "2459275.4837 0.00012", "2459275.4837 0.00012"),
            ("WASP-177 b, no standard: the archive's", "2458584.14248", "0.00017", "2458584.142", "\"0.00017\"", unknown, "", "2458584.14248 0.00017", "2458584.14248 0.00017"),
            ("in BJD_TDB, no uncertainty: the archive's", "2458584.14248", "0.00017", "2458584.142", "null", "BJD_TDB", "2458584.142", "2458584.14248 0.00017", "2458584.14248 0.00017"),
            ("in HJD_UTC, no uncertainty: the archive's, but the stable version gets the converted one", "2458584.14248", "0.00017", "2458584.142", "null", "HJD_UTC", "2458584.1459", "2458584.14248 0.00017", "2458584.1459"),
            ("no uncertainty in the archive: its time with the report's uncertainty", "2458584.14248", "null", "2458584.142", "\"0.00019\"", unknown, "", "2458584.14248 0.00019", "2458584.14248 0.00019"),
            ("the same number: the archive's uncertainty", "2458584.14248", "0.00017", "2458584.14248", "\"0.00019\"", unknown, "", "2458584.14248 0.00017", "2458584.14248 0.00017"),
            ("halfway, rounded down: the archive's", "2458584.1425", "0.00017", "2458584.142", "null", unknown, "", half, half),
            ("halfway, rounded up: the archive's", "2458584.1425", "0.00017", "2458584.143", "null", unknown, "", half, half),
            ("a zero as its one decimal: the archive's", "2458584.04", "0.00017", "2458584.0", "null", unknown, "", "2458584.04 0.00017", "2458584.04 0.00017"),
            ("a zero as its one decimal, and another time: the report's", "2458584.4", "0.00017", "2458584.0", "null", unknown, "", "2458584 Smith 2016", "2458584.4 0.00017"),
            ("more decimals than the archive's: the report's", "2458584.142", "0.00017", "2458584.14248", "\"0.00019\"", unknown, "", "2458584.14248 0.00019 Smith 2016", "2458584.142 0.00017"),
            ("a time that rounds to the next one: the report's", "2458584.14251", "0.00017", "2458584.142", "\"0.00019\"", unknown, "", "2458584.142 0.00019 Smith 2016", "2458584.14251 0.00017"),
            ("in BJD_TDB with an uncertainty: the report's", "2458584.14248", "0.00017", "2458584.142", "\"0.00019\"", "BJD_TDB", "2458584.142", "2458584.142 0.00019 BJD_TDB Smith 2016", "2458584.142 0.00019 BJD_TDB Smith 2016"),
            ("in HJD with an uncertainty: the report's", "2458584.14248", "0.00017", "2458584.142", "\"0.00019\"", "HJD", "", "2458584.142 0.00019 HJD Smith 2016", "2458584.14248 0.00017"),
            ("too large to double, from a damaged file: the report's", "2458584.14248", "0.00017", "7E28", "null", unknown, "", "7E+28 Smith 2016", "2458584.14248 0.00017"),
            ("as large as the archive's, but not its sign: the report's", "-7E28", "0.00017", "7E28", "null", unknown, "", "7E+28 Smith 2016", "-7E+28 0.00017"),
            ("with 28 decimals: the report's", "2458584.14248", "0.00017", "1E-28", "null", unknown, "", "1E-28 Smith 2016", "2458584.14248 0.00017"),
            ("no time in the archive: the report's", "null", "null", "2458584.142", "null", unknown, "", "2458584.142 Smith 2016", "2461389.94992 0.00095"),
        })
        {
            new CannedWeb(_ => $"[{{\"pl_name\":\"WASP-177 b\",\"pl_orbper\":3.0717,\"pl_tranmid\":{archiveTime},\"pl_tranmiderr1\":{archiveUnc}}}]").InPlaceOf(typeof(NeaService));
            File.WriteAllLines(report, [.. common, "#PRIORS-XC={" + priors + ",\"Tc\":{\"value\":\"" + time + "\",\"uncertainty\":" + unc + "}}", fitted,
                "#TIMING-XC={\"ephemeris\":{\"source_epoch\":" + time + ",\"source_standard\":\"" + standard + "\",\"source_reference\":\"Smith 2016\",\"model_epoch\":" +
                (converted.Length > 0 ? converted + ",\"status\":\"verified\"}}" : time + ",\"status\":\"unverified_assumed_model_standard\"}}")]);
            foreach (var (prerelease, expected) in new[] { (true, prereleaseGets), (false, stableGets) })
            {
                vmType.GetField("_isPrereleaseActive", fields)!.SetValue(mainVm, prerelease);
                var import = (Task<bool>)applyReport.Invoke(mainVm, [AavsoReportImportService.Parse(report)])!;
                Check(Task.WhenAny(import).Result.IsCompletedSuccessfully && import.Result, $"{(prerelease ? "Pre-release" : "Stable version")}, a report's time {what}: the import fails: {import.Exception?.InnerException?.Message}");
                var got = string.Join(" ", new[] { et.MidTransitTime, et.MidTransitTimeUnc, et.MidTransitTimeStandard, et.MidTransitTimeReference }.Where(part => part.Length > 0));
                Check(got == expected, $"{(prerelease ? "Pre-release" : "Stable version")}, a report's time {what}: \"{got}\", not \"{expected}\"");
            }
        }
        System.Globalization.CultureInfo.CurrentCulture = pcNumbers;

        // Without the archive nothing is imported, and the message says what it is needed for.
        string? refusal = null;
        var showError = mainVm.ShowErrorFunc;
        mainVm.ShowErrorFunc = (_, text) => { refusal = text; return Task.CompletedTask; };
        new CannedWeb(_ => null).InPlaceOf(typeof(NeaService));
        Check(!((Task<bool>)applyReport.Invoke(mainVm, [AavsoReportImportService.Parse(report)])!).Result && refusal!.Contains("Teff/logg/FeH") && refusal.Contains("mid-transit time"), $"The archive is needed for a mid-transit time too: {refusal}");
        mainVm.ShowErrorFunc = showError;
        new CannedWeb(Archive).InPlaceOf(typeof(NeaService));

        // The filter's range: the newer form first, numbers without quotes too, and the filter code's own when the report has none.
        foreach (var (what, filter, range) in new[]
        {
            ("Both forms", """#FILTER-XC={"fwhm":[{"value":"350.0"},{"value":"850.0"}],"filter_width":{"left_side_wavelength":{"value":402.5},"right_side_wavelength":{"value":698.5}}}""", "402.5-698.5"),
            ("Neither form", "#FILTER=V", "502.8-586.8"),
        })
        {
            File.WriteAllLines(report, [.. common, "#PRIORS-XC={" + priors + "}", fitted, filter]);
            Check(((Task<bool>)applyReport.Invoke(mainVm, [AavsoReportImportService.Parse(report)])!).Result && $"{et.FilterMin}-{et.FilterMax}" == range, $"{what} of the filter range: {et.FilterMin}-{et.FilterMax}");
        }

        File.WriteAllLines(report, [.. common, "#PRIORS-XC={" + priors + "}", fitted,
            "#FILTER-XC={\"name\":\"L\",\"desc\":\"Luminance\",\"fwhm\":[{\"value\":\"402.5\",\"units\":\"nm\"},{\"value\":\"698.5\",\"units\":\"nm\"}]}"]);
        var stable = AavsoReportImportService.Parse(report);
        Check(stable.Tc is null && stable.FittedTc == 2461389.94992 && stable.WlMin == 402.5 && stable.WlMax == 698.5, "A 4.3.1 report has no published time; its fwhm list still reads");
        Check(((Task<bool>)applyReport.Invoke(mainVm, [stable])!).Result && et.MidTransitTime == "2457650.409087", "Then the archive's is used: " + et.MidTransitTime);
        foreach (var planet in new[] { "55 Cnc e", "TIC 220432308 b" })
        {
            et.HostStarName = "WASP-43"; et.MidTransitTime = "2457650.409087"; et.Teff = "4500"; et.Logg = "4.6";
            Check(((Task<bool>)applyReport.Invoke(mainVm, [stable with { PlanetName = planet, HostStarName = planet[..^2] }])!).Result
                  && et.HostStarName == planet[..^2] && et.MidTransitTime == "2461389.94992" && et.MidTransitTimeUnc == "0.00095" && et.Teff.Length == 0 && et.Logg.Length == 0,
                $"{planet}: without one there either, the night's own time, and nothing of the previous planet's: {et.HostStarName}, {et.MidTransitTime}, {et.Teff}, {et.Logg}");
        }
    }
    finally { File.Delete(report); }

    // Values EXOTIC 4.3.2 writes as posterior intervals: History takes the best fit with its adjusted uncertainty,
    // both for a submission's own row and for a FinalParams file imported on the History tab. The lines are those
    // of two real runs, in the folders EXOTIC writes them to. Later, another planet had a Quick Look.
    var runs = Path.Combine(Path.GetTempPath(), "tl_finalparams_" + Guid.NewGuid().ToString("N"));
    string formPlanet = et.PlanetName, formDate = mainVm.Observation.ObsDate, formSave = mainVm.Observation.SaveDir;
    var pcFormat = System.Globalization.CultureInfo.CurrentCulture;
    try
    {
        string Written(string folder, string file, DateTime time, params string[] lines)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(runs, folder)).FullName, file);
            File.WriteAllLines(path, file.EndsWith(".json") ? ["{\"FINAL PLANETARY PARAMETERS\": {", string.Join(",\n", lines), "}}"] : lines);
            File.SetLastWriteTime(path, time);
            return path;
        }
        var night = DateTime.Now.AddHours(-3); var later = night.AddHours(1);
        const string run432 = "WASP-2 b_08-June-2017_Results1_4.3.2", run431 = "WASP-43 b_15-December-2026_Results1_4.3.1", look = "HAT-P-32 b_15-DEC-2026_Results1_4.3.2";
        var final432 = Written(run432, "FinalParams_WASP-2b_08-June-2017.json", night,
            """ "Mid-Transit Time (Tmid)": "2457912.8926 -0.0074/+0.0060 BJD_TDB" """,
            """ "Ratio of Planet to Stellar Radius (Rp/R*)": "0.136 -0.025/+0.022" """,
            """ "Radius-ratio area depth (Rp/R*)^2": "1.86 +/- 0.90 [%]" """,
            """ "Orbital Inclination (inc)": "84.82 -0.18/+0.18 deg; > 84.54 deg (95%)" """,
            """ "Residual scatter around full model fit": "1.7989 %" """,
            """ "Transit Duration (day)": "0.0747 +/- 0.0064" """,
            """ "Mid-Transit Time (Tmid) best-fit with adjusted uncertainty": "2457912.894 +/- 0.015 BJD_TDB" """,
            """ "Ratio of Planet to Stellar Radius (Rp/R*) best-fit with adjusted uncertainty": "0.144 +/- 0.031" """,
            """ "Orbital Inclination (inc) best-fit with adjusted uncertainty": "84.96 +/- 0.20 " """);
        Written(Path.Combine(run432, "AAVSO_Files"), "AAVSO_WASP-2b_08-June-2017.txt", night, "#TYPE=EXOPLANET", "#OBSDATE=08-June-2017", "#EXOPLANET_NAME=WASP-2 b", "2457912.79,1.0,0.01,1.1");
        var final431 = Written(Path.Combine(run431, "temp"), "FinalParams_WASP-43 b_15-December-2026.json", night,
            """ "Mid-Transit Time (Tmid)": "2461389.9496 +/- 0.0015 BJD_TDB" """,
            """ "Ratio of Planet to Stellar Radius (Rp/R*)": "0.158 +/- 0.016" """,
            """ "Transit depth (Rp/Rs)^2": "2.49 +/- 0.49 [%]" """,
            """ "Orbital Inclination (inc)": "81.99 +/- 1.27 " """,
            """ "Scatter in the residuals of the lightcurve fit is": "0.87 %" """,
            """ "Transit Duration (day)": "0.0503 +/- 0.0044" """);
        Written(run431, "AAVSO_WASP-43 b_15-December-2026.txt", night, "#TYPE=EXOPLANET", "#EXOPLANET_NAME=WASP-43 b", "#DATE,DIFF,ERR,DETREND_1,DETREND_2", "2461389.8838022,1.0118586,0.0089576,1.9850172,1.0092937");
        foreach (var place in new[] { look, Path.Combine(run432, look) })   // beside both, and inside the first
            Written(Path.Combine(place, "QuickLook"), "FinalParams_HAT-P-32b_15-DEC-2026.json", later, """ "Mid-Transit Time (Tmid)": "2461390.7 +/- 0.1 BJD_TDB" """);

        var history = new HistoryViewModel();
        vmType.GetField("<History>k__BackingField", fields)!.SetValue(mainVm, history);
        TransitLab.Models.HistoryEntry Added(string what, Action add)
        {
            int rows = history.Entries.Count;
            add();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Check(history.Entries.Count == rows + 1, $"{what}: one more History row, not {history.Entries.Count - rows}");
            return history.Entries[0];
        }
        TransitLab.Models.HistoryEntry Submit(string? folder) => Added("Submit " + folder, () =>
        {
            var submitted = new ResultsViewModel();
            if (folder is not null) submitted.ScanOutputFiles(Path.Combine(runs, folder));
            vmType.GetField("<Results>k__BackingField", fields)!.SetValue(mainVm, submitted);
            vmType.GetMethod("RecordSubmissionFromFinalParams", fields)!.Invoke(mainVm, null);
        });
        TransitLab.Models.HistoryEntry Import(string file) => Added("Import " + file, () =>
        {
            history.OpenJsonFunc = () => Task.FromResult<string?>(file);
            history.ImportJsonCommand.ExecuteAsync(null).Wait();
        });
        static string Numbers(TransitLab.Models.HistoryEntry row) => $"{row.Tmid} {row.TmidUnc}, {row.RpRs} {row.RpRsUnc} {row.Snr}, {row.Depth}, {row.Inc}, {row.Duration}, {row.Scatter}";

        et.PlanetName = "Form b"; mainVm.Observation.ObsDate = "01-JAN-2020";
        foreach (var (version, place, file, numbers, planet, date) in new[]
        {
            ("4.3.2", run432, final432, "2457912.894 0.015, 0.144 0.031 4.6, 1.86, 84.96, 0.0747, 1.7989", "WASP-2 b", "08-June-2017"),
            ("4.3.1", run431, final431, "2461389.9496 0.0015, 0.158 0.016 9.9, 2.49, 81.99, 0.0503, 0.87", "WASP-43 b", "15-DEC-2026"),
        })
        {
            var row = Submit(place);
            Check(Numbers(row) == numbers, $"A submission of {version} has its own run's numbers, with the adjusted uncertainties: {Numbers(row)}");
            Check(row.Planet == planet && row.ObsDate == date, $"A submission of {version} has the report's planet and date, not the form's: {row.Planet}, {row.ObsDate}");
            Check(Numbers(Import(file)) == numbers, $"Importing that FinalParams file of {version} gives the same numbers: {Numbers(history.Entries[0])}");
        }

        // A blank adjusted value, an adjusted one alone, no Rp/R*, and one with fewer decimals than its uncertainty; none of these reports names a planet or a date.
        foreach (var (what, file, line, numbers) in new[]
        {
            ("A blank adjusted value leaves the plain one in use", "FinalParams_blank.json",
             """ "Orbital Inclination (inc)": "82.1 +/- 0.3", "Orbital Inclination (inc) best-fit with adjusted uncertainty": "" """, "2461389.9496 0.0015,   , , 82.1, , "),
            ("An adjusted value needs no plain one", "FinalParams_alone.json",
             """ "Mid-Transit Time (Tmid) best-fit with adjusted uncertainty": "2461389.9496 +/- 0.0015 BJD_TDB" """, "2461389.9496 0.0015,   , , , , "),
            ("Without Rp/R* the depth is kept with its uncertainty", "FinalParams_depth.json",
             """ "Transit depth (Rp/Rs)^2": "2.54 +/- 0.11 [%]" """, "2461389.9496 0.0015, 0.025400 0.001100 23.1, 2.54, , , "),
            ("EXOTIC 4.3.1 leaves out a zero at the end", "FinalParams_ratio.json",
             """ "Ratio of Planet to Stellar Radius (Rp/R*)": "0.16 +/- 0.016" """, "2461389.9496 0.0015, 0.16 0.016 10.0, , , , "),
        })
        {
            var place = $"{Path.GetFileNameWithoutExtension(file)}_Results1";
            var path = Written(place, file, night, line.Contains("(Tmid)") ? [line] : [""" "Mid-Transit Time (Tmid)": "2461389.9496 +/- 0.0015 BJD_TDB" """, line]);
            Written(place, "AAVSO_x.txt", night, "#TYPE=EXOPLANET", "#EXOPLANET_NAME=", "#OBSDATE=");
            var row = Submit(place);
            Check(Numbers(row) == numbers, $"{what}: {Numbers(row)}");
            Check(row.Planet == "Form b" && row.ObsDate == "01-JAN-2020", $"The form's planet and date stay when the report has none: {row.Planet}, {row.ObsDate}");
            Check(Numbers(Import(path)) == numbers, $"{what}, imported: {Numbers(history.Entries[0])}");
        }

        mainVm.Observation.SaveDir = Path.Combine(runs, run431);
        Check(Submit(null).Tmid == "2461389.9496", "Without a scanned report, Save Plots is searched: " + history.Entries[0].Tmid);

        // A PC with a decimal comma reads EXOTIC's numbers too.
        System.Globalization.CultureInfo.CurrentCulture = new("de-DE");
        mainVm.Observation.ObsDate = "";
        double Read(string number) => NumericParseService.TryParse(number, out var value) ? value : double.NaN;
        var comma = Submit("FinalParams_depth_Results1");
        Check(Read(comma.RpRs) == 0.0254 && Read(comma.RpRsUnc) == 0.0011, $"Decimal comma: the depth as (Rp/R*)²: {comma.RpRs} {comma.RpRsUnc}");
        Check(comma.ObsDate.StartsWith("15-D") && comma.ObsDate.EndsWith("-2026"), "Decimal comma: the date from the mid-transit time: " + comma.ObsDate);
        Check(Read(Submit("FinalParams_ratio_Results1").Snr) == 10, "Decimal comma: the S/N: " + history.Entries[0].Snr);
    }
    finally
    {
        System.Globalization.CultureInfo.CurrentCulture = pcFormat;
        et.PlanetName = formPlanet; mainVm.Observation.ObsDate = formDate; mainVm.Observation.SaveDir = formSave;
        Directory.Delete(runs, true);
    }

    // A Quick Look keeps its files, the log included, in a QuickLook subfolder.
    var qlRun = Path.Combine(Path.GetTempPath(), "tl-quicklook-" + Guid.NewGuid().ToString("N"), "WASP-43 b_Results1");
    try
    {
        var qlLogs = Directory.CreateDirectory(Path.Combine(qlRun, "QuickLook", "Diagnostics")).FullName;
        File.WriteAllText(Path.Combine(qlRun, "QuickLook", "ComparisonEnsemble.json"), """{"partial":true,"warning":"Partial comparison ensemble: omitted Comp 2."}""");
        File.WriteAllText(Path.Combine(qlLogs, "EXOTIC_RunLog_20261223T162705_720316_pid1.log"), "");
        var quick = new ResultsViewModel();
        quick.ScanOutputFiles(qlRun);
        Check(quick.EnsembleWarning.Contains("omitted Comp 2"), "Quick Look shows which comparison star was left out");
        quick.ScanOutputFiles(Path.GetDirectoryName(qlRun)!);
        Check(quick.EnsembleWarning.Length == 0, "Another run's omission isn't this one's: " + quick.EnsembleWarning);
        File.WriteAllText(Path.Combine(qlRun, "ComparisonEnsemble.json"), """{"partial":true,"warning":"Partial comparison ensemble: omitted Comp 3."}""");
        quick.ScanOutputFiles(qlRun);
        Check(quick.EnsembleWarning.Contains("omitted Comp 3"), "The run's own file comes before its Quick Look's: " + quick.EnsembleWarning);
        var findLog = vmType.GetMethod("FindExoticErrorLogPath", BindingFlags.NonPublic | BindingFlags.Static)!;
        Check((string?)findLog.Invoke(null, [qlRun]) is { } found && found.StartsWith(qlLogs), "Find a failed Quick Look's own log");
    }
    finally { Directory.Delete(Path.GetDirectoryName(qlRun)!, true); }
    Console.WriteLine("EXOTIC 4.3.2 file checks passed.");
}

// ── Running and setting up EXOTIC 4.3.2 ──────────────────────────────────────────────────────
{
    var et = mainVm.EquipmentTarget;
    var ob = mainVm.Observation;
    var work = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tl-run-" + Guid.NewGuid().ToString("N"))).FullName;
    string Dir(params string[] parts) => Directory.CreateDirectory(Path.Combine([work, .. parts])).FullName;
    void Touch(string file, DateTime? written = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, Path.GetFileName(file));
        if (written is { } t) File.SetLastWriteTime(file, t);
    }
    System.Text.Json.Nodes.JsonObject Inits() => (System.Text.Json.Nodes.JsonObject)buildInits.Invoke(mainVm, [null])!;
    try
    {
        versionField.SetValue(mainVm, "4.3.2.dev266+g139833d6b.d20261223");

        // A calibration folder without FITS files isn't sent: EXOTIC would ask for another one without end.
        ob.DarksDir = Dir("night", "Darks"); ob.FlatsDir = Path.Combine(work, "gone"); ob.BiasDir = Dir("night", "Bias");
        Touch(Path.Combine(ob.DarksDir, "readme.txt")); Touch(Path.Combine(ob.BiasDir, "bias_001.FITS.gz"));
        var ui = Inits()["user_info"]!;
        Check(ui["Directory of Darks"] is null && ui["Directory of Flats"] is null && (string?)ui["Directory of Biases"] == ob.BiasDir, "Only calibration folders with FITS files are sent");
        ob.BiasDir = Dir("other", "Bias");
        Touch(Path.Combine(ob.BiasDir, "readme.txt"));
        Check(Inits()["user_info"]!["Directory of Biases"] is null, "A Bias folder with only a text file isn't sent");
        // The pre-release also takes a single file, such as a ready-made master; .fts.gz is no name EXOTIC knows.
        var flats = Dir("night", "Flats"); var masterFlat = Path.Combine(flats, "MasterFlat.fits.fz");
        Touch(Path.Combine(flats, "flat_001.fts.gz")); ob.FlatsDir = flats;
        Check(Inits()["user_info"]!["Directory of Flats"] is null, "A folder with files EXOTIC can't take isn't sent");
        Touch(masterFlat); ob.FlatsDir = masterFlat;
        foreach (var (version, sent) in new[] { ("4.3.1", null), ("4.3.2", masterFlat), ("4.3.2.dev266+g139833d6b.d20261223", masterFlat) })
        {
            versionField.SetValue(mainVm, version);
            Check((string?)Inits()["user_info"]!["Directory of Flats"] == sent, $"A single master file for EXOTIC {version}: {sent ?? "no"}");
        }
        ob.DarksDir = ob.FlatsDir = ob.BiasDir = "";

        // Blank is an answer; null makes EXOTIC stop and ask.
        ob.AavsoCode = ob.SecondaryCode = et.Notes = "";
        ui = Inits()["user_info"]!;
        Check(((string?)ui["AAVSO Observer Code (blank if none)"])?.Length == 0 && ((string?)ui["Secondary Observer Codes (blank if none)"])?.Length == 0 && ((string?)ui["Observing Notes"])?.Length == 0,
            "Blank observer codes and notes go out as blank text");
        ob.AavsoCode = " ABC "; ob.SecondaryCode = " DEF "; et.Notes = " A clear night ";
        ui = Inits()["user_info"]!;
        Check((string?)ui["AAVSO Observer Code (blank if none)"] == "ABC" && (string?)ui["Secondary Observer Codes (blank if none)"] == "DEF"
              && (string?)ui["Observing Notes"] == "A clear night", "Trim observer codes and notes");
        ob.Latitude = "not a number";
        foreach (var sign in new[] { "+", "-" })
        {
            ob.Longitude = sign + "12,50";
            ui = Inits()["user_info"]!;
            Check((string?)ui["Obs. Latitude"] == ob.Latitude && (string?)ui["Obs. Longitude"] == sign + "12.5",
                  $"Write the latitude as typed and the signed longitude in decimal degrees: {ob.Longitude}");
        }
        foreach (var (latitude, expected) in new[] { ("+33 51 00", "+33.85"), ("33 51 00", "+33.85"), ("33:51:00", "+33.85"),
                                                    ("  -33 51 00  ", "-33.85"), ("33 51", "+33.85"), ("-0 30 00", "-0.5"),
                                                    ("- 33 51 00", "-33.85"), ("+33,85", "+33.85"), ("+33\u00A051\u00A000", "+33.85"),
                                                    ("+33\u202F51\u202F00", "+33.85"), ("+33'51'00", "+33'51'00"), ("north", "north"),
                                                    ("+-33 51 00", "+-33 51 00"), ("--33 51 00", "--33 51 00"), ("-+33 51 00", "-+33 51 00"),
                                                    ("33 x 00", "33 x 00"), ("33.85 N", "33.85 N"), ("33 60 00", "33 60 00"),
                                                    ("1e999", "1e999"), ("-0.0", "+0"), ("0", "+0"), ("-0.0000000001", "+0") })
        {
            ob.Latitude = latitude;
            var sent = (string?)Inits()["user_info"]!["Obs. Latitude"];
            Check(sent == expected, $"Latitude \"{latitude}\" written as \"{sent}\"");
        }
        foreach (var (longitude, expected) in new[] { ("-110 44 04", "-110.734444444"), ("+-110 52 48", "+-110 52 48"),
                                                     ("110 44 04", "110 44 04"), ("110.88", "110.88") })
        {
            ob.Longitude = longitude;
            var sent = (string?)Inits()["user_info"]!["Obs. Longitude"];
            Check(sent == expected, $"Longitude \"{longitude}\" written as \"{sent}\"");
        }
        et.PixelScale = "0,63";
        Check((string?)Inits()["optional_info"]!["Pixel Scale (Ex: 5.21 arcsecs/pixel)"] == "0.63", "A decimal comma in the pixel scale");

        // A candidate is a planet the archive doesn't have, whatever its name; without network
        // EXOTIC's rule for names decides.
        bool IsCandidate(string planet) { et.PlanetName = planet; return et.IsCandidateAsync().Result; }
        int lists = 0;
        var web = new CannedWeb(url =>
        {
            if (url.Contains("tran_flag = 1 AND default_flag = 1")) { lists++; return """[{"pl_name":"WASP-43 b"}]"""; }
            return url.Contains("TOI-9999") ? "[]" : """[{"pl_name":"TIC 237913194 b"}]""";
        }).InPlaceOf(typeof(NeaService));
        Check(!IsCandidate("TIC 237913194 b") && web.Requests == 3 && !IsCandidate("tic 237913194 b ") && web.Requests == 3, $"A confirmed planet named TIC, asked about once: {web.Requests} requests");
        Check(IsCandidate("TOI-9999 b"), "A planet the archive doesn't have");
        new CannedWeb(_ => null).InPlaceOf(typeof(NeaService));
        var logField = typeof(SessionLogService).GetField("_logPath", BindingFlags.Static | BindingFlags.NonPublic)!;
        var before = logField.GetValue(null);
        logField.SetValue(null, Path.Combine(work, "lookup.log"));
        foreach (var (name, candidate) in new[] { ("TOI-1019.01", true), ("TIC 220432308", true), ("WASP-12 b", false), ("TOI-214 b", false),
                                                  ("Field.1", false), ("a TIC 42", false), ("tic 42", true) })
            Check(IsCandidate(name) == candidate, $"Without network {name} is a candidate: {candidate}");

        Check(SessionLogService.ReadAll().Contains("Couldn't check whether \"tic 42\" is confirmed: No network"), "Log a failed candidate lookup");
        logField.SetValue(null, before);
        new CannedWeb(url => url.Contains("WASP-11 b") ? """[{"pl_name":"WASP-11 b"}]""" : "[]").InPlaceOf(typeof(NeaService));
        Check(!IsCandidate("HAT-P-10 b"), "Look up the archive's name for HAT-P-10 b");
        foreach (var table in new[] { "toi", "toi_targets", "ps" })
        {
            var cache = new CannedWeb(url => url.Contains("nextastro") ? """{"params":{"name":"TOI-1234.01","source":{"table":"TABLE"}}}""".Replace("TABLE", table) : null).InPlaceOf(typeof(NeaService));
            et.PlanetName = "another";
            IsCandidate("another");
            bool candidate = table != "ps";
            Check(IsCandidate("TOI-1234.01") == candidate, $"A {table} row is a candidate: {candidate}");
            int requests = cache.Requests;
            Check(et.IsCandidateAsync().Result == candidate && cache.Requests == requests, $"Remember the {table} answer before Lookup");
            Finish(et.FetchFromNeaAsync());
            requests = cache.Requests;
            Check(et.IsCandidateAsync().Result == candidate && cache.Requests == requests, $"Lookup remembers the {table} answer");
        }

        // An exact miss still has to try EXOTIC's other spellings. Some names here are
        // deliberately like observation phases, so the order of those tries matters.
        const string listQuery = "tran_flag = 1 AND default_flag = 1";
        const string names = """[{"pl_name":"WASP-43 b"},{"pl_name":"Xingress"},{"pl_name":"Xegress"},{"pl_name":"Kepler-10"}]""";
        var lookup = new EquipmentTargetViewModel { PlanetName = "WASP-43b" };
        bool asking = false, askedFirst = false;
        new CannedWeb(url =>
        {
            if (!url.Contains(listQuery)) return "[]";
            askedFirst = asking;
            return names;
        }).InPlaceOf(typeof(NeaService));
        Finish(lookup.FetchFromNeaAsync());
        Check(!lookup.IsCandidateAsync(_ => asking = true).Result && askedFirst, "Show the wait before asking for the list after Lookup");
        foreach (var planet in new[] { "X ingress", "X egress", "night WASP-43 b", "WASP-43 b field" })
        {
            lookup.PlanetName = planet;
            Check(!lookup.IsCandidateAsync().Result, $"The spellings include a listed planet for {planet}");
        }
        foreach (var planet in new[] { "WASP-44 b", "night X ingress", "night X egress", "X ingress egress", "night X INGRESS", "Kepler-10 b" })
        {
            lookup.PlanetName = planet;
            Check(lookup.IsCandidateAsync().Result, $"The spellings include no listed planet for {planet}");
        }

        foreach (bool cancel in new[] { false, true })
        {
            var fresh = new EquipmentTargetViewModel { PlanetName = "TIC 42.01" };
            int attempts = 0;
            new CannedWeb(url =>
            {
                if (!url.Contains(listQuery)) return "[]";
                if (++attempts > 1) return """[{"pl_name":"TIC 42.01"}]""";
                if (cancel) throw new OperationCanceledException();
                return null;
            }).InPlaceOf(typeof(NeaService));
            Check(fresh.IsCandidateAsync().Result && !fresh.IsCandidateAsync().Result && attempts == 2,
                  $"Ask again after the first list request {(cancel ? "was cancelled" : "failed")}");
        }

        // What Save & Run asks for depends on the EXOTIC that will run: this program, playing one of each.
        var self = Path.Combine(AppContext.BaseDirectory, "TransitLab.RegressionTests" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        vmType.GetField("<Results>k__BackingField", fields)!.SetValue(mainVm, new ResultsViewModel());
        string message = "";
        mainVm.ShowErrorFunc = (_, text) => { message = text; return Task.CompletedTask; };
        void AskedFor(string exotic, string planet, string[] expected, string[] not)
        {
            Environment.SetEnvironmentVariable("TL_TEST_EXOTIC_VERSION", exotic);
            config.PythonExePath = config.ExoticEnvironments.Count == 0 ? self : Path.Combine(work, "missing.exe");
            message = "";
            et.PlanetName = planet;
            Finish((Task)vmType.GetMethod("SaveAndRunAsync", fields)!.Invoke(mainVm, ["-red"])!, what: $"Save & Run for {planet}", run: mainVm);   // stops here: there is no FITS folder
            Check(message.Contains("• FITS Files Directory") && expected.All(message.Contains) && !not.Any(message.Contains), $"EXOTIC {exotic}, {planet}, asked for:\n{message}");
        }
        new CannedWeb(url => url.Contains("TOI-9999") ? "[]" : """[{"pl_name":"TIC 237913194 b"}]""").InPlaceOf(typeof(NeaService));
        et.RpRs = et.ARs = et.Inclination = et.Teff = et.Logg = et.Metallicity = "";
        et.SetMidTransitTime(("2454963.6568", "HJD_UTC", ""));
        ob.Longitude = "110.88"; ob.Latitude = "31.68";
        AskedFor("4.3.2.dev266+g139833d6b", "TOI-9999 b", ["110.88 needs its sign"], ["• Rp/Rs", "• a/Rs", "• Orbital Inclination", "• Star", "• Mid-Transit Time", "• Observatory Latitude"]);
        AskedFor("4.3.2.dev266+g139833d6b", "TIC 237913194 b", ["• Rp/Rs", "• a/Rs", "• Orbital Inclination"], ["• Star", "• Mid-Transit Time"]);
        AskedFor("4.3.1", "TOI-9999 b", ["• Rp/Rs", "• a/Rs", "• Orbital Inclination", "• Star Effective", "• Star Metallicity", "• Star Surface", "• Mid-Transit Time  (it is in HJD_UTC"], []);
        et.SetMidTransitTime(("2454963.6568", "bjd-tdb", "")); ob.Longitude = "-110.88";
        AskedFor("4.3.1", "TOI-9999 b", ["• Rp/Rs"], ["• Mid-Transit Time", "• Observatory Longitude"]);
        var spellings = new CannedWeb(_ => "[]").InPlaceOf(typeof(NeaService));
        string[] required = ["• Rp/Rs", "• a/Rs", "• Orbital Inclination"];
        foreach (var name in new[] { "WASP-43b", "wasp 43 b", "WASP-43 b ingress", "night WASP-43 b field" })
            AskedFor("v4.3.2", name, required, ["• Star Effective"]);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Check(mainVm.Results.GetLogText().Contains("Asking the NASA Exoplanet Archive whether WASP-43b is a confirmed planet…"), "Show the wait for the archive");
        mainVm.Results.ClearLog();
        AskedFor("4.3.2", "night WASP-43 b field", required, []);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Check(!mainVm.Results.GetLogText().Contains("Asking the NASA") && lists == 1 && spellings.Requests == 4, "One list, no query or message for the remembered answer");
        et.PlanetName = "WASP-43b";
        Finish(et.FetchFromNeaAsync());
        int afterLookup = spellings.Requests;
        Check(!et.IsCandidateAsync().Result && spellings.Requests == afterLookup, "An exact miss still checks the spellings without another exact request");
        AskedFor("4.3.2", "TOI-9999.01", ["may be left blank", "period and mid-transit time must be entered"], required);
        config.NextAstroCandidateEstimator = "Off";
        AskedFor("4.3.2", "TOI-9999.01", [.. required, "• Star Effective", "• Star Metallicity", "• Star Surface", "4.3.2 pre-release", "Ask or On"], []);
        config.NextAstroCandidateEstimator = "Ask";
        et.RpRs = "wrong"; et.PixelScale = "5 arcsec";
        ob.Latitude = ob.Longitude = "";
        AskedFor("4.3.2", "TOI-9999.01", ["• Observatory Latitude", "• Observatory Longitude"], ["needs its sign", "(\"\" is not"]);
        ob.Latitude = "-90:00:01"; ob.Longitude = "+249";
        AskedFor("4.3.2", "TOI-9999.01", ["\"wrong\" is not a valid number", "\"5 arcsec\" is not a valid number", "-90:00:01 is outside -90 to +90", "+249 is outside -180 to +180: west is negative"], []);
        ob.Latitude = "+91"; ob.Longitude = "-180 00 01";
        AskedFor("4.3.2", "TOI-9999.01", ["+91 is outside", "-180 00 01 is outside"], []);
        ob.Latitude = "90:00:00"; ob.Longitude = "-180 00 00";
        et.SetMidTransitTime(("2454963.6568", "BJD_TT", ""));
        AskedFor("4.3.1", "TOI-9999.01", ["• a/Rs"], ["• Observatory Latitude", "• Observatory Longitude", "• Mid-Transit Time"]);
        Check((string?)Inits()["user_info"]!["Obs. Longitude"] == "-180" && (string?)Inits()["user_info"]!["Obs. Latitude"] == "+90",
              "The run gets the limits in signed decimal degrees");
        foreach (var value in new[] { "+33'51'00", "33.85 N", "1e999", "- 33.85", "+33 51 60", "+-33 51 00" })
        {
            ob.Latitude = ob.Longitude = value;
            AskedFor("4.3.1", "TOI-9999.01", [$"Observatory Latitude  (\"{value}\" is not a valid number)",
                                              $"Observatory Longitude  (\"{value}\" is not a valid number)"], []);
            ui = Inits()["user_info"]!;
            Check((string?)ui["Obs. Latitude"] == value && (string?)ui["Obs. Longitude"] == value, $"An unreadable site stays as typed: {value}");
        }
        foreach (var value in new[] { "33:51:00", "33 51", "+33\u00A051\u00A000", "+33\u202F51\u202F00" })
        {
            ob.Latitude = value;
            ob.Longitude = InitsReader.HasSign(value) ? value : "+" + value;
            AskedFor("4.3.1", "TOI-9999.01", ["• a/Rs"], ["• Observatory Latitude", "• Observatory Longitude"]);
            ui = Inits()["user_info"]!;
            Check((string?)ui["Obs. Latitude"] == "+33.85" && (string?)ui["Obs. Longitude"] == "+33.85", $"The run reads the same degrees it writes: {value}");
        }
        ob.Longitude = "33:51:00";
        AskedFor("4.3.1", "TOI-9999.01", ["33:51:00 needs its sign"], ["• Observatory Latitude", "Observatory Longitude  (\"33:51:00\" is not a valid number)"]);
        ob.Longitude = "-110.88";
        et.RpRs = et.PixelScale = "";
        config.ExoticEnvironments.Add(new ExoticEnvironment { Name = config.ActiveEnvironmentName, PythonExePath = self });
        AskedFor("4.3.2.dev55", "TOI-9999.01", ["may be left blank"], required);
        Check(mainVm.Results.ExoticVersion == "EXOTIC 4.3.2.dev55", "Display the active environment's version");
        config.ExoticEnvironments.Clear();
        AskedFor("", "TOI-9999.01", required, ["may be left blank"]);
        versionField.SetValue(mainVm, "4.3.2.dev266+g139833d6b.d20261223");

        ob.Latitude = "-33.85"; ob.Longitude = "151.2"; ob.Elevation = "10";
        Check((string?)Inits()["user_info"]!["Obs. Latitude"] == "-33.85", "The form's site for everything else");

        // After a restart the save folder holds every run: the report and its picture come from one run.
        var run1 = Dir("save", "WASP-43 b_Results1"); var run2 = Dir("save", "HAT-P-32 b_Results1");
        var early = DateTime.Now.AddHours(-2);
        Touch(Path.Combine(run1, "inits_1.json")); Touch(Path.Combine(run2, "inits_2.json"));
        Touch(Path.Combine(run1, "AAVSO_Files", "AAVSO_WASP-43b.txt"), early); Touch(Path.Combine(run1, "FinalLightCurve_WASP-43b.png"), early);
        Touch(Path.Combine(run2, "QuickLook", "FinalLightCurve_HAT-P-32b.png"));
        Check(ResultsViewModel.LatestReportRun(Path.Combine(work, "save")) == run1, "The newest report's run");
        var view = new ResultsViewModel();
        view.ScanOutputFiles(ResultsViewModel.LatestReportRun(Path.Combine(work, "save")));
        Check(view.ReportFile.Contains("WASP-43b") && view.ImageFile.Contains("WASP-43b"), $"One night's files: {view.ReportFile}, {view.ImageFile}");
        Check(ResultsViewModel.LatestReportRun(run1) == run1 && ResultsViewModel.LatestReportRun(run2) == run2, "A run folder is its own run");
        Check(ResultsViewModel.LatestReportRun(Dir("no results yet")) == Dir("no results yet"), "A folder without results is scanned itself");
        Touch(Path.Combine(run1, "AAVSO_Files", "AID_AAVSO_WASP-43.txt"), early);
        Touch(Path.Combine(work, "save", "HAT-P-32 b_Results2", "AAVSO_Files", "AID_AAVSO_HAT-P-32.txt"));   // a variability-only run's: it writes no report
        Touch(Path.Combine(work, "save", "HAT-P-32 b_Results2", "variables", "AAVSO_Files", "AID_AAVSO_FortuitousVariables.txt"), DateTime.Now.AddMinutes(1));   // the field variables', not the target's
        ConfigService.Save(new AppConfig { LastUi = new() { SaveDir = Path.Combine(work, "save") } });
        var restarted = new MainWindowViewModel().Results;
        Check(restarted.ReportFile.Contains("WASP-43b") && restarted.ImageFile.Contains("WASP-43b"), $"The same when TransitLab starts: {restarted.ReportFile}, {restarted.ImageFile}");
        Check(restarted.AidFile.EndsWith("AID_AAVSO_HAT-P-32.txt"), "And the target's newest AID file, whichever run wrote it: " + restarted.AidFile);
        Check(ResultsViewModel.TargetFiles(Path.Combine(work, "save"), "FinalLightCurve_*.png").Count == 2, "The folder that holds the runs has the pictures of both");

        // What Save inits.json Only puts beside the runs doesn't make their folder a run.
        var looks = Dir("quick looks only"); var look1 = Path.Combine(looks, "WASP-43 b_Results1");
        Touch(Path.Combine(look1, "inits_3.json")); Touch(Path.Combine(look1, "QuickLook", "FinalLightCurve_WASP-43b.png"));
        Touch(Path.Combine(looks, "inits_20261226_090000.json"));
        view = new ResultsViewModel();
        view.ScanOutputFiles(ResultsViewModel.LatestReportRun(looks));
        Check(view.ImageFile.Contains("WASP-43b") && view.ReportFile.EndsWith("—"), $"A saved inits file hides no run's picture: {view.ImageFile}, {view.ReportFile}");

        // Save Plots can be a run's own folder: after loading its settings.
        Touch(Path.Combine(look1, "QuickLook", "FinalLightCurve_WASP-43b.png"), early);
        Touch(Path.Combine(look1, "HAT-P-32 b_Results1", "QuickLook", "FinalLightCurve_HAT-P-32b.png"));
        view.ScanOutputFiles(ResultsViewModel.LatestReportRun(look1));
        Check(view.ImageFile.Contains("HAT-P-32b"), "Without any report, the newest picture: " + view.ImageFile);
        Touch(Path.Combine(looks, "WASP-43 b_Results2", "FinalLightCurve_WASP-43b.png"));
        Touch(Path.Combine(looks, "WASP-43 b_Results3", "Diagnostics", "comp1", "FinalLightCurve_WASP-43b.png"), DateTime.Now.AddMinutes(1));
        Check(ResultsViewModel.LatestReportRun(looks) == Path.Combine(looks, "WASP-43 b_Results2"), "Of several runs without a report, the one with the newest picture, not a trial fit's: " + ResultsViewModel.LatestReportRun(looks));

        // The folders TransitLab makes are runs; one the user names isn't, also when it lies in a folder with a run's name.
        foreach (var (name, isRun) in new[] { ("WASP-43 b_15-DEC-2026_Results12_4.3.2", true), ("WASP-43 b_15-DEC-2026_Results1_unknown", true), ("WASP-43 b_Results1", true),
                                              ("pre_import_20261226_093000", true), ("EXOTIC_Results", false), ("Results 2026", false) })
        {
            var parent = Dir("night_Results1", "save"); var made = Path.Combine(parent, name);
            Touch(Path.Combine(made, "AAVSO_WASP-43b.txt"));
            Check(ResultsViewModel.LatestReportRun(parent) == (isRun ? made : parent), $"{name} is {(isRun ? "" : "not ")}a run's folder: {ResultsViewModel.LatestReportRun(parent)}");
            Directory.Delete(parent, true);
        }

        // Loading a run's settings and running again puts the new run inside the old one's folder.
        var inner = Path.Combine(run1, "WASP-43 b_Results1");
        Touch(Path.Combine(inner, "inits_3.json")); Touch(Path.Combine(inner, "QuickLook", "FinalLightCurve_WASP-43b.png"));
        Check(ResultsViewModel.TargetFiles(run1, "FinalLightCurve_*.png").SequenceEqual([Path.Combine(run1, "FinalLightCurve_WASP-43b.png")])
              && ResultsViewModel.TargetFiles(inner, "FinalLightCurve_*.png").Count == 1, "Each run shows its own picture");
        foreach (var typed in new[] { run1 + Path.DirectorySeparatorChar, run1.Replace('\\', '/') })
            Check(ResultsViewModel.TargetFiles(typed, "FinalLightCurve_*.png").SequenceEqual([Path.Combine(run1, "FinalLightCurve_WASP-43b.png")]), $"However the folder is written: {typed}");

        // After a restart that run's report comes with its own picture, not with the old run's.
        var later = DateTime.Now.AddMinutes(1);
        Touch(Path.Combine(inner, "AAVSO_Files", "AAVSO_WASP-43b_again.txt"), later); Touch(Path.Combine(inner, "FinalLightCurve_WASP-43b_again.png"), later);
        Check(ResultsViewModel.LatestReportRun(Path.Combine(work, "save")) == inner, "The newest report's run is the one inside: " + ResultsViewModel.LatestReportRun(Path.Combine(work, "save")));
        view.ScanOutputFiles(ResultsViewModel.LatestReportRun(Path.Combine(work, "save")));
        Check(view.ReportFile.Contains("again") && view.ImageFile.Contains("again"), $"The run inside shows its own files: {view.ReportFile}, {view.ImageFile}");
        view.ScanOutputFiles(run1);
        Check(!view.ReportFile.Contains("again") && !view.ImageFile.Contains("again"), $"And the outer one its own: {view.ReportFile}, {view.ImageFile}");

        // A re-fit of a 4.3.2 report is a run inside the old one's AAVSO_Files.
        var refit = Path.Combine(run1, "AAVSO_Files", "pre_import_20261226_093000");
        Touch(Path.Combine(refit, "AAVSO_Files", "AAVSO_WASP-43b_refit.txt"), later.AddMinutes(1)); Touch(Path.Combine(refit, "FinalLightCurve_WASP-43b_refit.png"), later.AddMinutes(1));
        Check(ResultsViewModel.LatestReportRun(Path.Combine(work, "save")) == refit && ResultsViewModel.TargetFiles(run1, "*_refit.*").Count == 0,
              "A re-fit is a run of its own: " + ResultsViewModel.LatestReportRun(Path.Combine(work, "save")));

        // The target's own files only, however deep; any other folder in a run is part of it.
        foreach (var folder in new[] { "variables", Path.Combine("QuickLook", "variables"), Path.Combine("QuickLook", "Diagnostics", "comp1") })
            Touch(Path.Combine(run1, folder, "FinalLightCurve_field.png"), later);
        Touch(Path.Combine(run1, "kept", "FinalParams_x.json")); Touch(Path.Combine(run1, "kept", "FinalLightCurve_kept.png"));
        Check(ResultsViewModel.TargetFiles(run1, "FinalLightCurve_*.png").Select(Path.GetFileName).SequenceEqual(["FinalLightCurve_WASP-43b.png", "FinalLightCurve_kept.png"]),
              "Pictures of the target: " + string.Join(", ", ResultsViewModel.TargetFiles(run1, "FinalLightCurve_*.png")));

        // EXOTIC tries every comparison star first and saves those fits under the final names.
        var stopped = Dir("stopped");
        Touch(Path.Combine(stopped, "Diagnostics", "comp1", "FinalLightCurve_WASP-43b.png")); Touch(Path.Combine(stopped, "Diagnostics", "comp1", "FinalParams_WASP-43b.json"));
        view = new ResultsViewModel();
        view.ScanOutputFiles(stopped);
        var realOutput = vmType.GetMethod("HasRealExoticOutput", BindingFlags.NonPublic | BindingFlags.Static)!;
        Check(!view.ImageFile.Contains("FinalLightCurve"), "A trial fit is not the result: " + view.ImageFile);
        Check(!(bool)realOutput.Invoke(null, [stopped])!, "A run with trial fits only has produced nothing");

        // A variability-only run without a catalog magnitude has only its differential plot
        // (the names a real run of EXOTIC 4.3.2 wrote).
        var sv = Dir("sv");
        Touch(Path.Combine(sv, "DifferentialMagnitude_WASP-43b_15-December-2026.png"));
        Touch(Path.Combine(sv, "Stellar_Variability_DifferentialMagnitude.png"));
        Touch(Path.Combine(sv, "working_artifacts", "Stellar_Variability_DifferentialMagnitude.png"));
        var svResults = new ResultsViewModel();
        svResults.ScanOutputFiles(sv, stellarVariabilityOnly: true);
        Check(svResults.ImageFile.Contains("Stellar_Variability_DifferentialMagnitude"), "Show the differential plot: " + svResults.ImageFile);
        svResults = new ResultsViewModel();
        svResults.ScanOutputFiles(sv);
        Check(svResults.ImageFile.EndsWith("—"), "A transit run doesn't show it: " + svResults.ImageFile);

        // The pictures on the tab: a trial fit isn't shown, the differential plot is.
        Avalonia.Skia.SkiaPlatform.Initialize();   // reads the files; nothing is drawn
        var dot = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        foreach (var png in new[] { Path.Combine(stopped, "Diagnostics", "comp1", "FinalLightCurve_WASP-43b.png"), Path.Combine(sv, "Stellar_Variability_DifferentialMagnitude.png") })
            File.WriteAllBytes(png, dot);
        view.LoadOutputImages(stopped);
        Check(!view.HasLightCurve, "A trial fit isn't shown as the light curve");
        svResults.LoadOutputImages(sv, stellarVariabilityOnly: true);
        Check(svResults.HasLightCurve, "The differential plot is shown");
        Touch(Path.Combine(sv, "FinalLightCurve_WASP-43b.png"), early);
        svResults.ScanOutputFiles(sv, stellarVariabilityOnly: true);
        Check(svResults.ImageFile.Contains("FinalLightCurve"), "The light curve comes before the differential plot: " + svResults.ImageFile);

        // Limb darkening: names with a dot on every PC, and only files the server has.
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("de-DE");
            var needed = ExoticInstallService.ComputeNeededLdtkFiles(4400, 200, 4.646, 0.05, -0.05, 0.17);
            Check(needed.All(f => !f.FileName.Contains(',') && !f.ZDir.Contains(',')), "ldtk file names on a PC with a decimal comma: " + needed[0].FileName);
            var server = needed.Skip(1).GroupBy(f => f.ZDir).ToDictionary(g => g.Key, g => g.Select(f => (f.FileName, 1L)).Append(("lte99999-9.99-9.9.fits", 1L)).ToList());
            needed.Add(("missing", "no folder"));
            needed.Add(("empty", "no model"));
            server.Add("empty", []);
            try
            {
                Check(!ExoticInstallService.LdtkFilesOnServer(needed, server).ContainsKey("empty"), "Leave out missing and empty metallicity folders");
            }
            catch (KeyNotFoundException ex) { Check(false, $"A missing metallicity folder must be skipped: {ex.Message}"); }
            needed.RemoveRange(needed.Count - 2, 2);
            server.Remove("empty");
            var wanted = ExoticInstallService.LdtkFilesOnServer(needed, server);
            Check(wanted.Sum(z => z.Value.Count) == needed.Count - 1 && !wanted.Any(z => z.Value.Any(f => f.Name == needed[0].FileName)), "Leave out what the PHOENIX grid doesn't have");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
    }
    finally { Directory.Delete(work, true); }
    Console.WriteLine("EXOTIC 4.3.2 run and setup checks passed.");
}

// ── While EXOTIC runs: its output, questions, failures, Cancel ───────────────────────────────
{
    var launch = vmType.GetMethod("LaunchExoticAsync", fields)!;
    var self = Path.Combine(AppContext.BaseDirectory, "TransitLab.RegressionTests" + (OperatingSystem.IsWindows() ? ".exe" : ""));
    var work = Path.Combine(Path.GetTempPath(), "tl-run-test-" + Guid.NewGuid().ToString("N"));
    string Dir(params string[] parts) => Directory.CreateDirectory(Path.Combine([work, .. parts])).FullName;
    var sessionLog = typeof(SessionLogService).GetField("_logPath", BindingFlags.NonPublic | BindingFlags.Static)!;
    var dialogs = new List<string>();
    vmType.GetField("<Observation>k__BackingField", fields)!.SetValue(mainVm, new ObservationViewModel());
    vmType.GetField("<EquipmentTarget>k__BackingField", fields)!.SetValue(mainVm, new EquipmentTargetViewModel { TargetXY = "[445, 232]" });
    vmType.GetField("_runStopwatch", fields)!.SetValue(mainVm, new System.Diagnostics.Stopwatch());
    mainVm.ShowErrorFunc = (title, _) => { dialogs.Add(title); return Task.CompletedTask; };

    // One run with PlayExotic (top of this file) in EXOTIC's place. Returns the Results tab's log.
    string Run(string what, Action<ResultsViewModel>? meanwhile = null, string exotic = "4.3.2.dev266", params string[] steps)
    {
        var dir = Dir(what);
        var inits = Path.Combine(dir, what + ".json");
        File.WriteAllLines(inits, steps);
        var view = new ResultsViewModel();
        vmType.GetField("<Results>k__BackingField", fields)!.SetValue(mainVm, view);
        if (what == "manual") view.AutoAnswerPrompts = false;
        sessionLog.SetValue(null, Path.Combine(dir, "session.log"));
        var task = (Task)launch.Invoke(mainVm, [inits, false, "-ql", new ExoticRuntime(self, null, exotic)])!;
        Finish(task, () => meanwhile?.Invoke(view), what, mainVm, expectsPrompt: what is "talk" or "apart" or "manual" or "folders" || steps.Contains("wait"));
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Check(!mainVm.IsExoticRunning && !view.IsExoticRunning && mainVm.ExoticStatusText.Length == 0, $"{what}: nothing is shown as running afterwards");
        return view.GetLogText();
    }
    void Cancel() => vmType.GetMethod("CancelExotic", fields)!.Invoke(mainVm, null);
    bool passed = false;

    // LaunchExoticAsync goes on where it is pumped, in Finish, as on the app's UI thread. Otherwise the
    // retry clears the log on a pool thread, while Finish may be adding lines to it.
    var context = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new Avalonia.Threading.AvaloniaSynchronizationContext());
    try
    {
        var log = Run("talk", view =>
        {
            if (!view.IsPromptActive) return;
            view.PromptInput = "Föhn wind, 12°C";
            view.SendPromptCommand.Execute(null);
        });
        Check(log.Contains("Line one\nWarning: line two\nThinking - ... \nThinking ... DONE!\nYour notes: \nAnswer: Föhn wind, 12°C\n"),
              "Show Windows line ends as single lines, the spinner in place, no color codes, and send answers as typed:\n" + log);
        var session = File.ReadAllText(Path.Combine(work, "talk", "session.log"));
        Check(session.Contains("[EXOTIC] Line one") && session.Contains("[EXOTIC] Warning: line two") && !session.Contains("Thinking -"),
              "The session log has what EXOTIC printed, without the spinner:\n" + session);

        Run("two-streams");
        var numbered = File.ReadLines(SessionLogService.CurrentLogPath)
            .Select(entry => entry.Split("[EXOTIC] ").Last()).ToHashSet();
        int Lines(string stream) => Enumerable.Range(0, 3000).Count(i => numbered.Contains($"{stream} {i}"));
        int output = Lines("stdout");
        int errors = Lines("stderr");
        Check(output == 3000 && errors == 3000, $"Concurrent output: {output} stdout and {errors} stderr lines of 3000 each");

        // EXOTIC prints two positions before its pixel question, and they end in CR LF like
        // every line. They have to reach the check that decides whether Auto prompts may answer.
        void AnswerYes(ResultsViewModel view)
        {
            if (!view.IsPromptActive) return;
            view.PromptInput = "y";
            view.SendPromptCommand.Execute(null);
        }
        log = Run("apart", AnswerYes, exotic: "4.3.1");
        Check(log.Contains("Answer: y\n"), "Auto prompts: with the positions far apart the pixel question is the user's:\n" + log);
        log = Run("close", exotic: "4.3.1");
        Check(log.Contains("Answer: n\n"), "Auto prompts: with the positions close together the pixel question is answered:\n" + log);
        log = Run("manual", AnswerYes);
        Check(log.Contains("Answer: y\n"), "Manual prompts: the pixel question is the user's, also with the positions close together:\n" + log);

        // #124: while EXOTIC runs, the form can get the next target (Read FITS Header for another folder). The run
        // keeps the values it started with, and puts EXOTIC's target position on the form only while it holds the run's target.
        {
            var rt = mainVm.EquipmentTarget; var ro = mainVm.Observation;
            void RunTarget() { rt.PlanetName = "WASP-43 b"; rt.PmRa = "3000"; rt.PmDec = "0"; rt.PixelScale = "1"; ro.SecondaryCode = "RUN1"; rt.TargetXY = "[445, 232]"; }
            void NextTarget() { rt.PlanetName = "Next b"; rt.PmRa = "0"; ro.SecondaryCode = "NEXT"; rt.TargetXY = "[10, 20]"; }
            Action<ResultsViewModel> Once(Action a) { var done = false; return _ => { if (!done) { done = true; a(); } }; }
            Action<ResultsViewModel> NextThenGoOn = view =>
            {
                if (!view.IsPromptActive) return;
                NextTarget();
                view.PromptInput = "";
                view.SendPromptCommand.Execute(null);
            };
            Action<ResultsViewModel> GoOn = view =>
            {
                if (!view.IsPromptActive) return;
                view.PromptInput = "";
                view.SendPromptCommand.Execute(null);
            };
            string[] moved = ["wait", "The pixel position of your target is [300, 200]"];

            RunTarget();
            Run("steps", GoOn, steps: moved);
            Check(rt.TargetXY == "[300, 200]", "The form still holds the run's target: EXOTIC's position goes onto it: " + rt.TargetXY);

            RunTarget();
            Run("steps", NextThenGoOn, steps: moved);
            Check(rt.TargetXY == "[10, 20]" && SessionLogService.ReadAll().Contains("EXOTIC's target position [300, 200] is not put on the form"),
                  "Another target was loaded: its Target X,Y stays: " + rt.TargetXY);

            // The FITS folder is being typed in: a blank or half-typed path is another folder, not a crash.
            foreach (var typed in new[] { " ", "C:\\a\0b" })
            {
                RunTarget();
                ro.FitsDir = Dir("run frames");
                Run("steps", view => { if (view.IsPromptActive) { ro.FitsDir = typed; GoOn(view); } }, steps: moved);
                Check(rt.TargetXY == "[445, 232]", $"FITS folder \"{typed}\" during the run: the form's Target X,Y stays: {rt.TargetXY}");
            }
            ro.FitsDir = "";

            // EXOTIC's two positions are 67 px apart, which the run's star's proper motion explains, and the next one's doesn't.
            RunTarget();
            Environment.SetEnvironmentVariable("TL_TEST_EXOTIC_RUN", "apart");
            try { log = Run("moved-apart", Once(NextTarget), exotic: "4.3.1"); }
            finally { Environment.SetEnvironmentVariable("TL_TEST_EXOTIC_RUN", null); }
            Check(log.Contains("Answer: n\n"), "The pixel question is decided with the run's proper motion:\n" + log);

            RunTarget();
            log = Run("steps", Once(NextTarget), steps: ["ask Please enter the Secondary Observer Codes: "]);
            Check(log.Contains("Answer: RUN1\n"), "The run's secondary observer code is sent:\n" + log);
            RunTarget();
            rt.PlanetName = ""; rt.PmRa = ""; rt.PixelScale = ""; ro.SecondaryCode = ""; rt.TargetXY = "[445, 232]";
        }

        foreach (var (what, cause) in new[] { ("pool", "concurrent.futures.process.BrokenProcessPool: A process ended abruptly"), ("memory", "MemoryError"),
                                              ("stop", "Error: every comparison star was rejected.") })
        {
            log = Run(what);
            Check(log.Contains("Likely cause: " + cause + "\n") || log.Contains("Likely cause (from EXOTIC's own run log): " + cause + "\n"),
                  $"{what}: name what stopped EXOTIC:\n" + log);
        }
        log = Run("crash-4.3.1", exotic: "4.3.1");
        Check(log.Contains("Likely cause: ValueError: cannot reshape array of size 161280 into shape (500,650)\n"), "4.3.1: name what stopped EXOTIC:\n" + log);
        log = Run("stop-4.3.1", exotic: "4.3.1");
        Check(log.Contains("exotic.log") && !log.Contains("Likely cause"), "What numba writes isn't the cause:\n" + log);

        var read = vmType.GetMethod("TryReadLastErrorFromLog", BindingFlags.Static | BindingFlags.NonPublic)!;
        string? Cause(params string[] lines)
        {
            var path = Path.Combine(work, "test.log");
            File.WriteAllLines(path, lines);
            return (string?)read.Invoke(null, [path]);
        }
        const string trace = "Traceback (most recent call last):";
        Check(Cause(trace, "One", trace, "  file", "Two") == "Two", "The last traceback");
        Check(Cause("[12:34] Error: stopped", "  here", "INFO:module:next") == "Error: stopped here", "Keep just the message and its continuation");
        Check(Run("both", exotic: "4.3.1").Contains("Likely cause: ValueError: from stderr"), "Stable prefers the traceback on stderr");
        Check(Run("both").Contains("Likely cause: ValueError: from log"), "The pre-release prefers the run log");
        Check(Run("crash-4.3.1").Contains("Likely cause: ValueError: cannot reshape"), "Pre-release falls back to stderr");
        Check(Run("log-only", exotic: "4.3.1").Contains("Likely cause: Error: from log"), "Stable falls back to exotic.log");
        Check(Run("no-result", exotic: "4.3.1").Contains("Likely cause (from EXOTIC's own run log): Error: from log"),
              "Stable without a result prefers the log on exit zero");
        Check(Run("late", exotic: "4.3.1").Contains("Likely cause: ValueError: late"), "Read stderr to its end after stdout closes");
        config.NonInteractiveRun = true;
        Check(!Run("switches", exotic: "4.3.1").Contains("--non-interactive-run") && Run("switches").Contains("--non-interactive-run"), "Advanced switches on the pre-release only");
        config.MultiprocessTransformations = 10;
        log = Run("switches");
        Check(log.Contains("with Advanced switches: --non-interactive-run --multiprocess-transformations 10\n"), "The log names the Advanced switches a run had:\n" + log);
        Check(!Run("switches", exotic: "4.3.1").Contains("with Advanced switches"), "Stable gets none, and the log names none");
        config.MultiprocessTransformations = null;
        config.NonInteractiveRun = false;
        var seen = Path.Combine(work, "idle", "idle.json.seen");
        log = Run("idle", view =>
        {
            if (view.GetLogText().Contains("Idle spinner") && !File.Exists(seen)) File.WriteAllText(seen, "");
        });
        Check(File.Exists(seen) && log.Contains("Idle spinner\n") && !log.Contains('\x1b') && !File.ReadAllText(SessionLogService.CurrentLogPath).Contains("Idle spinner"), "Show the idle spinner without logging it");
        Check(Run("last").Contains("Last spinner") && !File.ReadAllText(SessionLogService.CurrentLogPath).Contains("Last spinner"), "A spinner at EOF stays out of the session log");
        vmType.GetField("_isAutomationRunning", fields)!.SetValue(mainVm, true);
        log = Run("folders", view =>
        {
            if (!view.IsPromptActive) return;
            view.PromptInput = "replacement";
            view.SendPromptCommand.Execute(null);
        });
        vmType.GetField("_isAutomationRunning", fields)!.SetValue(mainVm, false);
        foreach (var kind in new[] { "Darks", "Flats", "Bias" })
            Check(log.Contains($"Answer for {kind}: replacement"), $"{kind} asks for a replacement during automation: {log}");

        Run("damaged-image");
        Check(dialogs.Count == 0, "A damaged image is not a limb-darkening cache problem");
        Run("damaged-cache");
        Check(dialogs.SequenceEqual(["Limb-Darkening Cache Corrupted"]), "A damaged limb-darkening file is: " + string.Join(", ", dialogs));

        int worker = 0;
        System.Diagnostics.Process? launcher = null;
        log = Run("workers", view =>
        {
            if (worker != 0 || System.Text.RegularExpressions.Regex.Match(view.GetLogText(), @"worker (\d+)") is not { Success: true } m) return;
            worker = int.Parse(m.Groups[1].Value);
            var process = (System.Diagnostics.Process)vmType.GetField("_exoticProcess", fields)!.GetValue(mainVm)!;
            launcher = System.Diagnostics.Process.GetProcessById(process.Id);
            Cancel();
        });
        using (launcher) Check(launcher?.HasExited == true, "Cancel waits for the EXOTIC launcher to exit");
        Check(log.Contains("EXOTIC run cancelled.") && !log.Contains("exited with code"), "Cancel is reported as cancelled:\n" + log);
        bool Alive()
        {
            try { using var p = System.Diagnostics.Process.GetProcessById(worker); return !p.HasExited; }
            // gone; or Windows has given its number to a program that this one may not look at
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        }
        for (int i = 0; i < 50 && Alive(); i++) Thread.Sleep(100);
        Check(!Alive(), "Cancel ends EXOTIC's worker processes too");

        // Neither ldtk's FTP server nor the first mirror answers. TransitLab gets the models from the second one and
        // starts EXOTIC again, all as one run; Cancel ends it at any point, and leaves no half of a file for ldtk.
        var ldtk = Environment.GetEnvironmentVariable("LDTK_ROOT")!; var savedList = Path.Combine(ldtk, "server_file_list_vis-lowres.pkl");
        void NoLdtkFiles() { if (Directory.Exists(ldtk)) Directory.Delete(ldtk, true); }
        string[] Models()
        {
            var folder = Path.Combine(ldtk, "cache_vis-lowres");
            return Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : [];
        }
        bool WholeList() => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(savedList))!.Sum(z => z.Value.Length) == 7260;
        mainVm.EquipmentTarget.Teff = "4400"; mainVm.EquipmentTarget.Logg = "4.646"; mainVm.EquipmentTarget.Metallicity = "-0.05";
        NoLdtkFiles();
        Finish(ExoticInstallService.CompleteLdtkServerFileListAsync(self));
        Check(!File.Exists(savedList), "A missing list is left for ldtk to create");
        var outside = ExoticInstallService.FetchLdtkFilesForTargetAsync(self, 50000, 1, 0, 0, -4, 0);
        Check(outside.Exception?.InnerException?.Message == "The PHOENIX grid has no limb-darkening models for this star.", "No models for this star");
        bool fetching = false;
        bool running = true; int toFirst = 0;
        CannedWeb Mirrors() => new CannedWeb(url =>
        {
            running &= mainVm.IsExoticRunning;
            fetching |= mainVm.ExoticStatusText == "Fetching limb-darkening data…" && mainVm.Results.ExoticStatusText == mainVm.ExoticStatusText;
            if (url.Contains("nextastro")) return "a model";
            toFirst++;
            return null;
        }).InPlaceOf(typeof(ExoticInstallService));
        Mirrors();
        log = Run("no-ftp");
        Check(log.Contains("Limb darkening done\n") && !log.Contains("incomplete") && Models().Length > 0 && Models().All(f => f.EndsWith(".fits") && File.ReadAllText(f) == "a model") && WholeList(), $"The second mirror's {Models().Length} models and the whole list:\n{log}");
        Check(running && toFirst < 10, $"It is one run ({running}), and doesn't try the first mirror for each file ({toFirst} times)");
        Check(fetching, "Both status lines say the models are being fetched");
        NoLdtkFiles();
        Directory.CreateDirectory(ldtk);
        File.WriteAllText(savedList + ".fail", "");
        Mirrors();
        Run("no-ftp");
        Check(!File.Exists(savedList) && Models().Length > 0 && SessionLogService.ReadAll().Contains("Could not complete ldtk's file list."),
              "Report a missing list after the HTTPS download");
        NoLdtkFiles();
        Mirrors();
        Run("twice");
        Check(File.ReadAllText(Path.Combine(work, "twice", "twice.json.tries")) == "xx", "One retry even if the mirror fails again");

        // #124: a 6000 K star was loaded while EXOTIC ran. The models are the run's 4400 K star's.
        NoLdtkFiles();
        Mirrors();
        var swapped = false;
        log = Run("no-ftp", _ => { if (!swapped) { swapped = true; mainVm.EquipmentTarget.Teff = "6000"; } });
        mainVm.EquipmentTarget.Teff = "4400";
        var fetched = Models().Select(Path.GetFileName).ToArray();
        Check(log.Contains("Limb darkening done\n") && fetched.Length > 0 && fetched.All(f => f!.StartsWith("lte04")),
              $"The retry fetches the models of the run's star: {string.Join(", ", fetched.Take(3))}\n{log}");

        // A different version on a second probe must not replace the runtime that started the run.
        NoLdtkFiles();
        Environment.SetEnvironmentVariable("TL_TEST_EXOTIC_VERSION", "4.3.1");
        Mirrors();
        Run("no-ftp");
        Check(mainVm.Results.ExoticVersion == "EXOTIC 4.3.2.dev266", "The retry keeps the same runtime");
        NoLdtkFiles();
        Mirrors().Halfway = Cancel;
        log = Run("no-ftp");
        Check(log.Contains("EXOTIC run cancelled.") && !log.Contains("Retrying") && Models().Length == 0, $"Cancelled while it gets the models, with {Models().Length} left:\n{log}");

        // A run that got past a network problem by itself needs no second one.
        log = Run("steps", steps: ["  File \"C:\\env\\Lib\\site-packages\\ldtk\\client.py\", line 1, in __init__", "TimeoutError: timed out", "Now from a mirror"]);
        Check(log.Contains("Now from a mirror") && !log.Contains("Fetching"), "It succeeded:\n" + log);

        // Type the decimal sign the PC does not use. The fallback must select the same grid.
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            var target = mainVm.EquipmentTarget;
            foreach (var pc in new[] { "en-US", "de-DE", "fr-FR" })
            {
                System.Globalization.CultureInfo.CurrentCulture = new(pc);
                string Typed(string number) => pc == "en-US" ? number.Replace('.', ',') : number;
                foreach (bool plus in new[] { true, false })
                {
                    target.Teff = Typed("4400.5"); target.Logg = Typed("4.646"); target.Metallicity = Typed("-0.2");
                    target.TeffPlus = target.TeffMinus = target.LoggPlus = target.LoggMinus = target.MetallicityPlus = target.MetallicityMinus = "";
                    if (plus) { target.TeffPlus = Typed("60.5"); target.LoggPlus = Typed("0.2"); target.MetallicityPlus = Typed("0.15"); }
                    else { target.TeffMinus = Typed("60.5"); target.LoggMinus = Typed("0.2"); target.MetallicityMinus = Typed("0.15"); }
                    var needed = ExoticInstallService.ComputeNeededLdtkFiles(4400.5, 60.5, 4.646, 0.2, -0.2, 0.15);
                    var expected = ExoticInstallService.LdtkFilesOnServer(needed, LdtkServerFiles.All).Values
                        .SelectMany(files => files.Select(f => f.Name)).ToHashSet();
                    var requested = new System.Collections.Concurrent.ConcurrentBag<string>();
                    new CannedWeb(url => { requested.Add(Path.GetFileName(url)); return "a model"; }).InPlaceOf(typeof(ExoticInstallService));
                    NoLdtkFiles();
                    Run("no-ftp");
                    Check(expected.SetEquals(requested), $"{pc} with the other decimal sign, plus={plus}: {requested.Count} models, expected {expected.Count}");
                }
            }
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }

        // TransitLab 2 saved lists with one star's files. The next run gets the whole list, and
        // later ones leave it alone.
        NoLdtkFiles(); Directory.CreateDirectory(ldtk); File.WriteAllText(savedList, "{}");
        log = Run("steps");
        Check(log.Contains("list of limb-darkening files is incomplete") && WholeList(), "Complete a short list:\n" + log);
        Check(!log.Contains("Could not complete"), "Check the new length after repairing a short list");
        Check(!Run("steps").Contains("incomplete"), "The whole list is whole");
        File.WriteAllText(Path.Combine(ldtk, "notes.txt"), "");
        Directory.CreateDirectory(Path.Combine(ldtk, "cache_vis-lowres", "Z-1.0"));
        Finish(ExoticInstallService.ClearLdtkCacheAsync());
        Run("steps");
        Check(Directory.GetFileSystemEntries(ldtk).Select(Path.GetFileName).SequenceEqual(["notes.txt"]), "Clearing the cache takes ldtk's files only, and without a list ldtk makes its own");

        NoLdtkFiles();
        Directory.CreateDirectory(ldtk);
        File.WriteAllText(savedList, "{}");
        File.WriteAllText(savedList + ".fail", "");
        Check(Run("steps").Contains("Could not complete ldtk's file list."), "Report an unsuccessful list repair");
        File.Delete(savedList + ".fail");
        File.WriteAllText(savedList + ".remove", "");
        Check(Run("steps").Contains("Could not complete ldtk's file list.") && !File.Exists(savedList), "Report a list that disappeared during repair");
        File.Delete(savedList + ".remove");
        File.WriteAllText(savedList, "{}");
        File.WriteAllText(savedList + ".wait", "");
        bool cancelled = false;
        try
        {
            log = Run("steps", _ =>
            {
                if (cancelled || !File.Exists(savedList + ".started")) return;
                cancelled = true;
                Cancel();
            }, steps: ["EXOTIC started"]);
            Check(cancelled && log.Contains("EXOTIC run cancelled.") && !log.Contains("EXOTIC started") && !File.Exists(savedList + ".done"), "Cancel the list repair before launch");
        }
        finally
        {
            File.Delete(savedList + ".wait");
            if (File.Exists(savedList + ".started"))
                Check(SpinWait.SpinUntil(() => File.Exists(savedList + ".done"), TimeSpan.FromSeconds(10)), "The list writer finished");
        }

        NoLdtkFiles();

        // Field Scan calibrates with one run's masters: the last pre-release run with a result.
        var lights = Dir("lights"); var masters = Path.Combine(lights, "_exotic_masters");
        var earlier = Path.Combine(lights, "_exotic_masters - earlier runs");
        string Writes(string master) => "write " + Path.Combine(lights, master);
        string Kept() => string.Join(" ", Directory.GetFiles(masters).Select(Path.GetFileName).Order());
        var saved = Dir("save"); var ready = Path.Combine(Dir("flats"), "MasterFlat.fits"); File.WriteAllText(ready, "");
        var result = Path.Combine(Dir("steps"), "FinalParams_1.json");
        WriteFits(Path.Combine(saved, "MasterFlat.fits"));
        var calibrate = typeof(FieldScanService).GetMethod("LoadCalibration", BindingFlags.NonPublic | BindingFlags.Static)!;
        string Calibration(string lightsDir, string? saveDir = null)
        {
            object?[] call = [new FieldScanService.Options(lightsDir, saveDir ?? saved, [], 0, 0), Header(), "light_1.fits", 4, 4, null, null];
            calibrate.Invoke(null, call);
            return $"{call[5]}{call[6]}";
        }

        // Until a run leaves a kept set, take the first folder's masters without mixing in later ones.
        var noSaved = Dir("no saved masters");
        foreach (bool cancel in new[] { false, true })
        {
            var folder = Dir(cancel ? "cancelled" : "failed");
            mainVm.Observation.FitsDir = folder;
            bool stopped = false;
            log = Run("steps", view =>
            {
                if (!cancel || stopped || !view.IsPromptActive) return;
                stopped = true;
                Cancel();
            }, steps: ["fits " + Path.Combine(folder, "MasterDark.fits"), cancel ? "wait" : "exit 1"]);
            Check(log.Contains(cancel ? "EXOTIC run cancelled." : "exited with code 1") &&
                  File.Exists(Path.Combine(folder, "_exotic_masters - earlier runs", "MasterDark.fits")) &&
                  !Directory.Exists(Path.Combine(folder, "_exotic_masters")) && Calibration(folder) == "EXOTIC's master flat from save",
                  $"First run {(cancel ? "cancelled" : "failed")}: {Calibration(folder)}");
            Check(Calibration(folder, noSaved) == "EXOTIC's master dark from _exotic_masters - earlier runs",
                  $"The first {(cancel ? "cancelled" : "failed")} run left a usable dark: {Calibration(folder, noSaved)}");
            var bias = Path.Combine(folder, "MasterBias.fits");
            Run("steps", exotic: "4.3.1", steps: ["write " + result, "fits " + bias]);
            Check(!File.Exists(bias) && File.Exists(Path.Combine(folder, "_exotic_masters - earlier runs", "MasterBias.fits")),
                  "A master left by 4.3.1 moves out of the lights before another run");
            Check(Calibration(folder) == "EXOTIC's master flat from save", $"Stable after {folder}: {Calibration(folder)}");
            WriteFits(Path.Combine(folder, "MasterBias.fits"));
            Check(Calibration(folder, noSaved) == $"EXOTIC's master bias from {Path.GetFileName(folder)}", "Lights before earlier runs");
            Check(Calibration(folder) == "EXOTIC's master flat from save", "Save Plots before Lights");
            File.Delete(result);
        }

        var empty = Dir("no masters");
        mainVm.Observation.FitsDir = empty;
        Run("steps", steps: ["write " + result]);
        Check(Directory.Exists(Path.Combine(empty, "_exotic_masters")) && Calibration(empty).StartsWith("No calibration found."),
              "A first result without masters rules out the older flat in Save Plots");
        File.Delete(result);

        mainVm.Observation.FitsDir = lights;
        File.WriteAllText(Path.Combine(lights, "light_1.fits"), ""); File.WriteAllText(Path.Combine(lights, "MasterBias.fits"), "");
        log = Run("steps", steps: ["list " + lights, "exit 1"]);
        Check(log.Contains("In the folder: light_1.fits.") && !Directory.Exists(masters) && File.Exists(Path.Combine(earlier, "MasterBias.fits")),
              $"Move the stray bias aside before EXOTIC sees the lights:\n{log}");
        foreach (var file in new[] { "AAVSO_target.txt", "FinalLightCurve_target.png" })
        {
            var only = Path.Combine(Dir("steps"), file);
            Run("steps", steps: ["write " + only, Writes("MasterDark.fits"), Writes("MasterFlat.fits")]);
            Check(Directory.Exists(masters) && Kept() == "MasterDark.fits MasterFlat.fits", $"A result with only {file} keeps this run's masters");
            File.Delete(only);
            File.Delete(Path.Combine(earlier, "MasterBias.fits"));
            File.WriteAllText(Path.Combine(lights, "MasterBias.fits"), "");
            Run("steps", exotic: "4.3.1", steps: ["exit 1"]);
            Check(Kept() == "MasterDark.fits MasterFlat.fits" && File.Exists(Path.Combine(earlier, "MasterBias.fits")),
                  "A stray bias before a failed stable run leaves the kept dark and flat alone");
            File.Delete(Path.Combine(masters, "MasterFlat.fits"));
        }
        foreach (var (what, exotic, kept, steps) in new[]
        {
            ("with darks and flats", "4.3.2.dev266", "MasterDark.fits MasterFlat.fits", new[] { Writes("MasterDark.fits"), Writes("MasterFlat.fits") }),
            ("without flats",        "4.3.2.dev266", "MasterDark.fits",                 [Writes("MasterDark.fits")]),
            ("that stopped",         "4.3.2.dev266", "MasterDark.fits",                 [Writes("MasterFlat.fits"), "exit 1"]),
            ("of 4.3.1",             "4.3.1",        "MasterDark.fits",                 []),
            ("with a ready flat",    "4.3.2.dev266", "MasterDark.fits MasterFlat.fits", [Writes("MasterDark.fits"), $"[12:00] Using existing master flat from {ready}; raw calibration frames will not be rebuilt."]),
            ("with the kept dark",   "4.3.2.dev266", "MasterDark.fits",                 [$"[12:00] Using existing master dark from {Path.Combine(masters, "MasterDark.fits")}; raw calibration frames will not be rebuilt."]),
        })
        {
            mainVm.Observation.FitsDir = lights;
            Run("steps", _ => mainVm.Observation.FitsDir = saved, exotic, ["write " + result, .. steps]);   // the user goes on to the next night
            Check(Kept() == kept && Directory.GetFiles(lights).Length == 1 && File.Exists(ready), $"Masters after a run {what}: {Kept()}; the lights folder: {string.Join(" ", Directory.GetFiles(lights))}");
        }

        mainVm.Observation.FitsDir = lights;
        File.WriteAllText(Path.Combine(masters, "MasterDark.fits"), "previous dark");
        Run("steps", steps: ["write " + result, Writes("MasterDark.fits")]);
        var previous = Path.Combine(earlier, "MasterDark.fits");
        Check(File.Exists(previous) && File.ReadAllText(previous) == "previous dark", "The replaced dark goes to the earlier runs folder");
        File.Delete(result);
        var earlierFlat = Path.Combine(earlier, "MasterFlat.fits");
        File.Delete(earlierFlat);
        log = Run("steps", steps: [Writes("MasterFlat.fits")]);
        Check(log.Contains("produced no report") && Kept() == "MasterDark.fits" && File.Exists(earlierFlat),
              "An exit without a result keeps the previous set and moves the new flat aside");
        var earlierBias = Path.Combine(earlier, "MasterBias.fits");
        File.Delete(earlierBias);
        var stage = vmType.GetField("_exoticDebayerPlan", fields)!;
        stage.SetValue(mainVm, new ExoticDebayerService.Plan(Dir("staged"), lights, null, null, null, "RGGB"));
        try { Run("steps", steps: ["write " + result, Writes("MasterBias.fits")]); }
        finally { stage.SetValue(mainVm, null); }
        Check(Kept() == "MasterDark.fits", "Staged raw masters don't fit the lights");
        Check(!File.Exists(Path.Combine(lights, "MasterBias.fits")) && File.Exists(earlierBias),
              "A staged run's bias moves out of the lights before another run");
        var compressed = ready + ".fz";
        File.WriteAllText(compressed, "");
        Run("steps", steps: ["write " + result, $"Using existing master flat from {compressed}; raw calibration frames will not be rebuilt."]);
        Check(Kept() == "MasterFlat.fits.fz" && File.Exists(compressed), "Keep a copy of a compressed ready-made master");
        var stray = Path.Combine(lights, "MasterBias.fits");
        WriteFits(stray);
        Finish((Task)launch.Invoke(mainVm, [Path.Combine(Dir("report"), "report.json"), false, "-pre", new ExoticRuntime(self, null, "4.3.2.dev266")])!,
               what: "Report refit", run: mainVm);
        Check(File.Exists(stray) && Kept() == "MasterFlat.fits.fz", "A report refit leaves the lights and kept masters alone");
        File.Delete(stray);

        foreach (var file in Directory.GetFiles(masters)) File.Delete(file);
        WriteFits(stray);
        WriteFits(Path.Combine(earlier, "MasterFlat.fits"));
        Check(Calibration(lights).StartsWith("No calibration found."), "An empty kept set rules out Save Plots, Lights and earlier runs");
        WriteFits(Path.Combine(masters, "mAsTeRdArK.fits.fz"));
        Check(Calibration(lights) == "EXOTIC's master dark from _exotic_masters", Calibration(lights));
        Check(Calibration(Dir("other lights")) == "EXOTIC's master flat from save", Calibration(Dir("other lights")));
        Check(Calibration(lights, noSaved) == "EXOTIC's master dark from _exotic_masters", "Loose and earlier masters cannot join the kept set");
        var same = Dir("same folder");
        WriteFits(Path.Combine(same, "MasterBias.fits"));
        Check(Calibration(same, noSaved) == "EXOTIC's master bias from same folder", "Use a master supplied among the lights");
        Check(Calibration(same, same) == "EXOTIC's master bias from same folder", "Save Plots can be the Lights folder");
        File.Delete(stray);

        var prompt = mainVm.Results.RequestPromptAsync("Your answer: ");
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Check(mainVm.Results.IsPromptActive, "A manual question is pending");
        Cancel();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Check(!mainVm.Results.IsPromptActive, "Cancel releases the pending question");
        Finish(prompt);

        // Closing TransitLab during a run, or during the import of a report, ends EXOTIC and leaves the user's folders
        // and frames as they were. From the click on, nothing else starts EXOTIC or takes its files away.
        var asked = new List<string>(); var goOn = false;
        mainVm.ShowInfoFunc = (title, _) => { asked.Add(title); return Task.CompletedTask; };
        mainVm.ShowConfirmFunc = (title, _) => { asked.Add(title); return Task.FromResult(goOn && title == "Excluded Frames"); };
        var frames = new FrameAnalysisViewModel(); var excluded = Path.Combine(lights, "light_2.fits");
        File.WriteAllText(excluded, "");
        frames.Frames.Add(new TransitLab.Models.FrameEntry { Path = excluded, Filename = "light_2.fits", IsExcluded = true });
        foreach (var (property, value) in new (string, object)[] { ("FrameAnalysis", frames), ("MObs", new MObsViewModel()), ("Automation", new AutomationViewModel()),
                                                                   ("RecentSessions", new System.Collections.ObjectModel.ObservableCollection<SessionRecord>()) })
            vmType.GetField($"<{property}>k__BackingField", fields)!.SetValue(mainVm, value);
        var report = Path.Combine(Dir("a report"), "AAVSO_WASP-43b.txt");
        File.WriteAllLines(report, ["#TYPE=EXOPLANET", "#EXOPLANET_NAME=WASP-43 b", "#STAR_NAME=WASP-43", "#FILTER=V", "#OBSLAT=+31.68", "#OBSLON=-110.88", "#OBSELEV=1268.0",
            "#PRIORS-XC={\"Period\":{\"value\":\"0.813\"},\"Rp/R*\":{\"value\":\"0.159\"},\"a/R*\":{\"value\":\"4.867\"},\"inc\":{\"value\":\"82.11\"},\"ecc\":{\"value\":\"0.0\"}}",
            "#RESULTS-XC={\"Tc\":{\"value\":\"2461389.94992\"}}"]);
        mainVm.OpenAavsoFilePickerFunc = _ => Task.FromResult<string?>(report);
        new CannedWeb(_ => """[{"pl_name":"WASP-43 b","pl_orbper":0.8135,"pl_tranmid":2457650.409087}]""").InPlaceOf(typeof(NeaService));
        config.PythonExePath = self;
        Environment.SetEnvironmentVariable("TL_TEST_EXOTIC_VERSION", "4.3.2.dev266+g139833d6b.d20261223");
        var ob = mainVm.Observation; var et = mainVm.EquipmentTarget;
        ob.FitsDir = lights; ob.SaveDir = saved; ob.ObsDate = "23-December-2026"; ob.Latitude = "+31.68"; ob.Longitude = "-110.88";
        et.PlanetName = "WASP-43 b"; et.HostStarName = "WASP-43"; et.TargetRa = "154.9"; et.TargetDec = "-9.8"; et.OrbitalPeriod = "0.8135"; et.MidTransitTime = "2457650.409"; et.RpRs = "0.159"; et.ARs = "4.867"; et.Inclination = "82.11";
        et.CameraType = "CCD"; et.Binning = "1x1"; et.Filter = "V"; et.FilterMin = "502.8"; et.FilterMax = "586.8"; et.PixelScale = "5.2"; et.TargetXY = "[445, 232]"; et.CompXY = "[[1, 2]]";
        Environment.SetEnvironmentVariable("TL_TEST_EXOTIC_RUN", "steps");   // the inits file as it is: nothing in it is a step
        Finish(mainVm.SaveAndRunCommand.ExecuteAsync(null), what: "Decline excluded frames", run: mainVm);
        Check(asked is ["Excluded Frames"] && ob.SaveDir == saved, $"Called off when asked about the excluded frame: {string.Join(", ", asked)}; {ob.SaveDir}");
        goOn = true;
        Finish(mainVm.SaveAndRunCommand.ExecuteAsync(null), () => { if (ob.SaveDir != saved) ob.SaveDir = lights; }, "Load another night", mainVm);
        Check(ob.SaveDir == lights, "A night loaded during the run keeps its own folder: " + ob.SaveDir);
        Check(frames.ScanStatus.StartsWith("✓  Excluded files restored to"), "Say that excluded frames are back: " + frames.ScanStatus);
        ob.SaveDir = saved;
        Environment.SetEnvironmentVariable("TL_TEST_EXOTIC_RUN", "workers");
        foreach (var (what, command, runs) in new (string, CommunityToolkit.Mvvm.Input.IAsyncRelayCommand, string)[]
                 { ("Save & Run", mainVm.SaveAndRunCommand, saved), ("Import AAVSO Report", mainVm.ImportAavsoReportCommand, Path.GetDirectoryName(report)!) })
        {
            var view = new ResultsViewModel();
            vmType.GetField("<Results>k__BackingField", fields)!.SetValue(mainVm, view);
            worker = 0; var during = "";
            asked.Clear(); dialogs.Clear();
            mainVm.ShowErrorFunc = (title, text) => { dialogs.Add($"{title}: {text}"); return Task.CompletedTask; };
            bool blocked = true;
            et.StellarVariabilityOnly = true;   // the run's; the next target loaded meanwhile has it off (#124)
            var run = command.ExecuteAsync(null);
            Check(!mainVm.IsExoticRunning, $"{what}: EXOTIC isn't running yet");
            Finish(mainVm.ClearLdtkCacheCommand.ExecuteAsync(null));
            Check(asked is ["EXOTIC Is Running", ..], $"{what}: the cache has to wait from the click on: {string.Join(", ", asked)}");
            Finish(run, () =>
            {
                if (worker != 0 || System.Text.RegularExpressions.Regex.Match(view.GetLogText(), @"worker (\d+)") is not { Success: true } m) return;
                worker = int.Parse(m.Groups[1].Value);
                during = $"{Path.GetDirectoryName(ob.SaveDir)}, {File.Exists(excluded)}";
                et.StellarVariabilityOnly = false;
                File.WriteAllText(Path.Combine(ob.SaveDir, "Stellar_Variability_DifferentialMagnitude.png"), "");
                if (what == "Save & Run")
                {
                    mainVm.IsPrereleaseActive = true;
                    int starts = 0;
                    // Stop an unexpected second launch before it can start another worker.
                    mainVm.SelectTabFunc = tab =>
                    {
                        if (tab != 3) return;
                        starts++;
                        throw new InvalidOperationException("Second launch");
                    };
                    var second = mainVm.SaveAndRunCommand.ExecuteAsync(null);
                    var quick = mainVm.QuickLookCommand.ExecuteAsync(null);
                    blocked = second.IsCompletedSuccessfully && quick.IsCompletedSuccessfully && starts == 0;
                    mainVm.SelectTabFunc = null;
                }
                bool logged = false;
                void RecordClose(string line) { if (line.Contains("TransitLab closed during an EXOTIC run")) logged = true; }
                SessionLogService.LineWritten += RecordClose;
                try { mainVm.SaveOnExit(); }
                finally { SessionLogService.LineWritten -= RecordClose; }
                Check(ob.SaveDir == saved && File.Exists(excluded), $"{what}: SaveOnExit itself restores the folder and frames");
                Check(vmType.GetField("_activeExclSession", fields)!.GetValue(mainVm) is null, "No excluded frames still set aside");
                Check(vmType.GetField("_saveDirs", fields)!.GetValue(mainVm) is null, "No temporary Save Plots folder");
                Check(logged, "Log the interrupted run");
                Check(SpinWait.SpinUntil(() => !Alive(), TimeSpan.FromSeconds(5)), $"{what}: closing ends EXOTIC");
            }, $"{what}: closing during a run", mainVm);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();   // the results are shown after the run
            et.StellarVariabilityOnly = false;
            Check(view.ImageFile.Contains("Stellar_Variability_DifferentialMagnitude"), $"{what}: a variability-only run's differential plot: {view.ImageFile}");
            Check(blocked, "No second launch while EXOTIC runs");
            Check(during == $"{runs}, {what[0] == 'I'}", $"{what}: during the run its own folder, and no excluded frame: {during} {string.Join(", ", dialogs)}\n{view.GetLogText()}");
            Check(ob.SaveDir == saved && config.LastUi.SaveDir == saved && File.Exists(excluded), $"{what}: afterwards the user's: {ob.SaveDir}, saved as {config.LastUi.SaveDir}, the excluded frame: {File.Exists(excluded)}");
        }
        Environment.SetEnvironmentVariable("TL_TEST_EXOTIC_RUN", null);

        mainVm.OpenAavsoFilePickerFunc = _ => { asked.Add("which report"); return Task.FromResult<string?>(null); };
        mainVm.ShowConfirmFunc = (_, _) => { asked.Add("clear"); return Task.FromResult(false); };
        foreach (var isRunning in new[] { true, false })
        {
            asked.Clear();
            vmType.GetField("isExoticRunning", fields)!.SetValue(mainVm, isRunning);
            Finish(mainVm.ImportAavsoReportCommand.ExecuteAsync(null));
            Finish(mainVm.ClearLdtkCacheCommand.ExecuteAsync(null));
            Check(asked.SequenceEqual(isRunning ? ["EXOTIC Is Running", "EXOTIC Is Running"] : ["which report", "clear"]), $"Import a report and clear the cache {(isRunning ? "during" : "without")} a run: {string.Join(", ", asked)}");
        }
        sessionLog.SetValue(null, Path.Combine(work, "idle-exit.log"));
        mainVm.SaveOnExit();
        Check(!SessionLogService.ReadAll().Contains("closed during an EXOTIC run"), "An idle close interrupts no run");
        passed = true;
    }
    finally
    {
        SynchronizationContext.SetSynchronizationContext(context);
        sessionLog.SetValue(null, "");
        try { Directory.Delete(work, true); }
        catch (IOException) when (!passed) { }   // a worker holding a file mustn't hide the failed check
    }
    Console.WriteLine("EXOTIC run handling checks passed.");
}

// "Debayer color-camera frames with: EXOTIC" — staging, fallback and inits (temp dirs only).
static void WriteFits(string path, params (string Key, string Value)[] extra)
{
    var cards = new List<string> { "SIMPLE  =                    T", "BITPIX  =                   16",
                                   "NAXIS   =                    2", "NAXIS1  =                    4", "NAXIS2  =                    4" };
    cards.AddRange(extra.Select(c => $"{c.Key,-8}= {c.Value,20}"));
    cards.Add("END");
    var header = string.Concat(cards.Select(c => c.PadRight(80)));
    header = header.PadRight((header.Length + 2879) / 2880 * 2880);
    var data = new byte[2880];
    for (int i = 0; i < 32; i++) data[i] = (byte)(i + 1);   // recognisable raw pixels
    File.WriteAllBytes(path, System.Text.Encoding.ASCII.GetBytes(header).Concat(data).ToArray());
}
var dbRoot = Path.Combine(Path.GetTempPath(), "tl-debayer-test-" + Guid.NewGuid().ToString("N"));
try
{
    string MakeSet(string name, string pattern, bool wcs, params string[] files)
    {
        var raw = Path.Combine(dbRoot, name); var deb = Path.Combine(raw, "Debayered");
        Directory.CreateDirectory(deb);
        foreach (var f in files)
        {
            WriteFits(Path.Combine(raw, f), ("BAYERPAT", $"'{pattern}'"));
            if (wcs) WriteFits(Path.Combine(deb, f), ("CTYPE1", "'RA---TAN'"), ("CTYPE2", "'DEC--TAN'"), ("CRVAL1", "10.5"), ("CRVAL2", "20.5"));
            else     WriteFits(Path.Combine(deb, f));
        }
        return deb;
    }
    var lightsDeb = MakeSet("Lights", "RGGB", true, "a.fits", "b.fits", "c.fits");
    WriteFits(Path.Combine(lightsDeb, "MasterDark.fits"));   // EXOTIC pre-release leaves masters here
    var darksDeb  = MakeSet("Darks", "RGGB", false, "d1.fits");
    var flatsDeb  = MakeSet("Flats", "GBRG", false, "f1.fits");

    var (plan, why) = await ExoticDebayerService.PrepareAsync(lightsDeb, darksDeb, "", "", new[] { Path.Combine(lightsDeb, "b.fits") });
    Check(plan is not null, "Plan EXOTIC debayer for matching raw lights/darks: " + why);
    Check(plan!.Pattern == "RGGB" && plan.RawDarksDir == Path.Combine(dbRoot, "Darks") && plan.RawFlatsDir is null, "Plan maps calibration folders to raw");
    var staged = Directory.GetFiles(plan.StagedLightsDir).Select(Path.GetFileName).OrderBy(n => n).ToArray();
    Check(staged.SequenceEqual(new[] { "a.fits", "c.fits" }), "Stage only non-excluded lights");
    var stagedHdr = FitsHeaderService.Read(Path.Combine(plan.StagedLightsDir, "a.fits"));
    Check(stagedHdr.Get("CTYPE1").Contains("RA---TAN") && stagedHdr.Get("BAYERPAT").Contains("RGGB"), "Staged light = raw header + WCS");
    var stagedBytes = File.ReadAllBytes(Path.Combine(plan.StagedLightsDir, "a.fits"));
    var rawBytes    = File.ReadAllBytes(Path.Combine(dbRoot, "Lights", "a.fits"));
    Check(stagedBytes.AsSpan(stagedBytes.Length - 2880).SequenceEqual(rawBytes.AsSpan(rawBytes.Length - 2880)), "Staged pixels are the raw pixels");
    Check(!FitsHeaderService.Read(Path.Combine(dbRoot, "Lights", "a.fits")).Get("CTYPE1").Contains("RA"), "Raw original untouched");

    // inits: plan present → raw dirs + demosaic, same on Stable and pre-release.
    var planField = vmType.GetField("_exoticDebayerPlan", fields)!;
    mainVm.Observation.FitsDir = lightsDeb; mainVm.Observation.DarksDir = darksDeb;
    foreach (var version in new[] { "4.3.1", "4.3.2.dev199+g4ec846c61.d20261104" })
    {
        versionField.SetValue(mainVm, version);
        planField.SetValue(mainVm, null);
        var ui0 = ((System.Text.Json.Nodes.JsonObject)buildInits.Invoke(mainVm, new object?[] { null })!)["user_info"]!.AsObject();
        Check(ui0["Demosaic Format"] is null && ui0["Demosaic Output"] is null
              && ui0["Directory with FITS files"]!.GetValue<string>() == lightsDeb
              && ui0["Directory of Darks"]!.GetValue<string>() == darksDeb, $"{version}: default (TransitLab) inits unchanged");
        planField.SetValue(mainVm, plan);
        var ui1 = ((System.Text.Json.Nodes.JsonObject)buildInits.Invoke(mainVm, new object?[] { null })!)["user_info"]!.AsObject();
        Check(ui1["Demosaic Format"]!.GetValue<string>() == "RGGB" && ui1["Demosaic Output"]!.GetValue<string>() == "green"
              && ui1["Directory with FITS files"]!.GetValue<string>() == plan.StagedLightsDir
              && ui1["Directory of Darks"]!.GetValue<string>() == plan.RawDarksDir
              && ui1["Directory of Flats"] is null, $"{version}: EXOTIC debayer inits");
    }
    planField.SetValue(mainVm, null);
    mainVm.Observation.FitsDir = ""; mainVm.Observation.DarksDir = "";
    versionField.SetValue(mainVm, "4.3.2.dev199+g4ec846c61.d20261104");

    Check(ExoticDebayerService.MapStagedPathBack(plan.StagedLightsDir) == Path.Combine(dbRoot, "Lights", "Debayered"), "Map staged path back to Debayered");
    ExoticDebayerService.Cleanup(plan);
    Check(!Directory.Exists(plan.StagedLightsDir) && File.Exists(Path.Combine(dbRoot, "Lights", "a.fits")), "Cleanup removes staging only");

    var (bad, badWhy) = await ExoticDebayerService.PrepareAsync(lightsDeb, darksDeb, flatsDeb, "", Array.Empty<string>());
    Check(bad is null && badWhy.Contains("Flats") && !Directory.Exists(Path.Combine(dbRoot, "Lights", ExoticDebayerService.StagingFolderName)), "Pattern mismatch falls back without staging");
    var (mono, monoWhy) = await ExoticDebayerService.PrepareAsync(Path.Combine(dbRoot, "Lights"), "", "", "", Array.Empty<string>());
    Check(mono is null, "Non-Debayered lights folder falls back");

    var adv = new AdvancedSettingsViewModel();
    adv.LoadFrom(new AppConfig { DebayerWith = "EXOTIC" });
    var cfgRound = new AppConfig();
    Check(adv.DebayerWithIndex == 1, "LoadFrom maps DebayerWith");
    adv.ApplyTo(cfgRound);
    Check(cfgRound.DebayerWith == "EXOTIC" && new AppConfig().DebayerWith == "TransitLab", "ApplyTo maps DebayerWith; default TransitLab");
    Console.WriteLine("Debayer-with-EXOTIC checks passed.");
}
finally
{
    try { Directory.Delete(dbRoot, true); } catch { }
}

// ── TransitLab debayering: a failure names its cause ─────────────────────────
{
    var describe = typeof(DebayerService).GetMethod("DescribeFailure", BindingFlags.NonPublic | BindingFlags.Static)!;
    string Describe(string stdout, params string[] stderr) =>
        (string)describe.Invoke(null, ["/home/u/env/bin/python3", 1, stdout, stderr.ToList()])!;
    var miss = Describe("MISSING:colour_demosaicing|No module named 'colour_demosaicing'");
    Check(miss.Contains("\"colour-demosaicing\" library") && miss.Contains("\"/home/u/env/bin/python3\" -m pip install colour-demosaicing"),
        "Missing colour_demosaicing names the pip package and command");
    Check(Describe("MISSING:colour.utilities|No module named 'colour'").Contains("pip install colour-science"), "Missing colour maps to colour-science");
    Check(Describe("MISSING:astropy.io|No module named 'astropy'").Contains("pip install astropy"), "Missing astropy");
    var crash = Describe("", "Traceback (most recent call last):", "  File \"x.py\", line 9", "PermissionError: [Errno 13] Permission denied: '/media/x/Debayered'");
    Check(crash.Contains("exited with code 1") && crash.Contains("PermissionError"), "A crash keeps Python's own error text");
    Check(Describe("").Contains("no output"), "A silent failure says so");

    // End to end: a bare Python with no libraries (a fresh venv in a temp folder).
    var venv = Path.Combine(Path.GetTempPath(), "tl_debayer_venv_" + Guid.NewGuid().ToString("N"));
    var src  = Path.Combine(Path.GetTempPath(), "tl_debayer_src_" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(src);
        var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("py", ["-3.12", "-m", "venv", "--without-pip", venv]) { UseShellExecute = false })!;
        mk.WaitForExit();
        var bare = Path.Combine(venv, "Scripts", "python.exe");
        Check(File.Exists(bare), "Test venv created");
        var r = await DebayerService.DebayerDirectoryAsync(src, "", bare);
        Check(!r.Success && r.Message.Contains("missing the \"astropy\" library") && r.Message.Contains("-m pip install astropy"),
            $"Bare Python reports the missing library: {r.Message}");
        Console.WriteLine("Debayer failure-message checks passed.");
    }
    finally
    {
        try { Directory.Delete(venv, true); } catch { }
        try { Directory.Delete(src, true); } catch { }
    }
}

// ── Field Scan (#11) ──────────────────────────────────────────────────────────
{
    var fs = typeof(FieldScanService);
    var midJd = fs.GetMethod("FrameMidJd", BindingFlags.NonPublic | BindingFlags.Static)!;
    double? Jd(params (string, string)[] cards) => (double?)midJd.Invoke(null, [Header(cards), 60.0]);
    // MicroObservatory writes local time with an offset: 19:39:38.413-0700 = 02:39:38.413 UT next day.
    var mobs = Jd(("DATE-OBS", "2026-11-30T19:39:38.413-0700"))!.Value;
    var utc  = Jd(("DATE-OBS", "2026-12-01T02:39:38.413"))!.Value;
    Check(Math.Abs(mobs - utc) < 1e-8, "Field Scan reads a DATE-OBS time-zone offset");
    // JD of 2000-01-01T12:00:00 UT is 2451545.0 (+30 s mid-exposure for a 60 s frame).
    Check(Math.Abs(Jd(("DATE-OBS", "2000-01-01T12:00:00"))!.Value - (2451545.0 + 30.0 / 86400)) < 1e-8, "Field Scan JD epoch");

    var looksCal = fs.GetMethod("LooksCalibrated", BindingFlags.NonPublic | BindingFlags.Static)!;
    Check((bool)looksCal.Invoke(null, [Header(), "C:/x/TIC 1_LIGHT_V_30.00s_5243_CAL.fits"])!, "Field Scan sees a _CAL file name");
    Check((bool)looksCal.Invoke(null, [Header(("SUBDARK", "yes")), "C:/x/frame_0001.fits"])!, "Field Scan sees a SUBDARK keyword");
    Check(!(bool)looksCal.Invoke(null, [Header(("EXPTIME", "30")), "C:/x/HATP-32261201023938.FITS"])!, "Field Scan treats a raw frame as raw");

    // Point-to-point noise isn't inflated by a dip that fills a large part of the night.
    var rng = new Random(1);
    var lc = Enumerable.Range(0, 300).Select(i => (i is >= 100 and < 230 ? -0.02 : 0) + 0.004 * Math.Sqrt(-2 * Math.Log(rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble())).ToArray();
    double p2p = (double)fs.GetMethod("PointToPointSigma", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [lc])!;
    Check(p2p is > 0.0035 and < 0.0047, $"Field Scan point-to-point noise ignores a long dip (got {p2p:F4})");
    // Flat-topped (clipped) star cores are caught on float frames with no saturation level.
    var apMeth = fs.GetMethod("Aperture", BindingFlags.NonPublic | BindingFlags.Static)!;
    bool FlatTop(double clip)
    {
        const int n = 81; var img = new float[n, n]; var raw = new float[n * n];
        double sg = 8.0 / 2.3548;
        for (int y = 0; y < n; y++) for (int x = 0; x < n; x++)
        {
            double v = 100 + 60000 * Math.Exp(-((x - 40) * (x - 40) + (y - 40) * (y - 40)) / (2 * sg * sg)) + 10 * Math.Sin(x * 7.1 + y * 3.3);
            v = Math.Min(v, clip); img[y, x] = (float)v; raw[y * n + x] = (float)v;
        }
        var r = apMeth.Invoke(null, [img, raw, n, 40.0, 40.0, 20.0, 24.0, 30.0, 1.0, new float[4000], 8.0, true])!;
        return (bool)r.GetType().GetField("Item4")!.GetValue(r)!;
    }
    Check(!FlatTop(1e9), "Field Scan leaves an unclipped star alone");
    Check(FlatTop(30000), "Field Scan sees a clipped (flat-topped) star");

    // Light centre: a lone star stays put; when a neighbour inside the window dims, the centre
    // moves away from it.
    (double Dx, double Dy) Centre(double nbFlux)
    {
        const int n = 81; var img = new float[n, n]; var raw = new float[n * n];
        double sg = 4.0 / 2.3548;
        for (int y = 0; y < n; y++) for (int x = 0; x < n; x++)
        {
            double v = 100 + 20000 * Math.Exp(-((x - 40) * (x - 40) + (y - 40) * (y - 40)) / (2 * sg * sg))
                           + nbFlux * Math.Exp(-((x - 44) * (x - 44) + (y - 40) * (y - 40)) / (2 * sg * sg));
            img[y, x] = (float)v; raw[y * n + x] = (float)v;
        }
        var r = apMeth.Invoke(null, [img, raw, n, 40.0, 40.0, 10.0, 14.0, 20.0, 1.0, new float[4000], 4.0, false])!;
        return ((double)r.GetType().GetField("Item5")!.GetValue(r)!, (double)r.GetType().GetField("Item6")!.GetValue(r)!);
    }
    var lone = Centre(0);
    Check(Math.Abs(lone.Dx) < 0.01 && Math.Abs(lone.Dy) < 0.01, $"Field Scan light centre of a lone star ({lone.Dx:F3}, {lone.Dy:F3})");
    var full = Centre(6000); var dimmed = Centre(3000);
    Check(dimmed.Dx < full.Dx - 0.05, $"Field Scan light centre moves away from a dimming neighbour ({full.Dx:F3} → {dimmed.Dx:F3})");

    // Significance against other stars' shifts in the same window
    var core = fs.GetMethod("CentroidShiftCore", BindingFlags.NonPublic | BindingFlags.Static)!;
    var shiftPool = Enumerable.Range(0, 30).Select(i => (Math.Sin(i * 1.7) * 0.02, Math.Cos(i * 2.3) * 0.02)).ToList();
    double Sig((double, double) real) { var r = core.Invoke(null, [real, shiftPool])!; return (double)r.GetType().GetField("Item3")!.GetValue(r)!; }
    Check(Sig((0.2, 0.0)) > 4, "Field Scan flags a shift far outside the field's spread");
    Check(Sig((0.01, -0.01)) < 2, "Field Scan ignores a shift like the field's");
    Check(core.Invoke(null, [(0.2, 0.0), shiftPool.Take(5).ToList()]) is null, "Field Scan needs at least 10 comparison stars for the shift test");

    // ZTF: only clean points (catflags 0), each object/band on its own median
    var ztf = ZtfLightCurveService.Parse("oid,expid,hjd,mjd,mag,magerr,catflags,filtercode,ra,dec\n" +
        string.Join("\n", Enumerable.Range(0, 12).Select(i => $"1,{i},0,{59000 + i},{(i == 5 ? 15.5 : 15.0 + 0.01 * Math.Sin(i * 1.3)).ToString(System.Globalization.CultureInfo.InvariantCulture)},0.01,{(i == 7 ? 32768 : 0)},zr,1,1")) + "\n");
    Check(ztf.Count == 11, $"ZTF keeps only clean points ({ztf.Count})");
    var (zp, zst) = ZtfLightCurveService.Relative(ztf);
    Check(zst["r"].Faint5 == 1 && Math.Abs(zp.First(p => p.Mjd == 59005).DMag - 0.5) < 0.02, "ZTF faint point counted, relative to the median");
    Console.WriteLine("Field Scan checks passed.");
}

// Issue #97: tile-compressed FITS (.fz). Each fixture was compressed by astropy (CFITSIO) and its
// .f32 is astropy's own decode (tests/fixtures/fz/make_fz_fixtures.py). Every pixel must match.
{
    var fzDir = Path.Combine(AppContext.BaseDirectory, "fixtures", "fz");
    var expectedFiles = Directory.GetFiles(fzDir, "*.f32");
    Check(expectedFiles.Length >= 14, $"Found the .fz fixtures ({expectedFiles.Length})");
    foreach (var f32 in expectedFiles)
    {
        var fz = Path.ChangeExtension(f32, ".fits.fz");
        var raw = File.ReadAllBytes(f32);
        var expected = new float[raw.Length / 4];
        Buffer.BlockCopy(raw, 0, expected, 0, raw.Length);

        Check(FitsCompressionService.IsCompressed(fz), $"{Path.GetFileName(fz)} is recognized as compressed");
        var img = FitsImageService.Load(fz);
        Check(img.Width == 64 && img.Height == 40, $"{Path.GetFileName(fz)} size {img.Width}x{img.Height}");
        int bad = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            float e = expected[i], a = img.Pixels[i];
            bool same = float.IsNaN(e) ? float.IsNaN(a) : a == e;
            if (!same && bad++ < 3) Console.WriteLine($"  {Path.GetFileName(fz)} pixel {i}: TransitLab {a}, astropy {e}");
        }
        Check(bad == 0, $"{Path.GetFileName(fz)} decodes pixel-identical to astropy ({bad} differ)");
    }

    foreach (var (name, says) in new[] { ("u16_hcompress", "HCOMPRESS compression is not supported"),
                                         ("u16_plio",      "PLIO compression is not supported") })
    {
        var fz = Path.Combine(fzDir, name + ".fits.fz");
        string msg = "";
        try { FitsImageService.Load(fz); } catch (NotSupportedException ex) { msg = ex.Message; }
        Check(msg.Contains(says) && msg.Contains("RICE_1 (NASA-preferred"), $"{name} is refused in plain words: \"{msg}\"");
        Check(PsfService.ReadFitsPixels(fz) is null, $"{name} gives no pixels to photometry");
    }
    Check(FitsCompressionService.CompressionType(Path.Combine(fzDir, "u16_gzip2.fits.fz")) == "GZIP_2", "Read ZCMPTYPE");

    // Plate solving a .fz: the uncompressed copy given to ASTAP / Astrometry.net / NextAstro has
    // exactly the decoded pixels and the image's header cards; the WCS goes into the .fz image header.
    var tmpDir = Path.Combine(Path.GetTempPath(), $"TransitLab_fztest_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try
    {
        foreach (var f32 in expectedFiles)
        {
            var fz = Path.ChangeExtension(f32, ".fits.fz");
            var copy = Path.Combine(tmpDir, Path.GetFileNameWithoutExtension(f32) + ".fits");
            FitsCompressionService.WriteUncompressedCopy(fz, copy);
            Check(!FitsCompressionService.IsCompressed(copy), $"{Path.GetFileName(copy)} is uncompressed");
            var a = FitsImageService.Load(fz).Pixels; var b = FitsImageService.Load(copy).Pixels;
            Check(a.Length == b.Length && a.Zip(b).All(p => p.First == p.Second || (float.IsNaN(p.First) && float.IsNaN(p.Second))),
                  $"{Path.GetFileName(copy)} holds exactly the decoded pixels");
            Check(FitsHeaderService.Read(copy).Get("OBJECT") == "fixture", $"{Path.GetFileName(copy)} keeps the image's header cards");
        }

        var target = Path.Combine(tmpDir, "solved.fits.fz");
        File.Copy(Path.Combine(fzDir, "u16_gzip2.fits.fz"), target);
        var before = FitsImageService.Load(target).Pixels;
        string C(string kw, string v) => $"{kw,-8}= {v,20}".PadRight(80);
        var wcsHeader = System.Text.Encoding.ASCII.GetBytes(string.Concat(
            C("SIMPLE", "T"), C("CTYPE1", "'RA---TAN'"), C("CTYPE2", "'DEC--TAN'"), C("CRVAL1", "61.5"), C("CRVAL2", "20.25"),
            C("CRPIX1", "32.5"), C("CRPIX2", "20.5"), C("CD1_1", "-7.2E-05"), C("CD1_2", "0.0"), C("CD2_1", "0.0"), C("CD2_2", "7.2E-05"),
            "END".PadRight(80)).PadRight(2880));
        object? Private(string method, params object?[] args) => typeof(PlateSolveService).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args);
        Private("WriteWcsToFits", target, wcsHeader, Private("FileVersion", target));
        var hdr = FitsHeaderService.Read(target);
        Check(hdr.Get("CTYPE1") == "RA---TAN" && hdr.GetDouble("CRVAL1") == 61.5 && hdr.Get("OBJECT") == "fixture",
              "WCS written into the .fz image header (where TransitLab and EXOTIC read it)");
        Check(FitsImageService.Load(target).Pixels.SequenceEqual(before), "Writing the WCS leaves a .fz frame's pixels unchanged");
        var primaryHasWcs = System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(target), 0, 2880).Contains("CTYPE1");
        Check(!primaryHasWcs, "The .fz empty primary header gets no WCS");
    }
    finally { try { Directory.Delete(tmpDir, true); } catch { } }
    Check(FitsCompressionService.Describe("RICE_1").StartsWith("RICE_1 (NASA-preferred: HEASARC's recommended standard"), "RICE_1 carries the NASA-preferred label");
    Console.WriteLine($".fz decoding checks passed ({expectedFiles.Length} types identical to astropy; HCOMPRESS/PLIO refused).");
}

// Issue #101: SIP distortion. Expected values are astropy's (tests/fixtures/wcs/make_wcs_fixtures.py):
// pixel -> sky and sky -> pixel must agree to 0.01 px over the whole frame, corners included.
{
    var wcsDir = Path.Combine(AppContext.BaseDirectory, "fixtures", "wcs");
    FitsHeaderService.FitsHeader ReadHdr(string path)
    {
        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in File.ReadAllLines(path))
        {
            if (card.Length < 10 || card[8] != '=') continue;
            var val = card[9..].Split('/')[0].Trim();
            if (val.StartsWith('\'')) val = val.Trim('\'').Trim();
            kv[card[..8].TrimEnd()] = val;
        }
        return new FitsHeaderService.FitsHeader(kv);
    }
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    static double SepDeg(double r1, double d1, double r2, double d2)
    {
        double r = Math.PI / 180, a = Math.Sin((d2 - d1) * r / 2), b = Math.Sin((r2 - r1) * r / 2);
        return 2 * Math.Asin(Math.Min(1, Math.Sqrt(a * a + Math.Cos(d1 * r) * Math.Cos(d2 * r) * b * b))) / r;
    }
    foreach (var name in new[] { "sip3_inverse", "sip3_forward_only", "sip2_fluxlab", "linear_pc_and_cd" })
    {
        var wcs = WcsService.ReadWcs(ReadHdr(Path.Combine(wcsDir, name + ".hdr")));
        Check(wcs is not null, $"{name}: WCS read");
        if (wcs is null) continue;
        Check((wcs.Sip is not null) == name.StartsWith("sip"), $"{name}: SIP terms {(wcs.Sip is null ? "absent" : "present")}");
        double scaleDeg = Math.Sqrt(Math.Abs(wcs.Cd11 * wcs.Cd22 - wcs.Cd12 * wcs.Cd21));
        double worstFwd = 0, worstInv = 0, worstLinearOnly = 0;
        foreach (var line in File.ReadAllLines(Path.Combine(wcsDir, name + ".csv")).Skip(1))
        {
            var f = line.Split(',').Select(s => double.Parse(s, inv)).ToArray();
            var (ra, dec) = WcsService.PixelToSky(wcs, f[0], f[1]);
            double sepDeg = SepDeg(ra, dec, f[2], f[3]);
            worstFwd = Math.Max(worstFwd, sepDeg / scaleDeg);
            var p = WcsService.SkyToPixelExact(wcs, f[2], f[3])!.Value;
            worstInv = Math.Max(worstInv, Math.Sqrt((p.X - f[0]) * (p.X - f[0]) + (p.Y - f[1]) * (p.Y - f[1])));
            var lin = WcsService.SkyToPixelExact(wcs with { Sip = null }, f[2], f[3])!.Value;
            worstLinearOnly = Math.Max(worstLinearOnly, Math.Sqrt((lin.X - f[0]) * (lin.X - f[0]) + (lin.Y - f[1]) * (lin.Y - f[1])));
        }
        Check(worstFwd < 0.01, $"{name}: pixel->sky within 0.01 px of astropy (worst {worstFwd:F4} px)");
        Check(worstInv < 0.01, $"{name}: sky->pixel within 0.01 px of astropy (worst {worstInv:F4} px)");
        Console.WriteLine($"  {name}: worst {worstFwd:F5} / {worstInv:F5} px vs astropy; reading it without SIP would be off by up to {worstLinearOnly:F2} px");
    }
    Console.WriteLine("SIP / WCS checks passed.");
}

// Issue #102: StarFix server mode — reply parsing and the solver-capability test.
{
    var ok = StarFixServerSession.ParseResponse("{\"ok\": true, \"num_detected\": 49, \"num_matched\": 48, \"rms_pixels\": 1.81, \"summary\": {\"pixel_scale_arcsec\": 0.2585}}");
    Check(ok.Ok && ok.Matched == 48 && ok.Detected == 49 && Math.Abs(ok.RmsPixels - 1.81) < 1e-9 && Math.Abs(ok.PixelScaleArcsec - 0.2585) < 1e-9,
          "StarFix server: a solved reply is read");
    var bad = StarFixServerSession.ParseResponse("{\"ok\": false, \"error\": \"Too few stars\"}");
    Check(!bad.Ok && bad.Message == "Too few stars", "StarFix server: a failed reply keeps the solver's error");
    var junk = StarFixServerSession.ParseResponse("Traceback (most recent call last):");
    Check(!junk.Ok && junk.Message.StartsWith("unreadable reply"), "StarFix server: a non-JSON line is a failed frame, not a crash");
    Check(!StarFixServerSession.HelpShowsTrackMode("usage: solve [-h] [--ra RA] [--json] [--server] [file]"),
          "StarFix server: a pre-2.0.0 solver (no --sip) is not used in server mode");
    Check(StarFixServerSession.HelpShowsTrackMode("usage: solve [-h] [--json] [--server] [--sip | --no-sip] [file]"),
          "StarFix server: a 2.0.0 solver is used in server mode");
    Console.WriteLine("StarFix server-mode checks passed.");
}

// Issue #99: AAVSO diagnostics logging — redaction and page summaries.
{
    Check(AavsoExositeService.RedactSetCookie("app1_session=abc123def; expires=Thu, 08 Jan 2027 00:00:00 GMT; HttpOnly; Path=/")
          == "app1_session=[REDACTED]; expires=Thu, 08 Jan 2027 00:00:00 GMT; HttpOnly; Path=/", "AAVSO log: Set-Cookie value hidden, attributes kept");
    Check(AavsoExositeService.RedactSetCookie("token=xyz") == "token=[REDACTED]", "AAVSO log: Set-Cookie without attributes");
    Check(AavsoExositeService.Redact("password", "hunter2") == "[REDACTED]", "AAVSO log: password redacted");
    Check(AavsoExositeService.Redact("csrfmiddlewaretoken", "tok") == "[present]" && AavsoExositeService.Redact("csrfmiddlewaretoken", "") == "[missing]",
          "AAVSO log: CSRF token logged as present/missing");
    Check(AavsoExositeService.Redact("username", "a@b.c") == "a@b.c", "AAVSO log: ordinary fields unchanged");
    Check(AavsoExositeService.EntryKind("me@example.com") == "email" && AavsoExositeService.EntryKind("ATRA") == "username (no @)", "AAVSO log: entry kind");
    var page = "<html><head><title>Log in | AAVSO</title></head><body><input type=hidden name=csrfmiddlewaretoken value=SECRETTOKEN>" +
               "<div role=\"alert\">  Something   went wrong </div><span class=\"ulp-input-error-message\">Wrong email or password</span>" +
               new string('x', 60000) + "</body></html>";
    var sum = AavsoExositeService.PageSummary(page);
    Check(sum.Contains("title=\"Log in | AAVSO\"") && sum.Contains("Something went wrong") && sum.Contains("Wrong email or password"),
          $"AAVSO log: page summary has title and alerts ({sum})");
    Check(!sum.Contains("SECRETTOKEN") && sum.Length <= 401, "AAVSO log: page summary is short and carries no hidden-input values");
    Check(AavsoExositeService.PageSummary("<html><title>x</title></html>").Contains("no alert text"), "AAVSO log: page with no alerts");
    Console.WriteLine("AAVSO logging checks passed.");
}

// Issue #94: fallback solver — per-frame retry order, per-solver counts, summaries, settings rules.
{
    var calls = new List<string>();
    var mainS = new FakeFrameSolver("ASTAP", f => !f.Contains("hard") && !f.Contains("blank"), calls);
    var fbS   = new FakeFrameSolver("StarFix", f => !f.Contains("blank"), calls);
    var frames = new[] { "f1", "hard2", "f3", "blank4", "hard5" };
    var run = await PlateSolveService.SolveFramesAsync(frames, mainS, fbS, null, CancellationToken.None);
    Check(string.Join(",", calls) == "ASTAP:f1,ASTAP:hard2,StarFix:hard2,ASTAP:f3,ASTAP:blank4,StarFix:blank4,ASTAP:hard5,StarFix:hard5",
          $"fallback: each failed frame is retried at once, no second pass ({string.Join(",", calls)})");
    Check(run.Solved == 4 && run.Failed == 1 && run.SolvedBy["ASTAP"] == 2 && run.SolvedBy["StarFix"] == 2 && run.FirstSolvedPath == "f1",
          "fallback: counts per solver");
    Check(fbS.BeginCalls == 1 && mainS.BeginCalls == 1, "fallback: each solver's run starts once");
    Check(PlateSolveService.SummarizeRun(run, true).StartsWith("4 solved (ASTAP 2, StarFix 2), 1 failed"),
          $"fallback: summary splits counts ({PlateSolveService.SummarizeRun(run, true)})");

    calls.Clear();
    var lazy = new FakeFrameSolver("StarFix", _ => true, calls);
    var run2 = await PlateSolveService.SolveFramesAsync(new[] { "a", "b" }, new FakeFrameSolver("ASTAP", _ => true, calls), lazy, null, CancellationToken.None);
    Check(lazy.BeginCalls == 0 && run2.SolvedBy["StarFix"] == 0, "fallback: not started when no frame needs it");
    Check(PlateSolveService.SummarizeRun(run2, true) == "All 2 frames solved (ASTAP 2, StarFix 0) — no errors.", "fallback: all-solved summary");
    var run3 = await PlateSolveService.SolveFramesAsync(new[] { "a", "hard" }, new FakeFrameSolver("ASTAP", f => f != "hard", calls), null, null, CancellationToken.None);
    Check(run3.Solved == 1 && run3.Failed == 1 && PlateSolveService.SummarizeRun(run3, false).StartsWith("1 solved, 1 failed"), "no fallback: as before");

    using var cts = new CancellationTokenSource();
    var cancelling = new FakeFrameSolver("StarFix", _ => { cts.Cancel(); return false; }, calls);
    bool cancelled = false;
    try { await PlateSolveService.SolveFramesAsync(new[] { "x", "y" }, new FakeFrameSolver("ASTAP", _ => false, calls), cancelling, null, cts.Token); }
    catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled, "fallback: cancel during the fallback stops the run");

    PlateSolveService.SolverConfig Cfg(string s, string fb) => new(s, "", FallbackSolver: fb);
    Check(PlateSolveService.EffectiveFallback(Cfg("ASTAP", "StarFix")) == "StarFix", "fallback: ASTAP → StarFix");
    Check(PlateSolveService.EffectiveFallback(Cfg("StarFix", "StarFix")) is null, "fallback: never the active solver");
    Check(PlateSolveService.EffectiveFallback(Cfg("ASTAP", "None")) is null && PlateSolveService.EffectiveFallback(Cfg("ASTAP", "Unknown")) is null,
          "fallback: None, or an unknown solver, means no fallback");
    Check(PlateSolveService.EffectiveFallback(Cfg("ASTAP", "AstrometryNet")) == "AstrometryNet" && PlateSolveService.EffectiveFallback(Cfg("AstrometryNet", "NextAstro")) == "NextAstro" &&
          PlateSolveService.EffectiveFallback(Cfg("NextAstro", "NextAstro")) is null,
          "fallback: the online solvers can be fallbacks too (#94)");
    Check(PlateSolveService.FallbackNeedsExotic(Cfg("ASTAP", "AstrometryNet")) && !PlateSolveService.FallbackNeedsExotic(Cfg("ASTAP", "StarFix")) &&
          !PlateSolveService.FallbackNeedsExotic(Cfg("AstrometryNet", "NextAstro")),
          "fallback: EXOTIC is looked for when only the fallback needs it");
    Check(!PlateSolveService.NeedsExotic(Cfg("StarFix", "ASTAP")) && !PlateSolveService.NeedsExotic(Cfg("ASTAP", "None")) &&
          PlateSolveService.NeedsExotic(Cfg("AstrometryNet", "StarFix")) && PlateSolveService.NeedsExotic(Cfg("NextAstro", "None")),
          "EXOTIC is needed only for an online active solver");
    Console.WriteLine("Fallback solver checks passed.");
}


// Issue #96: EXOTIC pre-release update check — version parsing (the GitHub call is checked live by hand).
{
    Check(ExoticPrereleaseCheckService.InstalledHash("4.3.2.dev130+g6efeab8f1.d20260829") == "6efeab8f1", "pre-release check: hash from a dirty-build version");
    Check(ExoticPrereleaseCheckService.InstalledHash("4.3.2.dev234+g202e5a333") == "202e5a333", "pre-release check: hash from a clean-build version");
    Check(ExoticPrereleaseCheckService.InstalledHash("4.3.1") is null, "pre-release check: stable has no hash, no check");
    Check(ExoticPrereleaseCheckService.InstalledHash("4.3.2.dev5") is null, "pre-release check: no hash, no check");
    Check(ExoticPrereleaseCheckService.InstalledHash("4.3.3.dev1+gabcdef12") is null, "pre-release check: only 4.3.2.dev builds");
    var behind = new ExoticPrereleaseCheckService.CheckResult(ExoticPrereleaseCheckService.State.Behind, "a1b2c3d4e5", new DateTime(2026, 12, 20), 7);
    Check(ExoticPrereleaseCheckService.Describe(behind) == "Your EXOTIC pre-release is 7 commits behind the latest dev branch (latest: 2026-12-20).",
          "pre-release check: behind message");

    // Update waits for a run to end.
    void Set(string field, object? value) => vmType.GetField(field, fields)!.SetValue(mainVm, value);
    Set("_cfg", new AppConfig());
    mainVm.IsExoticPrereleaseNoticeVisible = true;

    var updated = false;
    var told = new List<string>();
    mainVm.UpdateExoticPrereleaseFunc = () => { updated = true; return Task.CompletedTask; };
    mainVm.ShowInfoFunc = (title, _) => { told.Add(title); return Task.CompletedTask; };
    mainVm.IsExoticRunning = true;
    mainVm.UpdateExoticPrereleaseCommand.Execute(null);
    Check(!updated && told.SequenceEqual(["EXOTIC Is Running"]) && mainVm.IsExoticPrereleaseNoticeVisible, "pre-release notice: no update under a running EXOTIC");
    mainVm.IsExoticRunning = false;
    mainVm.UpdateExoticPrereleaseCommand.Execute(null);
    Check(updated && !mainVm.IsExoticPrereleaseNoticeVisible, "pre-release notice: Update works once the run has ended");

    // TransitLab's own update closes it, so it waits as well, for the Archive tab too.
    Set("<Archive>k__BackingField", new ArchiveViewModel());
    Set("_pendingInstallerUpdate", new UpdateInfo("99.0.0", "setup.exe", "http://localhost:1/setup.exe"));
    mainVm.IsUpdateAvailable = true;
    foreach (var (exotic, archive) in new[] { (true, false), (false, true) })
    {
        told.Clear();
        mainVm.IsExoticRunning = exotic; mainVm.Archive.IsRunning = archive;
        mainVm.SelfUpdateNowCommand.Execute(null);
        Check(told is [var title] && title.Contains(exotic ? "EXOTIC" : "Archive") && mainVm is { IsUpdateAvailable: true, IsUpdateDownloading: false },
              $"update of TransitLab: no download during {(exotic ? "an EXOTIC run" : "an archive")}: {string.Join(", ", told)}");
    }
    mainVm.Archive.IsRunning = false;
    mainVm.IsExoticRunning = true;
    mainVm.IsUpdateAvailable = false;
    mainVm.IsUpdateDownloading = true;
    told.Clear();
    var install = (Task<bool>)vmType.GetMethod("CanInstallUpdateAsync", fields)!.Invoke(mainVm, null)!;
    Finish(install);
    Check(!install.Result && told is ["EXOTIC Is Running"] && mainVm is { IsUpdateAvailable: true, IsUpdateDownloading: false },
          "A run started during the download: leave Update Now available without installing");
    mainVm.IsExoticRunning = false; mainVm.IsUpdateAvailable = false;
    told.Clear();
    install = (Task<bool>)vmType.GetMethod("CanInstallUpdateAsync", fields)!.Invoke(mainVm, null)!;
    Finish(install);
    Check(install.Result && told.Count == 0, "An idle app can install a verified download");

    // #125: Update Now on every system. GitHub's own v2.10.4 release record, and a file signed with the release key.
    {
        string Fx(string n) => Path.Combine(AppContext.BaseDirectory, "fixtures", "update", n);
        var real = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Fx("transitlab-v2.10.4-release.json")))!;
        Check(UpdateService.AssetNameFor("3.0.1") == "TransitLab-Setup-v3.0.1.exe" && UpdateService.DownloadNameFor("3.0.1") == "TransitLab-v3.0.1-win-x64.zip",
              "update: Windows installs from the installer, and Download Update saves the zip");
        var win = UpdateService.ParseRelease(real, "2.10.3", UpdateService.AssetNameFor)!;
        Check(win.DownloadUrl.EndsWith("/TransitLab-Setup-v2.10.4.exe") && win.SignatureUrl!.EndsWith("/TransitLab-Setup-v2.10.4.exe.sig")
              && win.ReleasePageUrl == "https://github.com/ArtTrail/TransitLab/releases/tag/v2.10.4", $"update: the installer, its signature and the page: {win}");
        var dmg = UpdateService.ParseRelease(real, "2.10.3", v => $"TransitLab-v{v}-osx-x64.dmg")!;
        Check(dmg.DownloadUrl.EndsWith("/TransitLab-v2.10.4-osx-x64.dmg") && dmg.SignatureUrl is null, "update: a DMG released without a signature has none, so it is refused");
        var tar = UpdateService.ParseRelease(real, "2.10.3", v => $"TransitLab-v{v}-linux-x64.tar.gz")!;
        Check(tar.Version == "2.10.4" && tar.DownloadUrl.Length == 0, "update: a newer release without this system's file is still an update");
        Check(UpdateService.ParseRelease(real, "2.10.4", UpdateService.AssetNameFor) is null, "update: the same version is no update");

        var sample = Fx("signed-sample.bin");
        var signature = File.ReadAllBytes(sample + ".sig");
        Check(UpdateService.VerifySignature(sample, signature).Ok, "update: a file the release key signed");
        var changed = Path.Combine(Directory.CreateTempSubdirectory("tl-update-test-").FullName, "changed.bin");
        File.WriteAllText(changed, File.ReadAllText(sample) + " ");
        Check(UpdateService.VerifySignature(changed, signature) == (false, "the download does not match its signature"), "update: a changed file is refused");
        Directory.Delete(Path.GetDirectoryName(changed)!, true);
        var appDll = typeof(TransitLab.App).Assembly.Location;
        Check(UpdateService.CheckAppIdentity(appDll, TransitLab.AppInfo.Version).Ok, "update: TransitLab.dll is TransitLab at AppInfo.Version (the csproj's Version and Product)");
        Check(UpdateService.CheckAppIdentity(appDll, "3.0.1") is (false, var older) && older == $"the update is TransitLab {TransitLab.AppInfo.Version}, not 3.0.1",
              "update: an older build under a newer tag is refused");
        Check(UpdateService.CheckAppIdentity(typeof(Avalonia.Application).Assembly.Location, TransitLab.AppInfo.Version) is (false, var other) && other.EndsWith("not TransitLab"),
              "update: another program's file is refused");

        // The folder a Linux update replaces holds only TransitLab's files, and not its settings.
        var folder = Directory.CreateTempSubdirectory("tl-update-target-").FullName;
        foreach (var f in new[] { "TransitLab", "TransitLab.dll", "libSkiaSharp.so", "TransitLab.deps.json", "TransitLab.pdb", "LICENSE", "README.txt", "createdump" })
            File.WriteAllText(Path.Combine(folder, f), "");
        Directory.CreateDirectory(Path.Combine(folder, "de"));
        File.WriteAllText(Path.Combine(folder, "de", "Microsoft.CodeAnalysis.resources.dll"), "");
        Check(UpdateInstaller.CheckTarget(folder) is null, "update: a folder of TransitLab's own files: " + UpdateInstaller.CheckTarget(folder));
        File.WriteAllText(Path.Combine(folder, "de", "notes.txt"), "");
        Check(UpdateInstaller.CheckTarget(folder)?.EndsWith("also holds other files (de)") == true, "update: a folder with other files in it: " + UpdateInstaller.CheckTarget(folder));
        Directory.Delete(Path.Combine(folder, "de"), true);
        File.WriteAllText(Path.Combine(folder, "holiday photos.zip"), "");
        Check(UpdateInstaller.CheckTarget(folder)?.EndsWith("also holds other files (holiday photos.zip)") == true, "update: other files: " + UpdateInstaller.CheckTarget(folder));
        File.Delete(Path.Combine(folder, "holiday photos.zip"));
        // A user's own .json beside the program (an EXOTIC inits file) would be deleted by the swap.
        File.WriteAllText(Path.Combine(folder, "wasp12b_inits.json"), "{}");
        Check(UpdateInstaller.CheckTarget(folder)?.EndsWith("also holds other files (wasp12b_inits.json)") == true, "update: a user's .json in the folder: " + UpdateInstaller.CheckTarget(folder));
        Directory.Delete(folder, true);

        // The restart script runs in bash, so it has LF line endings whatever this checkout's are.
        var script = (string)typeof(UpdateInstaller).GetMethod("Script", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object[] { 1234, "/opt/tl", "/tmp/w/app", "/tmp/w", true, "/usr/bin/flock" })!;
        Check(script.StartsWith("#!/bin/bash\n") && !script.Contains('\r'), "update: the restart script has LF line endings");

        // The version shown (AppInfo) and the one TransitLab.dll carries (csproj <Version>, which Update Now on
        // macOS/Linux compares with the release) are bumped together.
        var product = System.Diagnostics.FileVersionInfo.GetVersionInfo(appDll).ProductVersion?.Split('+')[0];
        Check(product == TransitLab.AppInfo.Version, $"update: TransitLab.csproj <Version> ({product}) is AppInfo.Version ({TransitLab.AppInfo.Version})");
        var settings = Environment.GetEnvironmentVariable("TRANSITLAB_DATA_DIR")!;
        Check(UpdateInstaller.CheckTarget(Path.GetDirectoryName(Path.GetFullPath(settings))!) == "TransitLab keeps its settings inside its own folder",
              "update: settings inside the folder");

        // Update Now, through GitHub's release list as it arrives. Nothing is installed unless all checks pass.
        string List(params string[] files) => "[" + new System.Text.Json.Nodes.JsonObject
        {
            ["tag_name"] = "v99.0.0", ["html_url"] = "https://github.com/ArtTrail/TransitLab/releases/tag/v99.0.0",
            ["assets"] = new System.Text.Json.Nodes.JsonArray([.. files.Select(n => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                { ["name"] = n, ["browser_download_url"] = "https://github.com/ArtTrail/TransitLab/releases/download/v99.0.0/" + n })]),
        }.ToJsonString() + "]";
        var list = "";
        byte[]? sig = signature;
        var web = new CannedWeb(url => url.StartsWith("https://api.github.com/") ? list : url.EndsWith(".exe") ? File.ReadAllText(sample) : null)
            { Binary = url => url.EndsWith(".sig") ? sig : null };
        web.InPlaceOf(typeof(UpdateService), typeof(ExoticInstallService));
        int Leftovers() => Directory.GetDirectories(Path.GetTempPath(), "TransitLab-update-*").Length;
        var before = Leftovers();
        foreach (var (what, files, signedBy, reason) in new (string, string[], byte[]?, string)[]
        {
            ("signed by the release key, but not a TransitLab installer", ["TransitLab-Setup-v99.0.0.exe", "TransitLab-Setup-v99.0.0.exe.sig"], signature, "the download is not a TransitLab installer"),
            ("a signature that doesn't match", ["TransitLab-Setup-v99.0.0.exe", "TransitLab-Setup-v99.0.0.exe.sig"], [.. signature.Reverse()], "the download does not match its signature"),
            ("no signature", ["TransitLab-Setup-v99.0.0.exe"], null, "no signature was published with this release"),
        })
        {
            list = List(files); sig = signedBy;
            var check = UpdateService.CheckInstallerAsync("3.0.0");
            Finish(check);
            Set("_pendingInstallerUpdate", check.Result);
            mainVm.IsUpdateAvailable = true; mainVm.IsUpdateDone = false;
            Finish(mainVm.SelfUpdateNowCommand.ExecuteAsync(null));
            Check(mainVm is { IsUpdateDone: true, IsUpdateDownloading: false } && mainVm.UpdateStatusText.StartsWith($"Update not installed: {reason}."),
                  $"Update Now, {what}: {mainVm.UpdateStatusText}");
        }
        Check(Leftovers() == before, "update: a refused download is deleted");

        // Closing the window while Update Now downloads stops it: the download is deleted, then the window closes.
        Check(!mainVm.StopUpdateBeforeClosing(), "update: closing with no update under way closes at once");
        list = List("TransitLab-Setup-v99.0.0.exe", "TransitLab-Setup-v99.0.0.exe.sig");
        var closes = 0; bool? heldOpen = null, secondHeld = null;
        mainVm.RequestAppExitAction = () => closes++;
        web.Binary = url => { if (url.EndsWith(".sig")) { heldOpen = mainVm.StopUpdateBeforeClosing(); secondHeld = mainVm.StopUpdateBeforeClosing(); } return url.EndsWith(".sig") ? signature : null; };
        var closeCheck = UpdateService.CheckInstallerAsync("3.0.0");
        Finish(closeCheck);
        Set("_pendingInstallerUpdate", closeCheck.Result);
        mainVm.IsUpdateAvailable = true; mainVm.IsUpdateDone = false;
        Finish(mainVm.SelfUpdateNowCommand.ExecuteAsync(null));
        Check(heldOpen == true && closes == 1 && Leftovers() == before && !mainVm.StopUpdateBeforeClosing(),
              $"update: closing during Update Now stops it, cleans up and closes (held open {heldOpen}, closed {closes}, leftovers {Leftovers() - before})");
        Check(secondHeld == false, "update: a second close while the update stops goes ahead");
        // If that close is then cancelled (a run's question answered Cancel), the update banner is back as it was.
        Check(mainVm is { IsUpdateAvailable: true, IsUpdateDownloading: false, UpdateStatusText: "" },
              $"update: the banner is back after a stopped update (available {mainVm.IsUpdateAvailable}, downloading {mainVm.IsUpdateDownloading}, '{mainVm.UpdateStatusText}')");
        mainVm.RequestAppExitAction = null;
        Set("_closeAfterUpdate", false);
        web.Binary = url => url.EndsWith(".sig") ? sig : null;

        // A newer release with no file for this system is shown, not "up to date"; Download Update opens its page.
        list = List("TransitLab-v99.0.0-linux-x64.zip");
        Set("<Version>k__BackingField", TransitLab.AppInfo.Version);   // this view model was made without its constructor
        told.Clear();
        var opened = new List<string>();
        typeof(MainWindowViewModel).GetProperty("OpenUrlAction", fields)!.SetValue(mainVm, (Action<string>)opened.Add);
        Finish(mainVm.CheckForUpdatesCommand.ExecuteAsync(null));
        Check(told.Count == 0 && mainVm is { IsUpdateAvailable: true, CanSelfUpdate: false } && mainVm.UpdateVersionText == "TransitLab v99.0.0 is available",
              $"update: a release without this system's file is still shown ({string.Join(", ", told)})");
        Finish(mainVm.DownloadUpdateCommand.ExecuteAsync(null));
        Check(opened is ["https://github.com/ArtTrail/TransitLab/releases/tag/v99.0.0"] && !mainVm.IsUpdateAvailable, "update: Download Update opens the release page: " + string.Join(", ", opened));
        new CannedWeb(_ => null).InPlaceOf(typeof(UpdateService), typeof(ExoticInstallService));
        mainVm.IsUpdateAvailable = mainVm.IsUpdateDone = false;
        Console.WriteLine("Update checks passed.");
    }

    // Python & EXOTIC Setup leaves the installs alone while EXOTIC runs.
    var environment = Directory.CreateTempSubdirectory("tl-setup-test-").FullName;
    var running = true;
    var asked = 0;
    var setup = new ExoticSetupViewModel { IsExoticRunningFunc = () => running, ShowConfirmAsync = (_, _) => { asked++; return Task.FromResult(false); }, BranchUrl = "x" };
    foreach (var name in new[] { "_pythonExe", "_prereleasePythonBaseExe", "_stableVenvPath", "_prereleaseVenvPath" })
        typeof(ExoticSetupViewModel).GetField(name, fields)!.SetValue(setup, environment);
    foreach (var name in new[] { "_stablePythonExe", "_prereleasePythonExe" })
        typeof(ExoticSetupViewModel).GetField(name, fields)!.SetValue(setup, Path.Combine(environment, "missing.exe"));
    foreach (var command in new[] { setup.UninstallStableCommand, setup.UninstallPrereleaseCommand })
    {
        setup.HeadlineText = "";
        Finish(command.ExecuteAsync(null));
        Check(setup.HeadlineText.StartsWith("EXOTIC is running."), "Uninstall during a run: " + setup.HeadlineText);
    }
    setup.InstallStableCommand.Execute(null);
    setup.InstallBranchCommand.Execute(null);
    setup.RemoveStableCommand.Execute(null);
    setup.RemovePrereleaseCommand.Execute(null);
    Check(asked == 0 && Directory.Exists(environment) && setup.HeadlineText.StartsWith("EXOTIC is running."), "Setup during a run: nothing is installed or removed");
    running = false;
    setup.InstallStableCommand.Execute(null);
    setup.RemovePrereleaseCommand.Execute(null);
    Check(asked == 1 && !Directory.Exists(environment), "Setup without a run: works as before");
    Console.WriteLine("EXOTIC pre-release check checks passed.");
}

// Issue #95: Bayer pattern — header keywords and the pixel check, on synthetic mosaics.
{
    // A sensor with pattern `sensorPat` read top-down; R=3000, G=2000, B=1000 plus noise, plus a
    // smooth background gradient. Returns the array as stored for the given offsets/row order.
    float[,] Mosaic(string sensorPat, int h, int w, int dx, int dy, bool bottomUp, double scale = 1, int seed = 1)
    {
        var rnd = new Random(seed);
        var a = new float[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int sy = y + dy, sx = x + dx;                       // sensor coordinates of stored pixel (top-down)
                char c = sensorPat[(sy % 2) * 2 + (sx % 2)];
                double v = c == 'R' ? 3000 : c == 'G' ? 2000 : 1000;
                v = 100 + scale * v * (1 + 0.3 * x / w) + rnd.NextDouble() * 40;
                a[bottomUp ? h - 1 - y : y, x] = (float)v;
            }
        return a;
    }
    string Truth(string sensorPat, int dx, int dy, bool bottomUp, int h)
    {
        // Pattern seen at stored (0,0): sensor row of stored row 0 and its neighbour.
        int y0 = bottomUp ? h - 1 + dy : dy, y1 = bottomUp ? h - 2 + dy : dy + 1;
        char At(int r, int c) => sensorPat[(r % 2) * 2 + (c % 2)];
        return new string([At(y0, dx), At(y0, dx + 1), At(y1, dx), At(y1, dx + 1)]);
    }

    Check(BayerPatternService.Shift("RGGB", 1, 0) == "GRBG" && BayerPatternService.Shift("RGGB", 0, 1) == "GBRG" &&
          BayerPatternService.Shift("RGGB", 1, 1) == "BGGR" && BayerPatternService.Shift("GBRG", 2, 2) == "GBRG",
          "Bayer: offsets shift the pattern");
    Check(BayerPatternService.ForStoredArray("RGGB", 0, 0, "BOTTOM-UP", 1000) == "GBRG" &&
          BayerPatternService.ForStoredArray("RGGB", 0, 0, "BOTTOM-UP", 999) == "RGGB" &&
          BayerPatternService.ForStoredArray("RGGB", 0, 0, "TOP-DOWN", 1000) == "RGGB",
          "Bayer: BOTTOM-UP swaps the pattern rows (even height)");

    int ok = 0, cases = 0;
    foreach (var pat in BayerPatternService.Patterns)
        foreach (var (dx, dy) in new[] { (0, 0), (1, 0), (0, 1), (1, 1) })
            foreach (var bu in new[] { false, true })
            {
                cases++;
                const int H = 240, W = 320;
                var px = Mosaic(pat, H, W, dx, dy, bu, seed: cases);
                var d = BayerPatternService.Decide(pat, dx, dy, bu ? "BOTTOM-UP" : "TOP-DOWN", H, px);
                if (d.Pattern == Truth(pat, dx, dy, bu, H) && d.Warning is null && d.Source.Contains("confirmed")) ok++;
                else Console.WriteLine($"  Bayer case {pat} dx={dx} dy={dy} bottomUp={bu}: got {d.Pattern}, expected {Truth(pat, dx, dy, bu, H)} — {d.Source}");
            }
    Check(ok == cases, $"Bayer: header + offsets + row order give the stored pattern, confirmed by the pixels ({ok}/{cases})");

    // Header pattern deliberately wrong (an odd crop the header doesn't mention): the pixels win.
    var crop = Mosaic("RGGB", 240, 320, 1, 0, false);           // stored pattern is GRBG
    var wrong = BayerPatternService.Decide("RGGB", 0, 0, null, 240, crop);
    Check(wrong.Pattern == "GRBG" && wrong.Warning is not null && wrong.Warning.Contains("GRBG"),
          $"Bayer: a wrong header pattern is corrected from the pixels ({wrong.Pattern})");

    // A dark frame (no colour): the check can't tell, so the header pattern stands, and is logged as unconfirmed.
    var dark = new float[240, 320];
    var rnd2 = new Random(7);
    for (int y = 0; y < 240; y++) for (int x = 0; x < 320; x++) dark[y, x] = 500 + (float)(rnd2.NextDouble() * 20);
    var dd = BayerPatternService.Decide("RGGB", 0, 0, null, 240, dark);
    Check(dd.Pattern == "RGGB" && dd.Warning is null && dd.Source.Contains("couldn't confirm"), "Bayer: unclear frame keeps the header pattern");
    // ...but follows the Lights' correction when the header is the same.
    var dRef = BayerPatternService.Decide("RGGB", 0, 0, null, 240, dark, wrong);
    Check(dRef.Pattern == "GRBG" && dRef.Warning is null, "Bayer: an unclear calibration folder follows the Lights' correction");

    // A faint, nearly colourless frame still has to be called right or left alone — never flipped wrongly.
    var faint = Mosaic("GBRG", 240, 320, 0, 0, false, scale: 0.02);
    var df = BayerPatternService.Decide("GBRG", 0, 0, null, 240, faint);
    Check(df.Pattern == "GBRG" && df.Warning is null, $"Bayer: faint frame isn't flipped ({df.Source})");
    Console.WriteLine("Bayer pattern checks passed.");
}

await PlateSolveTests.RunAsync();

// Issue #100: Archive — naming, and a real archive / verify / delete round trip in a temp folder.
{
    Check(ArchiveService.BuildName("{Target}_{Date}_{Filters}", "HAT-P-37 b", "2026-12-19", ["V", "SR"], 120, "12_20_2026") == "HAT-P-37 b_2026-12-19_V-SR",
          "archive: {Date} token");
    Check(ArchiveService.BuildName("{Target}_{Night}_{Filters}", "HAT-P-37 b", "2026-12-19", ["V", "SR"], 120, "12_20_2026") == "HAT-P-37 b_2026-12-19_V-SR",
          "archive: name from the pattern");
    Check(ArchiveService.BuildName("{Target}:{Frames}", "a/b", "", [], 7, "") == "a_b_7", "archive: characters not allowed in a file name become _");
    Check(ArchiveService.DateFromFolderName("12_20_2026") == "2026-12-20" && ArchiveService.DateFromFolderName("WASP-12") is null,
          "archive: date from a folder name");

    var root = Path.Combine(Path.GetTempPath(), "tl_archive_test_" + Guid.NewGuid().ToString("N"));
    var night = Path.Combine(root, "src", "WASP-12 b", "12_20_2026");
    Directory.CreateDirectory(Path.Combine(night, "output"));
    try
    {
        // two tiny FITS frames (one .fz name: stored, not compressed) and a result file
        byte[] Fits(string obj, string date)
        {
            var cards = new[] { "SIMPLE  =                    T", "BITPIX  =                    8", "NAXIS   =                    0",
                                $"OBJECT  = '{obj}'", $"DATE-OBS= '{date}'", "END" };
            var hdr = new byte[2880];
            Array.Fill(hdr, (byte)' ');
            for (int i = 0; i < cards.Length; i++) System.Text.Encoding.ASCII.GetBytes(cards[i].PadRight(80)).CopyTo(hdr, i * 80);
            return hdr;
        }
        File.WriteAllBytes(Path.Combine(night, "a.fits"), Fits("WASP-12", "2026-12-20T03:00:00"));
        File.WriteAllBytes(Path.Combine(night, "b.fits.fz"), Fits("WASP-12", "2026-12-20T04:00:00"));
        File.WriteAllText(Path.Combine(night, "output", "AAVSO_report.txt"), "#TYPE=EXOPLANET\n");
        var scan = ArchiveService.Scan(night);
        Check(scan.Target == "WASP-12" && scan.Night == "2026-12-19" && scan.Frames.Count == 2 && scan.Others.Count == 1,
              $"archive: scan reads OBJECT and the evening date ({scan.Target}, {scan.Night})");
        var name = ArchiveService.BuildName(ArchiveService.DefaultPattern, scan.Target!, scan.Night!, scan.Filters, scan.Frames.Count, scan.FolderName);
        var dir = Path.Combine(root, "archive", name);
        var res = ArchiveService.ArchiveAsync(scan, dir, name, scan.Target!, scan.Night!, "test", null, default).GetAwaiter().GetResult();
        Check(res.Ok && File.Exists(Path.Combine(dir, name + "_frames.zip")) && File.Exists(Path.Combine(dir, "output", "AAVSO_report.txt"))
              && File.Exists(Path.Combine(dir, "archive_manifest.txt")) && !File.Exists(Path.Combine(dir, name + "_frames.zip.partial")),
              $"archive: zip, copied results and manifest written ({res.Message})");
        using (var z = System.IO.Compression.ZipFile.OpenRead(Path.Combine(dir, name + "_frames.zip")))
        {
            var fz = z.GetEntry("b.fits.fz");
            Check(fz is not null && fz.CompressedLength == fz.Length, "archive: .fz frames are stored without compression");
        }
        Check(ArchiveService.FindArchived(night, Path.Combine(root, "archive")) == name, "archive: found again by its manifest");
        var marked = ArchiveService.MarkArchivedAsync(night).GetAwaiter().GetResult();
        Check(!Directory.Exists(night) && Path.GetFileName(marked) == ArchiveService.MarkPrefix + Path.GetFileName(night) && Directory.GetFiles(marked, "*", SearchOption.AllDirectories).Length == 3,
              "archive: the source folder is renamed ARCHIVED_, with every file still in it");
        Check(ArchiveService.IsMarked(marked) && ArchiveService.IsMarked(Path.Combine(marked, "sub")) && !ArchiveService.IsMarked(night), "archive: an ARCHIVED_ folder, and one inside it, count as archived");
    }
    finally { try { Directory.Delete(root, true); } catch { } }
    Console.WriteLine("Archive checks passed.");
}
ArchiveTests.Run();
PixelPromptTests.Run();
UserGuideTests.Run();
SmallScreenTests.Run();
PlaySpeedTests.Run();
FieldScanPopOutTests.Run();   // last: it starts Avalonia's headless platform
