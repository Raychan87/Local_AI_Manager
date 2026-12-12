using System.Text;

namespace Local_AI_Translate;

/// <summary>
/// Textblöcke eines Bildes übersetzen – Block für Block, damit das Bild schon während der Arbeit nach und nach
/// übersetzt erscheint. Gleiche Texte (z. B. „Ja“ in vielen Tabellenzellen) werden nur einmal übersetzt.
/// </summary>
internal sealed class BlockTranslator
{
    private readonly Translator translator;

    public BlockTranslator(LlmClient llm) => translator = new Translator(llm);

    /// <param name="source">Sprache des Bildtextes (gewählt oder erkannt); null = das Modell bestimmt sie.</param>
    /// <param name="onBlock">Nach jedem übersetzten Block (Index), z. B. um das Bild neu zu zeichnen.</param>
    public async Task TranslateAsync(IReadOnlyList<TextRegion> blocks, Language? source, Language target, Settings settings,
        Action<int> onBlock, Action<string> onStatus, CancellationToken ct)
    {
        foreach (TextRegion b in blocks) { b.Translation = null; b.State = RegionState.Pending; }
        var done = new Dictionary<string, string>();
        for (int i = 0; i < blocks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            TextRegion b = blocks[i];
            string text = b.Text.Trim();
            // Frei auf der Zeichnung (Lautmalerei), ohne Buchstaben (Zahlen, Zeichen) oder schon in der Zielsprache: bleibt wie im Original
            if (b.KeepOriginal || !text.Any(char.IsLetter)) { b.State = RegionState.Unchanged; continue; }
            // Schon in der Zielsprache – nur bei längeren Texten prüfen (kurze wie „In progress“ erkennt die Spracherkennung unsicher)
            if (target.Code != Languages.RomajiCode && text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 4
                && Languages.Detect(text)?.Code == target.Code) { b.State = RegionState.Unchanged; continue; }
            if (!done.TryGetValue(text, out string? translation))
            {
                onStatus(Lang.T("status.translatingN", i + 1, blocks.Count));
                translation = await TranslateTextAsync(text, source, target, settings, onStatus, ct);
                done[text] = translation;
            }
            if (translation.Length > 0) { b.Translation = translation; b.State = RegionState.Translated; }
            else b.State = RegionState.Failed;
            onBlock(i);
        }
    }

    /// <summary>
    /// Eine einzelne Textstelle übersetzen (Bearbeiten im Hauptfenster): wie im Durchlauf oben, also ohne Übersetzung, wenn
    /// sie unverändert bleiben soll oder schon in der Zielsprache ist.
    /// </summary>
    public async Task TranslateRegionAsync(TextRegion b, Language? source, Language target, Settings settings,
        Action<string> onStatus, CancellationToken ct)
    {
        b.Translation = null;
        b.State = RegionState.Pending;
        await TranslateAsync(new[] { b }, source, target, settings, _ => { }, onStatus, ct);
    }

    /// <summary>Einen Text übersetzen und säubern; leer = verworfen (Erklärung statt Übersetzung).</summary>
    public async Task<string> TranslateTextAsync(string text, Language? source, Language target, Settings settings,
        Action<string> onStatus, CancellationToken ct)
    {
        text = text.Trim();
        var sb = new StringBuilder();
        await translator.TranslateAsync(new TranslationJob(text, source, target, settings.Model, settings.Format),
            s => sb.Append(s), _ => { }, m => { if (Translator.IsLoadingStatus(m)) onStatus(m); }, ct);
        ct.ThrowIfCancellationRequested();   // abgebrochen, während die letzte Antwort noch kam
        string translation = Tidy(text, sb.ToString().Trim());
        return Rambling(text, translation) ? "" : translation;
    }

    /// <summary>
    /// Kurze Texte (Tabellenzellen, Beschriftungen): Übersetzungsmodelle liefern dort gern Alternativen („Testen / Prüfung“)
    /// oder hängen einen Punkt an – nur die erste Alternative, Punkt nur, wenn das Original einen hat.
    /// </summary>
    /// <summary>
    /// Statt einer Übersetzung eine Erklärung? Bei unverständlichen Schnipseln (Fehllesungen der Erkennung) schreiben Modelle
    /// gern lange Sätze („Da der Kontext fehlt, kann ich nur …“). Verworfen wird, was weit länger ist als das Original:
    /// mehr als das Dreifache plus 40 Zeichen (Japanisch/Chinesisch: das Fünffache – ein Schriftzeichen wird übersetzt oft
    /// ein ganzes Wort).
    /// </summary>
    private static bool Rambling(string original, string translation)
    {
        double factor = original.Any(TextRegions.IsCjk) ? 5 : 3;
        return translation.Length > original.Length * factor + 40;
    }

    private static string Tidy(string original, string translation)
    {
        if (original.Contains('\n') || translation.Contains('\n')) return translation;
        if (!original.Contains('/') && translation.Contains(" / ")) translation = translation[..translation.IndexOf(" / ", StringComparison.Ordinal)].Trim();
        if (translation.EndsWith('.') && !original.EndsWith('.') && !translation.EndsWith("..")) translation = translation[..^1];
        return translation;
    }
}

/// <summary>
/// Farben eines Textblocks aus den Bildpunkten: Hintergrund = Mittelwert (Median) eines schmalen Rahmens um den Block,
/// Schrift = die Bildpunkte im Block, die sich am stärksten vom Hintergrund abheben (Kern der Striche). Bei zu wenig Kontrast: Schwarz/Weiß.
/// </summary>
internal static class BlockColors
{
    /// <param name="pixels">Bildpunkte, je 4 Byte (B, G, R, A – oder R, G, B, A bei <paramref name="rgba"/>).</param>
    /// <returns>Farben als ARGB (0xAARRGGBB).</returns>
    public static (uint Background, uint Text) Sample(byte[] pixels, int stride, int width, int height, OcrBox box, double lineHeight, bool rgba = false)
    {
        (byte r, byte g, byte b) At(int x, int y)
        {
            int o = y * stride + x * 4;
            return rgba ? (pixels[o], pixels[o + 1], pixels[o + 2]) : (pixels[o + 2], pixels[o + 1], pixels[o]);
        }

        // Rahmen knapp außerhalb des Blocks
        OcrBox ring = box.Inflate(Math.Max(2, lineHeight * 0.2), width, height);
        int x0 = (int)ring.X, y0 = (int)ring.Y, x1 = Math.Min(width - 1, (int)ring.Right), y1 = Math.Min(height - 1, (int)ring.Bottom);
        var rs = new List<byte>(); var gs = new List<byte>(); var bs = new List<byte>();
        void Add(int x, int y) { var c = At(x, y); rs.Add(c.r); gs.Add(c.g); bs.Add(c.b); }
        int step = Math.Max(1, (x1 - x0 + y1 - y0) / 400);
        for (int x = x0; x <= x1; x += step) { Add(x, y0); Add(x, y1); }
        for (int y = y0; y <= y1; y += step) { Add(x0, y); Add(x1, y); }
        if (rs.Count == 0) return (0xFFFFFFFF, 0xFF000000);
        byte br = Median(rs), bg = Median(gs), bb = Median(bs);

        // Schrift: die 5 % der Punkte im Block mit dem größten Abstand zum Hintergrund – der Kern der Striche, ohne die
        // geglätteten Ränder und Farbsäume (ClearType), die die Farbe sonst blass und bräunlich machen
        var inner = new List<(int d, byte r, byte g, byte b)>();
        int bx0 = Math.Max(0, (int)box.X), by0 = Math.Max(0, (int)box.Y);
        int bx1 = Math.Min(width - 1, (int)box.Right), by1 = Math.Min(height - 1, (int)box.Bottom);
        int istep = Math.Max(1, (int)Math.Sqrt((double)(bx1 - bx0 + 1) * (by1 - by0 + 1) / 20000));
        for (int y = by0; y <= by1; y += istep)
            for (int x = bx0; x <= bx1; x += istep)
            {
                var c = At(x, y);
                inner.Add((Math.Abs(c.r - br) + Math.Abs(c.g - bg) + Math.Abs(c.b - bb), c.r, c.g, c.b));
            }
        uint back = Argb(br, bg, bb);
        uint contrast = Luminance(br, bg, bb) > 0.5 ? 0xFF000000 : 0xFFFFFFFF;
        if (inner.Count == 0) return (back, contrast);
        var top = inner.OrderByDescending(p => p.d).Take(Math.Max(1, inner.Count * 5 / 100)).ToList();
        byte tr = (byte)top.Average(p => p.r), tg = (byte)top.Average(p => p.g), tb = (byte)top.Average(p => p.b);
        if (Math.Abs(Luminance(tr, tg, tb) - Luminance(br, bg, bb)) < 0.3) return (back, contrast);
        // Fast schwarze oder fast weiße Schrift mit leichtem Farbstich (rote/blaue ClearType-Säume) ohne Stich
        int chroma = Math.Max(tr, Math.Max(tg, tb)) - Math.Min(tr, Math.Min(tg, tb));
        double lum = Luminance(tr, tg, tb);
        if (chroma < 60 && lum < 0.2) { byte v = Math.Min(tr, Math.Min(tg, tb)); return (back, Argb(v, v, v)); }
        if (chroma < 60 && lum > 0.85) { byte v = Math.Max(tr, Math.Max(tg, tb)); return (back, Argb(v, v, v)); }
        return (back, Argb(tr, tg, tb));
    }

    private static byte Median(List<byte> v)
    {
        v.Sort();
        return v[v.Count / 2];
    }

    private static double Luminance(byte r, byte g, byte b) => (0.299 * r + 0.587 * g + 0.114 * b) / 255;

    private static uint Argb(byte r, byte g, byte b) => 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
}
