using Docnet.Core;
using Docnet.Core.Models;

namespace Local_AI_Translate;

/// <summary>
/// Eine geöffnete PDF-Datei: Seiten zählen, Seitengröße, Seiten als Bild rendern (PDFium über Docnet.Core).
/// PDFium ist nicht threadsicher – alle Zugriffe laufen nacheinander (Sperre über alle Dateien).
/// </summary>
internal sealed class PdfFile : IDisposable
{
    private static readonly object Gate = new();
    private readonly byte[] data;
    private readonly (double Width, double Height)[] sizes;

    private PdfFile(string path, byte[] data, (double, double)[] sizes)
    {
        Path = path;
        this.data = data;
        this.sizes = sizes;
    }

    public string Path { get; }
    public int PageCount => sizes.Length;

    /// <summary>Seitengröße in Punkt (1/72 Zoll).</summary>
    public (double Width, double Height) PageSize(int page) => sizes[page];

    /// <summary>Datei öffnen; wirft <see cref="DocumentException"/>, wenn es keine lesbare PDF ist (oder sie ein Kennwort hat).</summary>
    public static PdfFile Open(string path)
    {
        byte[] data;
        try { data = File.ReadAllBytes(path); }
        catch (Exception ex) { throw new DocumentException("Die Datei lässt sich nicht lesen: " + ex.Message); }
        try
        {
            lock (Gate)
            {
                using var doc = DocLib.Instance.GetDocReader(data, new PageDimensions(1.0));
                int count = doc.GetPageCount();
                if (count == 0) throw new DocumentException("Die PDF hat keine Seiten.");
                var sizes = new (double, double)[count];
                for (int i = 0; i < count; i++)
                {
                    using var page = doc.GetPageReader(i);
                    sizes[i] = (page.GetPageWidth(), page.GetPageHeight());
                }
                return new PdfFile(path, data, sizes);
            }
        }
        catch (DocumentException) { throw; }
        catch (Exception ex)
        {
            throw new DocumentException("Die PDF lässt sich nicht öffnen (beschädigt oder mit Kennwort geschützt?). " + ex.Message);
        }
    }

    /// <summary>
    /// Maßstab für die Texterkennung: die längere Seite etwa 2400 Pixel (so groß vergrößert auch Windows-OCR kleine Bilder),
    /// mindestens 150 dpi, höchstens 300 dpi.
    /// </summary>
    public double RecognitionScale(int page)
    {
        (double w, double h) = sizes[page];
        return Math.Clamp(2400 / Math.Max(1, Math.Max(w, h)), 150 / 72.0, 300 / 72.0);
    }

    /// <summary>Seite als Bild (BGRA, auf weißem Grund); <paramref name="scale"/> = Pixel je Punkt.</summary>
    public PixelImage Render(int page, double scale)
    {
        lock (Gate)
        {
            using var doc = DocLib.Instance.GetDocReader(data, new PageDimensions(scale));
            using var reader = doc.GetPageReader(page);
            int width = reader.GetPageWidth(), height = reader.GetPageHeight();
            byte[] bgra = reader.GetImage();
            // PDFium rendert ohne Hintergrund (durchsichtig): auf Weiß setzen
            for (int i = 0; i < bgra.Length; i += 4)
            {
                int a = bgra[i + 3];
                if (a == 255) continue;
                bgra[i] = (byte)(bgra[i] * a / 255 + 255 - a);
                bgra[i + 1] = (byte)(bgra[i + 1] * a / 255 + 255 - a);
                bgra[i + 2] = (byte)(bgra[i + 2] * a / 255 + 255 - a);
                bgra[i + 3] = 255;
            }
            return new PixelImage(bgra, width * 4, width, height);
        }
    }

    /// <summary>
    /// Text, den die PDF selbst enthält (keine Scans), mit der Lage jedes Zeichens in Punkt – markierbar, bevor die Seite
    /// übersetzt ist. Leer bei gescannten Seiten.
    /// </summary>
    public TextLayer Characters(int page)
    {
        try
        {
            lock (Gate)
            {
                using var doc = DocLib.Instance.GetDocReader(data, new PageDimensions(1.0));
                using var reader = doc.GetPageReader(page);
                var chars = new List<LayerChar>();
                foreach (Docnet.Core.Models.Character c in reader.GetCharacters())
                {
                    if (char.IsWhiteSpace(c.Char) || char.IsControl(c.Char))
                    {
                        if (chars.Count == 0) continue;
                        CharBreak next = c.Char is (char)10 or (char)13 ? CharBreak.Line : CharBreak.Space;
                        if (next > chars[^1].After) chars[^1] = chars[^1] with { After = next };
                        continue;
                    }
                    var box = OcrBox.FromEdges(c.Box.Left, c.Box.Top, c.Box.Right, c.Box.Bottom);
                    if (box.Width <= 0 || box.Height <= 0) continue;
                    chars.Add(new LayerChar(c.Char.ToString(), box));
                }
                return new TextLayer(chars);
            }
        }
        catch { return TextLayer.Empty; }
    }

    public void Dispose() { }
}

/// <summary>Fehler beim Lesen oder Schreiben eines Dokuments (Meldung ist für den Nutzer gedacht).</summary>
internal sealed class DocumentException(string message) : Exception(message);
