using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Docnet.Core;
using Docnet.Core.Models;

namespace Local_AI_Chat;

/// <summary>Inhalt eines Dokuments für das Modell: Text (Seiten, Tabellen als Markdown) und Bilder (Seiten bzw. eingebettete Bilder).</summary>
internal sealed record DocContent(string Kind, string Text, IReadOnlyList<string> Images, IReadOnlyList<int> PagesWithoutText, int Pages)
{
    /// <summary>Kurzbeschreibung, z. B. „PDF, 4 Seiten“.</summary>
    public string Summary => Pages > 0 ? Lang.T(Kind == Lang.T("doc.kind.presentation") ? "doc.slides" : "doc.pages", Kind, Pages) : Kind;
}

/// <summary>
/// Liest gängige Dokumente, damit das Modell sie versteht wie Claude: PDF (Text je Seite, dazu jede Seite als Bild für Tabellen,
/// Grafiken und Scans), Word/Writer (Text mit Tabellen, eingebettete Bilder), Excel/Calc (Tabellen), PowerPoint/Impress (Folien,
/// Bilder), RTF, HTML. Ergebnisse bleiben nur im Arbeitsspeicher (personenbezogene Daten: keine Kopien auf der Platte).
/// </summary>
internal static class Documents
{
    private const int MaxTextChars = 2_000_000;
    private const int MaxImages = 60;              // Seiten bzw. Bilder je Dokument, die sich ansehen lassen
    private const int PageLongSide = 1400;         // Seitenbild: längere Seite in Pixel (A4 ≈ 120 dpi, Tabellen lesbar)
    private const long MaxBytes = 80_000_000;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".docm", ".dotx", ".xlsx", ".xlsm", ".pptx", ".pptm", ".odt", ".ods", ".odp", ".rtf", ".html", ".htm", ".xhtml",
    };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp",
    };
    private static readonly HashSet<string> OldOffice = new(StringComparer.OrdinalIgnoreCase) { ".doc", ".xls", ".ppt" };

    public static bool Supports(string path) => Extensions.Contains(Path.GetExtension(path));
    public static bool IsImageFile(string path) => ImageExtensions.Contains(Path.GetExtension(path));
    public static bool IsOldOffice(string path) => OldOffice.Contains(Path.GetExtension(path));

    // ------------------------------------------------------------------ Zwischenspeicher (nur im Arbeitsspeicher)

    private static readonly object Gate = new();   // PDFium ist nicht threadsicher
    private static readonly List<(string Key, DocContent Doc)> docs = new();
    private static readonly List<(string Key, byte[] Data)> images = new();
    private const int CachedDocs = 12, CachedImages = 48;

    private static string Key(string full)
    {
        var info = new FileInfo(full);
        return $"{full}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    /// <summary>Alles zu Dateien unter diesem Ordner vergessen (z. B. nach dem Löschen der Anhänge).</summary>
    public static void Forget(string folder)
    {
        lock (docs) docs.RemoveAll(d => d.Key.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        lock (images) images.RemoveAll(d => d.Key.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Dokument lesen (Fehler: Exception mit verständlicher Meldung).</summary>
    public static DocContent Read(string full)
    {
        string key = Key(full);
        lock (docs)
        {
            int i = docs.FindIndex(d => d.Key == key);
            if (i >= 0) { var hit = docs[i]; docs.RemoveAt(i); docs.Insert(0, hit); return hit.Doc; }
        }
        if (new FileInfo(full).Length > MaxBytes) throw new Exception(Lang.T("doc.tooLarge", MaxBytes / 1_000_000));
        DocContent doc = Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".pdf" => ReadPdf(full),
            ".docx" or ".docm" or ".dotx" => ReadWord(full),
            ".xlsx" or ".xlsm" => ReadExcel(full),
            ".pptx" or ".pptm" => ReadPowerPoint(full),
            ".odt" or ".ods" or ".odp" => ReadOpenDocument(full),
            ".rtf" => new DocContent("RTF", Cut(Rtf(File.ReadAllText(full, Encoding.Latin1))), [], [], 0),
            _ => new DocContent("HTML", Cut(Html(File.ReadAllText(full))), [], [], 0),
        };
        lock (docs)
        {
            docs.Insert(0, (key, doc));
            if (docs.Count > CachedDocs) docs.RemoveAt(docs.Count - 1);
        }
        return doc;
    }

    /// <summary>Bild Nummer <paramref name="index"/> (0-basiert) eines Dokuments als PNG/JPEG/GIF/BMP; null = gibt es nicht.</summary>
    public static byte[]? Image(string full, int index)
    {
        string key = Key(full) + "#" + index;
        lock (images)
        {
            int i = images.FindIndex(d => d.Key == key);
            if (i >= 0) { var hit = images[i]; images.RemoveAt(i); images.Insert(0, hit); return hit.Data; }
        }
        byte[]? data;
        if (IsImageFile(full)) data = index == 0 ? File.ReadAllBytes(full) : null;
        else if (Path.GetExtension(full).Equals(".pdf", StringComparison.OrdinalIgnoreCase)) data = RenderPage(full, index);
        else
        {
            DocContent doc = Read(full);
            if (index < 0 || index >= doc.Images.Count) return null;
            using ZipArchive zip = ZipFile.OpenRead(full);
            data = zip.GetEntry(doc.Images[index].Split(" · ")[^1]) is ZipArchiveEntry e ? ReadAll(e) : null;
        }
        if (data == null) return null;
        lock (images)
        {
            images.Insert(0, (key, data));
            if (images.Count > CachedImages) images.RemoveAt(images.Count - 1);
        }
        return data;
    }

    /// <summary>PNG, JPEG, GIF oder BMP (das, was llama.cpp/stb_image sicher liest) – erkannt an den ersten Bytes.</summary>
    public static bool IsReadableImage(byte[] d) =>
        d.Length > 8 && (
            (d[0] == 0x89 && d[1] == (byte)'P' && d[2] == (byte)'N' && d[3] == (byte)'G') ||
            (d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) ||
            (d[0] == (byte)'G' && d[1] == (byte)'I' && d[2] == (byte)'F' && d[3] == (byte)'8') ||
            (d[0] == (byte)'B' && d[1] == (byte)'M'));

    /// <summary>GIF oder WebP mit mehreren Bildern – erkannt an den Bytes (GIF: Schleifen-Block, WebP: Animations-Bit in VP8X).</summary>
    public static bool IsAnimatedImage(byte[] d)
    {
        if (d.Length > 21 && Encoding.ASCII.GetString(d, 0, 4) == "RIFF" && Encoding.ASCII.GetString(d, 8, 4) == "WEBP")
            return Encoding.ASCII.GetString(d, 12, 4) == "VP8X" && (d[20] & 0x02) != 0;
        if (d.Length > 6 && Encoding.ASCII.GetString(d, 0, 3) == "GIF")
        {
            string head = Encoding.ASCII.GetString(d, 0, Math.Min(d.Length, 4096));
            return head.Contains("NETSCAPE2.0") || head.Contains("ANIMEXTS1.0");
        }
        return false;
    }

    public static string Mime(byte[] d) =>
        d[0] == 0xFF ? "image/jpeg" : d[0] == (byte)'G' ? "image/gif" : d[0] == (byte)'B' ? "image/bmp" : "image/png";

    /// <summary>Seitenangabe wie „1-3,5“ in Indizes (0-basiert); leer = die ersten <paramref name="fallback"/>.</summary>
    public static List<int> ParsePages(string? text, int count, int fallback)
    {
        var list = new List<int>();
        if (string.IsNullOrWhiteSpace(text)) { for (int i = 0; i < Math.Min(count, fallback); i++) list.Add(i); return list; }
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] r = part.Split('-', StringSplitOptions.TrimEntries);
            if (!int.TryParse(r[0], out int from)) continue;
            int to = r.Length > 1 && int.TryParse(r[1], out int t) ? t : from;
            for (int p = Math.Max(1, from); p <= Math.Min(count, to); p++) if (!list.Contains(p - 1)) list.Add(p - 1);
        }
        return list;
    }

    private static string Cut(string text) => text.Length > MaxTextChars ? text[..MaxTextChars] + "\n" + Lang.T("common.shortened") : text;

    private static byte[] ReadAll(ZipArchiveEntry e)
    {
        using Stream s = e.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    // ------------------------------------------------------------------ PDF (PDFium über Docnet.Core)

    private static DocContent ReadPdf(string full)
    {
        byte[] data = File.ReadAllBytes(full);
        var text = new StringBuilder();
        var empty = new List<int>();
        int pages;
        lock (Gate)
        {
            using var doc = DocLib.Instance.GetDocReader(data, new PageDimensions(1.0));
            pages = doc.GetPageCount();
            for (int p = 0; p < pages; p++)
            {
                using var reader = doc.GetPageReader(p);
                string page = Layout(reader.GetCharacters());
                text.Append("\n=== " + Lang.T("doc.page", p + 1) + " ===\n");
                if (page.Length == 0) { empty.Add(p + 1); text.Append(Lang.T("doc.noText") + "\n"); }
                else text.Append(page).Append('\n');
                if (text.Length > MaxTextChars) break;
            }
        }
        var pageImages = Enumerable.Range(1, Math.Min(pages, MaxImages)).Select(p => Lang.T("doc.page", p)).ToList();
        return new DocContent("PDF", Cut(text.ToString().Trim()), pageImages, empty, pages);
    }

    /// <summary>
    /// Text einer Seite spaltentreu (wie „pdftotext -layout“): Wörter und Zeilen nach PDFium (Leerzeichen und Umbrüche im
    /// Zeichenstrom), jedes Wort an seiner waagerechten Lage ausgerichtet – so bleiben Tabellen als Spalten erhalten.
    /// </summary>
    private static string Layout(IEnumerable<Character> characters)
    {
        var lines = new List<List<(string Word, double L, double T, double B)>>();
        var line = new List<(string Word, double L, double T, double B)>();
        var word = new StringBuilder();
        double wordL = 0, top = double.MaxValue, bottom = double.MinValue;
        var widths = new List<double>();
        void EndWord()
        {
            if (word.Length > 0) line.Add((word.ToString(), wordL, top, bottom));
            word.Clear(); top = double.MaxValue; bottom = double.MinValue;
        }
        void EndLine()
        {
            EndWord();
            if (line.Count > 0) lines.Add(line);
            line = new();
        }
        foreach (Character c in characters)
        {
            if (c.Char is '\r' or '\n') { EndLine(); continue; }
            if (char.IsWhiteSpace(c.Char) || char.IsControl(c.Char)) { EndWord(); continue; }
            double l = Math.Min(c.Box.Left, c.Box.Right), r = Math.Max(c.Box.Left, c.Box.Right);
            if (word.Length == 0) wordL = l;
            word.Append(c.Char);
            top = Math.Min(top, Math.Min(c.Box.Top, c.Box.Bottom));
            bottom = Math.Max(bottom, Math.Max(c.Box.Top, c.Box.Bottom));
            if (r > l) widths.Add(r - l);
        }
        EndLine();
        if (lines.Count == 0) return "";
        widths.Sort();
        // Spaltenraster: etwas mehr als die mittlere Tintenbreite (≈ Breite eines Zeichens samt Abstand)
        double cw = Math.Max(1, (widths.Count > 0 ? widths[widths.Count / 2] : 5) * 1.15);
        double minX = lines.SelectMany(x => x).Min(w => w.L);
        var heights = lines.Select(x => x.Max(w => w.B) - x.Min(w => w.T)).Where(h => h > 0).OrderBy(h => h).ToList();
        double lineHeight = heights.Count > 0 ? heights[heights.Count / 2] : 10;
        var text = new StringBuilder();
        double lastBottom = double.NaN;
        foreach (var ln in lines)
        {
            double t = ln.Min(w => w.T), b = ln.Max(w => w.B);
            if (!double.IsNaN(lastBottom) && t - lastBottom > lineHeight * 1.8) text.Append('\n');   // Absatz/Abstand
            lastBottom = b;
            var s = new StringBuilder();
            foreach (var w in ln)
            {
                int col = (int)Math.Round((w.L - minX) / cw);
                if (s.Length == 0) s.Append(' ', Math.Min(col, 200));
                else if (col > s.Length + 1) s.Append(' ', Math.Min(col - s.Length, 200));
                else s.Append(' ');
                s.Append(w.Word);
            }
            text.Append(s.ToString().TrimEnd()).Append('\n');
        }
        return text.ToString().TrimEnd();
    }

    private static byte[]? RenderPage(string full, int page)
    {
        byte[] data = File.ReadAllBytes(full);
        lock (Gate)
        {
            double scale;
            using (var probe = DocLib.Instance.GetDocReader(data, new PageDimensions(1.0)))
            {
                if (page < 0 || page >= probe.GetPageCount()) return null;
                using var r = probe.GetPageReader(page);
                scale = Math.Clamp(PageLongSide / (double)Math.Max(1, Math.Max(r.GetPageWidth(), r.GetPageHeight())), 0.5, 4);
            }
            using var doc = DocLib.Instance.GetDocReader(data, new PageDimensions(scale));
            using var reader = doc.GetPageReader(page);
            int width = reader.GetPageWidth(), height = reader.GetPageHeight();
            return Png.FromBgraOnWhite(reader.GetImage(), width, height);
        }
    }

    // ------------------------------------------------------------------ Office Open XML (Word, Excel, PowerPoint)

    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";

    private static DocContent ReadWord(string full)
    {
        using ZipArchive zip = ZipFile.OpenRead(full);
        XDocument doc = XDocument.Load((zip.GetEntry("word/document.xml") ?? throw new Exception(Lang.T("doc.notWord"))).Open());
        var text = new StringBuilder();
        if (doc.Root?.Element(W + "body") is XElement body) WordBlocks(body, text);
        return new DocContent(Lang.T("doc.kind.word"), Cut(text.ToString().Trim()), Media(zip, "word/media/"), [], 0);
    }

    /// <summary>Absätze und Tabellen in Dokumentreihenfolge (Tabellen als Markdown).</summary>
    private static void WordBlocks(XElement parent, StringBuilder text)
    {
        foreach (XElement e in parent.Elements())
        {
            if (text.Length > MaxTextChars) return;
            if (e.Name == W + "p") text.Append(WordParagraph(e)).Append('\n');
            else if (e.Name == W + "tbl")
            {
                var rows = e.Elements(W + "tr").Select(tr => tr.Elements(W + "tc")
                    .Select(tc => string.Join(" ", tc.Elements(W + "p").Select(WordParagraph).Where(s => s.Length > 0))).ToList()).ToList();
                text.Append('\n').Append(Markdown(rows)).Append('\n');
            }
            else if (e.Name == W + "sdt" && e.Element(W + "sdtContent") is XElement content) WordBlocks(content, text);
        }
    }

    private static string WordParagraph(XElement p)
    {
        var s = new StringBuilder();
        foreach (XElement e in p.Descendants())
        {
            if (e.Name == W + "t") s.Append(e.Value);
            else if (e.Name == W + "tab") s.Append('\t');
            else if (e.Name == W + "br" || e.Name == W + "cr") s.Append('\n');
        }
        // Überschrift erkennen (Formatvorlage „Heading…“/„Überschrift…“)
        string? style = (string?)p.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val");
        if (style != null && Regex.Match(style, @"(?:Heading|berschrift)(\d)", RegexOptions.IgnoreCase) is { Success: true } m && s.Length > 0)
            return new string('#', Math.Clamp(int.Parse(m.Groups[1].Value), 1, 6)) + " " + s;
        return s.ToString();
    }

    private static DocContent ReadExcel(string full)
    {
        var text = new StringBuilder();
        foreach (var sheet in FilePreview.ReadXlsx(full))
        {
            text.Append($"\n=== Blatt „{sheet!["name"]}“ ===\n");
            var rows = (sheet["rows"] as System.Text.Json.Nodes.JsonArray ?? new())
                .Select(r => (r as System.Text.Json.Nodes.JsonArray ?? new()).Select(c => c?.ToString() ?? "").ToList()).ToList();
            text.Append(rows.Count == 0 ? "(leer)\n" : Markdown(rows, numbered: true) + "\n");
            if (text.Length > MaxTextChars) break;
        }
        using ZipArchive zip = ZipFile.OpenRead(full);
        return new DocContent(Lang.T("doc.kind.excel"), Cut(text.ToString().Trim()), Media(zip, "xl/media/"), [], 0);
    }

    private static DocContent ReadPowerPoint(string full)
    {
        using ZipArchive zip = ZipFile.OpenRead(full);
        var slides = zip.Entries.Select(e => (e, m: Regex.Match(e.FullName, @"^ppt/slides/slide(\d+)\.xml$")))
                                .Where(x => x.m.Success).OrderBy(x => int.Parse(x.m.Groups[1].Value)).Select(x => x.e).ToList();
        var text = new StringBuilder();
        int n = 0;
        foreach (ZipArchiveEntry entry in slides)
        {
            text.Append($"\n=== Folie {++n} ===\n");
            XDocument doc = XDocument.Load(entry.Open());
            DrawingBlocks(doc.Root!, text);
            if (text.Length > MaxTextChars) break;
        }
        return new DocContent(Lang.T("doc.kind.presentation"), Cut(text.ToString().Trim()), Media(zip, "ppt/media/"), [], slides.Count);
    }

    /// <summary>Text einer Folie: Absätze (a:p) und Tabellen (a:tbl) in Reihenfolge.</summary>
    private static void DrawingBlocks(XElement parent, StringBuilder text)
    {
        foreach (XElement e in parent.Elements())
        {
            if (e.Name == A + "tbl")
            {
                var rows = e.Elements(A + "tr").Select(tr => tr.Elements(A + "tc")
                    .Select(tc => string.Join(" ", tc.Descendants(A + "t").Select(t => t.Value))).ToList()).ToList();
                text.Append(Markdown(rows)).Append('\n');
            }
            else if (e.Name == A + "p")
            {
                string line = string.Concat(e.Descendants(A + "t").Select(t => t.Value));
                if (line.Trim().Length > 0) text.Append(line).Append('\n');
            }
            else DrawingBlocks(e, text);
        }
    }

    /// <summary>Eingebettete Bilder (nur Formate, die das Modell lesen kann), Name „Bild n · Pfad im Archiv“.</summary>
    private static List<string> Media(ZipArchive zip, string prefix)
    {
        var list = new List<string>();
        foreach (ZipArchiveEntry e in zip.Entries.Where(e => e.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.FullName))
        {
            if (list.Count >= MaxImages) break;
            if (e.Length < 2_000 || e.Length > 20_000_000) continue;   // Symbole und Riesen auslassen
            using Stream s = e.Open();
            var head = new byte[16];
            int read = s.Read(head, 0, head.Length);
            if (read < head.Length || !IsReadableImage(head)) continue;
            list.Add(Lang.T("doc.image", list.Count + 1) + $" · {e.FullName}");
        }
        return list;
    }

    // ------------------------------------------------------------------ OpenDocument (Writer, Calc, Impress)

    private static readonly XNamespace Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static readonly XNamespace Table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    private static readonly XNamespace Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";

    private static DocContent ReadOpenDocument(string full)
    {
        using ZipArchive zip = ZipFile.OpenRead(full);
        XDocument doc = XDocument.Load((zip.GetEntry("content.xml") ?? throw new Exception(Lang.T("doc.notOpenDocument"))).Open());
        var text = new StringBuilder();
        int pages = 0;
        OdfBlocks(doc.Root!, text, ref pages);
        string ext = Path.GetExtension(full).ToLowerInvariant();
        string kind = Lang.T(ext == ".ods" ? "doc.kind.calc" : ext == ".odp" ? "doc.kind.presentation" : "doc.kind.writer");
        return new DocContent(kind, Cut(text.ToString().Trim()), Media(zip, "Pictures/"), [], ext == ".odp" ? pages : 0);
    }

    private static void OdfBlocks(XElement parent, StringBuilder text, ref int pages)
    {
        foreach (XElement e in parent.Elements())
        {
            if (text.Length > MaxTextChars) return;
            if (e.Name == Text + "p" || e.Name == Text + "h")
            {
                string line = OdfText(e);
                if (e.Name == Text + "h") line = new string('#', Math.Clamp((int?)e.Attribute(Text + "outline-level") ?? 1, 1, 6)) + " " + line;
                text.Append(line).Append('\n');
            }
            else if (e.Name == Table + "table")
            {
                text.Append($"\n=== Tabelle „{(string?)e.Attribute(Table + "name")}“ ===\n");
                var rows = new List<List<string>>();
                foreach (XElement row in e.Descendants(Table + "table-row"))
                {
                    if (rows.Count >= 500) break;
                    int repeatRows = Math.Min((int?)row.Attribute(Table + "number-rows-repeated") ?? 1, 1);
                    var cells = new List<string>();
                    foreach (XElement c in row.Elements(Table + "table-cell"))
                    {
                        int repeat = Math.Min((int?)c.Attribute(Table + "number-columns-repeated") ?? 1, 50);
                        string value = string.Join(" ", c.Elements(Text + "p").Select(OdfText));
                        for (int i = 0; i < repeat && cells.Count < 50; i++) cells.Add(value);
                    }
                    while (cells.Count > 0 && cells[^1].Length == 0) cells.RemoveAt(cells.Count - 1);
                    for (int i = 0; i < repeatRows; i++) rows.Add(cells);
                }
                while (rows.Count > 0 && rows[^1].Count == 0) rows.RemoveAt(rows.Count - 1);
                text.Append(rows.Count == 0 ? "(leer)\n" : Markdown(rows) + "\n");
            }
            else if (e.Name == Draw + "page")
            {
                text.Append($"\n=== Folie {++pages} ===\n");
                OdfBlocks(e, text, ref pages);
            }
            else OdfBlocks(e, text, ref pages);
        }
    }

    private static string OdfText(XElement p)
    {
        var s = new StringBuilder();
        foreach (XNode n in p.Nodes())
        {
            if (n is XText t) s.Append(t.Value);
            else if (n is XElement e)
            {
                if (e.Name == Text + "s") s.Append(' ', Math.Clamp((int?)e.Attribute(Text + "c") ?? 1, 1, 50));
                else if (e.Name == Text + "tab") s.Append('\t');
                else if (e.Name == Text + "line-break") s.Append('\n');
                else s.Append(OdfText(e));
            }
        }
        return s.ToString();
    }

    // ------------------------------------------------------------------ RTF, HTML

    private static string Rtf(string rtf)
    {
        // eingebettete Bilder, Schrift- und Farbtabellen weglassen, dann Steuerwörter entfernen
        string s = Regex.Replace(rtf, @"\{\\(?:\*|fonttbl|colortbl|stylesheet|info|pict)[^{}]*(?:\{[^{}]*\}[^{}]*)*\}", "");
        s = Regex.Replace(s, @"\\'([0-9a-fA-F]{2})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
        s = Regex.Replace(s, @"\\u(-?\d+)\??", m => ((char)(int.Parse(m.Groups[1].Value) & 0xFFFF)).ToString());
        s = Regex.Replace(s, @"\\(par|line)\b ?", "\n");
        s = Regex.Replace(s, @"\\(tab|cell)\b ?", "\t");
        s = Regex.Replace(s, @"\\row\b ?", "\n");
        s = Regex.Replace(s, @"\\[a-zA-Z]+-?\d* ?", "");
        s = s.Replace("{", "").Replace("}", "").Replace("\\\\", "\\");
        return Regex.Replace(s, @"\n{3,}", "\n\n").Trim();
    }

    private static string Html(string html)
    {
        string s = Regex.Replace(html, @"<(script|style|head)[^>]*>.*?</\1>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<\s*(br|/p|/div|/h\d|/li|/tr)\s*/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<\s*/t[dh]\s*>", "\t", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, "<[^>]+>", "");
        s = WebUtility.HtmlDecode(s);
        s = Regex.Replace(s, @"[ \t]+\n", "\n");
        return Regex.Replace(s, @"\n{3,}", "\n\n").Trim();
    }

    // ------------------------------------------------------------------ Markdown-Tabelle

    private static string Markdown(List<List<string>> rows, bool numbered = false)
    {
        rows = rows.Where(r => r.Any(c => c.Trim().Length > 0) || numbered).ToList();
        if (rows.Count == 0) return "";
        int width = Math.Max(1, rows.Max(r => r.Count));
        static string Cell(string c) => c.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ").Trim();
        var s = new StringBuilder();
        for (int i = 0; i < rows.Count; i++)
        {
            if (numbered && rows[i].All(c => c.Length == 0)) continue;
            s.Append(numbered ? $"| {i + 1} " : "").Append("| ")
             .Append(string.Join(" | ", Enumerable.Range(0, width).Select(k => k < rows[i].Count ? Cell(rows[i][k]) : ""))).Append(" |\n");
            if (i == 0) s.Append(numbered ? "|---" : "").Append('|').Append(string.Concat(Enumerable.Repeat("---|", width))).Append('\n');
        }
        return s.ToString().TrimEnd();
    }
}

/// <summary>Kleiner PNG-Kodierer (RGB, ohne Bibliothek) für Seitenbilder.</summary>
internal static class Png
{
    /// <summary>BGRA (PDFium, durchsichtiger Grund) auf Weiß als PNG.</summary>
    public static byte[] FromBgraOnWhite(byte[] bgra, int width, int height)
    {
        var raw = new byte[(width * 3 + 1) * height];
        int o = 0;
        for (int y = 0; y < height; y++)
        {
            raw[o++] = 0;   // Filter: keiner
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int i = row + x * 4, a = bgra[i + 3];
                raw[o++] = (byte)(bgra[i + 2] * a / 255 + 255 - a);
                raw[o++] = (byte)(bgra[i + 1] * a / 255 + 255 - a);
                raw[o++] = (byte)(bgra[i] * a / 255 + 255 - a);
            }
        }
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        WriteInt(header, 0, width); WriteInt(header, 4, height);
        header[8] = 8; header[9] = 2;   // 8 Bit, RGB
        Chunk(ms, "IHDR", header);
        using (var z = new MemoryStream())
        {
            using (var zlib = new ZLibStream(z, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(raw);
            Chunk(ms, "IDAT", z.ToArray());
        }
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteInt(byte[] b, int at, int v) { b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v; }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteInt(len, 0, data.Length);
        s.Write(len);
        byte[] t = Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        uint crc = Crc(Crc(0xFFFFFFFF, t), data) ^ 0xFFFFFFFF;
        var c = new byte[4];
        WriteInt(c, 0, (int)crc);
        s.Write(c);
    }

    private static readonly uint[] Table = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc(uint crc, byte[] data)
    {
        foreach (byte b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
