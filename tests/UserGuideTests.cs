using System.Text;
using System.Text.RegularExpressions;
using TransitLab.Services;

// The User Guide (Views/Tabs/InstructionsView.axaml) and its PDF (Help → Save User Guide as PDF).
static class UserGuideTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("user guide: " + message);
    }

    internal static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "TransitLab.csproj"))) return d.FullName;
        throw new Exception("user guide: TransitLab.csproj not found above " + AppContext.BaseDirectory);
    }

    public static void Run()
    {
        var root  = RepoRoot();
        var xaml  = File.ReadAllText(Path.Combine(root, "Views", "Tabs", "InstructionsView.axaml"));

        // Every table-of-contents link goes to a section that exists.
        var names = Regex.Matches(xaml, "x:Name=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        var tags  = Regex.Matches(xaml, "Tag=\"([^\"]+)\"\\s+Click=\"TocClick\"").Select(m => m.Groups[1].Value).ToList();
        Check(tags.Count >= 20, $"the table of contents has its links ({tags.Count})");
        foreach (var t in tags) Check(names.Contains(t), $"the table of contents link {t} has a section");

        // Every screenshot exists, and every file in Assets/Guide is used.
        var used = Regex.Matches(xaml, "Source=\"/Assets/Guide/([^\"]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        Check(used.Count >= 15, $"the guide shows its screenshots ({used.Count})");
        foreach (var f in used) Check(File.Exists(Path.Combine(root, "Assets", "Guide", f)), $"screenshot {f} exists");
        foreach (var f in Directory.GetFiles(Path.Combine(root, "Assets", "Guide")))
            Check(used.Contains(Path.GetFileName(f)), $"Assets/Guide/{Path.GetFileName(f)} is used in the guide");

        // "section N" refers to a numbered section that exists.
        var numbered = Regex.Matches(xaml, "Classes=\"h2\" Text=\"(\\d+)\\.").Select(m => int.Parse(m.Groups[1].Value)).ToHashSet();
        Check(numbered.SetEquals(Enumerable.Range(1, numbered.Count)), "the sections are numbered 1, 2, 3 … without gaps");
        foreach (Match m in Regex.Matches(xaml, "section (\\d+)"))
            Check(numbered.Contains(int.Parse(m.Groups[1].Value)), $"'{m.Value}' names a section that exists");

        // The PDF: real pages, links to the sections, and screenshots stored without loss.
        var png = File.ReadAllBytes(Path.Combine(root, "Assets", "Guide", "tab_data.png"));
        var blocks = new List<UserGuidePdfService.Block>
        {
            new(UserGuidePdfService.Kind.H2, "Table of Contents"),
            new(UserGuidePdfService.Kind.Link, "1.  Data tab", Anchor: "Sec1"),
            new(UserGuidePdfService.Kind.Link, "2.  Image Analysis tab", Anchor: "Sec2"),
            new(UserGuidePdfService.Kind.H2, "1.  Data tab", Anchor: "Sec1"),
            new(UserGuidePdfService.Kind.Image, "", Png: png, PixelWidth: 1400, PixelHeight: 950),
            new(UserGuidePdfService.Kind.Caption, "The Data tab."),
            new(UserGuidePdfService.Kind.Text, string.Join(" ", Enumerable.Repeat("Long text, σ ✓ ⚠ → T₁₄, wraps across lines and pages.", 300))),
            new(UserGuidePdfService.Kind.Note, "Note: AAVSO upload is not part of the automated sequence."),
            new(UserGuidePdfService.Kind.H2, "2.  Image Analysis tab", Anchor: "Sec2"),
            new(UserGuidePdfService.Kind.Text, "• Indented and bold.", Indent: 14, Bold: true),
        };
        using var ms = new MemoryStream();
        UserGuidePdfService.Render(blocks, ms, "9.9.9", new DateTime(2026, 12, 24));
        var pdf   = ms.ToArray();
        var text  = Encoding.Latin1.GetString(pdf);
        var pages = Regex.Matches(text, "/Type /Page\\b").Count;
        Check(text.StartsWith("%PDF-"), "the PDF starts like a PDF");
        Check(pages >= 5, $"the PDF has a title page, contents, and the sections on their own pages ({pages} pages)");
        Check(text.Contains("/Subtype /Image") && !text.Contains("/DCTDecode"), "screenshots are stored without JPEG loss");
        Check(text.Contains("/Sec1") && text.Contains("/Sec2"), "the contents link to the sections");
        Check(text.Contains("TransitLab User Guide v9.9.9"), "the PDF is titled with the version");
        Console.WriteLine($"User Guide checks passed ({tags.Count} sections, {used.Count} screenshots, test PDF {pages} pages, {pdf.Length / 1024} KB).");
    }
}
