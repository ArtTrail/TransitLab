using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace TransitLab.Services;

/// <summary>
/// "White rat" logging: records what the user does, in the diagnostics (session) log only.
/// Every button, checkbox and radio-button click, menu choice, tab change, drop-down choice,
/// typed field (when the user leaves it changed) and window opened or closed, with the window
/// and tab it happened in. Class handlers, so every window and control is covered with no
/// per-control code. Only user actions are logged: values the app sets itself are not.
/// Ported from FITS Calibrator 3.0.0 (issue #85). Password boxes are never logged by value.
/// </summary>
public static class UiActivityLogger
{
    private static bool _started;
    private static readonly ConditionalWeakTable<TextBox, string> TextAtFocus = new();

    public static void Start()
    {
        if (_started) return;
        _started = true;

        // Button covers CheckBox, RadioButton and ToggleButton too; their Click fires after the toggle.
        Button.ClickEvent.AddClassHandler<Button>((b, _) => Safe(() => OnButton(b)), handledEventsToo: true);
        MenuItem.ClickEvent.AddClassHandler<MenuItem>((m, _) => Safe(() => OnMenu(m)), handledEventsToo: true);

        InputElement.GotFocusEvent.AddClassHandler<TextBox>((t, _) => Safe(() =>
        {
            TextAtFocus.Remove(t);
            TextAtFocus.Add(t, t.Text ?? "");
        }), handledEventsToo: true);
        InputElement.LostFocusEvent.AddClassHandler<TextBox>((t, _) => Safe(() => OnTextLeft(t)), handledEventsToo: true);

        SelectingItemsControl.SelectionChangedEvent.AddClassHandler<ComboBox>((c, e) => Safe(() => OnCombo(c, e)), handledEventsToo: true);
        SelectingItemsControl.SelectionChangedEvent.AddClassHandler<TabControl>((t, e) => Safe(() => OnTab(t, e)), handledEventsToo: true);

        Window.WindowOpenedEvent.AddClassHandler<Window>((w, _) => Safe(() => Log($"Window opened: \"{w.Title}\"")));
        Window.WindowClosedEvent.AddClassHandler<Window>((w, _) => Safe(() => Log($"Window closed: \"{w.Title}\"")));
    }

    /// <summary>A file or folder chosen in a picker (or the picker cancelled).</summary>
    public static void Picked(string title, string? path) =>
        Log(path is null ? $"Picker \"{title}\": cancelled" : $"Picker \"{title}\": {path}");

    // ── Pickers ─────────────────────────────────────────────────────────────────────────
    // Drop-in replacements for the IStorageProvider calls: they open the same picker and log
    // what was chosen (or that it was cancelled) with the picker's title.

    public static async Task<IReadOnlyList<IStorageFile>> OpenFilePickerLoggedAsync(
        this IStorageProvider sp, FilePickerOpenOptions options)
    {
        var r = await sp.OpenFilePickerAsync(options);
        Safe(() => Picked(options.Title ?? "Open file",
            r.Count == 0 ? null : string.Join("; ", r.Select(f => f.TryGetLocalPath() ?? f.Name))));
        return r;
    }

    public static async Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerLoggedAsync(
        this IStorageProvider sp, FolderPickerOpenOptions options)
    {
        var r = await sp.OpenFolderPickerAsync(options);
        Safe(() => Picked(options.Title ?? "Choose folder",
            r.Count == 0 ? null : string.Join("; ", r.Select(f => f.TryGetLocalPath() ?? f.Name))));
        return r;
    }

    public static async Task<IStorageFile?> SaveFilePickerLoggedAsync(
        this IStorageProvider sp, FilePickerSaveOptions options)
    {
        var r = await sp.SaveFilePickerAsync(options);
        Safe(() => Picked(options.Title ?? "Save file", r is null ? null : r.TryGetLocalPath() ?? r.Name));
        return r;
    }

    private static void Log(string msg) => SessionLogService.Write("[UI] " + msg);

    private static void Safe(Action a) { try { a(); } catch { /* logging must never break the UI */ } }

    // ── Handlers ────────────────────────────────────────────────────────────────────────

    private static void OnButton(Button b)
    {
        var where = Where(b);
        var label = Label(b);
        switch (b)
        {
            case RadioButton r:
                if (r.IsChecked == true) Log($"{where}: chose \"{label}\"");
                break;
            case CheckBox c:
                Log($"{where}: \"{label}\" {(c.IsChecked == true ? "ticked" : "unticked")}");
                break;
            case ToggleButton t:
                Log($"{where}: \"{label}\" {(t.IsChecked == true ? "on" : "off")}");
                break;
            default:
                Log($"{where}: clicked \"{label}\"");
                break;
        }
    }

    private static void OnMenu(MenuItem m)
    {
        if (m.ItemCount > 0) return;                    // a submenu opening, not a choice
        var path = m.GetLogicalAncestors().OfType<MenuItem>().Reverse()
                    .Select(x => Clean(x.Header?.ToString())).Append(Clean(m.Header?.ToString()));
        Log($"Menu: {string.Join(" → ", path)}");
    }

    private static void OnTextLeft(TextBox t)
    {
        if (!TextAtFocus.TryGetValue(t, out var before)) return;
        TextAtFocus.Remove(t);
        var now = t.Text ?? "";
        if (now == before) return;
        var where = Where(t);
        var label = Label(t);
        // Never write a password (e.g. the AAVSO password on the Results tab) to the log.
        if (t.PasswordChar != default || t.Classes.Contains("secret"))
        {
            Log($"{where}: \"{label}\" edited (hidden)");
            return;
        }
        // Multi-line text (feedback descriptions and the like) is summarised, not copied.
        if (t.AcceptsReturn || now.Length > 300)
            Log($"{where}: \"{label}\" edited ({now.Length} characters)");
        else
            Log($"{where}: \"{label}\" = \"{now}\" (was \"{before}\")");
    }

    private static void OnCombo(ComboBox c, SelectionChangedEventArgs e)
    {
        if (!(c.IsDropDownOpen || c.IsKeyboardFocusWithin || c.IsPointerOver)) return;   // set by the app
        if (e.AddedItems.Count == 0) return;
        Log($"{Where(c)}: \"{Label(c)}\" = \"{ItemText(e.AddedItems[0])}\"");
    }

    private static void OnTab(TabControl t, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, t)) return;      // a ComboBox inside a tab bubbles up here
        if (!(t.IsKeyboardFocusWithin || t.IsPointerOver)) return;
        if (e.AddedItems.Count == 0) return;
        Log($"{WindowTitle(t)}: tab \"{ItemText(e.AddedItems[0])}\"");
    }

    // ── Descriptions ────────────────────────────────────────────────────────────────────

    private static string Where(Control c)
    {
        var w = WindowTitle(c);
        var tab = c.GetLogicalAncestors().OfType<TabItem>().FirstOrDefault();
        return tab is null ? w : $"{w} · {Clean(tab.Header?.ToString())}";
    }

    private static string WindowTitle(Control c) =>
        TopLevel.GetTopLevel(c) is Window w && !string.IsNullOrEmpty(w.Title) ? w.Title! : "Window";

    private static string Label(Control c)
    {
        var auto = Avalonia.Automation.AutomationProperties.GetName(c);
        if (!string.IsNullOrWhiteSpace(auto)) return auto;

        if (c is ContentControl cc && cc.Content is string s && s.Trim().Length > 0)
        {
            var text = Clean(s);
            if (c is CheckBox) return text;              // a checkbox's own text is its label
            // A bare "Browse" says little: add the field it belongs to (same row or panel only).
            var near = NearbyLabel(c, 1);
            return near is null || near == text ? text : $"{near}: {text}";
        }
        if (c is ContentControl cc2 && cc2.Content is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
            return Clean(tb.Text);
        if (c is TextBox t && !string.IsNullOrWhiteSpace(t.Watermark?.ToString()))
            return NearbyLabel(c) ?? Clean(t.Watermark!.ToString());
        return RowLabel(c) ?? NearbyLabel(c) ?? c.Name ?? c.GetType().Name;
    }

    /// <summary>For a control inside a table row (e.g. the Excl tick box in the frame list):
    /// "column header: row item", e.g. "Excl: HATP-68261213103016.FITS".</summary>
    private static string? RowLabel(Control c)
    {
        var cell = c.GetVisualAncestors().FirstOrDefault(a => a.GetType().Name == "DataGridCell");
        if (cell is null) return null;
        var item = c.DataContext;
        if (item is null) return null;
        string? rowText = null;
        foreach (var prop in new[] { "Filename", "FileName", "Name", "Title", "Label" })
        {
            var v = item.GetType().GetProperty(prop)?.GetValue(item) as string;
            if (!string.IsNullOrWhiteSpace(v)) { rowText = v.Trim(); break; }   // as-is: file names keep their underscores
        }
        if (rowText is null) return null;
        var col = cell.GetType().GetProperty("OwningColumn",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(cell);
        var header = Clean((col?.GetType().GetProperty("Header")?.GetValue(col))?.ToString());
        return string.IsNullOrEmpty(header) ? rowText : $"{header}: {rowText}";
    }

    /// <summary>The caption of the row a control sits in: a TextBlock or CheckBox in the same Grid row
    /// (or the first one in the same StackPanel). Controls inside a NumericUpDown use its row.</summary>
    private static string? NearbyLabel(Control c, int maxDepth = 2)
    {
        Control target = c.GetLogicalAncestors().OfType<NumericUpDown>().FirstOrDefault() ?? c;
        for (int depth = 0; depth < maxDepth && target.Parent is Panel p; depth++)
        {
            // The closest caption before the control: in a Grid, in the same row and an earlier
            // column; in any other panel, the nearest one before it.
            int idx = p.Children.IndexOf(target);
            int row = Grid.GetRow(target), col = Grid.GetColumn(target);
            for (int i = (p is Grid ? p.Children.Count : idx) - 1; i >= 0; i--)
            {
                var sib = p.Children[i];
                if (ReferenceEquals(sib, target)) continue;
                if (p is Grid && (Grid.GetRow(sib) != row || Grid.GetColumn(sib) >= col)) continue;
                var cap = Caption(sib, c);
                if (cap is not null) return cap;
            }
            target = p;
        }
        return null;
    }

    private static string? Caption(Control sib, Control self)
    {
        if (sib is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text) && !tb.Classes.Contains("hint"))
            return Clean(tb.Text);
        if (sib is CheckBox cb && !ReferenceEquals(cb, self) && cb.Content is string s && s.Trim().Length > 0)
            return Clean(s);
        return null;
    }

    private static string ItemText(object? item) => item switch
    {
        null => "",
        HeaderedContentControl h => Clean(h.Header?.ToString()),
        ContentControl cc => Clean(cc.Content?.ToString()),
        _ => Clean(item.ToString()),
    };

    private static string Clean(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("_", "").Replace("\r", " ").Replace("\n", " ").Trim().TrimEnd(':').Trim();
        return s.Length > 80 ? s[..77] + "…" : s;
    }
}
