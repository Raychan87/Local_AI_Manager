namespace Local_AI_Translate;

/// <summary>
/// Schrift für Übersetzungen in Bildern und PDF-Seiten: Noto Sans Condensed (OFL, Datei in Fonts\, von beiden Programmen
/// eingebettet) – schmal und gut lesbar, deutscher Text braucht damit rund 12 % weniger Breite als mit Segoe UI. Sie deckt
/// Lateinisch, Griechisch und Kyrillisch ab; anderer Text (Japanisch, Arabisch, Pfeile …) bleibt bei den Systemschriften.
/// </summary>
internal static class TranslationFont
{
    public const string Family = "Noto Sans Condensed";
    public const string FileName = "NotoSans-Condensed.ttf";

    // Zeichenbereiche der Schrift (aus ihrer cmap-Tabelle, kleine Lücken zusammengefasst)
    private static readonly (int From, int To)[] Ranges =
    [
        (0x0020, 0x007E), (0x00A0, 0x052F), (0x1AB0, 0x1ACE), (0x1C80, 0x1C88), (0x1D00, 0x1FFE), (0x2000, 0x2064),
        (0x2066, 0x209C), (0x20A0, 0x20C0), (0x2100, 0x215F), (0x2212, 0x2212), (0x25CC, 0x25CC), (0x2C60, 0x2C7F),
        (0x2DE0, 0x2E5D), (0xA640, 0xA69F), (0xA700, 0xA7FF), (0xAB30, 0xAB6B), (0xFB00, 0xFB06), (0xFE20, 0xFE2F),
    ];

    /// <summary>Hat die Schrift jedes Zeichen des Textes? Sonst wird er in der Systemschrift gesetzt.</summary>
    public static bool Covers(string text)
    {
        foreach (char c in text)
        {
            if (c is '\n' or '\r' or '\t') continue;
            if (!Ranges.Any(r => c >= r.From && c <= r.To)) return false;
        }
        return true;
    }
}

/// <summary>
/// Schriftgröße und Platz für Übersetzungen außerhalb von Blasen (Windows und Linux gleich):
/// <list type="number">
/// <item>Im Platz des Originals schreiben, bei Bedarf bis auf 80 % der Originalgröße verkleinert.</item>
/// <item>Reicht das nicht, den freien Platz rechts und darunter nutzen (nur Hintergrund: keine Schrift, Linien oder Rahmen)
/// und bei Bedarf bis auf 70 % verkleinern (nicht unter 11 Pixel, außer das Original ist kleiner).</item>
/// <item>Passt es dann noch nicht, wächst die übermalte Fläche nach unten.</item>
/// </list>
/// Danach bekommen alle Blöcke einer Ebene (Originalgrößen höchstens 15 % auseinander, z. B. Fließtext oder
/// Zwischenüberschriften) dieselbe Größe – die kleinste ihrer Ebene –, damit die Seite einheitlich wirkt. Feste Schriftgrößen
/// (Bearbeiten) bleiben, wie sie sind, und zählen nicht mit.
/// </summary>
internal static class TextFit
{
    public const double FirstStep = 0.8, LastStep = 0.7;

    /// <summary>Ergebnis für einen Block: Schriftgröße, Breite zum Umbrechen und Höhe, die der Text haben darf.</summary>
    internal readonly record struct Fit(double Size, double Width, double Height, bool Fits);

    /// <summary>Gelten die Regeln für den Block (übersetzt, waagerecht, nicht in einer Blase, nicht verschoben)?</summary>
    public static bool Applies(TextRegion b) => b.Translation != null && !b.Vertical && b.Bubble == null && RegionEdits.Place(b) == null;

    /// <summary>Fläche, die übermalt wird: die Textstelle mit etwas Rand (selbst aufgezogene Bereiche genau).</summary>
    public static OcrBox Area(TextRegion b, PixelImage image) =>
        b.UserArea ? b.Box : b.Box.Inflate(Math.Max(1, b.LineHeight * 0.15), image.Width, image.Height);

    /// <summary>Kleinste Größe: 70 % des Originals, aber nicht unter 11 Pixel (kleinere Originale bleiben, wie sie sind).</summary>
    public static double Floor(double size) => Math.Min(size, Math.Max(11, size * LastStep));

    /// <summary>
    /// Größe und Platz aller Blöcke, für die die Regeln gelten (die übrigen bleiben null).
    /// </summary>
    /// <param name="sizes">Originalgrößen aus <see cref="TextRegions.FontSizes"/>.</param>
    /// <param name="heightAt">Höhe der umbrochenen Übersetzung eines Blocks bei Schriftgröße und Breite.</param>
    public static Fit?[] Plan(PixelImage image, IReadOnlyList<TextRegion> blocks, double[] sizes,
        Func<TextRegion, double, double, double> heightAt)
    {
        var fits = new Fit?[blocks.Count];
        var spaces = new List<(double Width, double Height)>?[blocks.Count];
        for (int i = 0; i < blocks.Count; i++)
        {
            TextRegion b = blocks[i];
            if (!Applies(b)) continue;
            double start = b.FontSize ?? sizes[i];
            double first = b.FontSize ?? Math.Max(Floor(start), start * FirstStep);
            double floor = b.FontSize ?? Floor(start);
            fits[i] = Find(image, blocks, b, start, first, floor, heightAt, ref spaces[i]);
        }

        // Ebenen angleichen: nach Originalgröße sortiert, eine Ebene reicht bis 15 % über ihren kleinsten Block; alle Blöcke
        // einer Ebene bekommen die kleinste Größe, die einer von ihnen braucht (nicht unter ihrer eigenen Untergrenze)
        var auto = Enumerable.Range(0, blocks.Count).Where(i => fits[i] != null && blocks[i].FontSize == null).OrderBy(i => sizes[i]).ToList();
        var levels = new List<List<int>>();
        foreach (int i in auto)
            if (levels.Count > 0 && sizes[i] <= sizes[levels[^1][0]] * 1.15) levels[^1].Add(i);
            else levels.Add(new List<int> { i });
        foreach (List<int> level in levels)
        {
            double smallest = level.Min(i => fits[i]!.Value.Size);
            foreach (int i in level)
            {
                double target = Math.Max(Floor(sizes[i]), smallest);
                if (target < fits[i]!.Value.Size - 0.25)
                    fits[i] = Find(image, blocks, blocks[i], target, target, target, heightAt, ref spaces[i]);
            }
        }
        return fits;
    }

    /// <summary>
    /// Erst im Platz des Originals von <paramref name="start"/> bis <paramref name="first"/> verkleinern, dann im freien
    /// Platz bis <paramref name="floor"/>; passt es nirgends, die kleinste Größe im größten Platz (die Fläche wächst dann).
    /// </summary>
    private static Fit Find(PixelImage image, IReadOnlyList<TextRegion> blocks, TextRegion b, double start, double first, double floor,
        Func<TextRegion, double, double, double> heightAt, ref List<(double Width, double Height)>? spaces)
    {
        OcrBox area = Area(b, image);
        double width = Math.Max(area.Width, TextRegions.AvailableWidth(blocks, b, image.Width));
        // Die Wortkästen der Erkennung haben keinen Zeilenabstand: die Höhe darf um eine halbe Zeile überstehen
        double allowed = area.Height + b.LineHeight * 0.6;
        for (double size = start; ; size = Math.Max(first, size * 0.95))
        {
            if (heightAt(b, size, width) <= allowed) return new Fit(size, width, allowed, true);
            if (size <= first) break;
        }

        spaces ??= FreeSpaces(image, blocks, b, area, width, allowed);
        for (double size = first; ; size = Math.Max(floor, size * 0.95))
        {
            foreach ((double w, double h) in spaces)
                if (heightAt(b, size, w) <= h) return new Fit(size, w, h, true);
            if (size <= floor) break;
        }
        (double bestWidth, double bestHeight) = spaces.MaxBy(s => s.Width * s.Height);
        return new Fit(floor, bestWidth, bestHeight, false);
    }

    /// <summary>
    /// Freier Platz um die Textstelle, in zwei Varianten: so breit wie möglich (nach rechts bis vor die nächste Schrift,
    /// Linie oder Kante, höchstens bis zum rechten Rand des Textes auf der Seite; mittige Blöcke nach beiden Seiten gleich
    /// weit) und darunter frei – und in der bisherigen Breite
    /// so weit nach unten wie frei. Frei heißt: nur Hintergrundfarbe der Textstelle, kein anderer Block.
    /// </summary>
    private static List<(double Width, double Height)> FreeSpaces(PixelImage image, IReadOnlyList<TextRegion> blocks, TextRegion b,
        OcrBox area, double width, double allowed)
    {
        (uint back, _) = BlockColors.Sample(image.Pixels, image.Stride, image.Width, image.Height, b.Box, b.LineHeight, image.Rgba);
        int br = (int)(back >> 16 & 0xFF), bg = (int)(back >> 8 & 0xFF), bb = (int)(back & 0xFF);
        bool Ink(int x, int y)
        {
            int o = y * image.Stride + x * 4;
            byte[] p = image.Pixels;
            (int r, int g, int bl) = image.Rgba ? (p[o], p[o + 1], p[o + 2]) : (p[o + 2], p[o + 1], p[o]);
            return Math.Abs(r - br) + Math.Abs(g - bg) + Math.Abs(bl - bb) > 80;
        }
        // Mindestens zwei Punkte Schrift in einer Spalte bzw. Zeile (einzelne Punkte sind Rauschen, z. B. JPEG)
        bool ColumnFree(int x, int y0, int y1, HashSet<int>? skip = null)
        {
            int n = 0;
            for (int y = y0; y < y1; y++) if (skip?.Contains(y) != true && Ink(x, y) && ++n >= 2) return false;
            return true;
        }
        bool RowFree(int y, int x0, int x1)
        {
            int n = 0;
            for (int x = x0; x < x1; x++) if (Ink(x, y) && ++n >= 2) return false;
            return true;
        }
        double margin = Math.Max(2, b.LineHeight * 0.5);
        var others = blocks.Where(o => !ReferenceEquals(o, b)).Select(o => o.Box).ToList();
        int top = Math.Max(0, (int)area.Y), bottom = Math.Min(image.Height, (int)Math.Ceiling(area.Bottom));

        // Nach rechts (bzw. bei mittigen Blöcken nach beiden Seiten) über die ganze Höhe der Fläche
        double Reach(int dir)
        {
            int edge = dir > 0 ? (int)Math.Ceiling(b.Centered ? area.Right : area.X + width) : (int)area.X - 1;
            HashSet<int> rules = Rules(dir > 0 ? (int)area.Right : (int)blocks.Min(o => o.Box.X), dir > 0 ? (int)blocks.Max(o => o.Box.Right) : (int)area.X);
            int x = edge;
            for (; x >= 0 && x < image.Width; x += dir)
            {
                if (!ColumnFree(x, top, bottom, rules)) break;
                if (others.Any(o => x >= o.X && x <= o.Right && o.Y < bottom && o.Bottom > top)) break;
            }
            return Math.Max(0, Math.Abs(x - edge) - margin);
        }
        // Zierlinien neben Überschriften („Titel ———“): dünne waagerechte Linien über fast die ganze Strecke zählen nicht
        // als Hindernis, die Übersetzung darf sie überdecken (Rahmen, Schrift und Bilder dagegen nicht)
        HashSet<int> Rules(int x0, int x1)
        {
            var rows = new HashSet<int>();
            x0 = Math.Max(0, x0); x1 = Math.Min(image.Width, x1);
            if (x1 - x0 < 3 * b.LineHeight) return rows;
            for (int y = top; y < bottom; y++)
            {
                int ink = 0;
                for (int x = x0; x < x1; x++) if (Ink(x, y)) ink++;
                if (ink >= 0.85 * (x1 - x0)) rows.Add(y);
            }
            return rows.Count <= Math.Max(4, b.LineHeight * 0.2) ? rows : [];
        }
        // Höchstens bis zum Rand des Textes auf der Seite (sonst liefe Fließtext bis an die Bildkante)
        double contentLeft = blocks.Min(o => o.Box.X), contentRight = blocks.Max(o => o.Box.Right);
        double wide = b.Centered
            ? area.Width + 2 * Math.Min(Math.Min(Reach(1), contentRight - area.Right), Math.Min(Reach(-1), area.X - contentLeft))
            : Math.Min(width + Reach(1), contentRight - area.X);
        wide = Math.Max(width, wide);

        // Nach unten, so breit wie der Text werden darf
        double Down(double w)
        {
            double x0 = b.Centered ? area.X + area.Width / 2 - w / 2 : area.X;
            int left = Math.Max(0, (int)x0), right = Math.Min(image.Width, (int)Math.Ceiling(x0 + w));
            int y = bottom;
            for (; y < image.Height; y++)
            {
                if (!RowFree(y, left, right)) break;
                if (others.Any(o => y >= o.Y && y <= o.Bottom && o.X < right && o.Right > left)) break;
            }
            return Math.Max(allowed, y - area.Y - margin);
        }
        var result = new List<(double, double)> { (wide, Down(wide)) };
        if (wide > width + 1) result.Add((width, Down(width)));
        return result;
    }
}
