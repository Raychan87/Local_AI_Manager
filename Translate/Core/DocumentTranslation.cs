using System.Text;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PdfSharp.Fonts;

namespace Local_AI_Translate;

/// <summary>Stand einer Seite im Dokument.</summary>
internal enum PageState
{
    /// <summary>Noch nicht übersetzt.</summary>
    Open,
    /// <summary>Wird gerade erkannt oder übersetzt.</summary>
    Working,
    /// <summary>Übersetzt (oder ohne Text).</summary>
    Done,
    /// <summary>Fehler bei Erkennung oder Übersetzung.</summary>
    Failed,
}

/// <summary>Eine Seite des Dokuments: Größe in Punkt, Ergebnis der Übersetzung.</summary>
internal sealed class DocumentPage(int index, double width, double height)
{
    public int Index { get; } = index;
    /// <summary>Seitengröße in Punkt.</summary>
    public double Width { get; } = width;
    public double Height { get; } = height;
    public PageState State { get; set; }
    /// <summary>Übersetzte Seite als Bild (PNG); null = noch nicht übersetzt.</summary>
    public byte[]? Translated { get; set; }
    /// <summary>Gefundene Textstellen samt Übersetzung (für die TXT-Datei und die Rahmen im Original).</summary>
    public List<TextRegion>? Blocks { get; set; }
    /// <summary>Hinweis der Texterkennung (fehlende Sprache …).</summary>
    public OcrHint? Hint { get; set; }
    public string? Error { get; set; }
    /// <summary>Größe des Seitenbildes, auf dem erkannt wurde (Pixel) – Bezug für die Lage der Textstellen.</summary>
    public int RenderWidth { get; set; }
    public int RenderHeight { get; set; }
    /// <summary>Markierbarer Text des Originals bzw. der übersetzten Seite (Lage in Pixeln des Seitenbildes).</summary>
    public TextLayer? OriginalLayer { get; set; }
    public TextLayer? TranslatedLayer { get; set; }
    /// <summary>Die ganze Seite wurde erkannt (nicht nur selbst aufgezogene Bereiche) – erst dann gilt sie als übersetzt.</summary>
    public bool Recognized { get; set; }
}

/// <summary>
/// Schriften für die unsichtbare Textebene, direkt aus den Schriftdateien des Systems (PDFsharp findet ohne eigenen
/// Resolver keine). Lateinisch: Arial bzw. DejaVu Sans; Japanisch/Chinesisch: MS Gothic bzw. Noto Sans CJK; Koreanisch:
/// Malgun Gothic. Fehlt eine Datei, bleiben deren Zeichen ohne Text in der PDF.
/// </summary>
internal sealed class PdfFonts : IFontResolver
{
    public const string Latin = "LocalAI Latin", Cjk = "LocalAI CJK", Korean = "LocalAI Korean";

    private static readonly Dictionary<string, string?> Files = new()
    {
        [Latin] = Find("arial.ttf", "DejaVuSans.ttf", "LiberationSans-Regular.ttf"),
        [Cjk] = Find("msgothic.ttc", "NotoSansCJK-Regular.ttc", "NotoSansCJKjp-Regular.otf", "droid-sans-fallback.ttf", "DroidSansFallbackFull.ttf"),
        [Korean] = Find("malgun.ttf", "NotoSansCJK-Regular.ttc", "NanumGothic.ttf"),
    };

    private static readonly Lazy<bool> available = new(() =>
    {
        if (Files[Latin] == null) return false;
        try
        {
            GlobalFontSettings.FontResolver ??= new PdfFonts();
            return GlobalFontSettings.FontResolver is PdfFonts;
        }
        catch { return false; }
    });

    public static bool Available => available.Value;

    public static string FamilyFor(string text)
    {
        string family = text.Length == 0 ? Latin
            : text[0] is >= '가' and <= '힯' ? Korean
            : TextRegions.IsCjk(text[0]) ? Cjk
            : Latin;
        return Files[family] != null ? family : Latin;
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic) =>
        Files.TryGetValue(familyName, out string? file) && file != null ? new FontResolverInfo(familyName) : null;

    public byte[]? GetFont(string faceName)
    {
        if (!Files.TryGetValue(faceName, out string? file) || file == null) return null;
        byte[] data = File.ReadAllBytes(file);
        return data.Length > 12 && data[0] == 't' && data[1] == 't' && data[2] == 'c' && data[3] == 'f' ? FirstOfCollection(data) : data;
    }

    /// <summary>
    /// Erste Schrift einer TrueType-Sammlung (.ttc, z. B. MS Gothic, Noto Sans CJK) als eigene Schriftdatei – PDFsharp liest
    /// nur einzelne Schriften. Die Tabellen werden mit neuen Positionen hintereinander geschrieben.
    /// </summary>
    private static byte[] FirstOfCollection(byte[] ttc)
    {
        static uint U32(byte[] d, int o) => (uint)(d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3]);
        static void W32(byte[] d, int o, uint v) { d[o] = (byte)(v >> 24); d[o + 1] = (byte)(v >> 16); d[o + 2] = (byte)(v >> 8); d[o + 3] = (byte)v; }
        int font = (int)U32(ttc, 12);                      // Position der ersten Schrift
        int tables = ttc[font + 4] << 8 | ttc[font + 5];
        int header = 12 + 16 * tables;
        var entries = Enumerable.Range(0, tables).Select(i => font + 12 + 16 * i)
            .Select(e => (Entry: e, Offset: (int)U32(ttc, e + 8), Length: (int)U32(ttc, e + 12))).ToList();
        int size = header + entries.Sum(t => (t.Length + 3) & ~3);
        var result = new byte[size];
        Array.Copy(ttc, font, result, 0, header);
        int position = header;
        for (int i = 0; i < tables; i++)
        {
            var t = entries[i];
            Array.Copy(ttc, t.Offset, result, position, t.Length);
            W32(result, 12 + 16 * i + 8, (uint)position);
            position += (t.Length + 3) & ~3;
        }
        return result;
    }

    private static string? Find(params string[] names)
    {
        var folders = new List<string>();
        if (OperatingSystem.IsWindows()) folders.Add(Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
        else folders.AddRange(new[] { "/usr/share/fonts", "/usr/local/share/fonts",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/share/fonts") });
        foreach (string name in names)
            foreach (string folder in folders.Where(Directory.Exists))
            {
                try
                {
                    string? hit = Directory.EnumerateFiles(folder, name, SearchOption.AllDirectories).FirstOrDefault();
                    if (hit != null) return hit;
                }
                catch { }
            }
        return null;
    }
}

/// <summary>Ein geöffnetes Dokument (PDF) mit seinen Seiten.</summary>
internal sealed class DocumentJob : IDisposable
{
    public DocumentJob(PdfFile file)
    {
        File = file;
        Pages = Enumerable.Range(0, file.PageCount)
            .Select(i => { (double w, double h) = file.PageSize(i); return new DocumentPage(i, w, h); }).ToList();
    }

    public PdfFile File { get; }
    public IReadOnlyList<DocumentPage> Pages { get; }
    public string Name => Path.GetFileName(File.Path);

    public bool AnyTranslated => Pages.Any(p => p.Translated != null);

    /// <summary>Ziel neben dem Original: „Name.de.pdf“ (Kürzel der Zielsprache).</summary>
    public string OutputPath(Language target, string extension) =>
        Path.Combine(Path.GetDirectoryName(File.Path) ?? "", Path.GetFileNameWithoutExtension(File.Path) + "." + target.Code + extension);

    /// <summary>
    /// Übersetzte PDF schreiben: übersetzte Seiten als Bild, alle anderen unverändert aus dem Original übernommen
    /// (Text und Grafik bleiben dort scharf). Lässt sich das Original nicht übernehmen (z. B. verschlüsselt), werden
    /// diese Seiten als Bild eingefügt.
    /// </summary>
    public void Save(string path, IImageTools tools)
    {
        using var output = new PdfDocument();
        PdfDocument? input = null;
        try
        {
            try { input = PdfReader.Open(new MemoryStream(System.IO.File.ReadAllBytes(File.Path)), PdfDocumentOpenMode.Import); }
            catch { input = null; }
            foreach (DocumentPage page in Pages)
            {
                if (page.Translated == null && input != null && page.Index < input.PageCount)
                {
                    output.AddPage(input.Pages[page.Index]);
                    continue;
                }
                byte[] image = page.Translated ?? tools.Encode(File.Render(page.Index, 150 / 72.0));
                PdfPage added = AddImagePage(output, page.Width, page.Height, tools.ForDocument(image));
                if (page.Translated != null && page.TranslatedLayer is { Chars.Count: > 0 } layer && page.RenderWidth > 0)
                    AddTextLayer(added, layer, page.Width / page.RenderWidth);
            }
        }
        finally { input?.Dispose(); }
        // Erst in eine Zwischendatei: eine halb geschriebene PDF ersetzt nie eine fertige
        string temp = path + ".tmp";
        output.Save(temp);
        System.IO.File.Move(temp, path, overwrite: true);
    }

    /// <summary>Übersetzter Text aller übersetzten Seiten, je Seite mit Überschrift.</summary>
    public void SaveText(string path)
    {
        var sb = new StringBuilder();
        foreach (DocumentPage page in Pages.Where(p => p.Blocks != null))
        {
            sb.Append("--- ").Append(Lang.T("main.pageN", page.Index + 1)).AppendLine(" ---").AppendLine();
            sb.AppendLine(TextRegions.JoinTranslations(page.Blocks!).Replace("\n", Environment.NewLine)).AppendLine();
        }
        System.IO.File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    private static PdfPage AddImagePage(PdfDocument document, double width, double height, byte[] image)
    {
        PdfPage page = document.AddPage();
        page.Width = XUnit.FromPoint(width);
        page.Height = XUnit.FromPoint(height);
        using XGraphics g = XGraphics.FromPdfPage(page);
        using XImage picture = XImage.FromStream(new MemoryStream(image));
        g.DrawImage(picture, 0, 0, width, height);
        return page;
    }

    /// <summary>
    /// Unsichtbarer Text unter dem Seitenbild (wie bei gescannten PDFs mit Texterkennung): jedes Zeichen an seiner Stelle,
    /// voll durchsichtig und zusätzlich vom Bild verdeckt – manche Reader zeichnen durchsichtige Schrift trotzdem.
    /// Markier- und durchsuchbar bleibt er. Ohne passende Schrift bleibt die Seite ohne Text.
    /// </summary>
    private static void AddTextLayer(PdfPage page, TextLayer layer, double scale)
    {
        if (!PdfFonts.Available) return;
        try
        {
            using XGraphics g = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Prepend);
            var brush = new XSolidBrush(XColor.FromArgb(0, 0, 0, 0));
            var fonts = new Dictionary<(string, int), XFont?>();
            foreach (LayerChar c in layer.Chars)
            {
                double size = Math.Max(1, (c.Vertical ? c.Box.Width : c.Box.Height) * scale * 0.85);
                string family = PdfFonts.FamilyFor(c.Text);
                var key = (family, (int)Math.Round(size * 4));
                if (!fonts.TryGetValue(key, out XFont? font))
                {
                    // Lässt sich eine Schrift nicht laden, bleiben nur ihre Zeichen ohne Text
                    try { font = new XFont(family, key.Item2 / 4.0, XFontStyleEx.Regular, new XPdfFontOptions(PdfFontEncoding.Unicode)); }
                    catch { font = null; }
                    fonts[key] = font;
                }
                if (font == null) continue;
                var box = new XRect(c.Box.X * scale, c.Box.Y * scale, Math.Max(0.1, c.Box.Width * scale), Math.Max(0.1, c.Box.Height * scale));
                // Leerzeichen zwischen Wörtern im selben Zug: PDF-Reader setzen Wörter sonst aneinander
                g.DrawString(c.After != CharBreak.None ? c.Text + " " : c.Text, font, brush, box, XStringFormats.CenterLeft);
            }
        }
        catch { }
    }

    public void Dispose() => File.Dispose();
}

/// <summary>
/// Seiten eines Dokuments übersetzen: Seite rendern (Auflösung passend zur Texterkennung), Text erkennen und übersetzen
/// wie bei einem Bild im Hauptfenster (Sprechblasen, senkrechter Text …), die Übersetzung ins Seitenbild schreiben.
/// </summary>
internal sealed class DocumentTranslator(TextRecognizer recognizer, BlockTranslator blockTranslator, IImageTools tools)
{
    // Zuletzt gebrauchte Seitenbilder in Erkennungsgröße (PNG): Bearbeiten zeichnet die Seite oft neu
    private const int KeepSources = 4;
    private readonly List<(DocumentJob Job, int Page, byte[] Png)> sources = new();

    /// <summary>
    /// Seite in der Größe, in der erkannt wird (PNG); setzt <see cref="DocumentPage.RenderWidth"/>/<see cref="DocumentPage.RenderHeight"/>.
    /// Nicht gleichzeitig aufrufen (eine Instanz arbeitet eine Seite nach der anderen ab).
    /// </summary>
    public async Task<byte[]> SourceAsync(DocumentJob job, DocumentPage page, CancellationToken ct)
    {
        int hit = sources.FindIndex(s => ReferenceEquals(s.Job, job) && s.Page == page.Index);
        if (hit >= 0)
        {
            var entry = sources[hit];
            sources.RemoveAt(hit);
            sources.Insert(0, entry);
            return entry.Png;
        }
        PixelImage pixels = await Task.Run(() => job.File.Render(page.Index, job.File.RecognitionScale(page.Index)), ct);
        page.RenderWidth = pixels.Width;
        page.RenderHeight = pixels.Height;
        byte[] png = await Task.Run(() => tools.Encode(pixels), ct);
        sources.Insert(0, (job, page.Index, png));
        if (sources.Count > KeepSources) sources.RemoveAt(sources.Count - 1);
        return png;
    }

    /// <summary>Breite des Seitenbildes für die Erkennung in Pixeln (auch bevor es gerendert ist).</summary>
    public static double RenderWidth(DocumentJob job, DocumentPage page) =>
        page.RenderWidth > 0 ? page.RenderWidth : Math.Floor(page.Width * job.File.RecognitionScale(page.Index));

    /// <summary>Übersetzung nach einer Änderung neu ins Seitenbild schreiben (Bearbeiten).</summary>
    public async Task RenderAsync(DocumentJob job, DocumentPage page, CancellationToken ct)
    {
        byte[] png = await SourceAsync(job, page, ct);
        List<TextRegion> blocks = page.Blocks ?? new List<TextRegion>();
        (byte[] image, TextLayer layer) = await Task.Run(() => (tools.RenderTranslation(png, blocks, out TextLayer l), l), ct);
        page.OriginalLayer = TextLayers.Original(blocks);
        page.TranslatedLayer = layer;
        page.Translated = image;
        if (page.State != PageState.Working) page.State = page.Recognized ? PageState.Done : PageState.Open;
    }

    /// <summary>
    /// Vom Nutzer aufgezogenen Bereich (Pixel des Seitenbildes) lesen, statt der überdeckten Textstellen einfügen, übersetzen
    /// und die Seite neu zeichnen. Null = kein Text im Bereich.
    /// </summary>
    public async Task<TextRegion?> AddRegionAsync(DocumentJob job, DocumentPage page, OcrBox box, Language? source, Language target,
        Settings settings, Action<string> onStatus, CancellationToken ct)
    {
        byte[] png = await SourceAsync(job, page, ct);
        TextRegion? region = await recognizer.ReadRegionAsync(png, box, settings, onStatus, ct);
        if (region == null) return null;
        page.Blocks ??= new List<TextRegion>();
        RegionEdits.Insert(page.Blocks, region);
        Language? src = source ?? Languages.Detect(region.Text);
        Language effective = Languages.EffectiveTarget(src, target, Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage));
        await blockTranslator.TranslateRegionAsync(region, src, effective, settings, onStatus, ct);
        await RenderAsync(job, page, ct);
        return region;
    }

    /// <param name="source">Gewählte Quellsprache; null = je Seite erkennen.</param>
    /// <param name="onUpdate">Nach jeder übersetzten Textstelle (mit <paramref name="live"/>) und am Ende der Seite.</param>
    /// <param name="live">Seitenbild nach jeder Textstelle neu zeichnen (Ansicht); sonst nur am Ende (Hintergrund).</param>
    public async Task TranslatePageAsync(DocumentJob job, DocumentPage page, Language? source, Language target, Settings settings,
        Action<string> onStatus, Action<DocumentPage> onUpdate, bool live, CancellationToken ct)
    {
        page.State = PageState.Working;
        page.Error = null;
        onUpdate(page);
        try
        {
            onStatus(Lang.T("ocr.status.page"));
            // Selbst aufgezogene Bereiche bleiben (mit korrigiertem Text), alles andere wird neu erkannt
            List<TextRegion> manual = page.Blocks?.Where(b => b.Manual).ToList() ?? new List<TextRegion>();
            byte[] png = await SourceAsync(job, page, ct);
            List<TextRegion> blocks = await recognizer.RecognizeBlocksAsync(png, settings.ImageOcr, settings, onStatus, ct);
            foreach (TextRegion m in manual) RegionEdits.Insert(blocks, m);
            page.Hint = recognizer.Hint;
            page.Blocks = blocks;
            page.Recognized = true;
            page.OriginalLayer = TextLayers.Original(blocks);
            if (blocks.Count > 0)
            {
                Language? src = source ?? Languages.Detect(TextRegions.Join(blocks));
                Language effective = Languages.EffectiveTarget(src, target,
                    Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage));
                await blockTranslator.TranslateAsync(blocks, src, effective, settings, _ =>
                {
                    if (!live) return;
                    byte[] image = tools.RenderTranslation(png, blocks, out TextLayer partial);
                    page.TranslatedLayer = partial;
                    page.Translated = image;
                    onUpdate(page);
                }, onStatus, ct);
            }
            (byte[] result, TextLayer layer) = blocks.Count > 0
                ? await Task.Run(() => (tools.RenderTranslation(png, blocks, out TextLayer l), l), ct)
                : (png, TextLayer.Empty);
            page.TranslatedLayer = layer;
            page.Translated = result;
            page.State = PageState.Done;
        }
        catch (OperationCanceledException)
        {
            page.State = page.Translated != null ? PageState.Done : PageState.Open;
            onUpdate(page);
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            page.State = PageState.Failed;
            page.Error = ex is OcrException or DocumentException ? ex.Message : Errors.Describe(ex);
        }
        onUpdate(page);
    }
}
