using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TransitLab.Services;

namespace TransitLab.Views;

/// <summary>
/// Builds the body of the "What's New" popup: the version's highlights first and emphasized,
/// then the other brief items, then a pointer to Help → Revision History for details.
/// Public so the UI harness can render it.
/// </summary>
public static class WhatsNewContent
{
    public static Control? Build(string version)
    {
        var panel = new StackPanel { Spacing = 6, Margin = new Thickness(18, 14, 18, 10) };
        var wn = WhatsNewData.For(version);
        if (wn is not null)
        {
            panel.Children.Add(Heading("Highlights"));
            foreach (var h in wn.Highlights)
                panel.Children.Add(Item(h, emphasized: true));
            if (wn.Other.Length > 0)
            {
                var also = Heading("Also in this version");
                also.Margin = new Thickness(0, 10, 0, 0);
                panel.Children.Add(also);
                foreach (var o in wn.Other)
                    panel.Children.Add(Item(o, emphasized: false));
            }
        }
        else
        {
            // No short list for this version: fall back to its Rev History bullets.
            var entry = RevisionHistoryData.All.FirstOrDefault(e => e.Version == version);
            if (entry is null) return null;
            foreach (var b in entry.Bullets)
                panel.Children.Add(new TextBlock { Text = b, TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        }
        panel.Children.Add(new TextBlock
        {
            Text         = "Details: Help → Revision History.",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 13,
            FontStyle    = FontStyle.Italic,
            Opacity      = 0.75,
            Margin       = new Thickness(0, 12, 0, 0),
        });
        return panel;
    }

    private static TextBlock Heading(string text) => new()
    {
        Text       = text,
        FontSize   = 15,
        FontWeight = FontWeight.Bold,
    };

    private static Control Item(string text, bool emphasized)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var dot = new TextBlock
        {
            Text = "•", Margin = new Thickness(2, 0, 8, 0),
            FontSize = emphasized ? 15 : 13,
        };
        if (emphasized) dot.Foreground = Brushes.Gold;
        var tb = new TextBlock
        {
            Text         = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize     = emphasized ? 15 : 13,
            FontWeight   = emphasized ? FontWeight.SemiBold : FontWeight.Normal,
        };
        Grid.SetColumn(tb, 1);
        grid.Children.Add(dot);
        grid.Children.Add(tb);
        return grid;
    }
}
