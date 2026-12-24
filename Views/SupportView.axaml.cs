using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TransitLab.Services;

namespace TransitLab.Views;

/// <summary>Help → Support (issue #93): support email and the Exoplanet Watch Slack.</summary>
public partial class SupportView : UserControl
{
    public const string SupportEmail = "art.trail@icloud.com";

    /// <summary>Exoplanet Watch Slack invite, from NASA's Exoplanet Watch checklist page (2026-12-13).
    /// Shared-invite links can expire; the dialog also names the workspace and the NASA page.</summary>
    public const string SlackInviteUrl = "https://join.slack.com/t/uol-ets/shared_invite/zt-3uu2uempi-E5xTBKIY1d5WHCr7FxuljA";

    public SupportView() => InitializeComponent();

    /// <summary>Set by the main window: opens Help → Submit Feedback.</summary>
    public Action? OpenFeedback { get; set; }

    private void OnFeedbackClick(object? sender, RoutedEventArgs e) => OpenFeedback?.Invoke();

    private void OnEmailClick(object? sender, RoutedEventArgs e) =>
        Open($"mailto:{SupportEmail}?subject={Uri.EscapeDataString($"TransitLab {AppInfo.Version} support")}");

    private void OnSlackClick(object? sender, RoutedEventArgs e) => Open(SlackInviteUrl);

    private async void OnCopyEmailClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } cb) return;
        await cb.SetTextAsync(SupportEmail);
        CopiedText.IsVisible = true;
        await Task.Delay(2000);
        Dispatcher.UIThread.Post(() => CopiedText.IsVisible = false);
    }

    private void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            OpenErrorText.IsVisible = false;
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Support] Could not open {target}: {ex.Message}");
            OpenErrorText.Text = target.StartsWith("mailto:")
                ? $"No email app opened. Copy the address and write to {SupportEmail} from your email."
                : "The web browser didn't open. Type uol-ets.slack.com into your browser, or find the invite on NASA's Exoplanet Watch web page.";
            OpenErrorText.IsVisible = true;
        }
    }
}
