using System.Drawing.Imaging;

namespace Local_AI_Translate;

/// <summary>Bilder für die Texterkennung holen (Zwischenablage, Dateien, Ziehen &amp; Ablegen) und als PNG liefern.</summary>
internal static class Images
{
    /// <summary>Dateiendungen, die als Bild gelten.</summary>
    private static readonly string[] Extensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" };

    public static bool IsImageFile(string path) => Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Bild als PNG.</summary>
    public static byte[] ToPng(Image image)
    {
        using var ms = new MemoryStream();
        image.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    /// <summary>Bilddatei als PNG; null, wenn sie sich nicht lesen lässt (z. B. WebP, das System.Drawing nicht kennt).</summary>
    public static byte[]? FromFile(string path)
    {
        try
        {
            using var image = Image.FromFile(path);
            return ToPng(image);
        }
        catch { return null; }
    }

    /// <summary>
    /// Bild aus einer Zwischenablage oder einem Ziehen &amp; Ablegen: erste Bilddatei, sonst das Bild selbst. Null = keins.
    /// Reihenfolge beim Bild: Format „PNG“ (Snipping Tool, Browser; verlustfrei), dann Bitmap. Unter .NET 10 liefert
    /// <c>GetData(DataFormats.Bitmap)</c> für fremde Bilder null – dafür gibt es <c>TryGetData&lt;Bitmap&gt;</c>.
    /// </summary>
    public static byte[]? FromData(IDataObject? data)
    {
        if (data == null) return null;
        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files)
                foreach (string f in files)
                    if (IsImageFile(f) && FromFile(f) is byte[] png) return png;
        }
        catch { }
        try
        {
            if (data.GetDataPresent("PNG") && data.GetData("PNG") is MemoryStream stream)
            {
                using var image = Image.FromStream(stream);
                return ToPng(image);
            }
        }
        catch { }
        try
        {
            if (data is ITypedDataObject typed && typed.TryGetData(DataFormats.Bitmap, out Bitmap? bitmap) && bitmap != null)
                using (bitmap) return ToPng(bitmap);
            if (data.GetData(DataFormats.Bitmap) is Image image) return ToPng(image);
        }
        catch { }
        return null;
    }

    /// <summary>Erste PDF-Datei oder erstes Textdokument (DOCX, ODT, TXT …) in einem Ziehen &amp; Ablegen; null = keins.</summary>
    public static string? DocumentFile(IDataObject? data)
    {
        try
        {
            if (data != null && data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files)
                return files.FirstOrDefault(f => Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase) || TextDocument.IsSupported(f));
        }
        catch { }
        return null;
    }

    /// <summary>Enthält die Zwischenablage oder ein gezogenes Objekt ein Bild (bzw. eine Bilddatei)?</summary>
    public static bool HasImage(IDataObject? data)
    {
        if (data == null) return false;
        try
        {
            if (data.GetDataPresent(DataFormats.Bitmap)) return true;
            return data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files && files.Any(IsImageFile);
        }
        catch { return false; }
    }
}

/// <summary>Ausschnitte für das Bildmodell (Windows, System.Drawing).</summary>
internal sealed class WindowsImageTools : IImageTools
{
    public byte[] CropPng(byte[] png, OcrBox box)
    {
        using var source = new Bitmap(new MemoryStream(png));
        var area = Rectangle.Intersect(Rectangle.Round(new RectangleF((float)box.X, (float)box.Y, (float)box.Width, (float)box.Height)),
            new Rectangle(Point.Empty, source.Size));
        if (area.Width < 1 || area.Height < 1) return png;
        // Kleine Ausschnitte vergrößern (Bildmodelle lesen winzige Schrift schlecht)
        double scale = area.Height < 64 ? Math.Min(4, 64.0 / area.Height) : 1;
        using var crop = new Bitmap((int)Math.Ceiling(area.Width * scale), (int)Math.Ceiling(area.Height * scale));
        using (Graphics g = Graphics.FromImage(crop))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(source, new Rectangle(Point.Empty, crop.Size), area, GraphicsUnit.Pixel);
        }
        return Images.ToPng(crop);
    }

    public PixelImage Decode(byte[] png)
    {
        using var bitmap = new Bitmap(new MemoryStream(png));
        return Pixels(bitmap);
    }

    public byte[] Encode(PixelImage image)
    {
        using Bitmap bitmap = ToBitmap(image);
        return Images.ToPng(bitmap);
    }

    public byte[] RenderTranslation(byte[] png, IReadOnlyList<TextRegion> blocks, out TextLayer layer)
    {
        using var original = new Bitmap(new MemoryStream(png));
        var chars = new List<LayerChar>();
        using Bitmap result = ImageRenderer.Render(original, blocks, chars);
        layer = new TextLayer(chars);
        return Images.ToPng(result);
    }

    public byte[] ForDocument(byte[] png)
    {
        using var image = new Bitmap(new MemoryStream(png));
        ImageCodecInfo? jpeg = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
        if (jpeg == null) return png;
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
        using var ms = new MemoryStream();
        image.Save(ms, jpeg, parameters);
        return ms.ToArray();
    }

    /// <summary>Alle Bildpunkte als BGRA.</summary>
    public static PixelImage Pixels(Bitmap bitmap)
    {
        using var copy = bitmap.Clone(new Rectangle(0, 0, bitmap.Width, bitmap.Height), PixelFormat.Format32bppArgb);
        BitmapData data = copy.LockBits(new Rectangle(0, 0, copy.Width, copy.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var pixels = new byte[data.Stride * copy.Height];
        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
        copy.UnlockBits(data);
        return new PixelImage(pixels, data.Stride, copy.Width, copy.Height);
    }

    /// <summary>Bildpunkte (BGRA) als Bild.</summary>
    public static Bitmap ToBitmap(PixelImage image)
    {
        var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        int row = image.Width * 4;
        for (int y = 0; y < image.Height; y++)
            System.Runtime.InteropServices.Marshal.Copy(image.Pixels, y * image.Stride, data.Scan0 + y * data.Stride, row);
        bitmap.UnlockBits(data);
        return bitmap;
    }
}

/// <summary>
/// Übersetzung ins Bild schreiben: In Sprechblasen wird die Schrift gelöscht (der Umriss bleibt) und die Übersetzung in die
/// Form der Blase eingepasst. Jede andere Textstelle wird mit ihrer Hintergrundfarbe übermalt und die Übersetzung in der
/// Schriftfarbe hineingeschrieben – höchstens so groß wie der Originaltext, Größe und Platz nach <see cref="TextFit"/>.
/// Schrift ist Noto Sans Condensed (schmal, eingebettet), für Zeichen außerhalb davon Segoe UI bzw. Yu Gothic UI.
/// </summary>
internal static class ImageRenderer
{
    /// <param name="layer">Wenn angegeben: bekommt die markierbare Textebene des Ergebnisses (Lage jedes gezeichneten
    /// Zeichens; nicht übersetzte Stellen wie im Original).</param>
    public static Bitmap Render(Bitmap original, IReadOnlyList<TextRegion> blocks, List<LayerChar>? layer = null)
    {
        if (!blocks.Any(b => b.Translation != null))
        {
            var copy = new Bitmap(original.Width, original.Height, PixelFormat.Format32bppArgb);
            using Graphics c = Graphics.FromImage(copy);
            c.DrawImage(original, new Rectangle(0, 0, original.Width, original.Height));
            if (layer != null) layer.AddRange(TextLayers.Original(blocks).Chars);
            return copy;
        }

        // Farben aus dem Original lesen (einmal alle Bildpunkte holen); im Ergebnis die Schrift in den Blasen löschen
        PixelImage source = WindowsImageTools.Pixels(original);
        byte[] pixels = source.Pixels;
        int stride = source.Stride;
        var erased = source with { Pixels = (byte[])pixels.Clone() };
        foreach (SpeechBubble bubble in blocks.Where(b => b.Translation != null && b.Bubble != null).Select(b => b.Bubble!).Distinct())
            bubble.Erase(erased);
        Bitmap result = WindowsImageTools.ToBitmap(erased);
        using Graphics g = Graphics.FromImage(result);

        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        // Typografisch messen und zeichnen: ohne den Rand, den GDI+ sonst links und rechts zugibt (der ließ kurze Wörter umbrechen)
        double[] sizes = TextRegions.FontSizes(blocks, (t, px) =>
        {
            using var f = new Font(OriginalFamily(t), (float)px, GraphicsUnit.Pixel);
            return g.MeasureString(t, f, PointF.Empty, StringFormat.GenericTypographic).Width;
        });
        // Übersetzungen außerhalb von Blasen: Größe und Platz für alle zusammen (gleiche Ebene, gleiche Größe)
        TextFit.Fit?[] fits = TextFit.Plan(source, blocks, sizes, (block, px, width) =>
        {
            string t = TextRegions.Flow(block.Translation!);
            using var f = new Font(FamilyFor(t), (float)px, GraphicsUnit.Pixel);
            return g.MeasureString(t, f, new SizeF((float)width, 100000), StringFormat.GenericTypographic).Height;
        });
        for (int i = 0; i < blocks.Count; i++)
        {
            TextRegion b = blocks[i];
            if (b.Translation is null)
            {
                if (layer != null) TextLayers.AddRegion(layer, b, b.Text, useLines: true);
                continue;
            }
            int layerStart = layer?.Count ?? 0;
            double size = b.FontSize ?? sizes[i];
            OcrBox? place = RegionEdits.Place(b);
            if (b.Vertical) DrawVertical(g, source, b, size, place, layer);
            else if (place is OcrBox p) DrawPlaced(g, source, b, p, size, layer);
            else if (b.Bubble != null) DrawInBubble(g, source, b, size, layer);
            else if (fits[i] is TextFit.Fit fit) DrawInRectangle(g, source, b, fit, layer);
            if (layer != null) TextLayers.EndParagraph(layer, layerStart);
        }
        return result;
    }

    /// <summary>
    /// Textstelle außerhalb von Blasen: Fläche übermalen, Übersetzung in Größe und Breite aus <see cref="TextFit"/>
    /// hineinschreiben (passt sie nicht in die Textstelle, wächst die Fläche nach unten).
    /// </summary>
    private static void DrawInRectangle(Graphics g, PixelImage source, TextRegion b, TextFit.Fit fit, List<LayerChar>? layer)
    {
        string text = TextRegions.Flow(b.Translation!);
        (uint back, uint fore) = BlockColors.Sample(source.Pixels, source.Stride, source.Width, source.Height, b.Box, b.LineHeight);
        OcrBox area = EraseArea(b, source);
        var rect = new RectangleF((float)area.X, (float)area.Y, (float)area.Width, (float)area.Height);
        float width = (float)fit.Width;

        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.Alignment = b.Centered ? StringAlignment.Center : StringAlignment.Near;
        float size = (float)fit.Size;
        using var font = new Font(FamilyFor(text), size, GraphicsUnit.Pixel);
        SizeF need = g.MeasureString(text, font, new SizeF(width, 100000), format);
        // Text senkrecht mittig auf der Textstelle, solange er in ihre Höhe passt (die Wortkästen haben keinen
        // Zeilenabstand: eine halbe Zeile darf überstehen); sonst beginnt er oben und die Fläche wächst nach unten.
        // Übermalt wird Textstelle und Text zusammen – das Original ist immer verdeckt. Mittige Blöcke wachsen nach
        // beiden Seiten um die Mitte des Originals
        float y = need.Height <= rect.Height + b.LineHeight * 0.6 ? rect.Y + (rect.Height - need.Height) / 2 : rect.Y;
        float center = rect.X + rect.Width / 2;
        var textRect = b.Centered
            ? new RectangleF(center - need.Width / 2 - 1, y, need.Width + 2, need.Height)
            : new RectangleF(rect.X, y, Math.Min(width, need.Width + 2), need.Height);
        var layout = b.Centered
            ? new RectangleF(center - width / 2, y, width, need.Height + 2)
            : new RectangleF(rect.X, y, width, need.Height + 2);
        RectangleF fill = RectangleF.Union(rect, textRect);
        using (var brush = new SolidBrush(Color.FromArgb((int)back))) g.FillRectangle(brush, fill);
        using (var brush = new SolidBrush(Color.FromArgb((int)fore))) g.DrawString(text, font, brush, layout, format);
        if (layer != null) AddChars(layer, text, CharRects(g, text, font, layout, format), r => r, vertical: false);
        b.Drawn = new OcrBox(fill.X, fill.Y, fill.Width, fill.Height);
        b.DrawnSize = size;
    }

    /// <summary>Lage jedes Zeichens, so wie DrawString es mit Rechteck und Format setzt (je Aufruf höchstens 32 Bereiche).</summary>
    private static RectangleF[] CharRects(Graphics g, string text, Font font, RectangleF layout, StringFormat format)
    {
        var result = new RectangleF[text.Length];
        using var f = (StringFormat)format.Clone();
        // Ohne „LineLimit“: sonst misst GDI+ nichts, wenn die Zeile knapp höher ist als das Rechteck (Blasenzeilen)
        f.FormatFlags &= ~StringFormatFlags.LineLimit;
        for (int start = 0; start < text.Length; start += 32)
        {
            int n = Math.Min(32, text.Length - start);
            f.SetMeasurableCharacterRanges(Enumerable.Range(start, n).Select(i => new CharacterRange(i, 1)).ToArray());
            Region[] regions = g.MeasureCharacterRanges(text, font, layout, f);
            for (int k = 0; k < n; k++)
            {
                result[start + k] = regions[k].GetBounds(g);
                regions[k].Dispose();
            }
        }
        return result;
    }

    /// <summary>
    /// Gemessene Zeichen in die Textebene: Leerzeichen und Zeilenumbrüche werden zu „danach“ des vorigen Zeichens,
    /// ein Umbruch des Textes (nächstes Zeichen tiefer bzw. bei senkrechter Schrift weiter links) zu Leerzeichen.
    /// </summary>
    private static void AddChars(List<LayerChar> layer, string text, RectangleF[] rects, Func<RectangleF, RectangleF> map, bool vertical)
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
            RectangleF r = map(rects[i]);
            if (r.Width <= 0 || r.Height <= 0) continue;   // nicht gezeichnet (abgeschnitten)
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
        var result = new Bitmap(original.Width, original.Height, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(result);
        g.DrawImage(original, new Rectangle(0, 0, original.Width, original.Height));
        float line = (float)TextRegions.FrameWidth(original.Width, original.Height);
        foreach (TextRegion b in blocks)
        {
            OcrBox box = b.Box.Inflate(line * 1.5, original.Width, original.Height);
            using var pen = new Pen(Color.FromArgb((int)TextRegions.FrameColor(b.State)), line);
            g.DrawRectangle(pen, (float)box.X, (float)box.Y, (float)box.Width, (float)box.Height);
        }
        return result;
    }

    /// <summary>Übersetzung zeilenweise in die Blase schreiben (Lage einmal berechnet und am Block gemerkt).</summary>
    /// <summary>
    /// Senkrechte Stelle: die Übersetzung um 90° im Uhrzeigersinn gedreht (liest sich von oben nach unten), in der Spalte
    /// mittig. Passt sie auch in der kleinsten lesbaren Schrift nicht, wird sie einzeilig und läuft über das Ende der Spalte.
    /// </summary>
    private static void DrawVertical(Graphics g, PixelImage source, TextRegion b, double fontSize, OcrBox? place, List<LayerChar>? layer)
    {
        string text = TextRegions.Flow(b.Translation!);
        (uint back, uint fore) = BlockColors.Sample(source.Pixels, source.Stride, source.Width, source.Height, b.Box, b.LineHeight);
        OcrBox area = EraseArea(b, source);
        if (place is OcrBox moved)
        {
            // Eigener Kasten: das Original verdecken, geschrieben wird im Kasten
            using (var brush = new SolidBrush(Color.FromArgb((int)back)))
                g.FillRectangle(brush, (float)area.X, (float)area.Y, (float)area.Width, (float)area.Height);
            area = moved;
        }
        float length = (float)area.Height, across = (float)area.Width * (place != null ? 1f : 1.15f);
        FontFamily family = FamilyFor(text);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.Alignment = StringAlignment.Center;
        float size = (float)fontSize, minSize = b.FontSize != null ? size : place != null ? Math.Min(size, 6f) : (float)TextRegions.MinReadableSize(fontSize);
        Font font = new(family, size, GraphicsUnit.Pixel);
        SizeF need = g.MeasureString(text, font, new SizeF(length, 100000), format);
        while (need.Height > across && size > minSize)
        {
            font.Dispose();
            size = Math.Max(minSize, size * 0.92f);
            font = new Font(family, size, GraphicsUnit.Pixel);
            need = g.MeasureString(text, font, new SizeF(length, 100000), format);
        }
        float width = length;
        if (need.Height > across)
        {
            format.FormatFlags |= StringFormatFlags.NoWrap;
            need = g.MeasureString(text, font, PointF.Empty, format);
            width = Math.Max(length, need.Width + 2);
        }
        using (var brush = new SolidBrush(Color.FromArgb((int)back)))
            g.FillRectangle(brush, (float)area.X, (float)area.Y, (float)area.Width, (float)area.Height);
        // Mitte der Schrift: mittig in der Spalte; läuft sie über, beginnt sie oben an der Spalte
        float cx = (float)(area.X + area.Width / 2), cy = (float)(width > length ? area.Y + width / 2 : area.Y + area.Height / 2);
        var state = g.Save();
        g.TranslateTransform(cx, cy);
        g.RotateTransform(90);
        var rect = new RectangleF(-width / 2, -need.Height / 2, width, need.Height + 2);
        using (var brush = new SolidBrush(Color.FromArgb((int)back))) g.FillRectangle(brush, -width / 2, -need.Height / 2, width, need.Height);
        using (var brush = new SolidBrush(Color.FromArgb((int)fore))) g.DrawString(text, font, brush, rect, format);
        g.Restore(state);
        // Lage der Zeichen: ungedreht gemessen, dann um 90° im Uhrzeigersinn um (cx, cy) gedreht – (u, v) → (cx − v, cy + u)
        if (layer != null)
            AddChars(layer, text, CharRects(g, text, font, rect, format),
                r => RectangleF.FromLTRB(cx - r.Bottom, cy + r.Left, cx - r.Top, cy + r.Right), vertical: true);
        b.Drawn = place ?? new OcrBox(area.X, area.Y, area.Width, Math.Max(area.Height, width));
        b.DrawnSize = size;
        font.Dispose();
    }

    private static void DrawInBubble(Graphics g, PixelImage source, TextRegion b, double size, List<LayerChar>? layer)
    {
        string text = TextRegions.Flow(b.Translation!);
        FontFamily family = FamilyFor(text);
        if (b.Fitted?.Source != text)
        {
            var fonts = new Dictionary<double, Font>();
            b.Fitted = BubbleLayout.Fit(b.Bubble!, b.Box, text, b.FontSize ?? size * 1.1, (t, px) =>
            {
                if (!fonts.TryGetValue(px, out Font? f)) fonts[px] = f = new Font(family, (float)px, GraphicsUnit.Pixel);
                return g.MeasureString(t, f, PointF.Empty, StringFormat.GenericTypographic).Width;
            });
            foreach (Font f in fonts.Values) f.Dispose();
        }
        BubbleText fit = b.Fitted;
        (_, uint fore) = BlockColors.Sample(source.Pixels, source.Stride, source.Width, source.Height, b.Box, b.LineHeight);
        using var font = new Font(family, (float)fit.FontSize, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(Color.FromArgb((int)fore));
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.Alignment = StringAlignment.Center;
        format.LineAlignment = StringAlignment.Center;
        format.FormatFlags |= StringFormatFlags.NoWrap;
        float span = b.Bubble!.Width * 2f;
        RectangleF drawn = RectangleF.Empty;
        foreach (PlacedLine line in fit.Lines)
        {
            var lineRect = new RectangleF((float)line.CenterX - span / 2, (float)line.Top, span, (float)fit.LineHeight);
            g.DrawString(line.Text, font, brush, lineRect, format);
            float lineWidth = g.MeasureString(line.Text, font, PointF.Empty, StringFormat.GenericTypographic).Width;
            var inked = new RectangleF((float)line.CenterX - lineWidth / 2, (float)line.Top, lineWidth, (float)fit.LineHeight);
            drawn = drawn.IsEmpty ? inked : RectangleF.Union(drawn, inked);
            if (layer == null) continue;
            int before = layer.Count;
            AddChars(layer, line.Text, CharRects(g, line.Text, font, lineRect, format), r => r, vertical: false);
            // Zeilen einer Blase gehören zu einem Satz: Leerzeichen dazwischen (Japanisch: nichts)
            if (layer.Count > before && layer[^1].After == CharBreak.None && !TextRegions.IsCjk(layer[^1].Text[0]))
                layer[^1] = layer[^1] with { After = CharBreak.Space };
        }
        b.Drawn = drawn.IsEmpty ? b.Box : new OcrBox(drawn.X, drawn.Y, drawn.Width, drawn.Height);
        b.DrawnSize = fit.FontSize;
    }

    /// <summary>
    /// Vom Nutzer aufgezogener, verschobener oder in der Größe geänderter Kasten: Original verdecken (Blasen sind schon geleert), die
    /// Übersetzung in den Kasten einpassen (mittig; bei Bedarf kleiner bis 6 Pixel, bei fester Größe nicht) und den Kasten
    /// mit der Hintergrundfarbe füllen. Passt sie nicht, wächst die Fläche nach unten.
    /// </summary>
    private static void DrawPlaced(Graphics g, PixelImage source, TextRegion b, OcrBox place, double fontSize, List<LayerChar>? layer)
    {
        string text = TextRegions.Flow(b.Translation!);
        (uint back, uint fore) = BlockColors.Sample(source.Pixels, source.Stride, source.Width, source.Height, b.Box, b.LineHeight);
        using var backBrush = new SolidBrush(Color.FromArgb((int)back));
        if (b.Bubble == null)
        {
            OcrBox area = EraseArea(b, source);
            g.FillRectangle(backBrush, (float)area.X, (float)area.Y, (float)area.Width, (float)area.Height);
        }
        var rect = new RectangleF((float)place.X, (float)place.Y, (float)Math.Max(4, place.Width), (float)Math.Max(4, place.Height));
        FontFamily family = FamilyFor(text);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.Alignment = b.Centered || b.Bubble != null ? StringAlignment.Center : StringAlignment.Near;
        float size = (float)fontSize, minSize = b.FontSize != null ? size : Math.Min(size, 6f);
        Font font = new(family, size, GraphicsUnit.Pixel);
        SizeF need = g.MeasureString(text, font, new SizeF(rect.Width, 100000), format);
        while (need.Height > rect.Height && size > minSize)
        {
            font.Dispose();
            size = Math.Max(minSize, size * 0.92f);
            font = new Font(family, size, GraphicsUnit.Pixel);
            need = g.MeasureString(text, font, new SizeF(rect.Width, 100000), format);
        }
        float y = need.Height <= rect.Height ? rect.Y + (rect.Height - need.Height) / 2 : rect.Y;
        var layout = new RectangleF(rect.X, y, rect.Width, need.Height + 2);
        RectangleF fill = RectangleF.Union(rect, new RectangleF(rect.X, y, rect.Width, need.Height));
        g.FillRectangle(backBrush, fill);
        using (var brush = new SolidBrush(Color.FromArgb((int)fore))) g.DrawString(text, font, brush, layout, format);
        if (layer != null) AddChars(layer, text, CharRects(g, text, font, layout, format), r => r, vertical: false);
        b.Drawn = place;
        b.DrawnSize = size;
        font.Dispose();
    }

    /// <summary>Fläche des Originals, die übermalt wird: selbst aufgezogene Bereiche genau, erkannte Textstellen mit etwas Rand.</summary>
    private static OcrBox EraseArea(TextRegion b, PixelImage source) => TextFit.Area(b, source);

    private static readonly FontFamily cjkFamily = new("Yu Gothic UI"), uiFamily = new("Segoe UI");

    /// <summary>Schrift der Übersetzung: Noto Sans Condensed, wenn sie alle Zeichen hat, sonst Systemschrift.</summary>
    private static FontFamily FamilyFor(string text) =>
        translationFamily.Value is FontFamily f && TranslationFont.Covers(text) ? f : OriginalFamily(text);

    /// <summary>Systemschrift, mit der die Größe des Originaltextes geschätzt wird (normal breit wie die meisten Vorlagen).</summary>
    private static FontFamily OriginalFamily(string text) => text.Any(TextRegions.IsCjk) ? cjkFamily : uiFamily;

    /// <summary>
    /// Noto Sans Condensed aus der eingebetteten Schriftdatei, einmal geladen (fehlt sie, null: dann Segoe UI). GDI+ liest
    /// die Schrift aus dem Speicher, solange sie benutzt wird – der Speicher bleibt deshalb bis zum Programmende.
    /// </summary>
    private static readonly Lazy<FontFamily?> translationFamily = new(() =>
    {
        try
        {
            using Stream? stream = typeof(ImageRenderer).Assembly.GetManifestResourceStream(TranslationFont.FileName);
            if (stream == null) return null;
            byte[] data = new byte[stream.Length];
            stream.ReadExactly(data);
            IntPtr memory = System.Runtime.InteropServices.Marshal.AllocCoTaskMem(data.Length);
            System.Runtime.InteropServices.Marshal.Copy(data, 0, memory, data.Length);
            var fonts = new System.Drawing.Text.PrivateFontCollection();
            fonts.AddMemoryFont(memory, data.Length);
            return fonts.Families.FirstOrDefault(f => f.Name == TranslationFont.Family) ?? fonts.Families.FirstOrDefault();
        }
        catch { return null; }
    });
}
