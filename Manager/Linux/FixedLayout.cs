using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Local_AI_Manager;

/// <summary>
/// Bausteine für Fenster mit festem Raster (Modelle, ComfyUI): Steuerelemente auf festen Koordinaten, Beschriftungen, Felder,
/// Knöpfe in den Farben der Windows-Fassung, Chips und selbst gezeichnete Listeneinträge.
/// </summary>
internal static class Fixed
{
    public static T At<T>(Panel parent, T c, double x, double y, double w = 0, double h = 0) where T : Control
    {
        Canvas.SetLeft(c, x);
        Canvas.SetTop(c, y);
        if (w > 0) c.Width = w;
        if (h > 0) c.Height = h;
        parent.Children.Add(c);
        return c;
    }

    public static T At<T>(Card card, T c, double x, double y, double w = 0, double h = 0) where T : Control => At(card.Inner, c, x, y, w, h);

    public static void Move(Control c, double x, double? w = null)
    {
        Canvas.SetLeft(c, x);
        if (w is double width) c.Width = Math.Max(0, width);
    }

    public static TextBlock Label(string text = "", string color = K.Text, double? size = null, bool bold = false, bool trim = false)
    {
        var t = new TextBlock { Text = text, TextWrapping = trim ? TextWrapping.NoWrap : TextWrapping.Wrap };
        if (trim) t.TextTrimming = TextTrimming.CharacterEllipsis;
        if (size is double s) t.FontSize = s;
        if (bold) t.FontWeight = FontWeight.SemiBold;
        return t.Fg(color);
    }

    public static void Tip(Control c, string? tip) => ToolTip.SetTip(c, string.IsNullOrEmpty(tip) ? null : tip);

    /// <summary>Beschriftung links vom Feld (senkrecht mittig zu einem 32 px hohen Feld in Zeile y).</summary>
    public static TextBlock Caption(Panel parent, string text, double x, double y, string? tip = null)
    {
        TextBlock l = At(parent, Label(text, K.Dimmed), x, y + 7);
        Tip(l, tip);
        return l;
    }

    /// <summary>Kurzer Hinweis hinter einem Feld, feste Breite, zu lange Texte enden mit „…“ (ganz im Tooltip).</summary>
    public static TextBlock Hint(Panel parent, string text, double x, double y, double w)
    {
        TextBlock l = Label(text, K.Dimmed, trim: true);
        l.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) Tip(l, l.Text); };
        Tip(l, text);
        return At(parent, l, x, y + 7, w, 20);
    }

    public static TextBlock CardTitle(Card parent, string text) =>
        At(parent, Label(text, K.Accent, 15, bold: true), 14, 10);

    public static TextBlock SectionLabel(string text) => Label(text, K.Accent, 15, bold: true);

    public static TextBox Input(string hint, double width = 0)
    {
        var t = new TextBox { PlaceholderText = hint, MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        if (width > 0) t.Width = width;
        return t;
    }

    /// <summary>
    /// Bei jeder Textänderung sofort melden. TextBox.TextChanged kommt erst später über den Dispatcher – dann ist ein
    /// „wird gerade befüllt“-Schalter schon wieder aus und das Befüllen sähe wie eine Änderung aus.
    /// </summary>
    public static void OnText(this TextBox t, Action changed) =>
        t.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) changed(); };

    /// <summary>
    /// Text für Knöpfe, Links und Häkchen: „_“ verdoppeln. Avalonia nimmt sonst den Buchstaben nach „_“ als Tastenkürzel
    /// und zeigt den Unterstrich nicht (animation_sticker → animationsticker).
    /// </summary>
    public static string NoKeys(string text) => text.Replace("_", "__");

    /// <summary>Liste nach oben zurücksetzen (sonst bleibt beim Neufüllen die alte Bildlaufposition samt Lücke stehen).</summary>
    public static void ResetScroll(ListBox l)
    {
        if (l.FindDescendantOfType<ScrollViewer>() is ScrollViewer v) v.Offset = default;
    }

    public static ComboBox Dropdown(double width, params string[] entries)
    {
        var c = new ComboBox { MinHeight = 32, Height = 32 };
        if (width > 0) c.Width = width;
        foreach (string e in entries) c.Items.Add(e);
        if (entries.Length > 0) c.SelectedIndex = 0;
        return c;
    }

    /// <summary>Kontext: Auswahl mit eigenen Werten (z. B. 40k).</summary>
    public static ComboBox EditableDropdown(double width) => new() { IsEditable = true, Width = width, MinHeight = 32, Height = 32 };

    /// <summary>Zahlenfeld (ohne Pfeilknöpfe: Pfeiltasten und Mausrad), so hoch wie Knöpfe.</summary>
    public static NumericUpDown Number(int min, int max) => new()
    {
        Minimum = min, Maximum = max, Increment = 1, Value = min, FormatString = "0", ShowButtonSpinner = false,
        ParsingNumberStyle = System.Globalization.NumberStyles.Integer, MinHeight = 32, Height = 32,
        VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Right,
    };

    public static int Val(NumericUpDown n) => (int)(n.Value ?? 0);

    public static int Max(NumericUpDown n) => (int)n.Maximum;

    /// <summary>Knopf in den Farben der Windows-Fassung: Surface (normal), AccentDark (Hauptaktion) oder Red (Entfernen).</summary>
    public static Button MakeButton(string text, string color = K.Surface)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 3), VerticalContentAlignment = VerticalAlignment.Center };
        if (color == K.AccentDark) b.Classes.Add("accent");
        if (color == K.Red)
        {
            b.Bg(K.Red);
            b.Foreground = Brushes.White;
        }
        return b;
    }

    public static string ButtonText(Button b) => b.Content as string ?? "";

    public static Border Chip(string text, string color, string? tip = null)
    {
        var chip = new Border
        {
            CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 6, 6),
            Child = Label(text, color, trim: true),
        }.Bg(K.Surface);
        Tip(chip, tip);
        return chip;
    }

    /// <summary>Auswahlfeld so breit wie sein längster Eintrag (höchstens max Pixel).</summary>
    public static void FitWidth(ComboBox c, int max)
    {
        double w = 0;
        foreach (object? o in c.Items) w = Math.Max(w, Draw.Width(o?.ToString() ?? ""));
        c.Width = Math.Min(max, Math.Max(70, w + 48));
    }

    public static string Gb(long b) => $"{b / 1073741824.0:0.0} GB";

    public static void Open(string url) => Shell.Open(url);

    /// <summary>Einträge einer Liste, die selbst gezeichnet werden; Tag = Datenobjekt.</summary>
    public static ListBoxItem Row(object tag, double height, Action<DrawingContext, Rect> draw, bool enabled = true) => new()
    {
        Tag = tag, Content = new DrawnRow(height, draw), Padding = new Thickness(0), MinHeight = 0, IsEnabled = enabled,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };

    public static object? Selected(ListBox l) => (l.SelectedItem as ListBoxItem)?.Tag;

    public static IEnumerable<object?> Tags(ListBox l) => l.Items.OfType<ListBoxItem>().Select(i => i.Tag);

    public static void Select(ListBox l, object? tag)
    {
        int i = Tags(l).ToList().IndexOf(tag);
        l.SelectedIndex = i;
        if (i >= 0) l.ScrollIntoView(i);
    }

    public static void Redraw(ListBox l)
    {
        foreach (ListBoxItem i in l.Items.OfType<ListBoxItem>()) (i.Content as Control)?.InvalidateVisual();
    }

    /// <summary>
    /// Liste ohne Virtualisierung: Überschriften und Einträge sind verschieden hoch, die virtualisierende Ablage schätzt dann
    /// beim Neufüllen falsch und lässt oben eine Lücke. Die Listen hier haben höchstens einige hundert Einträge.
    /// </summary>
    public static ListBox List() => new ListBox
    {
        BorderThickness = new Thickness(0),
        ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new StackPanel()),
    }.Bg(K.Surface);

    /// <summary>Listeneintrag mit zwei Zeilen und kurzem Wert rechts; entry = Farbe des Punkts links (null = keiner).</summary>
    public static void DrawEntry(DrawingContext g, Rect r, string line1, string line2, string right, string rightColor, string? entry)
    {
        const double x = 14;
        if (entry != null) g.DrawEllipse(Ui.Brush(entry), null, new Point(7, 14), 3, 3);
        double rightWidth = right.Length > 0 ? Draw.Width(right, Draw.Small) + 10 : 0;
        Draw.Text(g, line1, new Rect(x, 6, r.Width - x - rightWidth - 6, 22), K.Text, bold: true);
        Draw.Text(g, line2, new Rect(x, 27, r.Width - x - 10, 20), K.Dimmed, Draw.Small);
        if (right.Length > 0)
            Draw.Text(g, right, new Rect(r.Width - rightWidth - 6, 8, rightWidth, 20), rightColor, Draw.Small, right: true);
    }

    /// <summary>Gruppenüberschrift in einer Liste.</summary>
    public static void DrawHeader(DrawingContext g, Rect r, string text) =>
        Draw.Text(g, text, new Rect(10, 12, r.Width - 20, 20), K.Accent, Draw.Small);
}
