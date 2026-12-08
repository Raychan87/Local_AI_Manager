using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;

namespace Local_AI_Translate;

/// <summary>
/// Übersetzung ins Bild schreiben (Linux, Avalonia): In Sprechblasen wird die Schrift gelöscht (der Umriss bleibt) und die
/// Übersetzung in die Form der Blase eingepasst. Jede andere Textstelle wird mit ihrer Hintergrundfarbe übermalt und die
/// Übersetzung in der Schriftfarbe hineingeschrieben – so groß wie möglich, höchstens so groß wie der Originaltext.
/// Selbst aufgezogene, verschobene oder in der Größe geänderte Kästen (Bearbeiten) und feste Schriftgrößen wie unter Windows.
/// Größe und Platz außerhalb von Blasen nach <see cref="TextFit"/>. Schrift ist Noto Sans Condensed (schmal, eingebettet),
/// für Zeichen außerhalb davon die Standardschrift des Systems (Japanisch/Chinesisch über die Ersatzschriften von Avalonia).
/// </summary>
internal static class ImageRenderer
{
    /// <param name="layer">Wenn angegeben: bekommt die markierbare Textebene des Ergebnisses (Lage jedes gezeichneten
    /// Zeichens; nicht übersetzte Stellen wie im Original).</param>
    public static Bitmap Render(Bitmap original, IReadOnlyList<TextRegion> blocks, List<LayerChar>? layer = null)
    {
        PixelSize size = original.PixelSize;
        var result = new RenderTargetBitmap(size, new Vector(96, 96));
        // Bildpunkte des Originals (für die Farben); im Ergebnis die Schrift in den Blasen löschen
        PixelImage source = LinuxImageTools.Pixels(original);
        var erased = source with { Pixels = (byte[])source.Pixels.Clone() };
        foreach (SpeechBubble bubble in blocks.Where(b => b.Translation != null && b.Bubble != null).Select(b => b.Bubble!).Distinct())
            bubble.Erase(erased);
        using WriteableBitmap background = LinuxImageTools.ToBitmap(erased);

        // Originalgröße mit der Standardschrift schätzen (normal breit wie die meisten Vorlagen)
        var typeface = new Typeface(FontFamily.Default);
        double Width(string t, double px)
        {
            using var l = new TextLayout(t, typeface, px, null);
            return l.WidthIncludingTrailingWhitespace;
        }
        double[] sizes = TextRegions.FontSizes(blocks, Width);
        // Übersetzungen außerhalb von Blasen: Größe und Platz für alle zusammen (gleiche Ebene, gleiche Größe)
        TextFit.Fit?[] fits = TextFit.Plan(source, blocks, sizes, (block, px, width) =>
        {
            string t = TextRegions.Flow(block.Translation!);
            using var l = new TextLayout(t, TypefaceFor(t), px, null, TextAlignment.Left, TextWrapping.Wrap, maxWidth: width);
            return l.Height;
        });
        using (DrawingContext dc = result.CreateDrawingContext())
        {
            dc.DrawImage(background, new Rect(0, 0, size.Width, size.Height));
            for (int i = 0; i < blocks.Count; i++)
            {
                TextRegion b = blocks[i];
                if (b.Translation is null)
                {
                    if (layer != null) TextLayers.AddRegion(layer, b, b.Text, useLines: true);
                    continue;
                }
                int layerStart = layer?.Count ?? 0;
                double fontSize = b.FontSize ?? sizes[i];
                OcrBox? place = RegionEdits.Place(b);
                Typeface face = TypefaceFor(TextRegions.Flow(b.Translation));
                double FaceWidth(string t, double px)
                {
                    using var l = new TextLayout(t, face, px, null);
                    return l.WidthIncludingTrailingWhitespace;
                }
                if (b.Vertical) DrawVertical(dc, source, b, fontSize, place, face, layer);
                else if (place is OcrBox p) DrawPlaced(dc, source, b, p, fontSize, face, layer);
                else if (b.Bubble != null) DrawInBubble(dc, source, b, fontSize, face, FaceWidth, layer);
                else if (fits[i] is TextFit.Fit fit) DrawInRectangle(dc, source, b, fit, face, layer);
                if (layer != null) TextLayers.EndParagraph(layer, layerStart);
            }
        }
        return result;
    }

    /// <summary>
    /// Textstelle außerhalb von Blasen: Fläche übermalen, Übersetzung in Größe und Breite aus <see cref="TextFit"/>
    /// hineinschreiben (passt sie nicht in die Textstelle, wächst die Fläche nach unten).
    /// </summary>
    private static void DrawInRectangle(DrawingContext dc, PixelImage source, TextRegion b, TextFit.Fit fit, Typeface typeface,
        List<LayerChar>? layer)
    {
        string text = TextRegions.Flow(b.Translation!);
        (uint back, uint fore) = BlockColors.Sample(source.Pixels, source.Stride, source.Width, source.Height, b.Box, b.LineHeight);
        OcrBox area = EraseArea(b, source);
        var rect = new Rect(area.X, area.Y, area.Width, area.Height);
        double width = fit.Width;

        var brush = new SolidColorBrush(Color.FromUInt32(fore));
        TextAlignment align = b.Centered ? TextAlignment.Center : TextAlignment.Left;
        double fontSize = fit.Size;
        using var layout = new TextLayout(text, typeface, fontSize, brush, align, TextWrapping.Wrap, maxWidth: width);
        // Text senkrecht mittig auf der Textstelle, solange er in ihre Höhe passt (die Wortkästen haben keinen
        // Zeilenabstand: eine halbe Zeile darf überstehen); sonst beginnt er oben und die Fläche wächst nach unten.
        // Mittige Blöcke wachsen nach beiden Seiten; übermalt wird Textstelle und Text
        double y = layout.Height <= rect.Height + b.LineHeight * 0.6 ? rect.Y + (rect.Height - layout.Height) / 2 : rect.Y;
        double center = rect.X + rect.Width / 2;
        double needWidth = layout.WidthIncludingTrailingWhitespace;
        Rect textRect = b.Centered
            ? new Rect(center - needWidth / 2 - 1, y, needWidth + 2, layout.Height)
            : new Rect(rect.X, y, Math.Min(width, needWidth + 2), layout.Height);
        Rect fill = rect.Union(textRect);
        dc.FillRectangle(new SolidColorBrush(Color.FromUInt32(back)), fill);
        var origin = new Point(b.Centered ? center - width / 2 : rect.X, y);
        layout.Draw(dc, origin);
        if (layer != null) AddChars(layer, text, layout, r => r.Translate(origin), vertical: false);
        b.Drawn = new OcrBox(fill.X, fill.Y, fill.Width, fill.Height);
        b.DrawnSize = fontSize;
    }

    /// <summary>
    /// Vom Nutzer aufgezogener, verschobener oder in der Größe geänderter Kasten: Original verdecken (Blasen sind schon
    /// geleert), die Übersetzung in den Kasten einpassen (mittig; bei Bedarf kleiner bis 6 Pixel, bei fester Größe nicht)
    /// und den Kasten mit der Hintergrundfarbe füllen. Passt sie nicht, wächst die Fläche nach unten.
    /// </summary>
    private static void DrawPlaced(DrawingContext dc, PixelImage source, TextRegion b, OcrBox place, double startSize, Typeface typeface,
        List<LayerChar>? layer)
    {
        string text = TextRegions.Flow(b.Translation!);
        (uint back, uint fore) = BlockColors.Sample(source.Pixels, source.Stride, source.Width, source.Height, b.Box, b.LineHeight);
        var backBrush = new SolidColorBrush(Color.FromUInt32(back));
        if (b.Bubble == null)
        {
            OcrBox area = EraseArea(b, source);
            dc.FillRectangle(backBrush, new Rect(area.X, area.Y, area.Width, area.Height));
        }
        var rect = new Rect(place.X, place.Y, Math.Max(4, place.Width), Math.Max(4, place.Height));
        var brush = new SolidColorBrush(Color.FromUInt32(fore));
        TextAlignment align = b.Centered || b.Bubble != null ? TextAlignment.Center : TextAlignment.Left;
        double fontSize = startSize, minSize = b.FontSize != null ? startSize : Math.Min(startSize, 6);
        TextLayout Layout() => new(text, typeface, fontSize, brush, align, TextWrapping.Wrap, maxWidth: rect.Width);
        TextLayout layout = Layout();
        while (layout.Height > rect.Height && fontSize > minSize)
        {
            layout.Dispose();
            fontSize = Math.Max(minSize, fontSize * 0.92);
            layout = Layout();
        }
        double y = layout.Height <= rect.Height ? rect.Y + (rect.Height - layout.Height) / 2 : rect.Y;
        dc.FillRectangle(backBrush, rect.Union(new Rect(rect.X, y, rect.Width, layout.Height)));
        var origin = new Point(rect.X, y);
        layout.Draw(dc, origin);
        if (layer != null) AddChars(layer, text, layout, r => r.Translate(origin), vertical: false);
        b.Drawn = place;
        b.DrawnSize = fontSize;
        layout.Dispose();
    }

    /// <summary>
    /// Senkrechte Stelle: die Übersetzung um 90° im Uhrzeigersinn gedreht (liest sich von oben nach unten), in der Spalte
    /// mittig. Passt sie auch in der kleinsten lesbaren Schrift nicht, wird sie einzeilig und läuft über das Ende der Spalte.
    /// </summary>
    private static void DrawVertical(DrawingContext dc, PixelImage source, TextRegion b, double fontSize, OcrBox? place, Typeface typeface,
        List<LayerChar>? layer)
    {
        string text = TextRegions.Flow(b.Translation!);
        (uint back, uint fore) = BlockColors.Sample(source.Pixels, source.Stride, source.Width, source.Height, b.Box, b.LineHeight);
        var backBrush = new SolidColorBrush(Color.FromUInt32(back));
        OcrBox area = EraseArea(b, source);
        if (place is OcrBox moved)
        {
            // Eigener Kasten: das Original verdecken, geschrieben wird im Kasten
            dc.FillRectangle(backBrush, new Rect(area.X, area.Y, area.Width, area.Height));
            area = moved;
        }
        double length = area.Height, across = area.Width * (place != null ? 1 : 1.15);
        var brush = new SolidColorBrush(Color.FromUInt32(fore));
        double size = fontSize, minSize = b.FontSize != null ? size : place != null ? Math.Min(size, 6) : TextRegions.MinReadableSize(fontSize);
        TextLayout Layout(TextWrapping wrap) => new(text, typeface, size, brush, TextAlignment.Center, wrap, maxWidth: length);
        TextLayout layout = Layout(TextWrapping.Wrap);
        while (layout.Height > across && size > minSize)
        {
            layout.Dispose();
            size = Math.Max(minSize, size * 0.92);
            layout = Layout(TextWrapping.Wrap);
        }
        double width = length;
        if (layout.Height > across)
        {
            layout.Dispose();
            layout = new TextLayout(text, typeface, size, brush, TextAlignment.Left, TextWrapping.NoWrap);
            width = Math.Max(length, layout.WidthIncludingTrailingWhitespace + 2);
        }
        dc.FillRectangle(backBrush, new Rect(area.X, area.Y, area.Width, area.Height));
        // Mitte der Schrift: mittig in der Spalte; läuft sie über, beginnt sie oben an der Spalte
        double cx = area.X + area.Width / 2, cy = width > length ? area.Y + width / 2 : area.Y + area.Height / 2;
        var origin = new Point(width > length ? -width / 2 : -length / 2, -layout.Height / 2);
        using (dc.PushTransform(Matrix.CreateRotation(Math.PI / 2) * Matrix.CreateTranslation(cx, cy)))
        {
            dc.FillRectangle(backBrush, new Rect(-width / 2, -layout.Height / 2, width, layout.Height));
            layout.Draw(dc, origin);
        }
        // Lage der Zeichen: ungedreht gemessen, dann um 90° im Uhrzeigersinn um (cx, cy) gedreht – (u, v) → (cx − v, cy + u)
        if (layer != null)
            AddChars(layer, text, layout, r =>
            {
                Rect t = r.Translate(origin);
                return new Rect(new Point(cx - t.Bottom, cy + t.Left), new Point(cx - t.Top, cy + t.Right));
            }, vertical: true);
        b.Drawn = place ?? new OcrBox(area.X, area.Y, area.Width, Math.Max(area.Height, width));
        b.DrawnSize = size;
        layout.Dispose();
    }

    /// <summary>Übersetzung zeilenweise in die Blase schreiben (Lage einmal berechnet und am Block gemerkt).</summary>
    private static void DrawInBubble(DrawingContext dc, PixelImage source, TextRegion b, double size, Typeface typeface,
        Func<string, double, double> width, List<LayerChar>? layer)
    {
        string text = TextRegions.Flow(b.Translation!);
        if (b.Fitted?.Source != text) b.Fitted = BubbleLayout.Fit(b.Bubble!, b.Box, text, b.FontSize ?? size * 1.1, width);
        BubbleText fit = b.Fitted;
        (_, uint fore) = BlockColors.Sample(source.Pixels, source.Stride, source.Width, source.Height, b.Box, b.LineHeight);
        var brush = new SolidColorBrush(Color.FromUInt32(fore));
        Rect drawn = default;
        foreach (PlacedLine line in fit.Lines)
        {
            using var layout = new TextLayout(line.Text, typeface, fit.FontSize, brush, TextAlignment.Left, TextWrapping.NoWrap);
            double w = layout.WidthIncludingTrailingWhitespace;
            var origin = new Point(line.CenterX - w / 2, line.Top + (fit.LineHeight - layout.Height) / 2);
            layout.Draw(dc, origin);
            var inked = new Rect(origin.X, line.Top, w, fit.LineHeight);
            drawn = drawn.Width <= 0 ? inked : drawn.Union(inked);
            if (layer == null) continue;
            int before = layer.Count;
            AddChars(layer, line.Text, layout, r => r.Translate(origin), vertical: false);
            // Zeilen einer Blase gehören zu einem Satz: Leerzeichen dazwischen (Japanisch: nichts)
            if (layer.Count > before && layer[^1].After == CharBreak.None && !TextRegions.IsCjk(layer[^1].Text[0]))
                layer[^1] = layer[^1] with { After = CharBreak.Space };
        }
        b.Drawn = drawn.Width <= 0 ? b.Box : new OcrBox(drawn.X, drawn.Y, drawn.Width, drawn.Height);
        b.DrawnSize = fit.FontSize;
    }

    /// <summary>Fläche des Originals, die übermalt wird: selbst aufgezogene Bereiche genau, erkannte Textstellen mit etwas Rand.</summary>
    private static OcrBox EraseArea(TextRegion b, PixelImage source) => TextFit.Area(b, source);

    private static readonly Typeface translationFace =
        new(new FontFamily("avares://Local_AI_Translate.Linux/Assets/Fonts#" + TranslationFont.Family));

    /// <summary>Schrift der Übersetzung: Noto Sans Condensed (eingebettet), wenn sie alle Zeichen hat, sonst die Standardschrift.</summary>
    private static Typeface TypefaceFor(string text) =>
        TranslationFont.Covers(text) ? translationFace : new Typeface(FontFamily.Default);

    /// <summary>
    /// Gezeichnete Zeichen in die Textebene (Lage aus dem Textsatz): Leerzeichen und Zeilenumbrüche werden zu „danach“ des
    /// vorigen Zeichens, ein Umbruch des Textes (nächstes Zeichen tiefer bzw. bei senkrechter Schrift weiter links) zu Leerzeichen.
    /// </summary>
    private static void AddChars(List<LayerChar> layer, string text, TextLayout layout, Func<Rect, Rect> map, bool vertical)
    {
        int first = layer.Count;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLowSurrogate(c)) continue;
            string item = char.IsHighSurrogate(c) && i + 1 < text.Length ? text.Substring(i, 2) : c.ToString();
            if (char.IsWhiteSpace(c))
            {
                if (layer.Count > first && layer[^1].After == CharBreak.None) layer[^1] = layer[^1] with { After = CharBreak.Space };
                continue;
            }
            Rect local;
            try { local = layout.HitTestTextPosition(i); }
            catch { continue; }
            // Breite des Zeichens: bis zur nächsten Position derselben Zeile (HitTestTextPosition liefert die Einfügemarke)
            Rect next = i + item.Length < text.Length ? layout.HitTestTextPosition(i + item.Length) : local;
            double w = Math.Abs(next.Y - local.Y) < 1 && next.X > local.X ? next.X - local.X : layout.WidthIncludingTrailingWhitespace - local.X;
            if (w <= 0) w = local.Height * 0.5;
            Rect r = map(new Rect(local.X, local.Y, Math.Min(w, local.Height * 2), local.Height));
            if (r.Width <= 0 || r.Height <= 0) continue;
            if (layer.Count > first)
            {
                OcrBox prev = layer[^1].Box;
                bool wrapped = vertical ? r.Right < prev.X + prev.Width * 0.5 : r.Top > prev.Y + prev.Height * 0.5;
                bool cjk = TextRegions.IsCjk(c) && layer[^1].Text.Length > 0 && TextRegions.IsCjk(layer[^1].Text[0]);
                if (wrapped && layer[^1].After == CharBreak.None && !cjk) layer[^1] = layer[^1] with { After = CharBreak.Space };
            }
            layer.Add(new LayerChar(item, new OcrBox(r.X, r.Y, r.Width, r.Height), Vertical: vertical));
        }
    }

    /// <summary>
    /// Das Original mit einem Rahmen um jede gefundene Textstelle (Farbe nach <see cref="TextRegion.State"/>): zeigt, was
    /// übersetzt wurde, was unverändert blieb – und durch fehlende Rahmen, was nicht gefunden wurde.
    /// </summary>
    public static Bitmap Frames(Bitmap original, IReadOnlyList<TextRegion> blocks)
    {
        PixelSize size = original.PixelSize;
        var result = new RenderTargetBitmap(size, new Vector(96, 96));
        double line = TextRegions.FrameWidth(size.Width, size.Height);
        using (DrawingContext dc = result.CreateDrawingContext())
        {
            dc.DrawImage(original, new Rect(0, 0, size.Width, size.Height));
            foreach (TextRegion b in blocks)
            {
                OcrBox box = b.Box.Inflate(line * 1.5, size.Width, size.Height);
                var pen = new Pen(new SolidColorBrush(Color.FromUInt32(TextRegions.FrameColor(b.State))), line);
                dc.DrawRectangle(null, pen, new Rect(box.X, box.Y, box.Width, box.Height));
            }
        }
        return result;
    }
}
