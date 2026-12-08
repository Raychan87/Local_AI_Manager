using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Translate;

/// <summary>
/// Womit Text in Bildern erkannt wird. Für den Ausschnitt (nur Text) und das Bild im Hauptfenster (Text samt Lage)
/// getrennt einstellbar.
/// </summary>
internal enum OcrMethod
{
    /// <summary>Texterkennung des Systems (Windows-OCR, Tesseract): schnell, liefert die Lage des Textes.</summary>
    System,
    /// <summary>Das System findet die Textstellen, das Bildmodell liest jede einzeln (genauer, langsamer).</summary>
    SystemAndModel,
    /// <summary>Nur das Bildmodell: beim Ausschnitt liest es das ganze Bild, im Hauptfenster liefert es Text und Lage (Versuch).</summary>
    Model,
}

/// <summary>Eine Sprache der System-Texterkennung (Windows: „de-DE“, Tesseract: „deu“).</summary>
internal sealed record OcrLanguage(string Code, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Rechteck in Pixeln des Originalbildes.</summary>
internal readonly record struct OcrBox(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double CenterX => X + Width / 2;

    public static OcrBox FromEdges(double left, double top, double right, double bottom) =>
        new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));

    public bool Overlaps(OcrBox o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;

    public OcrBox Union(OcrBox o) =>
        FromEdges(Math.Min(X, o.X), Math.Min(Y, o.Y), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));

    /// <summary>Um <paramref name="d"/> vergrößert, auf das Bild beschnitten.</summary>
    public OcrBox Inflate(double d, double imageWidth, double imageHeight) =>
        FromEdges(Math.Max(0, X - d), Math.Max(0, Y - d), Math.Min(imageWidth, Right + d), Math.Min(imageHeight, Bottom + d));
}

internal sealed record OcrWord(string Text, OcrBox Box);

/// <summary>Eine erkannte Zeile mit ihren Wörtern (von links nach rechts).</summary>
internal sealed record OcrLine(IReadOnlyList<OcrWord> Words)
{
    public OcrBox Box => Words.Skip(1).Aggregate(Words[0].Box, (b, w) => b.Union(w.Box));
    public string Text => TextRecognizer.RemoveCjkSpaces(string.Join(" ", Words.Select(w => w.Text)));
}

/// <summary>Ergebnis der System-Texterkennung: Zeilen mit Lage, in Pixeln des übergebenen Bildes.</summary>
internal sealed record OcrLayout(int Width, int Height, IReadOnlyList<OcrLine> Lines)
{
    /// <summary>Anzahl erkannter Buchstaben (auch Kana und Kanji) – Maß dafür, wie viel Text die Erkennung gelesen hat.</summary>
    public int Letters => Lines.Sum(l => l.Words.Sum(w => w.Text.Count(char.IsLetter)));

    /// <summary>
    /// „Automatisch“ bei mehreren Erkennungssprachen: Jede liest das Bild, gewählt wird die mit den meisten Buchstaben.
    /// Die erste (Standardsprache) gilt, solange keine andere deutlich mehr liefert (+30 %) – eine falsche Sprache liest
    /// fremde Schrift kaum (Deutsch auf einer japanischen Seite: ein paar Zeichen), die eigene aber fast gleich gut.
    /// </summary>
    public static OcrLayout Best(IReadOnlyList<OcrLayout> results, IReadOnlyList<string>? codes = null)
    {
        OcrLayout best = results[0];
        int score = best.Letters;
        foreach (OcrLayout r in results.Skip(1))
        {
            int s = r.Letters;
            if (s > score * 1.3 + 5) { best = r; score = s; }
        }
        // Sprache des Textes ist installiert (z. B. Englisch, die Profilsprache Deutsch las ähnlich viel): deren Ergebnis nehmen,
        // wenn es nicht deutlich weniger fand – es liest Wörter und Sonderzeichen der Sprache genauer
        if (codes != null && Local_AI_Translate.Languages.Detect(string.Join(" ", best.Lines.Select(l => l.Text))) is Language detected)
            for (int i = 0; i < results.Count && i < codes.Count; i++)
                if (codes[i].Split('-')[0].Equals(detected.Code, StringComparison.OrdinalIgnoreCase) && results[i].Letters >= score * 0.8)
                    return results[i];
        return best;
    }
}

/// <summary>
/// Texterkennung des Systems – Windows: Windows-OCR (Windows.Media.Ocr), Linux: Tesseract.
/// Bekommt immer ein PNG; liefert Zeilen und Wörter mit ihrer Lage (das Zusammenfassen zu Blöcken macht <see cref="TextRegions"/>).
/// </summary>
internal interface ISystemOcr
{
    /// <summary>Anzeigename, z. B. „Windows-OCR“.</summary>
    string Name { get; }

    /// <summary>Installierte Erkennungssprachen (kann leer sein).</summary>
    IReadOnlyList<OcrLanguage> Languages { get; }

    /// <summary>Was bei fehlenden Sprachen hilft (Hinweis in den Einstellungen und bei leerem Ergebnis).</summary>
    string LanguageHint { get; }

    /// <summary>Ist die Sprache (ISO 639-1, z. B. „ja“) zum Erkennen installiert? Unbekannte Sprachen gelten als installiert.</summary>
    bool Supports(string languageCode);

    /// <summary>Wie man die Sprache nachinstalliert (für die Hinweisleiste).</summary>
    string HowToAdd(Language language);

    /// <summary>Befehl zum Nachinstallieren, zum Kopieren (Linux: apt); null = keiner (Windows: Einstellungen öffnen).</summary>
    string? AddCommand(Language language);

    /// <param name="language">Code aus <see cref="Languages"/>; leer = automatisch.</param>
    Task<OcrLayout> RecognizeAsync(byte[] png, string language, CancellationToken ct);
}

/// <summary>Hinweis zur Erkennung für die Hinweisleiste: Text, die fehlende Sprache (falls bekannt), ein Befehl zum Kopieren.</summary>
internal sealed record OcrHint(string Message, Language? Missing, string? Command);

/// <summary>Bildbearbeitung, die der Kern braucht (je System mit dessen Grafikbibliothek).</summary>
internal interface IImageTools
{
    /// <summary>Ausschnitt als PNG; kleine Ausschnitte vergrößert, damit ein Bildmodell sie gut lesen kann.</summary>
    byte[] CropPng(byte[] png, OcrBox box);

    /// <summary>Bildpunkte des PNG (für die Suche nach Sprechblasen).</summary>
    PixelImage Decode(byte[] png);

    /// <summary>Bildpunkte als PNG (für den Streifen aus senkrechter Schrift).</summary>
    byte[] Encode(PixelImage image);

    /// <summary>Die Übersetzung ins Bild schreiben (wie im Hauptfenster); Ergebnis als PNG und seine markierbare Textebene.</summary>
    byte[] RenderTranslation(byte[] png, IReadOnlyList<TextRegion> blocks, out TextLayer layer);

    /// <summary>Bild für eine PDF-Seite verkleinern (JPEG, Qualität 90); ohne JPEG-Kodierer das PNG unverändert.</summary>
    byte[] ForDocument(byte[] png);
}

/// <summary>Bildpunkte eines Bildes, je 4 Byte: B, G, R, A – bei <see cref="Rgba"/> R, G, B, A.</summary>
internal sealed record PixelImage(byte[] Pixels, int Stride, int Width, int Height, bool Rgba = false)
{
    public (byte R, byte G, byte B) At(int x, int y)
    {
        int o = y * Stride + x * 4;
        return Rgba ? (Pixels[o], Pixels[o + 1], Pixels[o + 2]) : (Pixels[o + 2], Pixels[o + 1], Pixels[o]);
    }

    public void Set(int x, int y, uint argb)
    {
        int o = y * Stride + x * 4;
        byte r = (byte)(argb >> 16), g = (byte)(argb >> 8), b = (byte)argb;
        if (Rgba) { Pixels[o] = r; Pixels[o + 2] = b; }
        else { Pixels[o] = b; Pixels[o + 2] = r; }
        Pixels[o + 1] = g;
        Pixels[o + 3] = 255;
    }
}

/// <summary>Fehler bei der Texterkennung mit einer Meldung für den Nutzer.</summary>
internal sealed class OcrException : Exception
{
    public OcrException(string message) : base(message) { }
}

/// <summary>
/// Text in einem Bild erkennen – nach dem eingestellten Verfahren mit der System-Texterkennung und/oder einem bildfähigen
/// Modell (metadata „vision: true“). Liefert entweder fertigen Text (Ausschnitt) oder Textblöcke mit Lage (Bild im Hauptfenster).
/// </summary>
internal sealed class TextRecognizer
{
    private const string TranscribePrompt =
        "Transcribe all text in this image exactly as written, in its original language and script. " +
        "Do not translate, correct or explain anything. Keep paragraphs separated by a blank line. " +
        "Output only the transcribed text. If the image contains no text, output exactly " + NoText + " and nothing else.";

    /// <summary>
    /// Antwort des Bildmodells, wenn es keinen Text sieht. Ohne festes Kennwort schreiben Modelle gern einen Satz wie
    /// „There is no text in this image.“ – der wurde sonst übersetzt und ins Bild geschrieben.
    /// </summary>
    private const string NoText = "NO_TEXT";

    private readonly ISystemOcr system;
    private readonly IImageTools tools;
    private readonly LlmClient llm;

    public TextRecognizer(ISystemOcr system, IImageTools tools, LlmClient llm)
    {
        this.system = system;
        this.tools = tools;
        this.llm = llm;
    }

    public ISystemOcr System => system;

    /// <summary>
    /// Hinweis zur letzten Erkennung im Hauptfenster: die Sprache des Textes ist für die System-Texterkennung nicht
    /// installiert, oder es wurde kaum Text gelesen, obwohl viel Schrift im Bild ist; null = keiner.
    /// </summary>
    public OcrHint? Hint { get; private set; }

    /// <summary>Text im Bild (PNG) als fertiger Text in Absätzen. Leer = nichts erkannt.</summary>
    /// <param name="onStatus">Statusmeldungen („Erkenne Text …“, „Modell wird geladen …“).</param>
    public async Task<string> RecognizeTextAsync(byte[] png, OcrMethod method, Settings settings, Action<string> onStatus, CancellationToken ct)
    {
        if (method == OcrMethod.Model)
        {
            string text = await TranscribeAsync(png, RequireModel(settings), onStatus, 4096, ct);
            return TextLines.Join(RemoveCjkSpaces(text));
        }
        List<TextRegion> blocks = await RecognizeBlocksAsync(png, method, settings, onStatus, ct, readUnread: false);
        return TextRegions.Join(blocks);
    }

    /// <summary>
    /// Textblöcke (Absätze, Tabellenzellen, Sprechblasen) mit ihrer Lage im Bild. Leer = nichts erkannt.
    /// Wörter in derselben Sprechblase werden ein Block; Text frei auf der Zeichnung bleibt unverändert (siehe <see cref="TextRegions.FromLayout"/>).
    /// </summary>
    /// <param name="readUnread">Blasen mit Schrift, in denen die System-Texterkennung nichts fand, vom Bildmodell lesen lassen
    /// (nur wenn eins da ist).</param>
    public async Task<List<TextRegion>> RecognizeBlocksAsync(byte[] png, OcrMethod method, Settings settings, Action<string> onStatus,
        CancellationToken ct, bool readUnread = true)
    {
        Hint = null;
        PixelImage pixels = tools.Decode(png);
        if (method == OcrMethod.Model)
        {
            List<TextRegion> found = await BlocksFromModelAsync(png, RequireModel(settings), onStatus, ct);
            if (found.Count == 0) return found;
            double typical = found.Select(b => b.LineHeight).OrderBy(h => h).ElementAt(found.Count / 2);
            return await Task.Run(() => TextRegions.AttachBubbles(found, new SpeechBubbles(pixels, typical)), ct);
        }

        onStatus("Erkenne Text …");
        OcrLayout layout = await system.RecognizeAsync(png, settings.OcrLanguage, ct);
        // Kaum Buchstaben, aber viele dunkle Punkte: Die Erkennung kennt die Schrift vermutlich nicht
        bool few = layout.Letters < 30 && DarkShare(pixels) > 0.03;
        double[] heights = layout.Lines.SelectMany(l => l.Words).Select(w => w.Box.Height).OrderBy(h => h).ToArray();
        double textHeight = heights.Length > 0 ? heights[heights.Length / 2] : Math.Max(8, pixels.Height / 80.0);
        (SpeechBubbles bubbles, List<VerticalColumn> columns, List<MisreadParagraph> misread) = await Task.Run(() =>
        {
            var bubbles = new SpeechBubbles(pixels, textHeight);
            // Senkrechte Spalten außerhalb von Blasen (in Blasen liest das Bildmodell nach): ihre Bruchstücke kommen nicht
            // in die Blöcke, die Spalte wird unten als Ganzes gelesen
            List<VerticalColumn> columns = VerticalText.FindColumns(layout, pixels).Where(c => bubbles.Find(c.Box) == null).ToList();
            // Waagerechte Absätze, die die OCR spaltenweise gelesen hat (außerhalb von Blasen): werden zeilenweise neu gelesen
            List<MisreadParagraph> misread = VerticalText.FindMisreadParagraphs(layout, pixels, columns)
                .Where(p => bubbles.Find(p.Box) == null).ToList();
            return (bubbles, columns, misread);
        }, ct);
        if (misread.Count > 0) layout = await RereadRowsAsync(layout, pixels, misread, settings, onStatus, ct);

        List<TextRegion> blocks = await Task.Run(() =>
        {
            OcrLayout rest = columns.Count == 0 ? layout : layout with
            {
                Lines = layout.Lines
                    .Select(l => new OcrLine(l.Words.Where(w => !columns.Any(c => c.Box.Overlaps(w.Box))).ToList()))
                    .Where(l => l.Words.Count > 0).ToList(),
            };
            List<TextRegion> found = TextRegions.FromLayout(rest, bubbles);
            // Gedrehte Beschriftungen (hoher, schmaler Kasten): senkrecht schreiben, Schriftgröße aus der Breite
            foreach (TextRegion b in found.Where(VerticalText.IsRotated))
            {
                b.Vertical = true;
                b.LineHeight = b.Box.Width;
            }
            return found;
        }, ct);

        if (columns.Count > 0)
        {
            string? columnModel = VisionModel(settings);
            for (int i = 0; i < columns.Count && i < 30; i++)
            {
                ct.ThrowIfCancellationRequested();
                VerticalColumn column = columns[i];
                onStatus($"Lese senkrechten Text {i + 1}/{columns.Count} …");
                OcrLayout strip = await system.RecognizeAsync(tools.Encode(VerticalText.Strip(pixels, column)), settings.OcrLanguage, ct);
                string text = VerticalText.Clean(string.Join("", strip.Lines.Select(l => l.Text)));
                // Liest die OCR weniger als die Hälfte der Zeichen, liest das Bildmodell die Spalte (falls vorhanden)
                if (text.Count(char.IsLetter) < column.Cells.Count / 2 && columnModel != null)
                {
                    string read = await TranscribeAsync(tools.CropPng(png, column.Box), columnModel, onStatus, 512, ct);
                    read = RemoveCjkSpaces(read).Replace("\n", "").Trim();
                    if (read.Length > 0) text = read;
                }
                if (text.Count(char.IsLetter) == 0) continue;
                var region = new TextRegion(column.Box, text, column.CharSize, 1, centered: true) { Vertical = true };
                // Wie bei waagerechtem Text: Hat das Bild Sprechblasen, bleibt Schrift frei auf der Zeichnung (Lautmalerei)
                region.KeepOriginal = blocks.Any(b => b.Bubble != null) && !bubbles.InTextBox(column.Box);
                blocks.Add(region);
            }
            blocks = TextRegions.ReadingOrder(blocks);
        }

        string? model = VisionModel(settings);
        if (method == OcrMethod.SystemAndModel && blocks.Count > 0)
        {
            model = RequireModel(settings);
            for (int i = 0; i < blocks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                TextRegion b = blocks[i];
                if (b.KeepOriginal) continue;
                // In einer Blase liest das Modell die ganze Blase (sieht dann auch, was die Erkennung übersehen hat)
                OcrBox area = b.Bubble?.Box ?? ReadArea(b, blocks, layout.Width, layout.Height);
                byte[] crop = tools.CropPng(png, area);
                // Beim ersten Ausschnitt meldet AskModelAsync, ob das Modell erst geladen wird; danach nur der Fortschritt
                if (i > 0) onStatus($"Bildmodell liest Stelle {i + 1}/{blocks.Count} …");
                string text = await TranscribeAsync(crop, model, i == 0 ? onStatus : _ => { }, 1024, ct);
                text = TextLines.Join(RemoveCjkSpaces(text));
                if (text.Length > 0 && text != b.Text) { b.Text = text; b.Lines = null; }
            }
        }

        // Blasen mit Schrift, in denen die Erkennung nichts fand (andere Schrift, Satzzeichen, senkrechtes Japanisch)
        if (readUnread && model != null)
        {
            List<SpeechBubble> unread = bubbles.Unread(blocks.Where(b => b.Bubble != null).Select(b => b.Bubble!));
            for (int i = 0; i < unread.Count && i < 40; i++)
            {
                ct.ThrowIfCancellationRequested();
                SpeechBubble bubble = unread[i];
                if (i > 0) onStatus($"Bildmodell liest Sprechblase {i + 1}/{unread.Count} …");
                string text = await TranscribeAsync(tools.CropPng(png, bubble.Box), model, i == 0 ? onStatus : _ => { }, 1024, ct);
                text = TextLines.Join(RemoveCjkSpaces(text));
                if (text.Length == 0) continue;
                int lines = Math.Max(1, (int)Math.Round(bubble.InkBox.Height / Math.Max(1, bubble.InkHeight * 1.3)));
                blocks.Add(new TextRegion(bubble.InkBox, text, bubble.InkHeight, lines, centered: true) { Bubble = bubble });
            }
            if (unread.Count > 0) blocks = TextRegions.ReadingOrder(blocks);
        }
        Hint = HintFor(blocks, few);
        return blocks;
    }

    /// <summary>
    /// Waagerechte Absätze, die die OCR spaltenweise gelesen hat, zeilenweise neu lesen: Die Bruchstücke darin fallen weg,
    /// jede Zeile wird einzeln (auf weißem Rand) erkannt und als eine Zeile mit Wortkästen im ganzen Bild eingesetzt.
    /// </summary>
    private async Task<OcrLayout> RereadRowsAsync(OcrLayout layout, PixelImage pixels, List<MisreadParagraph> paragraphs,
        Settings settings, Action<string> onStatus, CancellationToken ct)
    {
        bool Inside(OcrBox b) => paragraphs.Any(p =>
            b.X + b.Width / 2 >= p.Box.X && b.X + b.Width / 2 <= p.Box.Right && b.Y + b.Height / 2 >= p.Box.Y && b.Y + b.Height / 2 <= p.Box.Bottom);
        var lines = layout.Lines
            .Select(l => new OcrLine(l.Words.Where(w => !Inside(w.Box)).ToList()))
            .Where(l => l.Words.Count > 0).ToList();
        int total = paragraphs.Sum(p => p.Rows.Count), done = 0;
        foreach (MisreadParagraph paragraph in paragraphs)
            foreach (OcrBox row in paragraph.Rows)
            {
                ct.ThrowIfCancellationRequested();
                onStatus($"Lese waagerechten Absatz neu, Zeile {++done}/{total} …");
                int pad = Math.Max(8, (int)(paragraph.CharSize / 2));
                OcrLayout read = await system.RecognizeAsync(tools.Encode(VerticalText.Row(pixels, row, pad)), settings.OcrLanguage, ct);
                var words = read.Lines.SelectMany(l => l.Words)
                    .Select(w => w with { Box = new OcrBox(row.X + w.Box.X - pad, row.Y + w.Box.Y - pad, w.Box.Width, w.Box.Height) })
                    .OrderBy(w => w.Box.X).ToList();
                if (words.Count > 0) lines.Add(new OcrLine(words));
            }
        return layout with { Lines = lines };
    }

    /// <summary>
    /// Vom Nutzer aufgezogenen Bereich lesen (Bearbeiten im Hauptfenster): als eine Textstelle. Hohe, schmale Bereiche
    /// gelten als senkrechte Schrift (Spalte in Zeichen zerlegt wie bei der Erkennung). Liest die System-Texterkennung
    /// nichts oder ist „Bildmodell“ eingestellt, liest das Bildmodell (falls vorhanden). Null = kein Text gefunden.
    /// </summary>
    public async Task<TextRegion?> ReadRegionAsync(byte[] png, OcrBox box, Settings settings, Action<string> onStatus, CancellationToken ct)
    {
        PixelImage pixels = tools.Decode(png);
        box = OcrBox.FromEdges(Math.Max(0, box.X), Math.Max(0, box.Y), Math.Min(pixels.Width, box.Right), Math.Min(pixels.Height, box.Bottom));
        if (box.Width < 4 || box.Height < 4) return null;
        OcrMethod method = settings.ImageOcr;
        string? model = VisionModel(settings);
        bool vertical = box.Height > box.Width * 1.8;
        string text = "";
        IReadOnlyList<OcrLine>? lines = null;
        double lineHeight = 0;
        int lineCount = 1;

        if (method != OcrMethod.Model)
        {
            onStatus("Lese den Bereich …");
            if (vertical && VerticalText.ManualColumn(pixels, box) is VerticalColumn column)
            {
                OcrLayout strip = await system.RecognizeAsync(tools.Encode(VerticalText.Strip(pixels, column)), settings.OcrLanguage, ct);
                text = VerticalText.Clean(string.Join("", strip.Lines.Select(l => l.Text)));
                lineHeight = column.CharSize;
                // Kaum gelesen: vielleicht doch keine japanische Spalte (gedrehte lateinische Schrift) – das Bildmodell entscheidet
                if (text.Count(char.IsLetter) < column.Cells.Count / 2) text = "";
            }
            else
            {
                vertical = false;
                byte[] crop = tools.CropPng(png, box);
                (int cw, _) = PngSize(crop);
                double scale = cw / Math.Max(1, box.Width);
                OcrLayout layout = await system.RecognizeAsync(crop, settings.OcrLanguage, ct);
                // Wortkästen zurück ins ganze Bild (für die markierbare Textebene)
                var mapped = layout.Lines.Select(l => new OcrLine(l.Words.Select(w => w with
                {
                    Box = new OcrBox(box.X + w.Box.X / scale, box.Y + w.Box.Y / scale, w.Box.Width / scale, w.Box.Height / scale),
                }).ToList())).Where(l => l.Words.Count > 0).ToList();
                // Waagerechter Absatz spaltenweise gelesen: zeilenweise neu lesen, nur was im gezogenen Bereich liegt
                var whole = new OcrLayout(pixels.Width, pixels.Height, mapped);
                List<MisreadParagraph> misread = VerticalText.FindMisreadParagraphs(whole, pixels, Array.Empty<VerticalColumn>());
                if (misread.Count > 0)
                {
                    bool InBox(OcrBox w) => w.X + w.Width / 2 >= box.X && w.X + w.Width / 2 <= box.Right
                                            && w.Y + w.Height / 2 >= box.Y && w.Y + w.Height / 2 <= box.Bottom;
                    mapped = (await RereadRowsAsync(whole, pixels, misread, settings, onStatus, ct)).Lines
                        .Select(l => new OcrLine(l.Words.Where(w => InBox(w.Box)).ToList()))
                        .Where(l => l.Words.Count > 0).OrderBy(l => l.Box.Y).ToList();
                }
                text = TextLines.Join(RemoveCjkSpaces(string.Join("\n", mapped.Select(l => l.Text))));
                if (mapped.Count > 0)
                {
                    lines = mapped;
                    lineCount = mapped.Count;
                    double[] heights = mapped.SelectMany(l => l.Words).Select(w => w.Box.Height).OrderBy(h => h).ToArray();
                    lineHeight = heights[heights.Length / 2];
                }
            }
        }
        bool useModel = model != null && (method != OcrMethod.System || text.Count(char.IsLetter) == 0);
        if (useModel)
        {
            string read = await TranscribeAsync(tools.CropPng(png, box), model!, onStatus, 1024, ct);
            read = vertical ? RemoveCjkSpaces(read).Replace("\n", "").Trim() : TextLines.Join(RemoveCjkSpaces(read));
            if (read.Length > 0 && read != text) { text = read; lines = null; }
        }
        else if (method == OcrMethod.Model) RequireModel(settings);
        if (text.Trim().Length == 0) return null;

        if (vertical) lineHeight = lineHeight > 0 ? lineHeight : box.Width;
        else if (lines == null || lineHeight <= 0)
        {
            lineCount = Math.Max(1, text.Count(c => c == '\n') + 1);
            lineHeight = Math.Min(box.Height / lineCount, Math.Max(8, box.Height));
        }
        return new TextRegion(box, text, lineHeight, lineCount, centered: false)
        {
            Manual = true,
            UserArea = true,
            Vertical = vertical,
            Lines = lines,
        };
    }

    /// <summary>
    /// Hinweis nach der Erkennung: Ist die Sprache des gelesenen Textes (oft vom Bildmodell gelesen) nicht installiert, wird
    /// sie genannt; sonst, wenn kaum Text gelesen wurde, ein allgemeiner Hinweis.
    /// </summary>
    private OcrHint? HintFor(List<TextRegion> blocks, bool few)
    {
        Language? language = Languages.Detect(TextRegions.Join(blocks));
        if (language != null && !system.Supports(language.Code))
        {
            // Installierte Sprachen mit derselben Schrift lesen den Text trotzdem – nur ungenauer
            string script = Languages.Script(language.Code);
            List<string> sameScript = Languages.Sources
                .Where(s => s.Code != language.Code && Languages.Script(s.Code) == script && system.Supports(s.Code))
                .Select(s => s.Name).ToList();
            string message = sameScript.Count > 0
                ? $"{language.Name} ist für {system.Name} nicht installiert. Der Text wurde über {string.Join(" / ", sameScript)} " +
                  $"trotzdem gelesen, mit dem Sprachpaket für {language.Name} liest die Erkennung aber genauer (sonst werden " +
                  $"Wörter oder Sonderzeichen leichter falsch erkannt). {system.HowToAdd(language)}"
                : $"{language.Name} ist für {system.Name} nicht installiert – deshalb wurde der Text kaum oder nur " +
                  $"teilweise erkannt. {system.HowToAdd(language)}";
            return new OcrHint(message, language, system.AddCommand(language));
        }
        if (few)
            return new OcrHint($"Kaum Text erkannt, obwohl das Bild viel Schrift zu enthalten scheint. Ist die Sprache des Textes " +
                               $"(z. B. Japanisch) für {system.Name} installiert? {system.LanguageHint}", null, null);
        return null;
    }

    /// <summary>Meldung, wenn im Bild kein Text gefunden wurde (mit Hinweis auf fehlende Sprachen der System-Texterkennung).</summary>
    public string NothingFound(OcrMethod method) => method != OcrMethod.Model
        ? "Kein Text im Bild erkannt. Ist die Sprache des Textes installiert? " + system.LanguageHint
        : "Kein Text im Bild erkannt.";

    /// <summary>Fehlermeldung für den Nutzer.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        OcrException => ex.Message,
        LlmException { Status: 404 } => "Bildmodell nicht gefunden (Einstellungen → Texterkennung).",
        LlmException f => "Das Modell konnte das Bild nicht lesen – ist es bildfähig (mit mmproj)? " + f.Message,
        _ => Errors.Describe(ex),
    };

    /// <summary>Eingestelltes Bildmodell, sonst das erste bildfähige der Modellliste; null = keins.</summary>
    public static string? VisionModel(Settings settings) =>
        settings.OcrModel.Length > 0 ? settings.OcrModel : ModelList.Items.FirstOrDefault(m => m.Vision)?.Id;

    private string RequireModel(Settings settings) =>
        VisionModel(settings) ?? throw new OcrException(
            "Kein bildfähiges Modell gefunden (in config.yaml „metadata: vision: true“). " +
            "Einstellungen → Texterkennung: „" + system.Name + "“ wählen oder ein Modell eintragen.");

    /// <summary>Leerzeichen zwischen zwei Zeichen chinesischer/japanischer Schrift (setzen manche Erkenner zwischen jedes Zeichen).</summary>
    private static readonly Regex CjkSpaces = new(@"(?<=[　-ヿ㐀-䶿一-鿿＀-￯]) +(?=[　-ヿ㐀-䶿一-鿿＀-￯])", RegexOptions.Compiled);

    public static string RemoveCjkSpaces(string text) => CjkSpaces.Replace(text, "");

    // ================================================================ Bildmodell

    /// <summary>Text im Bild vom Bildmodell abschreiben lassen; leer, wenn es keinen sieht.</summary>
    private async Task<string> TranscribeAsync(byte[] png, string model, Action<string> onStatus, int maxTokens, CancellationToken ct)
    {
        string text = await AskModelAsync(png, TranscribePrompt, model, onStatus, maxTokens, ct);
        return text.Contains(NoText, StringComparison.OrdinalIgnoreCase) ? "" : text;
    }

    private async Task<string> AskModelAsync(byte[] png, string prompt, string model, Action<string> onStatus, int maxTokens, CancellationToken ct)
    {
        try
        {
            if (Providers.IsExternal(model)) throw new InvalidOperationException();   // externe Anbieter: kein Laden wie bei llama-swap
            List<RunningModel> running = await llm.RunningAsync(ct);
            onStatus(running.Any(m => m.Id == model && m.State == "ready")
                ? $"„{ModelList.DisplayName(model)}“ liest den Text …"
                : $"Modell „{ModelList.DisplayName(model)}“ wird geladen …");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { onStatus(Providers.IsExternal(model) ? $"„{ModelList.DisplayName(model)}“ liest den Text …" : "Erkenne Text …"); }

        var request = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = 0,
            ["max_tokens"] = maxTokens,
            // Denkende Modelle: Denkmodus aus – beim Abschreiben kostet er nur Zeit
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false },
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = prompt },
                    new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64," + Convert.ToBase64String(png) },
                    }),
            }),
        };
        var filter = new OutputFilter(_ => { });
        await llm.StreamAsync(request, filter.Push, ct);
        filter.Finish();
        return filter.Total.Trim();
    }

    /// <summary>Versuch: Das Bildmodell liefert Text und Lage als JSON. Koordinaten in Pixeln oder (häufig) 0–1000.</summary>
    private async Task<List<TextRegion>> BlocksFromModelAsync(byte[] png, string model, Action<string> onStatus, CancellationToken ct)
    {
        (int width, int height) = PngSize(png);
        string prompt =
            $"Find every piece of text in this image. The image is {width} x {height} pixels. " +
            "Answer only with a JSON array, one entry per text block (paragraph, table cell, speech bubble, label, button): " +
            "[{\"text\": \"the exact text in its original language\", \"box\": [x1, y1, x2, y2]}] " +
            "where box is the bounding box of the text in pixels of this image (top left x1,y1, bottom right x2,y2). " +
            "Do not translate. No explanation, no markdown.";
        string answer = await AskModelAsync(png, prompt, model, onStatus, 8192, ct);

        int start = answer.IndexOf('['), end = answer.LastIndexOf(']');
        if (start < 0 || end <= start) throw new OcrException("Das Bildmodell hat keine Textstellen geliefert (keine JSON-Liste). Antwort: " + Shorten(answer));
        JsonArray? items;
        try { items = JsonNode.Parse(answer[start..(end + 1)]) as JsonArray; }
        catch { throw new OcrException("Die Antwort des Bildmodells ließ sich nicht lesen. Antwort: " + Shorten(answer)); }

        var raw = new List<(string Text, double X1, double Y1, double X2, double Y2)>();
        foreach (JsonNode? item in items ?? new JsonArray())
        {
            string text = item?["text"]?.GetValue<string>()?.Trim() ?? "";
            if (text.Length == 0 || item?["box"] is not JsonArray box || box.Count < 4) continue;
            try { raw.Add((text, box[0]!.GetValue<double>(), box[1]!.GetValue<double>(), box[2]!.GetValue<double>(), box[3]!.GetValue<double>())); }
            catch { }
        }
        // Viele Modelle rechnen in 0–1000 statt in Pixeln: alle Werte ≤ 1000, das Bild aber größer → umrechnen
        double maxX = raw.Count > 0 ? raw.Max(r => Math.Max(r.X1, r.X2)) : 0, maxY = raw.Count > 0 ? raw.Max(r => Math.Max(r.Y1, r.Y2)) : 0;
        bool normalized = maxX <= 1000 && maxY <= 1000 && (width > 1050 || height > 1050);
        double sx = normalized ? width / 1000.0 : 1, sy = normalized ? height / 1000.0 : 1;

        var blocks = new List<TextRegion>();
        foreach (var r in raw)
        {
            OcrBox b = OcrBox.FromEdges(Math.Min(r.X1, r.X2) * sx, Math.Min(r.Y1, r.Y2) * sy, Math.Max(r.X1, r.X2) * sx, Math.Max(r.Y1, r.Y2) * sy)
                .Inflate(0, width, height);
            if (b.Width < 2 || b.Height < 2) continue;
            string text = TextLines.Join(RemoveCjkSpaces(r.Text));
            int lines = Math.Max(1, r.Text.Count(c => c == '\n') + 1);
            blocks.Add(new TextRegion(b, text, Math.Min(b.Height / lines, height * 0.08), lines, centered: false));
        }
        return TextRegions.ReadingOrder(blocks);
    }

    /// <summary>Anteil dunkler Bildpunkte (Helligkeit &lt; 128), jeder 16. Punkt.</summary>
    /// <summary>
    /// Ausschnitt, den das Bildmodell für eine Textstelle liest: in Leserichtung um ein Zeichen breiter (die Erkennung
    /// übersieht oft das erste oder letzte Zeichen, z. B. „普“ in „普通のキャラクター“), quer dazu etwas Rand – aber nie
    /// in eine Nachbarstelle hinein (sonst liest das Modell deren Text mit, z. B. „part.“ über einer Überschrift).
    /// </summary>
    private static OcrBox ReadArea(TextRegion b, List<TextRegion> blocks, double imageWidth, double imageHeight)
    {
        double along = Math.Max(3, b.LineHeight * 1.0), across = Math.Max(3, b.LineHeight * 0.35);
        (double dx, double dy) = b.Vertical ? (across, along) : (along, across);
        OcrBox box = b.Box;
        double left = Math.Max(0, box.X - dx), right = Math.Min(imageWidth, box.Right + dx);
        double top = Math.Max(0, box.Y - dy), bottom = Math.Min(imageHeight, box.Bottom + dy);
        foreach (TextRegion o in blocks)
        {
            if (ReferenceEquals(o, b)) continue;
            OcrBox r = o.Box;
            if (!r.Overlaps(OcrBox.FromEdges(left, top, right, bottom))) continue;
            double cx = r.CenterX, cy = r.Y + r.Height / 2;
            if (cy < box.Y) top = Math.Max(top, Math.Min(r.Bottom, box.Y));
            else if (cy > box.Bottom) bottom = Math.Min(bottom, Math.Max(r.Y, box.Bottom));
            else if (cx < box.X) left = Math.Max(left, Math.Min(r.Right, box.X));
            else if (cx > box.Right) right = Math.Min(right, Math.Max(r.X, box.Right));
        }
        return OcrBox.FromEdges(left, top, right, bottom);
    }

    private static double DarkShare(PixelImage image)
    {
        int dark = 0, total = 0;
        for (int y = 0; y < image.Height; y += 4)
            for (int x = 0; x < image.Width; x += 4)
            {
                var (r, g, b) = image.At(x, y);
                total++;
                if (0.299 * r + 0.587 * g + 0.114 * b < 128) dark++;
            }
        return total == 0 ? 0 : (double)dark / total;
    }

    private static string Shorten(string s) => s.Length <= 200 ? s : s[..200] + " …";

    /// <summary>Breite und Höhe aus dem PNG-Kopf (IHDR).</summary>
    public static (int Width, int Height) PngSize(byte[] png)
    {
        if (png.Length < 24) return (0, 0);
        int Read(int o) => (png[o] << 24) | (png[o + 1] << 16) | (png[o + 2] << 8) | png[o + 3];
        return (Read(16), Read(20));
    }
}
