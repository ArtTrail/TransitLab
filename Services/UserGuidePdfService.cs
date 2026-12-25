using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using SkiaSharp;

namespace TransitLab.Services;

/// <summary>
/// Help → Save User Guide as PDF. The PDF is made from the User Guide window's own content
/// (InstructionsView), so it always matches the guide in this version: <see cref="Collect"/>
/// walks the guide's controls into a list of blocks, and <see cref="Render"/> lays them out on
/// Letter pages with SkiaSharp's PDF back end (the renderer Avalonia itself uses), with real,
/// searchable text, the screenshots, and a table of contents with page numbers and links.
/// </summary>
public static class UserGuidePdfService
{
    // ── The guide as blocks ──────────────────────────────────────────────────────────────

    public enum Kind { H2, H3, Text, Caption, Note, Link, Image }

    public sealed record Block(Kind Kind, string Text, float Indent = 0, bool Bold = false,
        bool Italic = false, Color? Color = null, string? Anchor = null, byte[]? Png = null,
        int PixelWidth = 0, int PixelHeight = 0, float SpaceBefore = 0);

    /// <summary>Walks a User Guide view into blocks. Call on the UI thread.</summary>
    public static List<Block> Collect(Views.Tabs.InstructionsView guide)
    {
        var panel = guide.FindControl<StackPanel>("ContentPanel")
                    ?? throw new InvalidOperationException("The User Guide has no ContentPanel.");
        var blocks = new List<Block>();
        Walk(panel, blocks);
        return blocks;
    }

    private static void Walk(ILogical parent, List<Block> blocks)
    {
        foreach (var child in parent.LogicalChildren)
        {
            switch (child)
            {
                case TextBlock tb:
                    AddText(tb, blocks);
                    break;
                case Button { Tag: string anchor } b when b.Classes.Contains("link"):
                    blocks.Add(new Block(Kind.Link, b.Content?.ToString() ?? "", Anchor: anchor));
                    break;
                case Border { Child: Image { Source: Bitmap bmp } } shot when shot.Classes.Contains("shot"):
                    using (var ms = new MemoryStream())
                    {
                        bmp.Save(ms);
                        blocks.Add(new Block(Kind.Image, "", Png: ms.ToArray(),
                            PixelWidth: bmp.PixelSize.Width, PixelHeight: bmp.PixelSize.Height));
                    }
                    break;
                case Border { Child: TextBlock note } box when box.Classes.Contains("note"):
                    blocks.Add(new Block(Kind.Note, note.Text ?? ""));
                    break;
                case Control c:
                    Walk(c, blocks);
                    break;
            }
        }
    }

    private static void AddText(TextBlock tb, List<Block> blocks)
    {
        var text = tb.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        var cls = tb.Classes;
        var top = (float)tb.Margin.Top;
        if (cls.Contains("h2")) { blocks.Add(new Block(Kind.H2, text, Anchor: tb.Name)); return; }
        if (cls.Contains("h3")) { blocks.Add(new Block(Kind.H3, text, Anchor: tb.Name)); return; }
        if (cls.Contains("caption")) { blocks.Add(new Block(Kind.Caption, text)); return; }
        Color? color = tb.IsSet(TextBlock.ForegroundProperty) && tb.Foreground is ISolidColorBrush b ? b.Color : null;
        blocks.Add(new Block(Kind.Text, text,
            Indent: (float)tb.Margin.Left,
            Bold: tb.IsSet(TextBlock.FontWeightProperty) && tb.FontWeight >= FontWeight.SemiBold,
            Italic: cls.Contains("hint") || (tb.IsSet(TextBlock.FontStyleProperty) && tb.FontStyle == FontStyle.Italic),
            Color: color, SpaceBefore: top));
    }

    // ── Layout and drawing ───────────────────────────────────────────────────────────────

    private const float PageW = 612, PageH = 792;          // US Letter, in points
    private const float Left = 54, Right = 54, Top = 58, Bottom = 58;
    private const float ContentW = PageW - Left - Right;
    private const float IndentScale = 0.75f;               // guide indents are in pixels

    private static readonly SKColor Ink     = new(0x1A, 0x1A, 0x1A);
    private static readonly SKColor Accent  = new(0x1F, 0x5A, 0x7A);
    private static readonly SKColor Grey    = new(0x5A, 0x5A, 0x5A);
    private static readonly SKColor Rule    = new(0xC8, 0xC8, 0xC8);
    private static readonly SKColor NoteBox = new(0xB8, 0x86, 0x0B);

    /// <summary>Renders the blocks to a PDF. Safe to call off the UI thread.</summary>
    public static void Render(IReadOnlyList<Block> blocks, Stream output, string version, DateTime generated)
    {
        // Pass 1 finds the page of every section; pass 2 prints them in the table of contents.
        var pages = new Dictionary<string, int>();
        using (var scratch = new MemoryStream())
            new Writer(scratch, version, generated, pages, null).Run(blocks);
        new Writer(output, version, generated, new Dictionary<string, int>(), pages).Run(blocks);
    }

    private sealed class Writer
    {
        private readonly SKDocument _doc;
        private readonly string _version;
        private readonly DateTime _generated;
        private readonly Dictionary<string, int> _anchorPages;
        private readonly Dictionary<string, int>? _tocPages;
        private readonly Fonts _fonts = new();
        private SKCanvas? _canvas;
        private int _page;
        private float _y;

        public Writer(Stream output, string version, DateTime generated,
                      Dictionary<string, int> anchorPages, Dictionary<string, int>? tocPages)
        {
            _version = version; _generated = generated;
            _anchorPages = anchorPages; _tocPages = tocPages;
            _doc = SKDocument.CreatePdf(new SKManagedWStream(output), new SKDocumentPdfMetadata
            {
                Title    = $"TransitLab User Guide v{version}",
                Subject  = "TransitLab User Guide",
                Creator  = $"TransitLab {version}",
                Producer = "TransitLab",
                Creation = generated,
                Modified = generated,
                RasterDpi = 150,
                EncodingQuality = 101,   // lossless: screenshots are mostly text, which JPEG smears (the struct default, 0, is the worst JPEG)
            }) ?? throw new InvalidOperationException("SkiaSharp could not create a PDF document.");
        }

        public void Run(IReadOnlyList<Block> blocks)
        {
            TitlePage();
            NewPage();
            for (int i = 0; i < blocks.Count; i++)
            {
                // Keep a sub-heading with the screenshot under it.
                if (blocks[i].Kind == Kind.H3 && i + 1 < blocks.Count && blocks[i + 1].Kind == Kind.Image)
                    Need(30 + ImageSize(blocks[i + 1]).h + 30);
                Draw(blocks[i]);
            }
            _doc.EndPage();
            _doc.Close();
            _doc.Dispose();
        }

        private void TitlePage()
        {
            _canvas = _doc.BeginPage(PageW, PageH);
            _page = 1;
            float y = 250;
            DrawLine("TransitLab", Left, y, _fonts.Get(true, false), 40, Accent);
            y += 48;
            DrawLine("User Guide", Left, y, _fonts.Get(false, false), 28, Ink);
            y += 40;
            using (var p = new SKPaint { Color = Accent, StrokeWidth = 2, IsAntialias = true })
                _canvas.DrawLine(Left, y, PageW - Right, y, p);
            y += 30;
            DrawLine($"Version {_version}", Left, y, _fonts.Get(false, false), 14, Ink);
            y += 22;
            DrawLine("Exoplanet transit photometry via EXOTIC", Left, y, _fonts.Get(false, true), 12, Grey);
            y += 20;
            DrawLine($"Saved from TransitLab on {_generated:d MMMM yyyy}", Left, y, _fonts.Get(false, true), 10, Grey);
            DrawLine("github.com/ArtTrail/TransitLab", Left, PageH - Bottom, _fonts.Get(false, false), 10, Grey);
            _doc.EndPage();
        }

        private void NewPage()
        {
            if (_page >= 2) _doc.EndPage();
            _canvas = _doc.BeginPage(PageW, PageH);
            _page++;
            _y = Top;
            var f = _fonts.Get(false, false);
            DrawLine($"TransitLab User Guide · v{_version}", Left, PageH - 30, f, 8.5f, Grey);
            var num = $"Page {_page}";
            DrawLine(num, PageW - Right - Measure(num, f, 8.5f), PageH - 30, f, 8.5f, Grey);
            using var p = new SKPaint { Color = Rule, StrokeWidth = 0.5f };
            _canvas.DrawLine(Left, PageH - 42, PageW - Right, PageH - 42, p);
        }

        private bool AtTop => _y <= Top + 0.5f;

        private void Need(float height)
        {
            if (_y + height > PageH - Bottom && !AtTop) NewPage();
        }

        private void Draw(Block b)
        {
            switch (b.Kind)
            {
                case Kind.H2:
                    // Each section starts on a new page, except the table of contents.
                    if (b.Anchor is not null && !AtTop) NewPage();
                    else Need(60);
                    Anchor(b.Anchor);
                    Paragraph(b.Text, 0, _fonts.Get(true, false), 16, Accent, 20, before: 0, after: 4);
                    using (var p = new SKPaint { Color = Accent, StrokeWidth = 0.8f })
                        _canvas!.DrawLine(Left, _y, PageW - Right, _y, p);
                    _y += 8;
                    break;
                case Kind.H3:
                    Need(48);
                    Anchor(b.Anchor);
                    Paragraph(b.Text, 0, _fonts.Get(true, false), 12, Accent, 16, before: 6, after: 3);
                    break;
                case Kind.Text:
                {
                    var color = b.Color is { } c ? ForPaper(c) : Ink;
                    Paragraph(b.Text, b.Indent * IndentScale, _fonts.Get(b.Bold, b.Italic), 10, color, 13.6f,
                              before: Math.Min(b.SpaceBefore, 8) * IndentScale, after: 3.5f, keepLines: b.Bold ? 3 : 1);
                    break;
                }
                case Kind.Caption:
                    Paragraph(b.Text, 0, _fonts.Get(false, true), 8.5f, Grey, 11.5f, before: 1, after: 9);
                    break;
                case Kind.Note:
                    NoteBlock(b.Text);
                    break;
                case Kind.Link:
                    LinkLine(b);
                    break;
                case Kind.Image:
                    ImageBlock(b);
                    break;
            }
        }

        private void Anchor(string? name)
        {
            if (string.IsNullOrEmpty(name)) return;
            _anchorPages[name] = _page;
            _canvas!.DrawNamedDestinationAnnotation(new SKPoint(Left, _y), name);
        }

        private void LinkLine(Block b)
        {
            var f = _fonts.Get(false, false);
            const float size = 10.5f, lead = 15;
            Need(lead);
            var y = _y + size;
            DrawRuns(b.Text, Left + 8, y, f, size, Accent);
            float textRight = Left + 8 + Measure(b.Text, f, size);
            if (_tocPages is not null && b.Anchor is not null && _tocPages.TryGetValue(b.Anchor, out var pg))
            {
                var s = pg.ToString();
                var x = PageW - Right - Measure(s, f, size);
                DrawLine(s, x, y, f, size, Ink);
                using var dots = new SKPaint { Color = Rule, StrokeWidth = 0.6f, PathEffect = SKPathEffect.CreateDash(new[] { 1f, 2.5f }, 0) };
                if (x - 6 > textRight + 6) _canvas!.DrawLine(textRight + 6, y - 2, x - 6, y - 2, dots);
            }
            if (b.Anchor is not null)
                _canvas!.DrawLinkDestinationAnnotation(new SKRect(Left, _y, PageW - Right, _y + lead), b.Anchor);
            _y += lead;
        }

        private void NoteBlock(string text)
        {
            var f = _fonts.Get(false, false);
            const float size = 10, lead = 13.6f, pad = 7;
            var lines = Wrap(text, f, size, ContentW - 2 * pad);
            var h = lines.Count * lead + 2 * pad;
            Need(Math.Min(h, PageH - Top - Bottom));
            _y += 4;
            using (var p = new SKPaint { Color = NoteBox, Style = SKPaintStyle.Stroke, StrokeWidth = 1, IsAntialias = true })
                _canvas!.DrawRoundRect(new SKRect(Left, _y, PageW - Right, _y + h), 3, 3, p);
            var y = _y + pad;
            foreach (var line in lines) { DrawRuns(line, Left + pad, y + size, f, size, Ink); y += lead; }
            _y += h + 6;
        }

        private void ImageBlock(Block b)
        {
            using var img = SKImage.FromEncodedData(b.Png);
            if (img is null) return;
            var (w, h) = ImageSize(b);
            Need(h + 30);
            _y += 4;
            var rect = new SKRect(Left, _y, Left + w, _y + h);
            using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true })
                _canvas!.DrawImage(img, rect, paint);
            using (var p = new SKPaint { Color = Rule, Style = SKPaintStyle.Stroke, StrokeWidth = 0.6f })
                _canvas!.DrawRect(rect, p);
            _y += h + 5;
        }

        private static (float w, float h) ImageSize(Block b)
        {
            var w = Math.Min(b.PixelWidth * 0.75f, ContentW);       // 96 px per inch on screen
            var h = w * b.PixelHeight / b.PixelWidth;
            var maxH = PageH - Top - Bottom - 40;                     // leave room for the caption
            if (h > maxH) { w *= maxH / h; h = maxH; }
            return (w, h);
        }

        private void Paragraph(string text, float indent, SKTypeface face, float size, SKColor color, float lead,
                               float before, float after, int keepLines = 1)
        {
            _y += before;
            var lines = new List<string>();
            foreach (var para in text.Replace("\r", "").Split('\n'))
                lines.AddRange(para.Length == 0 ? new[] { "" } : Wrap(para, face, size, ContentW - indent));
            Need(Math.Min(lines.Count, keepLines) * lead);
            foreach (var line in lines)
            {
                Need(lead);
                DrawRuns(line, Left + indent, _y + size, face, size, color);
                _y += lead;
            }
            _y += after;
        }

        // ── Text helpers ─────────────────────────────────────────────────────────────────

        private List<string> Wrap(string text, SKTypeface face, float size, float width)
        {
            var lines = new List<string>();
            var line = new StringBuilder();
            float lineW = 0, spaceW = Measure(" ", face, size);
            foreach (var word in text.Split(' '))
            {
                var w = Measure(word, face, size);
                if (line.Length > 0 && lineW + spaceW + w > width)
                {
                    lines.Add(line.ToString()); line.Clear(); lineW = 0;
                }
                if (w > width)   // a long path or link: break it wherever it has to
                {
                    foreach (var ch in word)
                    {
                        var cw = Measure(ch.ToString(), face, size);
                        if (lineW + cw > width && line.Length > 0) { lines.Add(line.ToString()); line.Clear(); lineW = 0; }
                        line.Append(ch); lineW += cw;
                    }
                    continue;
                }
                if (line.Length > 0) { line.Append(' '); lineW += spaceW; }
                line.Append(word); lineW += w;
            }
            lines.Add(line.ToString());
            return lines;
        }

        private float Measure(string text, SKTypeface face, float size)
        {
            float w = 0;
            foreach (var (seg, tf) in _fonts.Segments(text, face))
            {
                using var paint = new SKPaint { Typeface = tf, TextSize = size };
                w += paint.MeasureText(seg);
            }
            return w;
        }

        private void DrawRuns(string text, float x, float baseline, SKTypeface face, float size, SKColor color)
        {
            foreach (var (seg, tf) in _fonts.Segments(text, face))
            {
                using var paint = new SKPaint { Color = color, IsAntialias = true, Typeface = tf, TextSize = size };
                _canvas!.DrawText(seg, x, baseline, paint);
                x += paint.MeasureText(seg);
            }
        }

        private void DrawLine(string text, float x, float baseline, SKTypeface face, float size, SKColor color)
            => DrawRuns(text, x, baseline, face, size, color);

        // The guide's own colors are made for a dark background: darken light ones for paper.
        private static SKColor ForPaper(Color c)
        {
            var lum = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255;
            var k = lum > 0.45 ? 0.55 : 1.0;
            return new SKColor((byte)(c.R * k), (byte)(c.G * k), (byte)(c.B * k));
        }
    }

    /// <summary>The body font in its four styles, plus a fallback font for any character it lacks
    /// (σ, ✓, ⚠, →, subscripts …), so nothing prints as an empty box.</summary>
    private sealed class Fonts
    {
        private static readonly string[] Families = { "Segoe UI", "Helvetica Neue", "Helvetica", "DejaVu Sans", "Liberation Sans", "Arial" };
        private readonly Dictionary<(bool, bool), SKTypeface> _faces = new();
        private readonly Dictionary<(int, SKTypeface), SKTypeface> _fallback = new();
        private List<SKTypeface>? _symbols;

        private List<SKTypeface> SymbolFaces() => _symbols ??=
            new[] { "Segoe UI Symbol", "Apple Symbols", "DejaVu Sans", "Noto Sans Symbols", "Noto Sans Symbols2" }
                .Select(f => SKFontManager.Default.MatchFamily(f))
                .Where(t => t is not null).Select(t => t!).ToList();

        public SKTypeface Get(bool bold, bool italic)
        {
            if (_faces.TryGetValue((bold, italic), out var tf)) return tf;
            var style = new SKFontStyle(bold ? SKFontStyleWeight.SemiBold : SKFontStyleWeight.Normal,
                                        SKFontStyleWidth.Normal,
                                        italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
            foreach (var fam in Families)
            {
                var t = SKFontManager.Default.MatchFamily(fam, style);
                if (t is not null) { tf = t; break; }
            }
            tf ??= SKTypeface.FromFamilyName(null, style) ?? SKTypeface.Default;
            _faces[(bold, italic)] = tf;
            return tf;
        }

        public IEnumerable<(string, SKTypeface)> Segments(string text, SKTypeface face)
        {
            var sb = new StringBuilder();
            SKTypeface? current = null;
            foreach (var rune in text.EnumerateRunes())
            {
                var tf = For(rune.Value, face);
                if (current is not null && tf != current && sb.Length > 0)
                {
                    yield return (sb.ToString(), current);
                    sb.Clear();
                }
                current = tf;
                sb.Append(rune.ToString());
            }
            if (sb.Length > 0 && current is not null) yield return (sb.ToString(), current);
        }

        private SKTypeface For(int cp, SKTypeface face)
        {
            if (cp < 0x80 || face.ContainsGlyph(cp)) return face;
            if (_fallback.TryGetValue((cp, face), out var tf)) return tf;
            // A symbol font first: whole fonts are embedded, and the emoji font alone is several MB.
            tf = SymbolFaces().FirstOrDefault(t => t.ContainsGlyph(cp))
                 ?? SKFontManager.Default.MatchCharacter(face.FamilyName, face.FontStyle, null, cp) ?? face;
            _fallback[(cp, face)] = tf;
            return tf;
        }
    }

    // ── Help → Save User Guide as PDF ────────────────────────────────────────────────────

    public static string DefaultFileName => $"TransitLab User Guide v{AppInfo.Version}.pdf";

    /// <summary>Asks where to save the guide, saves it, and opens it.</summary>
    public static async Task SaveWithPickerAsync(TopLevel owner)
    {
        var file = await owner.StorageProvider.SaveFilePickerLoggedAsync(new FilePickerSaveOptions
        {
            Title             = "Save User Guide as PDF",
            SuggestedFileName = DefaultFileName,
            DefaultExtension  = "pdf",
            ShowOverwritePrompt = true,
            FileTypeChoices   = new[] { new FilePickerFileType("PDF document") { Patterns = new[] { "*.pdf" } } },
        });
        if (file is null) return;
        var path = file.TryGetLocalPath();
        try
        {
            var blocks = Collect(new Views.Tabs.InstructionsView());
            var sw = Stopwatch.StartNew();
            await Task.Run(async () =>
            {
                await using var stream = await file.OpenWriteAsync();
                stream.SetLength(0);
                Render(blocks, stream, AppInfo.Version, DateTime.Now);
            });
            SessionLogService.Write($"[Guide] Saved the User Guide as PDF: {path ?? file.Name} ({sw.ElapsedMilliseconds} ms)");
            if (path is not null)
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
                catch (Exception ex) { SessionLogService.Write($"[Guide] Could not open the PDF: {ex.Message}"); }
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Guide] ERROR saving the User Guide as PDF: {ex}");
            await ShowError(owner, $"The User Guide could not be saved as a PDF.\n\n{ex.Message}");
        }
    }

    private static async Task ShowError(TopLevel owner, string message)
    {
        var ok = new Button { Content = "OK", HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 80 };
        var win = new Window
        {
            Title = "Save User Guide as PDF",
            SizeToContent = SizeToContent.WidthAndHeight,
            MaxWidth = 520,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16), Spacing = 12,
                Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, ok },
            },
        };
        ok.Click += (_, _) => win.Close();
        if (owner is Window w) await win.ShowDialog(w); else win.Show();
    }
}
