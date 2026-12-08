using System.Text;

namespace Local_AI_Translate;

/// <summary>Was nach einem Zeichen kommt, wenn markierter Text kopiert wird.</summary>
internal enum CharBreak
{
    /// <summary>Nichts (das nächste Zeichen schließt direkt an).</summary>
    None,
    /// <summary>Leerzeichen: Zeilenumbruch innerhalb eines Absatzes (umbrochener Text).</summary>
    Space,
    /// <summary>Neue Zeile.</summary>
    Line,
    /// <summary>Neue Textstelle (Leerzeile).</summary>
    Paragraph,
}

/// <summary>Ein Zeichen im Bild: Text (meist ein Zeichen), Lage in Bildpunkten, was danach kommt.</summary>
internal readonly record struct LayerChar(string Text, OcrBox Box, CharBreak After = CharBreak.None, bool Vertical = false);

/// <summary>
/// Unsichtbare Textebene eines Bildes: alle Zeichen in Lesereihenfolge mit ihrer Lage. Damit lässt sich Text im Bild
/// Zeichen für Zeichen markieren und kopieren (Hauptfenster) und in der gespeicherten PDF unsichtbar über das Bild legen.
/// </summary>
internal sealed class TextLayer(IReadOnlyList<LayerChar> chars)
{
    public static readonly TextLayer Empty = new(Array.Empty<LayerChar>());

    public IReadOnlyList<LayerChar> Chars { get; } = chars;

    /// <summary>
    /// Einfügemarke (0 … Anzahl Zeichen) am Punkt: das nächstgelegene Zeichen; liegt der Punkt hinter seiner Mitte
    /// (bei senkrechter Schrift: darunter), die Marke danach. -1 = keine Zeichen.
    /// </summary>
    public int CaretAt(double x, double y)
    {
        int best = -1;
        double bestDistance = double.MaxValue;
        for (int i = 0; i < Chars.Count; i++)
        {
            OcrBox b = Chars[i].Box;
            // Abstand zum Kasten; senkrecht stärker gewichtet, damit die Zeile zählt, in der die Maus steht
            double dx = Math.Max(0, Math.Max(b.X - x, x - b.Right)), dy = Math.Max(0, Math.Max(b.Y - y, y - b.Bottom));
            double d = Chars[i].Vertical ? dx * 3 + dy : dx + dy * 3;
            if (d < bestDistance) { bestDistance = d; best = i; }
        }
        if (best < 0) return -1;
        OcrBox hit = Chars[best].Box;
        bool after = Chars[best].Vertical ? y > hit.Y + hit.Height / 2 : x > hit.CenterX;
        return after ? best + 1 : best;
    }

    /// <summary>Liegt der Punkt auf einem Zeichen (für den Mauszeiger)?</summary>
    public bool IsOverText(double x, double y, double tolerance) =>
        Chars.Any(c => x >= c.Box.X - tolerance && x <= c.Box.Right + tolerance && y >= c.Box.Y - tolerance && y <= c.Box.Bottom + tolerance);

    /// <summary>Wort um das Zeichen (Buchstaben/Ziffern; Japanisch/Chinesisch: die zusammenhängende Schrift).</summary>
    public (int Start, int End) WordAt(int index)
    {
        if (index < 0 || index >= Chars.Count) return (0, 0);
        static int Kind(string t) => t.Length == 0 ? 0 : TextRegions.IsCjk(t[0]) ? 2 : char.IsLetterOrDigit(t[0]) ? 1 : 0;
        int kind = Kind(Chars[index].Text);
        if (kind == 0) return (index, index + 1);
        int start = index, end = index + 1;
        while (start > 0 && Kind(Chars[start - 1].Text) == kind && Chars[start - 1].After == CharBreak.None) start--;
        while (end < Chars.Count && Kind(Chars[end].Text) == kind && Chars[end - 1].After == CharBreak.None) end++;
        return (start, end);
    }

    /// <summary>Text der Zeichen [start, end) samt Leerzeichen und Umbrüchen.</summary>
    public string Text(int start, int end)
    {
        var sb = new StringBuilder();
        for (int i = Math.Max(0, start); i < Math.Min(end, Chars.Count); i++)
        {
            sb.Append(Chars[i].Text);
            if (i == end - 1) break;
            sb.Append(Chars[i].After switch
            {
                CharBreak.Space => " ",
                CharBreak.Line => "\n",
                CharBreak.Paragraph => "\n\n",
                _ => "",
            });
        }
        return sb.ToString();
    }
}

/// <summary>
/// Textebenen aus den Textstellen eines Bildes. Die Lage der Zeichen ist geschätzt: aus den Wortkästen der Erkennung
/// (Wörter nach der üblichen Breite ihrer Buchstaben aufgeteilt) oder – ohne Wortkästen – über die Fläche der Textstelle
/// verteilt. Die genaue Lage der Übersetzung liefert der Zeichner (ImageRenderer), der sie selbst setzt.
/// </summary>
internal static class TextLayers
{
    /// <summary>Ebene des Originals: der erkannte Text jeder Textstelle.</summary>
    public static TextLayer Original(IReadOnlyList<TextRegion> blocks)
    {
        var chars = new List<LayerChar>();
        foreach (TextRegion b in blocks) AddRegion(chars, b, b.Text, useLines: true);
        return new TextLayer(chars);
    }

    /// <summary>
    /// Ebene der Übersetzung, geschätzt (für Systeme ohne genaue Lage vom Zeichner): übersetzte Stellen über ihre Fläche
    /// verteilt, nicht übersetzte wie im Original.
    /// </summary>
    public static TextLayer Approximate(IReadOnlyList<TextRegion> blocks)
    {
        var chars = new List<LayerChar>();
        foreach (TextRegion b in blocks)
            if (b.Translation is string t) AddRegion(chars, b, TextRegions.Flow(t), useLines: false);
            else AddRegion(chars, b, b.Text, useLines: true);
        return new TextLayer(chars);
    }

    /// <summary>Zeichen einer Textstelle anhängen; die letzte bekommt einen Absatz danach.</summary>
    public static void AddRegion(List<LayerChar> chars, TextRegion b, string text, bool useLines)
    {
        int before = chars.Count;
        // Senkrecht zuerst: die Wortkästen gedrehter Schrift sind hochkant, eine Teilung nach der Breite passte nicht
        if (b.Vertical) Stack(chars, b.Box, text);
        else if (useLines && b.Lines is { Count: > 0 } lines) FromWords(chars, lines);
        else Spread(chars, b, text);
        EndParagraph(chars, before);
    }

    /// <summary>Den letzten Zeichen ab <paramref name="from"/> einen Absatz nachstellen.</summary>
    public static void EndParagraph(List<LayerChar> chars, int from)
    {
        if (chars.Count > from) chars[^1] = chars[^1] with { After = CharBreak.Paragraph };
    }

    /// <summary>Aus den Wortkästen der Erkennung: jedes Wort nach Buchstabenbreiten geteilt, Leerzeichen dazwischen.</summary>
    private static void FromWords(List<LayerChar> chars, IReadOnlyList<OcrLine> lines)
    {
        for (int li = 0; li < lines.Count; li++)
        {
            IReadOnlyList<OcrWord> words = lines[li].Words;
            for (int wi = 0; wi < words.Count; wi++)
            {
                OcrWord w = words[wi];
                SplitWord(chars, w.Text, w.Box);
                if (chars.Count == 0) continue;
                bool lastInLine = wi == words.Count - 1;
                if (!lastInLine)
                {
                    // Leerzeichen nur zwischen Wörtern lateinischer Schrift (Japanisch liefert jedes Zeichen als Wort)
                    string next = words[wi + 1].Text;
                    bool cjk = w.Text.Length > 0 && TextRegions.IsCjk(w.Text[^1]) || next.Length > 0 && TextRegions.IsCjk(next[0]);
                    if (!cjk) chars[^1] = chars[^1] with { After = CharBreak.Space };
                }
                else if (li < lines.Count - 1)
                {
                    bool cjk = w.Text.Length > 0 && TextRegions.IsCjk(w.Text[^1]);
                    chars[^1] = chars[^1] with { After = cjk ? CharBreak.None : CharBreak.Space };
                }
            }
        }
    }

    /// <summary>Text gleichmäßig über die Fläche: in so viele Zeilen umbrochen, wie die Stelle hat.</summary>
    private static void Spread(List<LayerChar> chars, TextRegion b, string text)
    {
        List<string> lines = Wrap(text, Math.Max(1, b.LineCount));
        double lineHeight = b.Box.Height / lines.Count;
        double widest = lines.Max(l => Width(l));
        for (int i = 0; i < lines.Count; i++)
        {
            double width = Width(lines[i]) / Math.Max(1e-6, widest) * b.Box.Width;
            double x = b.Centered ? b.Box.CenterX - width / 2 : b.Box.X;
            SplitWord(chars, lines[i], new OcrBox(x, b.Box.Y + i * lineHeight, width, lineHeight));
            if (i < lines.Count - 1 && chars.Count > 0)
                chars[^1] = chars[^1] with { After = lines[i].Length > 0 && TextRegions.IsCjk(lines[i][^1]) ? CharBreak.None : CharBreak.Space };
        }
    }

    /// <summary>Senkrechte Spalte: Zeichen untereinander.</summary>
    private static void Stack(List<LayerChar> chars, OcrBox box, string text)
    {
        string[] items = Elements(text.Replace("\n", "")).ToArray();
        if (items.Length == 0) return;
        double step = box.Height / items.Length;
        for (int i = 0; i < items.Length; i++)
            chars.Add(new LayerChar(items[i], new OcrBox(box.X, box.Y + i * step, box.Width, step), Vertical: true));
    }

    /// <summary>Wort (ohne Zeilenumbrüche) auf seinen Kasten verteilen; Leerzeichen werden zu „Leerzeichen danach“.</summary>
    private static void SplitWord(List<LayerChar> chars, string word, OcrBox box)
    {
        string[] items = Elements(word).ToArray();
        double total = items.Sum(Width);
        if (total <= 0) return;
        double x = box.X;
        foreach (string item in items)
        {
            double w = Width(item) / total * box.Width;
            if (item == " ")
            {
                if (chars.Count > 0) chars[^1] = chars[^1] with { After = CharBreak.Space };
            }
            else chars.Add(new LayerChar(item, new OcrBox(x, box.Y, w, box.Height)));
            x += w;
        }
    }

    /// <summary>Text in Zeichen (Ersatzpaare bleiben zusammen); mehrere Leerzeichen werden eins.</summary>
    private static IEnumerable<string> Elements(string text)
    {
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " "));
        while (e.MoveNext()) yield return (string)e.Current;
    }

    /// <summary>Übliche Breite eines Zeichens in Geviert (für die Aufteilung reicht eine grobe Schätzung).</summary>
    private static double Width(string s)
    {
        if (s.Length == 0) return 0;
        if (s.Length > 1) return s.Sum(c => Width(c.ToString()));
        char c = s[0];
        if (TextRegions.IsCjk(c) || c is >= '가' and <= '힯') return 1.0;
        if (c == ' ') return 0.28;
        if ("iljI.,:;!'|()[]".Contains(c)) return 0.3;
        if ("mwMW".Contains(c)) return 0.85;
        if (char.IsUpper(c) || char.IsDigit(c)) return 0.65;
        return 0.55;
    }

    /// <summary>Text in etwa gleich breite Zeilen umbrechen (vorhandene Zeilenumbrüche bleiben).</summary>
    private static List<string> Wrap(string text, int lineCount)
    {
        var given = text.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (given.Count == 0) return new List<string> { "" };
        if (given.Count >= lineCount) return given;
        string flat = string.Join(" ", given);
        double target = Width(flat) / lineCount;
        var lines = new List<string>();
        var current = new StringBuilder();
        bool cjk = flat.Any(TextRegions.IsCjk);
        foreach (string token in cjk ? Elements(flat) : flat.Split(' ').Select(t => t + " "))
        {
            if (current.Length > 0 && Width(current.ToString()) + Width(token) / 2 > target && lines.Count < lineCount - 1)
            {
                lines.Add(current.ToString().Trim());
                current.Clear();
            }
            current.Append(token);
        }
        if (current.Length > 0) lines.Add(current.ToString().Trim());
        return lines;
    }
}
