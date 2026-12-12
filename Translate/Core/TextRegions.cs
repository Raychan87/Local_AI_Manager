namespace Local_AI_Translate;

/// <summary>
/// Zusammenhängender Text im Bild (Absatz, Tabellenzelle, Sprechblase, Beschriftung) mit seiner Lage.
/// <see cref="Translation"/> = null: bleibt im Bild unverändert (keine Buchstaben, schon in der Zielsprache, noch nicht übersetzt).
/// </summary>
internal sealed class TextRegion
{
    public TextRegion(OcrBox box, string text, double lineHeight, int lineCount, bool centered)
    {
        Box = box;
        Text = text;
        LineHeight = lineHeight;
        LineCount = lineCount;
        Centered = centered;
    }

    public OcrBox Box { get; }
    public string Text { get; set; }
    /// <summary>Mittlere Zeilenhöhe in Pixeln – Anhalt für die Schriftgröße der Übersetzung.</summary>
    public double LineHeight { get; set; }
    public int LineCount { get; }
    /// <summary>Zeilen sind mittig ausgerichtet (z. B. Sprechblasen, Überschriften).</summary>
    public bool Centered { get; }
    public string? Translation { get; set; }
    /// <summary>Sprechblase, in der der Text steht; null = keine (die Übersetzung kommt dann auf ein Rechteck).</summary>
    public SpeechBubble? Bubble { get; set; }
    /// <summary>Bleibt unverändert im Bild (Text frei auf der Zeichnung, z. B. Lautmalerei): wird nicht übersetzt.</summary>
    public bool KeepOriginal { get; set; }
    /// <summary>Die in die Blase eingepasste Übersetzung (gemerkt, weil das Bild nach jedem Block neu gezeichnet wird).</summary>
    public BubbleText? Fitted { get; set; }
    /// <summary>Stand der Übersetzung (für die Rahmen im Original).</summary>
    public RegionState State { get; set; }
    /// <summary>
    /// Senkrechte Schrift (japanische Spalte, gedrehte Beschriftung): Die Übersetzung wird um 90° gedreht hineingeschrieben;
    /// <see cref="LineHeight"/> ist dann die Breite der Spalte.
    /// </summary>
    public bool Vertical { get; set; }
    /// <summary>Zeilen der Erkennung mit Wortkästen (für die markierbare Textebene); null = Text stammt nicht aus den
    /// Wortkästen (z. B. vom Bildmodell gelesen).</summary>
    public IReadOnlyList<OcrLine>? Lines { get; set; }

    // ---------------------------------------------------------------- Bearbeiten im Hauptfenster

    /// <summary>Vom Nutzer aufgezogener Bereich: bleibt beim erneuten Übersetzen der Seite erhalten.</summary>
    public bool Manual { get; set; }
    /// <summary>Kasten von Hand aufgezogen (nicht nur bearbeitet): Die Übersetzung steht zunächst in genau diesem Kasten,
    /// übermalt wird genau er (ohne Zugabe).</summary>
    public bool UserArea { get; set; }
    /// <summary>Vom Nutzer verschobener bzw. in der Größe geänderter Kasten für die Übersetzung; null = automatisch an der
    /// Stelle des Originals.</summary>
    public OcrBox? Placement { get; set; }
    /// <summary>Feste Schriftgröße der Übersetzung in Bildpunkten; null = automatisch.</summary>
    public double? FontSize { get; set; }
    /// <summary>Wo die Übersetzung zuletzt gezeichnet wurde (Bildpunkte; vom Zeichnen gesetzt) – zum Anklicken.</summary>
    public OcrBox? Drawn { get; set; }
    /// <summary>Zuletzt gezeichnete Schriftgröße in Bildpunkten (Anzeige im Bearbeiten-Feld).</summary>
    public double DrawnSize { get; set; }
}

/// <summary>Stand einer Textstelle: Farbe ihres Rahmens im Original.</summary>
internal enum RegionState
{
    /// <summary>Noch nicht übersetzt (blau).</summary>
    Pending,
    /// <summary>Übersetzt (grün).</summary>
    Translated,
    /// <summary>Absichtlich unverändert: Lautmalerei, ohne Buchstaben, schon in der Zielsprache (grau).</summary>
    Unchanged,
    /// <summary>Übersetzung leer oder verworfen (rot).</summary>
    Failed,
}

/// <summary>Zeilen der Texterkennung zu Textblöcken zusammenfassen.</summary>
internal static class TextRegions
{
    /// <summary>
    /// 1. Zeilen an großen Wortabständen teilen (Tabellenspalten, nebeneinanderstehende Beschriftungen).
    /// 2. Untereinanderliegende Teile mit ähnlicher Schriftgröße, kleinem Abstand und gemeinsamer Spalte zu einem Block
    ///    verbinden – außer Tabellenzeilen (Zeilen, die in mehrere Teile zerfallen): die bleiben Zelle für Zelle getrennt.
    /// </summary>
    /// <param name="bubbles">Sprechblasen des Bildes: Wörter in derselben Blase werden ein Block (auch wenn die Erkennung
    /// Zeilen über mehrere Blasen zieht). Hat das Bild Blasen, bleibt Text frei auf der Zeichnung unverändert.</param>
    public static List<TextRegion> FromLayout(OcrLayout layout, SpeechBubbles? bubbles = null)
    {
        var inBubbles = new List<TextRegion>();
        if (bubbles != null)
        {
            var words = new Dictionary<SpeechBubble, List<(int Line, OcrWord Word)>>();
            var rest = new List<OcrLine>();
            for (int li = 0; li < layout.Lines.Count; li++)
            {
                var free = new List<OcrWord>();
                foreach (OcrWord w in layout.Lines[li].Words)
                {
                    SpeechBubble? bubble = w.Text.Trim().Length > 0 ? bubbles.Find(w.Box) : null;
                    if (bubble == null) { free.Add(w); continue; }
                    if (!words.TryGetValue(bubble, out var list)) words[bubble] = list = new();
                    list.Add((li, w));
                }
                if (free.Count > 0) rest.Add(new OcrLine(free));
            }
            foreach (var (bubble, list) in words) inBubbles.Add(FromBubble(bubble, list));
            layout = layout with { Lines = rest };
        }
        List<TextRegion> blocks = Group(layout);
        if (bubbles != null && inBubbles.Count > 0)
            foreach (TextRegion b in blocks) b.KeepOriginal = KeepOutside(b, bubbles);
        blocks.AddRange(inBubbles);
        return ReadingOrder(blocks);
    }

    /// <summary>
    /// Blöcke mit Lage (etwa vom Bildmodell) ihren Blasen zuordnen; Blöcke in derselben Blase werden zusammengelegt.
    /// Hat das Bild Blasen, bleibt Text frei auf der Zeichnung unverändert.
    /// </summary>
    public static List<TextRegion> AttachBubbles(List<TextRegion> blocks, SpeechBubbles bubbles)
    {
        var result = new List<TextRegion>();
        var byBubble = new Dictionary<SpeechBubble, List<TextRegion>>();
        foreach (TextRegion b in blocks)
        {
            SpeechBubble? bubble = bubbles.Find(b.Box);
            if (bubble == null) { result.Add(b); continue; }
            if (!byBubble.TryGetValue(bubble, out var list)) byBubble[bubble] = list = new();
            list.Add(b);
        }
        if (byBubble.Count > 0)
            foreach (TextRegion b in result) b.KeepOriginal = KeepOutside(b, bubbles);
        foreach (var (bubble, list) in byBubble)
        {
            var ordered = ReadingOrder(list);
            OcrBox box = ordered.Skip(1).Aggregate(ordered[0].Box, (a, b) => a.Union(b.Box));
            result.Add(new TextRegion(box, string.Join("\n", ordered.Select(b => b.Text)), ordered.Average(b => b.LineHeight),
                ordered.Sum(b => b.LineCount), centered: true)
            {
                Bubble = bubble,
                Lines = ordered.All(b => b.Lines != null) ? ordered.SelectMany(b => b.Lines!).ToList() : null,
            });
        }
        return ReadingOrder(result);
    }

    /// <summary>
    /// Auf einer Seite mit Blasen bleibt Text außerhalb von Blasen stehen – außer in einem weißen, rechteckigen Kasten
    /// (Erzählkasten). Lautmalereien stehen frei auf der Zeichnung, auch auf weißen Stellen; ein einzelner Buchstabe ist
    /// meist ein Stück Umriss, das die Erkennung für Schrift hielt.
    /// </summary>
    private static bool KeepOutside(TextRegion b, SpeechBubbles bubbles) =>
        b.Text.Count(char.IsLetter) < 2 || !bubbles.InTextBox(b.Box);

    /// <summary>
    /// Die Wörter einer Blase als ein Block. Stehen in der Blase mehrere Textspalten nebeneinander (die Erkennung zieht
    /// ihre Zeilen oft quer darüber), werden sie erst einzeln zusammengefasst und dann in Lesereihenfolge aneinandergehängt.
    /// </summary>
    private static TextRegion FromBubble(SpeechBubble bubble, List<(int Line, OcrWord Word)> words)
    {
        var lines = words.GroupBy(w => w.Line)
            .Select(g => new OcrLine(g.Select(w => w.Word).OrderBy(w => w.Box.X).ToList()))
            .OrderBy(l => l.Box.Y).ToList();
        OcrBox box = lines.Skip(1).Aggregate(lines[0].Box, (b, l) => b.Union(l.Box));
        List<TextRegion> parts = ReadingOrder(Group(new OcrLayout(0, 0, lines), inBubble: true));
        string text = TextLines.Join(string.Join("\n", parts.Select(p => p.Text)));
        double height = Median(words.Select(w => w.Word.Box.Height));
        return new TextRegion(box, text, height, lines.Count, centered: true) { Bubble = bubble, Lines = parts.SelectMany(p => p.Lines!).ToList() };
    }

    /// <summary>Die Zeilen zu Blöcken zusammenfassen (siehe <see cref="FromLayout"/>).</summary>
    /// <param name="inBubble">Zeilen einer Blase: Teile geteilter Zeilen dürfen sich verbinden (dort gibt es keine Tabellen),
    /// größere Abstände und Größenunterschiede zählen noch zum selben Block.</param>
    private static List<TextRegion> Group(OcrLayout layout, bool inBubble = false)
    {
        var segments = new List<Segment>();
        foreach (OcrLine line in inBubble ? layout.Lines : JoinRows(layout.Lines))
        {
            var words = line.Words.Where(w => w.Text.Trim().Length > 0).OrderBy(w => w.Box.X).ToList();
            if (words.Count == 0) continue;
            double height = Median(words.Select(w => w.Box.Height));
            var parts = new List<List<OcrWord>> { new() { words[0] } };
            for (int i = 1; i < words.Count; i++)
            {
                double gap = words[i].Box.X - words[i - 1].Box.Right;
                if (gap > height * 1.6) parts.Add(new List<OcrWord>());
                parts[^1].Add(words[i]);
            }
            foreach (List<OcrWord> p in parts) segments.Add(new Segment(new OcrLine(p), parts.Count > 1));
        }

        var groups = new List<List<Segment>>();
        foreach (Segment s in segments.OrderBy(s => s.Box.Y))
        {
            List<Segment>? target = null;
            foreach (List<Segment> g in groups)
            {
                Segment last = g[^1];
                if (!inBubble && (s.Split || last.Split)) continue;
                double h = (s.Height + last.Height) / 2;
                double gap = s.Box.Y - last.Box.Bottom;
                double ratio = s.Height / Math.Max(1, last.Height);
                double overlap = Math.Min(s.Box.Right, last.Box.Right) - Math.Max(s.Box.X, last.Box.X);
                bool sameColumn = overlap > 0.3 * Math.Min(s.Box.Width, last.Box.Width) || Math.Abs(s.Box.X - last.Box.X) < h;
                bool close = inBubble ? gap < 2.0 * h && ratio is > 0.6 and < 1.6 : gap < 0.9 * h && ratio is > 0.7 and < 1.4;
                // Japanischer Fließtext hat oft weiten Zeilenabstand (Lücke fast eine Zeichenhöhe): lange Zeilen gehören
                // trotzdem zusammen, wenn sie gleich hoch sind (Überschriften sind größer; Absätze und Aufzählungspunkte trennt danach SplitParagraphs)
                if (!inBubble && IsProse(last, h) && IsProse(s, h) && ratio is > 0.85 and < 1.18) close = gap < 1.4 * h;
                if (gap > -0.5 * h && close && sameColumn) { target = g; break; }
            }
            if (target != null) target.Add(s);
            else groups.Add(new List<Segment> { s });
        }

        if (!inBubble) groups = groups.SelectMany(SplitParagraphs).ToList();

        var blocks = new List<TextRegion>();
        foreach (List<Segment> g in groups)
        {
            OcrBox box = g.Skip(1).Aggregate(g[0].Box, (b, s) => b.Union(s.Box));
            string text = TextLines.Join(string.Join("\n", g.Select(s => s.Line.Text)));
            if (text.Trim().Length == 0) continue;
            // Mittig: die Zeilenmitten liegen enger beieinander als die linken Kanten – und die linken Kanten liegen mehr als
            // eine Zeichenhöhe auseinander (sonst ist es Blocksatz mit eingerückten Folgezeilen, z. B. ein Aufzählungspunkt)
            double spreadX = Spread(g.Select(s => s.Box.X));
            bool centered = g.Count > 1 && Spread(g.Select(s => s.Box.CenterX)) < spreadX * 0.5 && spreadX > g.Average(s => s.Height);
            blocks.Add(new TextRegion(box, text, g.Average(s => s.Height), g.Count, centered) { Lines = g.Select(s => s.Line).ToList() });
        }
        return blocks;
    }

    /// <summary>Lesereihenfolge: zeilenweise von oben nach unten, innerhalb einer Zeile (z. B. Tabellenzeile) von links nach rechts.</summary>
    public static List<TextRegion> ReadingOrder(List<TextRegion> blocks)
    {
        var result = new List<TextRegion>();
        var rest = blocks.OrderBy(b => b.Box.Y).ToList();
        while (rest.Count > 0)
        {
            TextRegion first = rest[0];
            var row = rest.Where(b => b.Box.Y < first.Box.Y + Math.Max(4, first.LineHeight * 0.6)).OrderBy(b => b.Box.X).ToList();
            result.AddRange(row);
            rest.RemoveAll(row.Contains);
        }
        return result;
    }

    /// <summary>
    /// Breite, die die Übersetzung eines Blocks nutzen darf: Einzeilige, linksbündige Blöcke (Tabellenzellen, Beschriftungen)
    /// dürfen nach rechts bis kurz vor den nächsten Block derselben Zeile wachsen – höchstens um die Hälfte oder um vier
    /// Zeilenhöhen (kurze Wörter brauchen übersetzt oft das Doppelte), damit Text nicht aus Flächen wie Knöpfen ragt.
    /// Mittige Blöcke (Sprechblasen) dürfen nach beiden Seiten zusammen um ein Viertel breiter werden.
    /// </summary>
    public static double AvailableWidth(IReadOnlyList<TextRegion> blocks, TextRegion b, double imageWidth)
    {
        if (b.Centered)
        {
            double room = 2 * Math.Min(b.Box.CenterX, imageWidth - b.Box.CenterX) - 4;
            return Math.Max(b.Box.Width, Math.Min(b.Box.Width * 1.25, room));
        }
        if (b.LineCount > 1) return b.Box.Width;
        double limit = imageWidth - 2;
        foreach (TextRegion o in blocks)
        {
            if (ReferenceEquals(o, b) || o.Box.X < b.Box.Right - 1) continue;
            bool sameRow = Math.Min(o.Box.Bottom, b.Box.Bottom) - Math.Max(o.Box.Y, b.Box.Y) > 0;
            if (sameRow) limit = Math.Min(limit, o.Box.X - b.LineHeight * 0.6);
        }
        double grow = Math.Max(b.Box.Width * 1.5, b.Box.Width + b.LineHeight * 4);
        return Math.Max(b.Box.Width, Math.Min(limit - b.Box.X, grow));
    }

    /// <summary>
    /// Schriftgröße (Pixel) des Originaltextes je Block, Anhalt für die Übersetzung: so groß, dass der Originaltext in der
    /// Programmschrift genau die erkannte Breite hätte (die Höhe der Wortkästen schwankt mit Ober- und Unterlängen);
    /// mehrzeilig je Zeile, davon das Mittel (der Zeilenabstand taugt nicht: japanischer Fließtext hat oft fast eine
    /// Zeichenhöhe Abstand). Danach werden ähnliche Größen (±15 %) angeglichen, damit z. B. alle
    /// Zellen einer Tabelle gleich groß erscheinen.
    /// </summary>
    /// <param name="widthAt">Breite eines Textes bei einer Schriftgröße, gemessen mit der Schrift des Systems.</param>
    public static double[] FontSizes(IReadOnlyList<TextRegion> blocks, Func<string, double, double> widthAt)
    {
        var raw = new double[blocks.Count];
        for (int i = 0; i < blocks.Count; i++)
        {
            TextRegion b = blocks[i];
            if (b.Vertical) { raw[i] = Math.Max(7, b.LineHeight * 0.85); continue; }
            if (b.LineCount > 1)
            {
                // Mehrzeilig: wie einzeilig, je Zeile aus ihrer Breite (Mittel der Zeilen); ohne Zeilen aus dem Zeilenabstand
                double[] perLine = (b.Lines ?? []).Where(l => l.Words.Count > 0)
                    .Select(l => FitWidth(l.Text, l.Box.Width, Median(l.Words.Select(w => w.Box.Height)), widthAt)).ToArray();
                raw[i] = perLine.Length > 0 ? Median(perLine) : Math.Max(7, b.Box.Height / b.LineCount / 1.25);
                continue;
            }
            raw[i] = FitWidth(b.Text, b.Box.Width, b.Box.Height, widthAt);
        }
        var result = new double[blocks.Count];
        for (int i = 0; i < raw.Length; i++)
            result[i] = Median(raw.Where(s => Math.Abs(s / raw[i] - 1) <= 0.15));
        return result;
    }

    /// <summary>
    /// Schriftgröße, bei der der Text genau die Breite hätte (zwischen 0,8- und 1,6-mal der Höhe der Wortkästen). Mit
    /// japanischen/chinesischen Zeichen gerechnet statt gemessen: Sie sind im Druck eine Zeichenhöhe breit, andere Zeichen
    /// etwa halb so breit (die Systemschriften setzen Kana schmaler und schätzten die Größe deshalb zu groß).
    /// </summary>
    private static double FitWidth(string text, double width, double height, Func<string, double, double> widthAt)
    {
        int cjk = text.Count(IsCjk);
        double w100 = cjk > 0
            ? 100 * (cjk + 0.55 * text.Count(c => !IsCjk(c) && !char.IsWhiteSpace(c)) + 0.3 * text.Count(char.IsWhiteSpace))
            : widthAt(text, 100);
        double size = w100 > 0 ? 100 * width / w100 : height;
        return Math.Clamp(size, Math.Max(7, height * 0.8), Math.Max(7, height * 1.6));
    }

    /// <summary>
    /// Text zum Hineinschreiben ins Bild: Zeilenumbrüche werden zu Leerzeichen (bei Japanisch/Chinesisch zu nichts), damit der
    /// Text frei in die Fläche umbrechen kann – die Übersetzung ist ohnehin anders lang als das Original.
    /// </summary>
    public static string Flow(string text)
    {
        var sb = new System.Text.StringBuilder();
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (sb.Length > 0 && !(IsCjk(sb[^1]) && IsCjk(line[0]))) sb.Append(' ');
            sb.Append(line);
        }
        return sb.ToString();
    }

    /// <summary>Japanische/chinesische Schriftzeichen (Kana, Kanji, Vollbreite).</summary>
    public static bool IsCjk(char c) => c is >= '　' and <= 'ヿ' or >= '㐀' and <= '鿿' or >= '＀' and <= '￯';

    /// <summary>
    /// Kleinste Schrift für die Übersetzung außerhalb von Blasen: 85 % des Originals, mindestens 11 Pixel (kleinere Originale
    /// bleiben so groß wie sie sind). Große Schrift (Überschriften) darf bis auf 14 Pixel schrumpfen, damit sie im Platz des
    /// Originals bleibt. Passt die Übersetzung dann nicht, wächst die übermalte Fläche nach unten.
    /// </summary>
    public static double MinReadableSize(double size) => Math.Min(size, Math.Max(11, Math.Min(size * 0.85, 14)));

    /// <summary>Zählung für die Statuszeile, z. B. „12 übersetzt · 3 unverändert · 1 fehlgeschlagen“.</summary>
    public static string Summary(IReadOnlyList<TextRegion> blocks)
    {
        int translated = blocks.Count(b => b.State == RegionState.Translated);
        int unchanged = blocks.Count(b => b.State == RegionState.Unchanged);
        int failed = blocks.Count(b => b.State == RegionState.Failed);
        var parts = new List<string> { Lang.T("regions.translated", translated) };
        if (unchanged > 0) parts.Add(Lang.T("regions.unchanged", unchanged));
        if (failed > 0) parts.Add(Lang.T("main.failedCount", failed));
        return string.Join(" · ", parts);
    }

    /// <summary>Farbe des Rahmens einer Textstelle im Original (ARGB).</summary>
    public static uint FrameColor(RegionState state) => state switch
    {
        RegionState.Translated => 0xFF2EA043,   // grün
        RegionState.Unchanged => 0xFF8B949E,    // grau
        RegionState.Failed => 0xFFE5534B,       // rot
        _ => 0xFF3D7FFF,                        // blau: noch nicht übersetzt
    };

    /// <summary>Strichstärke der Rahmen: mit der Bildgröße, damit sie auch verkleinert angezeigt sichtbar bleiben.</summary>
    public static double FrameWidth(int width, int height) => Math.Max(2, Math.Min(width, height) / 300.0);

    /// <summary>Erkannter Text aller Blöcke, je Block ein Absatz.</summary>
    public static string Join(IEnumerable<TextRegion> blocks) => string.Join("\n\n", blocks.Select(b => b.Text));

    /// <summary>Übersetzung aller Blöcke als Text (unübersetzte Blöcke im Original).</summary>
    public static string JoinTranslations(IEnumerable<TextRegion> blocks) => string.Join("\n\n", blocks.Select(b => b.Translation ?? b.Text));

    /// <summary>
    /// Teile derselben Zeile, die die Erkennung als eigene Zeilen liefert, wieder verbinden: gleich hoch, auf gleicher Höhe
    /// und höchstens 1,2 Zeichenhöhen auseinander (Spaltenzwischenräume sind breiter).
    /// </summary>
    private static List<OcrLine> JoinRows(IReadOnlyList<OcrLine> lines)
    {
        var result = lines.Where(l => l.Words.Count > 0).OrderBy(l => l.Box.X).ToList();
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = 0; i < result.Count && !changed; i++)
                for (int j = 0; j < result.Count && !changed; j++)
                {
                    OcrLine a = result[i], b = result[j];
                    if (i == j) continue;
                    double ha = Median(a.Words.Select(w => w.Box.Height)), hb = Median(b.Words.Select(w => w.Box.Height));
                    double gap = b.Box.X - a.Box.Right;
                    double overlap = Math.Min(a.Box.Bottom, b.Box.Bottom) - Math.Max(a.Box.Y, b.Box.Y);
                    if (gap < -0.2 * Math.Min(ha, hb) || gap > 1.2 * Math.Min(ha, hb)) continue;
                    if (overlap < 0.6 * Math.Min(a.Box.Height, b.Box.Height) || ha / hb is < 0.75 or > 1.33) continue;
                    result[i] = new OcrLine(a.Words.Concat(b.Words).ToList());
                    result.RemoveAt(j);
                    changed = true;
                }
        }
        return result;
    }

    /// <summary>
    /// Japanischen Fließtext in Absätze bzw. Aufzählungspunkte teilen, nach dem häufigsten linken Rand der Zeilen: Steht
    /// eine Zeile weiter rechts (Einzug) oder weiter links (herausgerückter Punkt wie „1 …“ mit eingerückten Folgezeilen),
    /// beginnt mit ihr ein neuer Block. Nur bei mindestens drei Zeilen und einem eindeutigen Rand. Unabhängig davon beginnt
    /// jede Zeile mit einem Aufzählungszeichen einen neuen Block (in jeder Sprache).
    /// </summary>
    private static IEnumerable<List<Segment>> SplitParagraphs(List<Segment> g)
    {
        // Aufzählungspunkte (・ • ■ …) am Zeilenanfang beginnen immer einen neuen Block
        var items = new List<List<Segment>> { new() { g[0] } };
        foreach (Segment x in g.Skip(1))
        {
            if (Bullets.Contains(x.Line.Text.TrimStart().FirstOrDefault())) items.Add(new List<Segment>());
            items[^1].Add(x);
        }
        return items.SelectMany(SplitByMargin);
    }

    private const string Bullets = "・•●■◆◇□○▪‣◎※";

    /// <summary>Fließtext nach dem häufigsten linken Rand teilen (siehe <see cref="SplitParagraphs"/>).</summary>
    private static IEnumerable<List<Segment>> SplitByMargin(List<Segment> g)
    {
        double h = Median(g.Select(x => x.Height));
        if (g.Count < 3 || g.Count(x => IsProse(x, h)) * 2 < g.Count) return new[] { g };
        // Ränder: linke Kanten, die höchstens 0,3 Zeichenhöhen auseinanderliegen, zählen als einer
        var margins = new List<(double X, int Count)>();
        foreach (double x in g.Select(x => x.Box.X).OrderBy(x => x))
        {
            if (margins.Count > 0 && x - margins[^1].X <= 0.3 * h) margins[^1] = (margins[^1].X, margins[^1].Count + 1);
            else margins.Add((x, 1));
        }
        var main = margins.OrderByDescending(m => m.Count).ToList();
        if (main[0].Count < 2 || main.Count > 1 && main[1].Count >= main[0].Count) return new[] { g };
        double margin = main[0].X;
        var parts = new List<List<Segment>> { new() { g[0] } };
        foreach (Segment x in g.Skip(1))
        {
            if (Math.Abs(x.Box.X - margin) > 0.6 * h) parts.Add(new List<Segment>());
            parts[^1].Add(x);
        }
        return parts;
    }

    /// <summary>Zeile Fließtext in Japanisch/Chinesisch: überwiegend solche Zeichen und mindestens zwölf Zeichenhöhen lang.</summary>
    private static bool IsProse(Segment s, double h)
    {
        string text = s.Line.Text;
        int cjk = text.Count(IsCjk);
        return s.Box.Width > 12 * h && cjk >= 8 && cjk * 2 >= text.Count(char.IsLetterOrDigit);
    }

    private sealed record Segment(OcrLine Line, bool Split)
    {
        public OcrBox Box { get; } = Line.Box;
        public double Height { get; } = Median(Line.Words.Select(w => w.Box.Height));
    }

    private static double Median(IEnumerable<double> values)
    {
        double[] v = values.OrderBy(x => x).ToArray();
        return v.Length == 0 ? 0 : v[v.Length / 2];
    }

    private static double Spread(IEnumerable<double> values)
    {
        double[] v = values.ToArray();
        return v.Max() - v.Min();
    }
}
