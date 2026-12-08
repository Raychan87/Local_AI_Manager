namespace Local_AI_Translate;

/// <summary>Textstellen von Hand bearbeiten (Hauptfenster, „Bearbeiten“): Bereiche einfügen, finden, Seite neu zusammenstellen.</summary>
internal static class RegionEdits
{
    /// <summary>
    /// Neuen Bereich einfügen: Er ersetzt die Textstellen, die er überwiegend überdeckt (mindestens die Hälfte ihrer
    /// Fläche, z. B. falsch zerlegte Bruchstücke) oder die ihn überwiegend überdecken. Die Liste bleibt in Lesereihenfolge.
    /// </summary>
    /// <returns>Die ersetzten Textstellen.</returns>
    public static List<TextRegion> Insert(List<TextRegion> blocks, TextRegion region)
    {
        List<TextRegion> replaced = blocks.Where(b => !ReferenceEquals(b, region) && Covers(region.Box, b.Box)).ToList();
        foreach (TextRegion b in replaced) blocks.Remove(b);
        blocks.Add(region);
        List<TextRegion> ordered = TextRegions.ReadingOrder(blocks);
        blocks.Clear();
        blocks.AddRange(ordered);
        return replaced;
    }

    /// <summary>Überdecken sich die Kästen so weit, dass der neue den alten ersetzt?</summary>
    private static bool Covers(OcrBox added, OcrBox old)
    {
        double w = Math.Min(added.Right, old.Right) - Math.Max(added.X, old.X);
        double h = Math.Min(added.Bottom, old.Bottom) - Math.Max(added.Y, old.Y);
        if (w <= 0 || h <= 0) return false;
        double shared = w * h;
        return shared >= 0.5 * old.Width * old.Height || shared >= 0.5 * added.Width * added.Height;
    }

    /// <summary>Kasten der Übersetzung (wo sie gezeichnet wurde bzw. wohin sie geschoben wurde).</summary>
    public static OcrBox TranslatedBox(TextRegion b) => b.Placement ?? b.Drawn ?? b.Box;

    /// <summary>Kasten, in den die Übersetzung eingepasst wird: verschoben, sonst bei selbst aufgezogenen Bereichen der
    /// Bereich selbst; null = automatisch an der Stelle des Originals.</summary>
    public static OcrBox? Place(TextRegion b) => b.Placement ?? (b.UserArea ? b.Box : null);

    /// <summary>
    /// Textstelle unter dem Punkt: im Original nach ihrem Kasten, in der Übersetzung nach dem gezeichneten Kasten. Liegen
    /// mehrere darunter, die kleinste (Bruchstücke in einem großen Bereich bleiben anklickbar). Null = keine.
    /// </summary>
    public static TextRegion? At(IEnumerable<TextRegion> blocks, double x, double y, bool translated, double tolerance)
    {
        TextRegion? best = null;
        double bestArea = double.MaxValue;
        foreach (TextRegion b in blocks)
        {
            OcrBox box = translated && b.Translation != null ? TranslatedBox(b) : b.Box;
            if (x < box.X - tolerance || x > box.Right + tolerance || y < box.Y - tolerance || y > box.Bottom + tolerance) continue;
            double area = box.Width * box.Height;
            if (area < bestArea) { best = b; bestArea = area; }
        }
        return best;
    }
}
