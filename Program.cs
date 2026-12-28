using Avalonia;
using System;

namespace TransitLab;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // Update self-test (#125): the real update path (UpdateInstaller) against a release list at args[1] (a
        // local server in tests), as if this TransitLab were version args[2]. macOS/Linux: installs over this copy
        // once it has quit; --no-relaunch skips reopening it. Windows: stops once the installer is checked.
        if (args.Length > 2 && args[0] == "--selftest-update")
        {
            SelfTestUpdateAsync(args[1], args[2], relaunch: !Array.Exists(args, a => a == "--no-relaunch")).GetAwaiter().GetResult();
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    static async System.Threading.Tasks.Task SelfTestUpdateAsync(string apiUrl, string asVersion, bool relaunch)
    {
        Services.SessionLogService.Initialize($"v{AppInfo.Version} (selftest-update)");
        Services.UpdateService.ApiUrl = apiUrl;
        var info = await Services.UpdateService.CheckInstallerAsync(asVersion);
        Console.WriteLine(info is null ? "no update found" : $"update: {info.Version} {info.AssetName} sig={(info.SignatureUrl is null ? "none" : "yes")}");
        if (info is null) return;
        var outcome = await Services.UpdateInstaller.PrepareAsync(info, null, relaunch);
        Console.WriteLine($"prepare: {(outcome.Ok ? "OK" : "REFUSED")} {outcome.Reason}");
        if (outcome.InstallerPath is not null) { Console.WriteLine($"installer checked: {outcome.InstallerPath}"); Services.UpdateInstaller.Discard(outcome); }
        if (outcome.RestartScript is not null)
        {
            Services.UpdateInstaller.StartRestartScript(outcome.RestartScript);
            Console.WriteLine($"restart script started; log: {Services.UpdateInstaller.LogPath}");
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
