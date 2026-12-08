namespace Local_AI_Translate;

/// <summary>
/// Markierung in einer Textebene (Bild oder Seite im Hauptfenster): Anfang (Anker) und Einfügemarke als Positionen
/// zwischen den Zeichen. Zeichnet die Markierung und liefert den markierten Text. Die Umrechnung Bild ↔ Bildschirm macht
/// die Ansicht.
/// </summary>
internal sealed class TextSelection
{
    private static readonly Color Highlight = Color.FromArgb(110, 51, 153, 255);

    public TextLayer Layer { get; private set; } = TextLayer.Empty;
    public int Anchor { get; private set; }
    public int Caret { get; private set; }
    public bool Dragging { get; set; }

    public bool HasSelection => Anchor != Caret;
    public int Start => Math.Min(Anchor, Caret);
    public int End => Math.Max(Anchor, Caret);
    public string Text => Layer.Text(Start, End);

    /// <summary>Neue Ebene (Bild neu gezeichnet): Markierung aufheben, wenn es eine andere ist.</summary>
    public void SetLayer(TextLayer? layer)
    {
        layer ??= TextLayer.Empty;
        if (ReferenceEquals(layer, Layer)) return;
        Layer = layer;
        Anchor = Caret = 0;
        Dragging = false;
    }

    /// <summary>Maus gedrückt (Bildkoordinaten); mit Umschalt erweitern statt neu beginnen.</summary>
    public void Begin(double x, double y, bool extend)
    {
        int caret = Layer.CaretAt(x, y);
        if (caret < 0) return;
        if (!extend) Anchor = caret;
        Caret = caret;
        Dragging = true;
    }

    /// <summary>Maus gezogen: Einfügemarke folgt.</summary>
    public bool Extend(double x, double y)
    {
        int caret = Layer.CaretAt(x, y);
        if (caret < 0 || caret == Caret) return false;
        Caret = caret;
        return true;
    }

    /// <summary>Doppelklick: das Wort unter der Maus.</summary>
    public void SelectWord(double x, double y)
    {
        int caret = Layer.CaretAt(x, y);
        if (caret < 0) return;
        int index = Math.Min(caret, Layer.Chars.Count - 1);
        // Marke hinter einem Zeichen: das Zeichen links davon meinen, wenn die Maus darauf steht
        if (caret > 0 && !Contains(Layer.Chars[index].Box, x, y) && Contains(Layer.Chars[caret - 1].Box, x, y)) index = caret - 1;
        (Anchor, Caret) = Layer.WordAt(index);
        Dragging = false;
    }

    public void SelectAll()
    {
        Anchor = 0;
        Caret = Layer.Chars.Count;
    }

    public void Clear() => Anchor = Caret = 0;

    /// <summary>Markierte Zeichen hervorheben; <paramref name="toScreen"/> rechnet einen Kasten in Bildschirmpunkte um.</summary>
    public void Paint(Graphics g, Func<OcrBox, RectangleF> toScreen)
    {
        if (!HasSelection) return;
        using var brush = new SolidBrush(Highlight);
        for (int i = Start; i < End && i < Layer.Chars.Count; i++) g.FillRectangle(brush, toScreen(Layer.Chars[i].Box));
    }

    /// <summary>Markierten Text in die Zwischenablage; false = nichts markiert oder fehlgeschlagen.</summary>
    public bool Copy()
    {
        if (!HasSelection) return false;
        try
        {
            Clipboard.SetText(Text.Replace("\n", "\r\n"));
            return true;
        }
        catch { return false; }
    }

    private static bool Contains(OcrBox b, double x, double y) => x >= b.X && x <= b.Right && y >= b.Y && y <= b.Bottom;
}
