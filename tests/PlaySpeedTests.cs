using System.Reflection;
using System.Text.Json.Nodes;
using TransitLab.Services;
using TransitLab.ViewModels;

// #128: the Image Analysis tab's playback Speed is kept in the settings file between sessions.
static class PlaySpeedTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("play speed: " + message);
    }

    public static void Run()
    {
        var path = (string)typeof(ConfigService).GetField("ConfigPath", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Check(Environment.GetEnvironmentVariable("TRANSITLAB_DATA_DIR") is { Length: > 0 } dir && Path.GetFullPath(path).StartsWith(Path.GetFullPath(dir)),
              "the settings file is in the test's data folder: " + path);
        var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
        try
        {
            // A session changes the Speed; the next one starts with it, read back from the file.
            var first = new FrameAnalysisViewModel();
            first.Init(ConfigService.Load());
            first.PlaySpeed = 3.5;
            var next = new MainWindowViewModel();   // as TransitLab starts: it reads the settings file
            Check(next.FrameAnalysis.PlaySpeed == 3.5, $"the next session starts at {next.FrameAnalysis.PlaySpeed}");

            // Settings from before #128, and values the slider can't show.
            foreach (var (saved, expected) in new (double?, double)[] { (null, 2.0), (7, 5), (0.1, 0.5), (2.3, 2.5), (-1, 0.5) })
            {
                var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                json.Remove("ImageAnalysisPlaySpeed");
                if (saved is { } v) json["ImageAnalysisPlaySpeed"] = v;
                File.WriteAllText(path, json.ToJsonString());
                var vm = new FrameAnalysisViewModel();
                vm.Init(ConfigService.Load());
                Check(vm.PlaySpeed == expected, $"saved {saved?.ToString() ?? "nothing"}: starts at {vm.PlaySpeed}, not {expected}");
            }
        }
        finally
        {
            if (before is null) File.Delete(path); else File.WriteAllBytes(path, before);
        }
        Console.WriteLine("Play speed checks passed.");
    }
}
