namespace Local_AI_Translate;

/// <summary>
/// Eine Sprechblase (oder ein runder Erzählkasten): helle, ringsum begrenzte, nicht rechteckige Fläche mit Schrift darin.
/// Koordinaten in Pixeln des Originalbildes; die Masken liegen zeilenweise über <see cref="Box"/>.
/// </summary>
internal sealed class SpeechBubble
{
    /// <summary>Innenfläche samt Schrift (ohne den Rand der Blase).</summary>
    private readonly bool[] inside;
    /// <summary>Schrift und andere Striche in der Blase – wird vor dem Hineinschreiben mit <see cref="Color"/> übermalt.</summary>
    private readonly bool[] ink;

    internal SpeechBubble(int x, int y, int width, int height, bool[] inside, bool[] ink, uint color,
        OcrBox inkBox, int inkParts, double inkHeight, double inkShare)
    {
        X = x; Y = y; Width = width; Height = height;
        this.inside = inside;
        this.ink = ink;
        Color = color;
        InkBox = inkBox;
        InkParts = inkParts;
        InkHeight = inkHeight;
        InkShare = inkShare;
    }

    public int X { get; }
    public int Y { get; }
    public int Width { get; }
    public int Height { get; }
    public OcrBox Box => new(X, Y, Width, Height);
    /// <summary>Farbe der Blase (ARGB).</summary>
    public uint Color { get; }
    /// <summary>Umriss der Schrift in der Blase.</summary>
    public OcrBox InkBox { get; }
    /// <summary>Anzahl der zusammenhängenden Striche (Buchstaben, Satzzeichen).</summary>
    public int InkParts { get; }
    /// <summary>Mittlere Höhe der Striche in Pixeln.</summary>
    public double InkHeight { get; }
    /// <summary>Anteil der Schrift an der Innenfläche.</summary>
    public double InkShare { get; }
    /// <summary>Innenfläche im Verhältnis zu ihrer konvexen Hülle: Blasen sind fast konvex (≈ 1), Flächen der Zeichnung oft nicht.</summary>
    public double Solidity { get; init; }
    /// <summary>Anteil reinweißer Punkte (Helligkeit ≥ 235) der hellen Fläche: Blasen sind Papierweiß, Haut und Kleidung oft schattiert.</summary>
    public double Whiteness { get; init; }

    /// <summary>Liegt der Punkt in der Blase (auf der Innenfläche oder in der Schrift)?</summary>
    public bool Contains(double px, double py)
    {
        int x = (int)px - X, y = (int)py - Y;
        return x >= 0 && y >= 0 && x < Width && y < Height && inside[y * Width + x];
    }

    /// <summary>
    /// Waagrechter Platz für eine Zeile von <paramref name="top"/> bis <paramref name="bottom"/>: die Strecke um
    /// <paramref name="centerX"/>, die in allen Bildzeilen dazwischen in der Blase liegt. Null = dort ist keiner.
    /// </summary>
    public (double Left, double Right)? Span(double top, double bottom, double centerX)
    {
        int y0 = (int)Math.Floor(top) - Y, y1 = (int)Math.Ceiling(bottom) - Y;
        int cx = (int)centerX - X;
        if (y0 < 0 || y1 > Height || y1 <= y0 || cx < 0 || cx >= Width) return null;
        int left = 0, right = Width - 1;
        for (int y = y0; y < y1; y++)
        {
            int row = y * Width;
            if (!inside[row + cx]) return null;
            int l = cx, r = cx;
            while (l > left && inside[row + l - 1]) l--;
            while (r < right && inside[row + r + 1]) r++;
            left = l;
            right = r;
        }
        return (X + left, X + right + 1);
    }

    /// <summary>Schrift in der Blase mit der Farbe der Blase übermalen.</summary>
    public void Erase(PixelImage image)
    {
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                if (ink[y * Width + x]) image.Set(X + x, Y + y, Color);
    }
}

/// <summary>
/// Sprechblasen in einem Bild finden: Helle Bildpunkte werden um einen Rand von <c>radius</c> verkleinert (schließt
/// kleine Lücken im Umriss) und zu Flächen verbunden. Eine Fläche gilt als Blase, wenn sie begrenzt ist (am Bildrand
/// angeschnitten ist erlaubt), höchstens 40 % des Bildes einnimmt, nicht rechteckig ist (Tabellenzellen, Knöpfe, Fenster,
/// Seitenränder bleiben außen vor), höchstens zur Hälfte aus Schrift besteht und zu mindestens 90 % reinweiß ist (Helligkeit ≥ 235; helle Stellen der Zeichnung
/// sind meist schattiert). Die Löcher in der Fläche sind die Schrift.
/// </summary>
internal sealed class SpeechBubbles
{
    /// <summary>Ab dieser Helligkeit (0–255) zählt ein Bildpunkt als Blasenfläche.</summary>
    private const int WhiteLevel = 180;

    private readonly PixelImage image;
    private readonly int width, height, radius;
    private readonly double textHeight;
    /// <summary>Nummer der hellen Fläche je Bildpunkt, 0 = keine.</summary>
    private readonly int[] labels;
    private readonly List<Area> areas = new() { default };
    private readonly Dictionary<int, SpeechBubble?> cache = new();
    /// <summary>Flächen, die rechteckige weiße Kästen sind (Erzählkästen).</summary>
    private readonly HashSet<int> textBoxes = new();

    private struct Area
    {
        public int Count, MinX, MinY, MaxX, MaxY;
        public bool Border;
        public long R, G, B;
    }

    /// <param name="textHeight">Typische Höhe der Schrift in Pixeln (bestimmt, wie weit Lücken im Umriss geschlossen werden).</param>
    public SpeechBubbles(PixelImage image, double textHeight)
    {
        this.image = image;
        width = image.Width;
        height = image.Height;
        this.textHeight = textHeight;
        radius = Math.Clamp((int)Math.Round(textHeight * 0.08), 1, 4);

        var white = new bool[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var (r, g, b) = image.At(x, y);
                white[y * width + x] = 0.299 * r + 0.587 * g + 0.114 * b >= WhiteLevel;
            }
        labels = Label(Erode(white));
    }

    /// <summary>Blase, in der die Textstelle liegt; null = keine (freier Text, Bildschirmfoto, Tabelle).</summary>
    public SpeechBubble? Find(OcrBox box)
    {
        int label = LabelAround(box);
        SpeechBubble? bubble = label > 0 ? Bubble(label) : null;
        return bubble != null && bubble.Contains(box.CenterX, box.Y + box.Height / 2) ? bubble : null;
    }

    /// <summary>
    /// Steht die Textstelle in einem rechteckigen, weißen, begrenzten Kasten (Erzählkasten)? Auf Seiten mit Blasen wird
    /// Text außerhalb von Blasen nur dort übersetzt – Lautmalereien stehen frei auf der Zeichnung, auch auf weißen Stellen.
    /// </summary>
    public bool InTextBox(OcrBox box)
    {
        int label = LabelAround(box);
        if (label == 0) return false;
        Bubble(label);   // vermisst die Fläche und merkt sich Kästen
        return textBoxes.Contains(label);
    }

    /// <summary>Die helle Fläche um die Textstelle: die häufigste auf einem Ring knapp darum (mindestens 35 %); 0 = keine.</summary>
    private int LabelAround(OcrBox box)
    {
        int d = radius + 1 + (int)(box.Height * 0.15);
        int x0 = (int)box.X - d, y0 = (int)box.Y - d, x1 = (int)Math.Ceiling(box.Right) + d, y1 = (int)Math.Ceiling(box.Bottom) + d;
        var counts = new Dictionary<int, int>();
        int total = 0;
        void Count(int x, int y)
        {
            total++;
            if (x < 0 || y < 0 || x >= width || y >= height) return;
            int l = labels[y * width + x];
            if (l > 0) counts[l] = counts.GetValueOrDefault(l) + 1;
        }
        for (int x = x0; x <= x1; x++) { Count(x, y0); Count(x, y1); }
        for (int y = y0 + 1; y < y1; y++) { Count(x0, y); Count(x1, y); }
        if (counts.Count == 0) return 0;
        var best = counts.MaxBy(c => c.Value);
        return best.Value < total * 0.35 ? 0 : best.Key;
    }

    /// <summary>
    /// Blasen mit Schrift, die nicht unter <paramref name="known"/> sind – also Blasen, in denen die Texterkennung nichts
    /// gefunden hat. Nur einfache Blasen: fast konvex (≥ 0,9) und fast nur reinweiß (≥ 97 %) – Gesichter und helle Stellen der
    /// Zeichnung sind schattiert oder unregelmäßig. Schrift heißt: Striche etwa so hoch wie die übrige Schrift im Bild (bei
    /// kleinen Bildern verschmelzen die Buchstaben zu einem Strich), zusammen 1–15 % der Fläche, mittig mit Abstand zum Rand.
    /// </summary>
    public List<SpeechBubble> Unread(IEnumerable<SpeechBubble> known)
    {
        var seen = new HashSet<SpeechBubble>(known);
        var result = new List<SpeechBubble>();
        double minArea = 0.002 * width * height;
        for (int l = 1; l < areas.Count; l++)
        {
            Area a = areas[l];
            if (a.Border || a.Count < minArea) continue;
            SpeechBubble? b = Bubble(l);
            if (b == null || seen.Contains(b)) continue;
            OcrBox ink = b.InkBox;
            double marginX = b.Width * 0.06, marginY = b.Height * 0.06;
            bool textLike = b.Solidity >= 0.9 && b.Whiteness >= 0.97
                && b.InkParts is >= 1 and <= 120 && b.InkShare is >= 0.01 and <= 0.15
                && b.InkHeight >= Math.Max(3, textHeight * 0.6) && b.InkHeight <= Math.Min(b.Height * 0.35, textHeight * 2.5)
                && Math.Abs(ink.CenterX - (b.X + b.Width / 2.0)) < b.Width * 0.15
                && Math.Abs(ink.Y + ink.Height / 2 - (b.Y + b.Height / 2.0)) < b.Height * 0.15
                && ink.X - b.X >= marginX && b.X + b.Width - ink.Right >= marginX
                && ink.Y - b.Y >= marginY && b.Y + b.Height - ink.Bottom >= marginY;
            if (textLike) result.Add(b);
        }
        return result;
    }

    // ================================================================ Flächen

    /// <summary>Helle Punkte, um die in einem Quadrat mit Rand <c>radius</c> nur helle Punkte liegen (außerhalb des Bildes zählt als hell).</summary>
    private bool[] Erode(bool[] white)
    {
        var horizontal = new bool[white.Length];
        var dark = new int[Math.Max(width, height) + 1];
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = 0; x < width; x++) dark[x + 1] = dark[x] + (white[row + x] ? 0 : 1);
            for (int x = 0; x < width; x++)
                horizontal[row + x] = dark[Math.Min(width, x + radius + 1)] - dark[Math.Max(0, x - radius)] == 0;
        }
        var result = new bool[white.Length];
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++) dark[y + 1] = dark[y] + (horizontal[y * width + x] ? 0 : 1);
            for (int y = 0; y < height; y++)
                result[y * width + x] = dark[Math.Min(height, y + radius + 1)] - dark[Math.Max(0, y - radius)] == 0;
        }
        return result;
    }

    /// <summary>Zusammenhängende helle Flächen nummerieren (Nachbarn waagrecht und senkrecht) und vermessen.</summary>
    private int[] Label(bool[] eroded)
    {
        var result = new int[eroded.Length];
        var stack = new Stack<int>();
        for (int start = 0; start < eroded.Length; start++)
        {
            if (!eroded[start] || result[start] != 0) continue;
            int label = areas.Count;
            var a = new Area { MinX = int.MaxValue, MinY = int.MaxValue, MaxX = -1, MaxY = -1 };
            result[start] = label;
            stack.Push(start);
            while (stack.Count > 0)
            {
                int p = stack.Pop();
                int x = p % width, y = p / width;
                a.Count++;
                if (x < a.MinX) a.MinX = x;
                if (x > a.MaxX) a.MaxX = x;
                if (y < a.MinY) a.MinY = y;
                if (y > a.MaxY) a.MaxY = y;
                if (x == 0 || y == 0 || x == width - 1 || y == height - 1) a.Border = true;
                var (r, g, b) = image.At(x, y);
                a.R += r; a.G += g; a.B += b;
                if (x > 0 && eroded[p - 1] && result[p - 1] == 0) { result[p - 1] = label; stack.Push(p - 1); }
                if (x < width - 1 && eroded[p + 1] && result[p + 1] == 0) { result[p + 1] = label; stack.Push(p + 1); }
                if (y > 0 && eroded[p - width] && result[p - width] == 0) { result[p - width] = label; stack.Push(p - width); }
                if (y < height - 1 && eroded[p + width] && result[p + width] == 0) { result[p + width] = label; stack.Push(p + width); }
            }
            areas.Add(a);
        }
        return result;
    }

    /// <summary>Die Fläche als Blase – oder null, wenn sie keine ist (siehe Klasse). Ergebnis wird gemerkt.</summary>
    private SpeechBubble? Bubble(int label)
    {
        if (cache.TryGetValue(label, out SpeechBubble? known)) return known;
        SpeechBubble? result = Measure(label);
        cache[label] = result;
        return result;
    }

    private SpeechBubble? Measure(int label)
    {
        Area a = areas[label];
        // Blasen dürfen an den Bildrand stoßen (angeschnittene Blasen); Seitenränder und Zwischenräume der Panels fallen
        // als rechteckig bzw. zu groß heraus
        if (a.Count < 150) return null;
        int bw = a.MaxX - a.MinX + 1, bh = a.MaxY - a.MinY + 1;
        if ((double)bw * bh > 0.4 * width * height) return null;

        // Außen: alles im Rechteck um die Fläche (ein Punkt Rand, auch außerhalb des Bildes), was ohne die Fläche zu kreuzen
        // vom Rand aus erreichbar ist. Der Rest – Fläche und ihre Löcher – ist die Innenfläche der Blase, die Löcher sind die Schrift.
        int fx = a.MinX - 1, fy = a.MinY - 1, fw = bw + 2, fh = bh + 2;
        var outside = new bool[fw * fh];
        var stack = new Stack<int>();
        bool Own(int i)
        {
            int x = fx + i % fw, y = fy + i / fw;
            return x >= 0 && y >= 0 && x < width && y < height && labels[y * width + x] == label;
        }
        void Push(int i) { if (!outside[i] && !Own(i)) { outside[i] = true; stack.Push(i); } }
        for (int x = 0; x < fw; x++) { Push(x); Push((fh - 1) * fw + x); }
        for (int y = 1; y < fh - 1; y++) { Push(y * fw); Push(y * fw + fw - 1); }
        while (stack.Count > 0)
        {
            int i = stack.Pop();
            int x = i % fw, y = i / fw;
            if (x > 0) Push(i - 1);
            if (x < fw - 1) Push(i + 1);
            if (y > 0) Push(i - fw);
            if (y < fh - 1) Push(i + fw);
        }

        var inside = new bool[bw * bh];
        var ink = new bool[bw * bh];
        int insideCount = 0, inkCount = 0, pure = 0;
        var hull = new List<(double X, double Y)>();
        for (int y = 0; y < bh; y++)
        {
            int left = -1, right = -1;
            for (int x = 0; x < bw; x++)
            {
                int f = (y + 1) * fw + x + 1;
                if (outside[f]) continue;
                inside[y * bw + x] = true;
                insideCount++;
                if (left < 0) left = x;
                right = x;
                if (!Own(f)) { ink[y * bw + x] = true; inkCount++; continue; }
                var (r, g, b) = image.At(a.MinX + x, a.MinY + y);
                if (0.299 * r + 0.587 * g + 0.114 * b >= 235) pure++;
            }
            if (left < 0) continue;
            hull.Add((left, y)); hull.Add((right + 1, y)); hull.Add((left, y + 1)); hull.Add((right + 1, y + 1));
        }
        if (inkCount > 0.5 * insideCount) return null;   // eher Zeichnung als Blase
        if (pure < 0.9 * (insideCount - inkCount)) return null;   // nicht papierweiß: helle, schattierte Stelle der Zeichnung
        if (insideCount >= 0.9 * bw * bh)
        {
            // Rechteckig: keine Blase, aber ein weißer Kasten (Erzählkasten, Tabellenzelle) – siehe InTextBox
            textBoxes.Add(label);
            return null;
        }
        double solidity = insideCount / Math.Max(1, HullArea(hull));
        // Am Bildrand angeschnitten: nur einfache, fast konvexe Blasen – sonst verbindet sich dort leicht weißer Himmel
        // oder Hintergrund mehrerer Panels zu einer großen „Blase“
        if (a.Border && solidity < 0.9) return null;

        (OcrBox inkBox, int parts, double inkHeight) = InkParts(ink, bw, bh);
        uint color = 0xFF000000u | (uint)(a.R / a.Count) << 16 | (uint)(a.G / a.Count) << 8 | (uint)(a.B / a.Count);
        return new SpeechBubble(a.MinX, a.MinY, bw, bh, inside, ink, color,
            new OcrBox(inkBox.X + a.MinX, inkBox.Y + a.MinY, inkBox.Width, inkBox.Height), parts, inkHeight, (double)inkCount / insideCount)
        {
            Solidity = solidity,
            Whiteness = (double)pure / Math.Max(1, insideCount - inkCount),
        };
    }

    /// <summary>Fläche der konvexen Hülle der Punkte (Andrew's Monotone Chain, Gaußsche Trapezformel).</summary>
    private static double HullArea(List<(double X, double Y)> points)
    {
        var p = points.Distinct().OrderBy(q => q.X).ThenBy(q => q.Y).ToList();
        if (p.Count < 3) return 0;
        static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<(double X, double Y)>();
        for (int pass = 0; pass < 2; pass++)
        {
            int start = hull.Count;
            foreach (var q in pass == 0 ? p : Enumerable.Reverse(p))
            {
                while (hull.Count >= start + 2 && Cross(hull[^2], hull[^1], q) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(q);
            }
            hull.RemoveAt(hull.Count - 1);
        }
        double area = 0;
        for (int i = 0; i < hull.Count; i++)
        {
            var (x1, y1) = hull[i];
            var (x2, y2) = hull[(i + 1) % hull.Count];
            area += x1 * y2 - x2 * y1;
        }
        return Math.Abs(area) / 2;
    }

    /// <summary>Striche der Schrift (Nachbarn auch schräg): Umriss, Anzahl (ab 3 Punkten) und mittlere Höhe.</summary>
    private static (OcrBox Box, int Parts, double Height) InkParts(bool[] ink, int w, int h)
    {
        var seen = new bool[ink.Length];
        var heights = new List<int>();
        var stack = new Stack<int>();
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (int start = 0; start < ink.Length; start++)
        {
            if (!ink[start] || seen[start]) continue;
            int count = 0, top = int.MaxValue, bottom = -1;
            seen[start] = true;
            stack.Push(start);
            while (stack.Count > 0)
            {
                int p = stack.Pop();
                int x = p % w, y = p / w;
                count++;
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        int q = ny * w + nx;
                        if (ink[q] && !seen[q]) { seen[q] = true; stack.Push(q); }
                    }
            }
            if (count >= 3) heights.Add(bottom - top + 1);
        }
        if (maxX < 0) return (new OcrBox(0, 0, 0, 0), 0, 0);
        heights.Sort();
        return (OcrBox.FromEdges(minX, minY, maxX + 1, maxY + 1), heights.Count, heights.Count > 0 ? heights[heights.Count / 2] : 0);
    }
}

/// <summary>Eine Zeile der Übersetzung in einer Blase: waagrecht mittig um <see cref="CenterX"/>, Oberkante <see cref="Top"/>.</summary>
internal sealed record PlacedLine(string Text, double CenterX, double Top);

/// <summary>Die Übersetzung, eingepasst in eine Blase. <see cref="Source"/> = der eingepasste Text (zum Wiederverwenden).</summary>
internal sealed record BubbleText(string Source, double FontSize, double LineHeight, IReadOnlyList<PlacedLine> Lines);

/// <summary>
/// Übersetzung in die Form einer Sprechblase einpassen: Zeile für Zeile so breit, wie die Blase an dieser Höhe ist (bei
/// einer Ellipse in der Mitte breiter), senkrecht mittig um den Originaltext, so groß wie möglich.
/// </summary>
internal static class BubbleLayout
{
    /// <summary>Zeilenabstand im Verhältnis zur Schriftgröße.</summary>
    public const double LineSpacing = 1.2;

    /// <param name="textBox">Lage des Originaltextes in der Blase (Mitte der Übersetzung).</param>
    /// <param name="maxSize">Größte Schrift in Pixeln (etwa die des Originals).</param>
    /// <param name="widthAt">Breite eines Textes bei einer Schriftgröße, gemessen mit der Schrift des Systems.</param>
    public static BubbleText Fit(SpeechBubble bubble, OcrBox textBox, string text, double maxSize, Func<string, double, double> widthAt)
    {
        // Kleinste Schrift: lesbar – 60 % des Originals, mindestens 10 Pixel (kleinere Originale bleiben so groß wie sie sind)
        double minSize = Math.Min(maxSize, Math.Max(10, maxSize * 0.6));
        List<(string Text, bool Space)> tokens = Tokens(text);
        double cx = Math.Clamp(textBox.CenterX, bubble.X + 1, bubble.X + bubble.Width - 2);
        double cy = textBox.Y + textBox.Height / 2;
        if (tokens.Count == 0) return new BubbleText(text, minSize, minSize * LineSpacing, Array.Empty<PlacedLine>());

        for (double size = Math.Max(minSize, maxSize); ; size = Math.Max(minSize, size * 0.93))
        {
            double lh = size * LineSpacing, pad = size * 0.2;
            for (int n = 1; n * lh <= bubble.Height; n++)
            {
                double top = Math.Clamp(cy - n * lh / 2, bubble.Y, bubble.Y + bubble.Height - n * lh);
                var spans = new (double Left, double Right)[n];
                bool fits = true;
                for (int i = 0; i < n && fits; i++)
                {
                    var s = bubble.Span(top + i * lh, top + (i + 1) * lh, cx);
                    if (s == null || s.Value.Right - s.Value.Left - 2 * pad <= 0) fits = false;
                    else spans[i] = s.Value;
                }
                if (!fits) continue;
                List<string>? lines = Wrap(tokens, i => spans[i].Right - spans[i].Left - 2 * pad, n, size, widthAt);
                if (lines == null) continue;
                // Weniger Zeilen gebraucht als Platz da war: um die fehlenden Zeilen nach unten rücken, damit der Text mittig bleibt
                double shift = (n - lines.Count) * lh / 2;
                return new BubbleText(text, size, lh, lines.Select((l, i) =>
                {
                    var s = bubble.Span(top + shift + i * lh, top + shift + (i + 1) * lh, cx) ?? spans[i];
                    return new PlacedLine(l, (s.Left + s.Right) / 2, top + shift + i * lh);
                }).ToList());
            }
            if (size <= minSize) break;
        }

        // Passt auch in kleinster Schrift nicht: über die Breite der Blase, mittig um den Originaltext (ragt dann über die
        // Blase hinaus – lesbar geht vor)
        double lineHeight = minSize * LineSpacing, width = Math.Max(1, bubble.Width * 0.9);
        List<string> all = Wrap(tokens, _ => width, int.MaxValue, minSize, widthAt)!;
        double y0 = cy - all.Count * lineHeight / 2;
        return new BubbleText(text, minSize, lineHeight, all.Select((l, i) => new PlacedLine(l, cx, y0 + i * lineHeight)).ToList());
    }

    /// <summary>
    /// Wörter der Reihe nach auf höchstens <paramref name="maxLines"/> Zeilen verteilen (so viele je Zeile wie passen).
    /// Null = passt nicht. Bei <paramref name="maxLines"/> = unbegrenzt kommt ein zu breites Wort allein in eine Zeile.
    /// </summary>
    private static List<string>? Wrap(List<(string Text, bool Space)> tokens, Func<int, double> widthOf, int maxLines, double size,
        Func<string, double, double> widthAt)
    {
        var lines = new List<string>();
        string current = "";
        foreach (var (token, space) in tokens)
        {
            if (current.Length == 0)
            {
                if (widthAt(token, size) > widthOf(lines.Count) && maxLines != int.MaxValue) return null;
                current = token;
                continue;
            }
            string longer = current + (space ? " " : "") + token;
            if (widthAt(longer, size) <= widthOf(lines.Count)) { current = longer; continue; }
            lines.Add(current);
            if (lines.Count >= maxLines) return null;
            if (widthAt(token, size) > widthOf(lines.Count) && maxLines != int.MaxValue) return null;
            current = token;
        }
        if (current.Length > 0) lines.Add(current);
        return lines;
    }

    /// <summary>Wörter; Japanisch/Chinesisch Zeichen für Zeichen (dort darf überall umbrochen werden). Space = Leerzeichen davor.</summary>
    private static List<(string Text, bool Space)> Tokens(string text)
    {
        var result = new List<(string, bool)>();
        foreach (string word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            bool space = true;
            var run = new System.Text.StringBuilder();
            foreach (char c in word)
            {
                if (TextRegions.IsCjk(c))
                {
                    if (run.Length > 0) { result.Add((run.ToString(), space)); space = false; run.Clear(); }
                    result.Add((c.ToString(), space));
                    space = false;
                }
                else run.Append(c);
            }
            if (run.Length > 0) result.Add((run.ToString(), space));
        }
        return result;
    }
}
