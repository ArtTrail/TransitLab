using System.Reflection;
using TransitLab.ViewModels;

// EXOTIC's "re-enter the pixel coordinates?" question: Auto mode keeps the Target X,Y only when the
// two positions are as close as proper motion explains, and asks the user otherwise.
static class PixelPromptTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("pixel prompt: " + message);
    }

    static bool Large(MainWindowViewModel vm, int ix, int iy, int cx, int cy)
    {
        var prompt = $"Warning: The Y Pixel Coordinate entered does not match the target's Declination.\n" +
                     $"Your input pixel coordinates: [{ix}, {iy}]\nEXOTIC's calculated pixel coordinates: [{cx}, {cy}]\n" +
                     "Would you like to re-enter the pixel coordinates? (y/n): ";
        foreach (var f in new[] { "_exoticInputXY", "_exoticCalculatedXY" })
            typeof(MainWindowViewModel).GetField(f, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, null);
        return (bool)typeof(MainWindowViewModel).GetMethod("IsLargePixelMismatch", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, new object[] { prompt })!;
    }

    static bool LargeText(MainWindowViewModel vm, string lines)
    {
        foreach (var f in new[] { "_exoticInputXY", "_exoticCalculatedXY" })
            typeof(MainWindowViewModel).GetField(f, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, null);
        return (bool)typeof(MainWindowViewModel).GetMethod("IsLargePixelMismatch", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, new object[] { lines + "Would you like to re-enter the pixel coordinates? (y/n): " })!;
    }

    public static void Run()
    {
        // The allowance: 5 px, plus twice the motion since 2000 in pixels.
        Check(Math.Abs(MainWindowViewModel.AllowedPixelShift("", "", "5.01", 2026) - 5) < 1e-9, "no proper motion: 5 px");
        Check(Math.Abs(MainWindowViewModel.AllowedPixelShift("300", "400", "0.5", 2026) - (5 + 2 * 0.5 * 26 / 0.5)) < 1e-9,
              "500 mas/yr at 0.5\"/px over 26 years: 5 + 52 px");
        Check(Math.Abs(MainWindowViewModel.AllowedPixelShift("300", "400", "", 2026) - (5 + 2 * 13)) < 1e-9, "no pixel scale: 1\"/px");

        var vm = new MainWindowViewModel();
        var et = vm.EquipmentTarget;
        et.PmRa = "-23.7"; et.PmDec = "-21.3"; et.PixelScale = "5.01";      // Qatar-9 on a MicroObservatory frame
        Check(Large(vm, 453, 307, 453, 385), "78 px apart is asked about");
        Check(!Large(vm, 453, 384, 453, 385), "1 px apart is kept");
        Check(!Large(vm, 450, 384, 453, 385), "3 px apart is kept");
        // The pre-release prints floats, after a time stamp.
        Check(LargeText(vm, "[11:35] Your input pixel coordinates: [453, 307]\n[11:35] EXOTIC's calculated pixel coordinates: [453.2266465838459, 385.79411324808873]\n"),
              "the pre-release's float position 79 px away is asked about");
        Check(!LargeText(vm, "[11:35] Your input pixel coordinates: [453, 385]\n[11:35] EXOTIC's calculated pixel coordinates: [453.0, 386.0]\n"),
              "the pre-release's float position 1 px away is kept");
        et.PmRa = "3000"; et.PmDec = "0"; et.PixelScale = "1";              // a very fast star at 1"/px
        Check(!Large(vm, 400, 300, 400, 370), "70 px apart is kept for a star that moved about 78\" since 2000");
        Check(Large(vm, 400, 300, 400, 500), "200 px apart is still asked about");

        // Without both positions the question is answered as before.
        typeof(MainWindowViewModel).GetField("_exoticInputXY", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, null);
        typeof(MainWindowViewModel).GetField("_exoticCalculatedXY", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, null);
        Check(!(bool)typeof(MainWindowViewModel).GetMethod("IsLargePixelMismatch", BindingFlags.NonPublic | BindingFlags.Instance)!
                  .Invoke(vm, new object[] { "Would you like to re-enter the pixel coordinates? (y/n): " })!,
              "with no positions printed, the stored one is kept");

        Console.WriteLine("Pixel prompt checks passed.");
    }
}
