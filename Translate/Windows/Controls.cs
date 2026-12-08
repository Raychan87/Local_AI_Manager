namespace Local_AI_Translate;

/// <summary>Einheitliche Bedienelemente: gleiche Schrift, gleiche Höhe, gleiche Farben in allen Fenstern.</summary>
internal static class Ui
{
    public static readonly Font BaseFont = new("Segoe UI", 10f);
    public static readonly Font TextFont = new("Segoe UI", 11f);
    public static readonly Font TitleFont = new("Segoe UI Semibold", 14f);
    public static readonly Font SectionFont = new("Segoe UI Semibold", 11.5f);

    /// <summary>Pixel bei 96 dpi → Pixel auf dem Bildschirm des Elements.</summary>
    public static int S(Control c, int px) => (int)Math.Round(px * c.DeviceDpi / 96f);

    /// <summary>Einheitliche Höhe für Knöpfe, Auswahlfelder und Beschriftungen einer Zeile.</summary>
    public static int RowHeight(Control c) => S(c, 32);

    public static Button NewButton(string text, bool primary = false)
    {
        var b = new Button
        {
            Text = text, Font = BaseFont, AutoSize = false, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleCenter,
            BackColor = primary ? Palette.AccentDark : Palette.Surface, ForeColor = Palette.Text, Cursor = Cursors.Hand,
            UseMnemonic = false, Padding = Padding.Empty, Margin = Padding.Empty,
        };
        b.FlatAppearance.BorderColor = primary ? Palette.Accent : Palette.Border;
        b.FlatAppearance.MouseOverBackColor = primary ? Palette.AccentHover : Palette.Border;
        b.EnabledChanged += (_, _) => b.ForeColor = b.Enabled ? Palette.Text : Palette.Dimmed;
        return b;
    }

    /// <summary>Breite eines Knopfs passend zum Text.</summary>
    public static int ButtonWidth(Button b) => TextRenderer.MeasureText(b.Text, b.Font).Width + S(b, 28);

    public static ThemedComboBox NewCombo(params object[] items)
    {
        var c = new ThemedComboBox { Font = BaseFont };
        c.Items.AddRange(items);
        if (items.Length > 0) c.SelectedIndex = 0;
        return c;
    }

    /// <summary>Einzeilige Beschriftung mit fester Höhe: senkrecht mittig, zu lang → „…“.</summary>
    public static Label RowLabel(string text, Color? color = null, ContentAlignment alignment = ContentAlignment.MiddleLeft) => new()
    {
        Text = text, Font = BaseFont, AutoSize = false, AutoEllipsis = true, TextAlign = alignment,
        ForeColor = color ?? Palette.Text, BackColor = Color.Transparent, Margin = Padding.Empty, UseMnemonic = false,
    };

    /// <summary>Beschriftung mit eigener Breite (für Tabellen und Reihen).</summary>
    public static Label TextLabel(string text, Color? color = null) => new()
    {
        Text = text, Font = BaseFont, AutoSize = true, ForeColor = color ?? Palette.Text, BackColor = Color.Transparent, UseMnemonic = false,
    };

    /// <summary>Einzeiliges Textfeld, so hoch wie Knöpfe (32 px); Rahmen rund oder eckig zeichnet <see cref="Skin"/>.</summary>
    public static TextBox NewInput(string placeholder = "")
    {
        var t = new TextBox
        {
            PlaceholderText = placeholder, Font = BaseFont, BackColor = Palette.Surface, ForeColor = Palette.Text, BorderStyle = BorderStyle.FixedSingle,
            AutoSize = false,
        };
        t.Height = RowHeight(t);
        return t;
    }

    public static CheckBox NewCheckBox(string text) => new()
    {
        Text = text, Font = BaseFont, AutoSize = true, ForeColor = Palette.Text, FlatStyle = FlatStyle.Flat, Margin = Padding.Empty, UseMnemonic = false,
    };

    /// <summary>Zahlenfeld (ohne Pfeilknöpfe: Pfeiltasten und Mausrad), so hoch wie Knöpfe.</summary>
    public static NumberBox NewNumber(int min, int max, int value)
    {
        var n = new NumberBox { Font = BaseFont, AutoSize = false, Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max) };
        n.Height = RowHeight(n);
        return n;
    }
}

/// <summary>
/// Mehrzeiliges Textfeld mit Innenabstand und Rahmen (lila bei Fokus). Eingabe und Übersetzung nutzen dieselbe
/// Klasse – damit sehen beide Seiten exakt gleich aus.
/// </summary>
internal sealed class TextFrame : Panel
{
    public TextBox Box { get; }

    public TextFrame(bool readOnly)
    {
        BackColor = Palette.Surface;
        DoubleBuffered = true;
        Box = new TextBox
        {
            Multiline = true, ScrollBars = ScrollBars.Vertical, WordWrap = true, AcceptsReturn = true, AcceptsTab = false,
            ReadOnly = readOnly, BorderStyle = BorderStyle.None, Font = Ui.TextFont, Dock = DockStyle.Fill,
        };
        // Farben nach ReadOnly setzen (ReadOnly würde sonst den grauen Systemhintergrund nehmen)
        Box.BackColor = Palette.Surface;
        Box.ForeColor = Palette.Text;
        Dwm.ThemedScrollBars(Box);
        Box.GotFocus += (_, _) => Invalidate();
        Box.LostFocus += (_, _) => Invalidate();
        // Bildlaufleiste nur, wenn der Text nicht hineinpasst
        Box.ScrollBars = ScrollBars.None;
        Box.TextChanged += (_, _) => UpdateScrollBar();
        Box.SizeChanged += (_, _) => UpdateScrollBar();
        Box.FontChanged += (_, _) => UpdateScrollBar();
        Box.HandleCreated += (_, _) => UpdateScrollBar();
        Controls.Add(Box);
        Padding = new Padding(Ui.S(this, 10), Ui.S(this, 8), Ui.S(this, 2), Ui.S(this, 8));
        Click += (_, _) => Box.Focus();
    }

    protected override void OnPaintBackground(PaintEventArgs e) =>
        Skin.FillFrame(e.Graphics, ClientRectangle, Skin.SurfaceRadius(this), Skin.BackOf(Parent), Palette.Surface,
            Box.Focused ? Palette.Accent : Palette.Border);

    /// <summary>
    /// Bildlaufleiste ein, sobald mehr Zeilen da sind als sichtbar, sonst aus. Stabil: Mit Leiste wird der Text schmaler und
    /// hat eher mehr Zeilen – einmal nötig, bleibt sie nötig, bis wirklich genug Platz ist.
    /// </summary>
    private void UpdateScrollBar()
    {
        if (!Box.IsHandleCreated || updatingBars) return;
        const int EM_GETLINECOUNT = 0xBA, EM_GETFIRSTVISIBLELINE = 0xCE;
        int lines = (int)Native.SendMessage(Box.Handle, EM_GETLINECOUNT, 0, 0);
        int first = (int)Native.SendMessage(Box.Handle, EM_GETFIRSTVISIBLELINE, 0, 0);
        int visible = Math.Max(1, Box.ClientSize.Height / Math.Max(1, Box.Font.Height));
        bool need = first > 0 || lines > visible;
        var wanted = need ? ScrollBars.Vertical : ScrollBars.None;
        if (Box.ScrollBars == wanted) return;
        updatingBars = true;
        Box.ScrollBars = wanted;   // erzeugt das Fenster nicht neu, ändert nur den Stil
        Dwm.ThemedScrollBars(Box);
        updatingBars = false;
    }

    private bool updatingBars;
}

/// <summary>
/// Hinweisleiste über dem Inhalt (z. B. „Japanisch ist für Windows-OCR nicht installiert“): vollständiger Text mit gelbem
/// Rand, ein Knopf für die Abhilfe und ✕ zum Schließen. Die Höhe richtet sich nach dem umbrochenen Text (<see cref="HeightFor"/>).
/// </summary>
internal sealed class HintBar : Panel
{
    private readonly Label message;
    private readonly Button close;

    public HintBar()
    {
        BackColor = Palette.Surface;
        DoubleBuffered = true;
        Visible = false;
        message = new Label { AutoSize = false, Font = Ui.BaseFont, ForeColor = Palette.Text, BackColor = Color.Transparent, UseMnemonic = false };
        Action = Ui.NewButton("");
        close = Ui.NewButton("✕");
        close.Click += (_, _) => Visible = false;
        Controls.AddRange(new Control[] { message, Action, close });
        Resize += (_, _) => Arrange();
    }

    /// <summary>Knopf für die Abhilfe (z. B. „Spracheinstellungen öffnen“).</summary>
    public Button Action { get; }

    public void ShowHint(string text, string action)
    {
        message.Text = "⚠  " + text;
        Action.Text = action;
        Visible = true;
        Arrange();
    }

    /// <summary>Höhe bei dieser Breite: so viel, dass der ganze Text umbrochen hineinpasst.</summary>
    public int HeightFor(int width)
    {
        int textHeight = TextRenderer.MeasureText(message.Text, message.Font, new Size(Math.Max(50, TextWidth(width)), int.MaxValue),
            TextFormatFlags.WordBreak).Height;
        return Math.Max(Ui.RowHeight(this), textHeight) + 2 * S(10);
    }

    private int TextWidth(int width) => width - S(16) - S(10) - Ui.ButtonWidth(Action) - S(8) - S(36) - S(10);

    private void Arrange()
    {
        int p = S(10), h = Ui.RowHeight(this), cw = S(36), aw = Ui.ButtonWidth(Action);
        close.SetBounds(Width - p - cw, (Height - h) / 2, cw, h);
        Action.SetBounds(close.Left - S(8) - aw, (Height - h) / 2, aw, h);
        message.SetBounds(S(16), p, Math.Max(50, TextWidth(Width)), Height - 2 * p);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        int radius = Skin.SurfaceRadius(this);
        Skin.FillFrame(g, ClientRectangle, radius, Skin.BackOf(Parent), Palette.Surface, Palette.Yellow);
        // gelber Streifen links, innerhalb der Rundung
        using var path = Skin.RoundedRect(new RectangleF(0, 0, Width, Height), radius);
        g.SetClip(path);
        using var brush = new SolidBrush(Palette.Yellow);
        g.FillRectangle(brush, 0, 0, S(4), Height);
        g.ResetClip();
    }

    private int S(int px) => Ui.S(this, px);
}
