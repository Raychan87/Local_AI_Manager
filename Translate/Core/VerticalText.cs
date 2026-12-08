namespace Local_AI_Translate;

/// <summary>Eine senkrechte Spalte japanischer/chinesischer Schrift: ihr Rahmen, die Zeichengröße und die Zeichen von oben nach unten.</summary>
internal sealed record VerticalColumn(OcrBox Box, double CharSize, List<OcrBox> Cells);

/// <summary>
/// Waagerechter Absatz, den die OCR spaltenweise gelesen hat: seine Fläche, die Zeichengröße und die Zeilen (von oben nach
/// unten, auf die Schrift beschnitten). Jede Zeile wird einzeln neu gelesen.
/// </summary>
internal sealed record MisreadParagraph(OcrBox Box, double CharSize, List<OcrBox> Rows);

/// <summary>
/// Senkrechter Text. Windows-OCR liest senkrechtes Japanisch nicht: es liefert nur Bruchstücke aus ein bis drei Zeichen,
/// die untereinanderstehen. Aus diesen Bruchstücken wird die Spalte bestimmt (über die Bildpunkte bis zu ihrem Ende
/// verlängert), in einzelne Zeichen zerschnitten und waagerecht neu zusammengesetzt – diesen Streifen liest die OCR dann.
/// Umgekehrt liest die OCR manche waagerechten japanischen Absätze spaltenweise (dichtes Zeichenraster): Sie liefert hohe,
/// schmale Bruchstücke nebeneinander („イ塗設“, „定ラる“ …). Solche Absätze werden in Zeilen zerlegt und zeilenweise neu gelesen.
/// Außerdem: gedrehte lateinische Schrift (z. B. „Chapter.01“ am Seitenrand) erkennt die OCR, liefert aber einen hohen,
/// schmalen Kasten – solche Stellen werden ebenfalls senkrecht ins Bild geschrieben.
/// </summary>
internal static class VerticalText
{
    /// <summary>Spalten senkrechter Schrift aus den Bruchstücken der Erkennung.</summary>
    public static List<VerticalColumn> FindColumns(OcrLayout layout, PixelImage pixels)
    {
        // Bruchstücke: Zeilen mit höchstens drei Zeichen Japanisch/Chinesisch, höchstens anderthalb Zeichen breit
        var seeds = new List<OcrBox>();
        foreach (OcrLine line in layout.Lines)
        {
            string text = string.Concat(line.Words.Select(w => w.Text));
            int cjk = text.Count(TextRegions.IsCjk), letters = text.Count(char.IsLetter);
            if (cjk == 0 || cjk < letters) continue;
            OcrBox box = Union(line.Words.Select(w => w.Box));
            // Manchmal liefert die OCR die ganze Spalte als eine hohe Zeile (mit vertauschten Zeichen)
            if (cjk >= 2 && box.Height > 2.2 * box.Width) { seeds.Add(box); continue; }
            if (letters > 3) continue;
            double charSize = line.Words.Min(w => Math.Min(w.Box.Width, w.Box.Height));
            if (box.Width <= Math.Max(charSize, box.Height / Math.Max(1, cjk)) * 1.5) seeds.Add(box);
        }

        // Untereinanderstehende Bruchstücke zu Spalten verbinden (gemeinsame Breite, kleiner Abstand)
        var groups = new List<List<OcrBox>>();
        foreach (OcrBox seed in seeds.OrderBy(s => s.Y))
        {
            List<OcrBox>? group = groups.FirstOrDefault(g =>
            {
                OcrBox last = g[^1];
                double overlap = Math.Min(last.Right, seed.Right) - Math.Max(last.X, seed.X);
                double size = Math.Max(last.Width, seed.Width);
                return overlap >= 0.5 * Math.Min(last.Width, seed.Width) && seed.Y - last.Bottom < 2.5 * size;
            });
            if (group != null) group.Add(seed); else groups.Add(new List<OcrBox> { seed });
        }

        var columns = new List<VerticalColumn>();
        foreach (List<OcrBox> group in groups)
        {
            OcrBox union = Union(group);
            // Ein einzelnes Bruchstück zählt nur, wenn es schon deutlich höher als breit ist (mehrere Zeichen untereinander)
            if (group.Count < 2 && union.Height < 2.2 * union.Width) continue;
            if (Column(pixels, union) is VerticalColumn column && !columns.Any(c => c.Box.Overlaps(column.Box)))
                columns.Add(column);
        }
        return columns;
    }

    /// <summary>
    /// Waagerechte Absätze, die die OCR spaltenweise gelesen hat: mindestens drei hohe, schmale Bruchstücke (zwei oder mehr
    /// Zeichen Japanisch/Chinesisch untereinander) dicht nebeneinander, deren Abstand voneinander kleiner ist als der Abstand
    /// der Zeichen in einem Bruchstück – bei echter senkrechter Schrift ist es umgekehrt (Spalten weiter auseinander als die
    /// Zeichen). Bruchstücke in <paramref name="columns"/> (erkannte senkrechte Spalten) zählen nicht.
    /// </summary>
    public static List<MisreadParagraph> FindMisreadParagraphs(OcrLayout layout, PixelImage pixels, IReadOnlyCollection<VerticalColumn> columns)
    {
        var fragments = new List<(OcrBox Box, int Chars)>();
        foreach (OcrLine line in layout.Lines)
        {
            string text = string.Concat(line.Words.Select(w => w.Text));
            int cjk = text.Count(TextRegions.IsCjk), letters = text.Count(char.IsLetter);
            OcrBox box = line.Box;
            if (cjk < 2 || cjk < letters || box.Height < 1.8 * box.Width) continue;
            if (columns.Any(c => c.Box.Overlaps(box))) continue;
            fragments.Add((box, Math.Max(cjk, text.Replace(" ", "").Length)));
        }
        if (fragments.Count < 3) return new();

        // Nebeneinanderstehende Bruchstücke verbinden: senkrecht überwiegend gleiche Höhe, waagerecht kaum Abstand
        int[] group = Enumerable.Range(0, fragments.Count).ToArray();
        int Root(int i) => group[i] == i ? i : group[i] = Root(group[i]);
        for (int i = 0; i < fragments.Count; i++)
            for (int j = i + 1; j < fragments.Count; j++)
            {
                OcrBox a = fragments[i].Box, b = fragments[j].Box;
                double overlap = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
                double gap = Math.Max(a.X, b.X) - Math.Min(a.Right, b.Right);
                if (overlap >= 0.5 * Math.Min(a.Height, b.Height) && gap <= Math.Max(a.Width, b.Width)) group[Root(i)] = Root(j);
            }

        // Gruppen, die als spaltenweise gelesener Absatz gelten; überlappende werden zusammengelegt
        var accepted = new List<List<(OcrBox Box, int Chars)>>();
        foreach (var members in Enumerable.Range(0, fragments.Count).GroupBy(Root).Select(g => g.Select(i => fragments[i]).ToList()))
        {
            if (members.Count < 3) continue;
            // Abstand der Zeichen in einem Bruchstück (senkrecht) gegen Abstand der Bruchstücke (waagerecht)
            double yPitch = Median(members.Select(m => m.Box.Height / m.Chars));
            var centers = members.Select(m => m.Box.X + m.Box.Width / 2).OrderBy(x => x).ToList();
            double size = Median(members.Select(m => m.Box.Width));
            var steps = centers.Zip(centers.Skip(1), (a, b) => b - a).Where(d => d > 0.3 * size).ToList();
            if (steps.Count < 2 || Median(steps) >= 0.85 * yPitch) continue;
            accepted.Add(members);
        }
        // Flächen: die Bruchstücke und alles, was die Erkennung sonst darin gelesen hat (z. B. Ziffern)
        var areas = new List<(OcrBox Box, double Size)>();
        foreach (var members in accepted)
        {
            OcrBox area = Union(members.Select(m => m.Box));
            foreach (OcrLine line in layout.Lines)
            {
                OcrBox b = line.Box;
                double cx = b.X + b.Width / 2, cy = b.Y + b.Height / 2;
                if (cx >= area.X && cx <= area.Right && cy >= area.Y && cy <= area.Bottom) area = area.Union(b);
            }
            areas.Add((area, Median(members.Select(m => m.Box.Width))));
        }
        // Teile desselben Absatzes zusammenlegen: überlappend oder auf gleicher Höhe dicht nebeneinander
        for (bool merged = true; merged;)
        {
            merged = false;
            for (int i = 0; i < areas.Count && !merged; i++)
                for (int j = i + 1; j < areas.Count && !merged; j++)
                {
                    OcrBox a = areas[i].Box, b = areas[j].Box;
                    double overlap = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
                    double gap = Math.Max(a.X, b.X) - Math.Min(a.Right, b.Right);
                    if (a.Overlaps(b) || overlap >= 0.5 * Math.Min(a.Height, b.Height) && gap <= 1.5 * Math.Max(areas[i].Size, areas[j].Size))
                    {
                        areas[i] = (a.Union(b), Math.Max(areas[i].Size, areas[j].Size));
                        areas.RemoveAt(j);
                        merged = true;
                    }
                }
        }

        // Zeilen bestimmen; wachsen zwei Absätze dabei ineinander, werden sie einer (Zeilen dann aus beiden Flächen)
        var result = new List<(OcrBox Area, MisreadParagraph Paragraph)>();
        foreach ((OcrBox start, double charSize) in areas)
        {
            OcrBox area = start;
            double size = charSize;
            List<OcrBox> rows = Rows(pixels, area, size);
            if (rows.Count == 0) continue;
            for (int i = result.Count - 1; i >= 0; i--)
            {
                if (!result[i].Paragraph.Box.Overlaps(Union(rows).Union(area))) continue;
                area = area.Union(result[i].Area);
                size = Math.Max(size, result[i].Paragraph.CharSize);
                rows = Rows(pixels, area, size);
                result.RemoveAt(i);
            }
            if (rows.Count > 0) result.Add((area, new MisreadParagraph(Union(rows).Union(area), size, rows)));
        }
        return result.Select(r => r.Paragraph).ToList();
    }

    /// <summary>
    /// Zeilen eines Absatzes: Folgen von Bildzeilen mit Schrift (bis etwa zur Höhe eines Zeichens zusammengefasst), jede
    /// nach links und rechts über die Schrift bis zum Zeilenende verlängert (Lücke höchstens anderthalb Zeichen). Verlängert
    /// wird nur über Spalten, die knapp über und unter der Zeile frei sind: Schrift endet dort, Bilder und Rahmen nicht.
    /// </summary>
    private static List<OcrBox> Rows(PixelImage pixels, OcrBox area, double size)
    {
        int x0 = Math.Max(0, (int)area.X), x1 = Math.Min(pixels.Width - 1, (int)Math.Ceiling(area.Right));
        int y0 = Math.Max(0, (int)area.Y), y1 = Math.Min(pixels.Height - 1, (int)Math.Ceiling(area.Bottom));
        bool InkRow(int y)
        {
            for (int x = x0; x <= x1; x++) if (Dark(pixels, x, y)) return true;
            return false;
        }
        var runs = new List<(int Start, int End)>();
        for (int y = y0, start = -1; y <= y1 + 1; y++)
        {
            bool ink = y <= y1 && InkRow(y);
            if (ink && start < 0) start = y;
            if (!ink && start >= 0) { runs.Add((start, y - 1)); start = -1; }
        }
        var rows = new List<OcrBox>();
        for (int i = 0; i < runs.Count;)
        {
            int start = runs[i].Start, end = runs[i].End;
            i++;
            while (i < runs.Count && runs[i].End - start + 1 <= size * 1.3) { end = runs[i].End; i++; }
            if (end - start + 1 < size * 0.3) continue;   // Krümel (Unterstrich, Punkt zwischen den Zeilen)
            int margin = Math.Max(2, (int)(size * 0.25));
            // 1 = Schrift, 0 = frei, -1 = Bild oder Rahmen (reicht über die Zeile hinaus): dort endet die Zeile
            int Column(int x)
            {
                bool ink = false;
                for (int y = start; y <= end && !ink; y++) ink = Dark(pixels, x, y);
                if (!ink) return 0;
                for (int d = 2; d <= margin + 1; d++)   // ein Bildpunkt Spiel: Zeichen ragen manchmal knapp über die Zeile
                    if (start - d >= 0 && Dark(pixels, x, start - d) || end + d < pixels.Height && Dark(pixels, x, end + d)) return -1;
                return 1;
            }
            int maxGap = (int)Math.Ceiling(size * 1.5);
            // Schrift, die ohne Lücke an ein Bild stößt, gehört zum Bild (z. B. dessen Ecke): dann gilt das Ende davor
            int Extend(int from, int step, int edge)
            {
                int end = edge, beforeRun = edge;
                bool inRun = false;
                for (int x = from, gap = 0; x >= 0 && x < pixels.Width && gap <= maxGap; x += step)
                {
                    int c = Column(x);
                    if (c < 0) return inRun ? beforeRun : end;
                    if (c > 0)
                    {
                        if (!inRun) { beforeRun = end; inRun = true; }
                        end = x;
                        gap = 0;
                    }
                    else { inRun = false; gap++; }
                }
                return end;
            }
            int left = Extend(x0 - 1, -1, x0), right = Extend(x1 + 1, 1, x1);
            rows.Add(OcrBox.FromEdges(left, start, right + 1, end + 1));
        }
        return rows;
    }

    /// <summary>Eine Zeile auf weißem Rand – so liest die OCR sie waagerecht. <paramref name="pad"/>: Rand in Bildpunkten.</summary>
    public static PixelImage Row(PixelImage pixels, OcrBox row, int pad)
    {
        int rx = (int)row.X, ry = (int)row.Y, rw = (int)Math.Ceiling(row.Width), rh = (int)Math.Ceiling(row.Height);
        int width = rw + 2 * pad, height = rh + 2 * pad;
        var image = new PixelImage(new byte[width * 4 * height], width * 4, width, height, pixels.Rgba);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int sx = rx + x - pad, sy = ry + y - pad;
                bool inside = x >= pad && y >= pad && x < pad + rw && y < pad + rh && sx < pixels.Width && sy < pixels.Height;
                if (!inside) { image.Set(x, y, 0xFFFFFFFF); continue; }
                (byte r, byte g, byte b) = pixels.At(sx, sy);
                image.Set(x, y, 0xFF000000u | (uint)r << 16 | (uint)g << 8 | b);
            }
        return image;
    }

    private static double Median(IEnumerable<double> values)
    {
        double[] v = values.OrderBy(x => x).ToArray();
        return v.Length == 0 ? 0 : v[v.Length / 2];
    }

    /// <summary>
    /// Spalte über die Bildpunkte bis zu ihrem Ende verlängern und in Zeichen zerschneiden; null, wenn neben der Spalte
    /// ebenso viel Schrift steht (dann sind es Bruchstücke waagerechter Zeilen, keine Spalte).
    /// </summary>
    private static VerticalColumn? Column(PixelImage pixels, OcrBox seed)
    {
        double size = seed.Width;
        int x0 = Math.Max(0, (int)Math.Floor(seed.X - size * 0.15)), x1 = Math.Min(pixels.Width - 1, (int)Math.Ceiling(seed.Right + size * 0.15));
        if (x1 - x0 < 3) return null;
        bool InkRow(int y)
        {
            for (int x = x0; x <= x1; x++) if (Dark(pixels, x, y)) return true;
            return false;
        }
        int maxGap = (int)Math.Ceiling(size * 1.2), maxLength = (int)(size * 40);
        int top = (int)seed.Y, bottom = (int)Math.Min(pixels.Height - 1, seed.Bottom);
        for (int y = top - 1, gap = 0; y >= 0 && top - y < maxLength && gap <= maxGap; y--)
        {
            if (InkRow(y)) { top = y; gap = 0; } else gap++;
        }
        for (int y = bottom + 1, gap = 0; y < pixels.Height && y - bottom < maxLength && gap <= maxGap; y++)
        {
            if (InkRow(y)) { bottom = y; gap = 0; } else gap++;
        }

        // Schrift links und rechts neben der Spalte: viel davon = waagerechte Zeilen
        int side = Math.Max(2, (int)(size * 0.6));
        int inside = Count(pixels, x0, x1, top, bottom);
        int beside = Count(pixels, x0 - side, x0 - 1, top, bottom) + Count(pixels, x1 + 1, x1 + side, top, bottom);
        if (inside == 0 || beside > inside * 0.25) return null;

        List<OcrBox> cells = Cells(pixels, x0, x1, top, bottom, size);
        if (cells.Count < 2) return null;
        return new VerticalColumn(new OcrBox(x0, top, x1 - x0 + 1, bottom - top + 1), size, cells);
    }

    /// <summary>
    /// Vom Nutzer aufgezogener senkrechter Bereich als eine Spalte (ohne Verlängern und Prüfen): Zeichengröße = Breite der
    /// Schrift darin; null, wenn keine Schrift darin ist.
    /// </summary>
    public static VerticalColumn? ManualColumn(PixelImage pixels, OcrBox box)
    {
        int x0 = Math.Max(0, (int)box.X), x1 = Math.Min(pixels.Width - 1, (int)box.Right);
        int top = Math.Max(0, (int)box.Y), bottom = Math.Min(pixels.Height - 1, (int)box.Bottom);
        if (x1 - x0 < 3 || bottom - top < 3) return null;
        (int left, int right) = InkColumns(pixels, OcrBox.FromEdges(x0, top, x1, bottom));
        if (right <= left) return null;
        double size = right - left + 1;
        List<OcrBox> cells = Cells(pixels, left, right, top, bottom, size);
        if (cells.Count == 0) return null;
        return new VerticalColumn(Union(cells), size, cells);
    }

    /// <summary>
    /// Zeichen: Folgen von Zeilen mit Schrift, zusammengefasst bis etwa zur Höhe eines Zeichens (Zeichen aus mehreren
    /// Teilen wie 三 oder 「 bleiben eins).
    /// </summary>
    private static List<OcrBox> Cells(PixelImage pixels, int x0, int x1, int top, int bottom, double size)
    {
        bool InkRow(int y)
        {
            for (int x = x0; x <= x1; x++) if (Dark(pixels, x, y)) return true;
            return false;
        }
        var runs = new List<(int Start, int End)>();
        for (int y = top, start = -1; y <= bottom + 1; y++)
        {
            bool ink = y <= bottom && InkRow(y);
            if (ink && start < 0) start = y;
            if (!ink && start >= 0) { runs.Add((start, y - 1)); start = -1; }
        }
        var cells = new List<OcrBox>();
        for (int i = 0; i < runs.Count;)
        {
            int start = runs[i].Start, end = runs[i].End;
            i++;
            while (i < runs.Count && runs[i].End - start + 1 <= size * 1.1) { end = runs[i].End; i++; }
            cells.Add(new OcrBox(x0, start, x1 - x0 + 1, end - start + 1));
        }
        return cells;
    }

    /// <summary>
    /// Die Zeichen der Spalte nebeneinander auf weißem Grund – so liest die OCR sie wie eine waagerechte Zeile.
    /// </summary>
    public static PixelImage Strip(PixelImage pixels, VerticalColumn column)
    {
        int size = (int)Math.Ceiling(column.Box.Width);
        int pad = Math.Max(2, size / 4), gap = Math.Max(1, size / 8);
        int height = size + 2 * pad;
        int width = 2 * pad + column.Cells.Sum(c => (int)Math.Ceiling(Math.Max(c.Width, c.Height)) + gap);
        var strip = new PixelImage(new byte[width * 4 * height], width * 4, width, height, pixels.Rgba);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) strip.Set(x, y, 0xFFFFFFFF);
        int left = pad;
        foreach (OcrBox c in column.Cells)
        {
            int cw = (int)Math.Ceiling(c.Width), ch = (int)Math.Ceiling(c.Height);
            // Hoher, schmaler Strich (der senkrechte Längestrich „ー“, senkrechte Klammern): im Streifen quer legen
            (int inkLeft, int inkRight) = InkColumns(pixels, c);
            bool turn = ch > size * 0.5 && inkRight - inkLeft + 1 < ch * 0.45;
            int w = turn ? ch : cw, h = turn ? cw : ch;
            int dy = pad + Math.Max(0, (size - h) / 2);
            for (int y = 0; y < h && dy + y < height; y++)
                for (int x = 0; x < w; x++)
                {
                    // Gedreht: Zeile y des Streifens = Spalte des Originals, Spalte x = Zeile des Originals
                    int sx = (int)c.X + (turn ? y : x), sy = (int)c.Y + (turn ? x : y);
                    if (sx >= pixels.Width || sy >= pixels.Height) continue;
                    (byte r, byte g, byte b) = pixels.At(sx, sy);
                    strip.Set(left + x, dy + y, 0xFF000000u | (uint)r << 16 | (uint)g << 8 | b);
                }
            left += w + gap;
        }
        return strip;
    }

    /// <summary>
    /// Text aus dem Streifen säubern: Der senkrechte Längestrich „ー“ steht im Streifen hochkant und wird als „|“ oder „1“
    /// gelesen; die OCR trennt Japanisch mit Leerzeichen.
    /// </summary>
    public static string Clean(string text)
    {
        text = TextRecognizer.RemoveCjkSpaces(text);
        var chars = text.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if ("|｜丨lI1".Contains(chars[i]) && (i > 0 && TextRegions.IsCjk(chars[i - 1]) || i + 1 < chars.Length && TextRegions.IsCjk(chars[i + 1])))
                chars[i] = 'ー';
        return new string(chars).Replace(" ", "");
    }

    /// <summary>Gedrehte lateinische Schrift: mindestens drei Buchstaben, Kasten deutlich höher als breit.</summary>
    public static bool IsRotated(TextRegion b) =>
        b.Bubble == null && b.LineCount == 1 && b.Box.Height > 2.5 * b.Box.Width &&
        b.Text.Count(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z') is int latin && latin >= 3 && latin > b.Text.Count(TextRegions.IsCjk);

    private static bool Dark(PixelImage p, int x, int y)
    {
        (byte r, byte g, byte b) = p.At(x, y);
        return r * 0.299 + g * 0.587 + b * 0.114 < 140;
    }

    /// <summary>Linke und rechte Grenze der Schrift in einem Zeichen.</summary>
    private static (int Left, int Right) InkColumns(PixelImage p, OcrBox c)
    {
        int left = int.MaxValue, right = int.MinValue;
        for (int y = (int)c.Y; y < Math.Min(p.Height, (int)Math.Ceiling(c.Bottom)); y++)
            for (int x = (int)c.X; x < Math.Min(p.Width, (int)Math.Ceiling(c.Right)); x++)
                if (Dark(p, x, y)) { left = Math.Min(left, x); right = Math.Max(right, x); }
        return left > right ? (0, 0) : (left, right);
    }

    private static int Count(PixelImage p, int x0, int x1, int y0, int y1)
    {
        int n = 0;
        x0 = Math.Max(0, x0); x1 = Math.Min(p.Width - 1, x1);
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++) if (Dark(p, x, y)) n++;
        return n;
    }

    private static OcrBox Union(IEnumerable<OcrBox> boxes)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (OcrBox b in boxes) { x0 = Math.Min(x0, b.X); y0 = Math.Min(y0, b.Y); x1 = Math.Max(x1, b.Right); y1 = Math.Max(y1, b.Bottom); }
        return new OcrBox(x0, y0, x1 - x0, y1 - y0);
    }
}
