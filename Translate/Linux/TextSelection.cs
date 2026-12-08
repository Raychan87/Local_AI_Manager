using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;

namespace Local_AI_Translate;

/// <summary>Farben aus dem Design (App.axaml: LkSurface, LkBorder, LkDimmed, LkAccent …) für selbst gezeichnete Ansichten.</summary>
internal static class Themed
{
    public static Color Get(Control control, string key, Color fallback)
    {
        if (control.TryFindResource(key, control.ActualThemeVariant, out object? value))
        {
            if (value is ISolidColorBrush brush) return brush.Color;
            if (value is Color color) return color;
        }
        return fallback;
    }

    public static IBrush Brush(Control control, string key, Color fallback) => new SolidColorBrush(Get(control, key, fallback));
}

/// <summary>
/// Markierung in einer Textebene (Bild oder Seite im Hauptfenster): Anfang (Anker) und Einfügemarke als Positionen
/// zwischen den Zeichen. Zeichnet die Markierung und liefert den markierten Text. Die Umrechnung Bild ↔ Bildschirm macht
/// die Ansicht.
/// </summary>
internal sealed class TextSelection
{
    private static readonly IBrush Highlight = new SolidColorBrush(Color.FromArgb(110, 51, 153, 255));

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
    public void Paint(DrawingContext g, Func<OcrBox, Rect> toScreen)
    {
        if (!HasSelection) return;
        for (int i = Start; i < End && i < Layer.Chars.Count; i++) g.FillRectangle(Highlight, toScreen(Layer.Chars[i].Box));
    }

    /// <summary>Markierten Text in die Zwischenablage; false = nichts markiert oder fehlgeschlagen.</summary>
    public async Task<bool> CopyAsync(Visual owner)
    {
        if (!HasSelection || TopLevel.GetTopLevel(owner)?.Clipboard is not { } clipboard) return false;
        try
        {
            await clipboard.SetTextAsync(Text);
            return true;
        }
        catch { return false; }
    }

    private static bool Contains(OcrBox b, double x, double y) => x >= b.X && x <= b.Right && y >= b.Y && y <= b.Bottom;
}
