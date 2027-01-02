using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TransitLab.ViewModels;

namespace TransitLab.Views.Controls;

/// <summary>
/// The selected Field Scan star's title, detail line and light curves (issue #138). The Field Scan
/// tab shows one with a Pop Out button; the pop-out window shows a second one with Previous / Next.
/// The plots draw from the view model, so both instances follow the same selection.
/// </summary>
public partial class FieldScanDetailView : UserControl
{
    /// <summary>Pop Out was clicked (the tab's instance).</summary>
    public event Action? PopOutRequested;
    /// <summary>Previous (−1) or Next (+1) was clicked (the pop-out's instance).</summary>
    public event Action<int>? StepRequested;

    public FieldScanDetailView() => InitializeComponent();

    /// <summary>Connects both plots to <paramref name="vm"/>; null disconnects them (so a closed
    /// pop-out no longer listens to the view model's events).</summary>
    public void Attach(FieldScanViewModel? vm)
    {
        Plot.ViewModel = vm;
        ZtfPlot.ViewModel = vm;
    }

    /// <summary>For the pop-out: Previous / Next instead of Pop Out.</summary>
    public void ShowStepButtons()
    {
        PopOutButton.IsVisible = false;
        PreviousButton.IsVisible = true;
        NextButton.IsVisible = true;
    }

    private void OnPopOutClick(object? sender, RoutedEventArgs e) => PopOutRequested?.Invoke();
    private void OnPreviousClick(object? sender, RoutedEventArgs e) => StepRequested?.Invoke(-1);
    private void OnNextClick(object? sender, RoutedEventArgs e) => StepRequested?.Invoke(+1);
}
