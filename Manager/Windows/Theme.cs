using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Local_AI_Manager;

/// <summary>Ein Farbschema. AccentDark ist die Fläche für Hervorgehobenes (Hauptknopf, aktiver Reiter, Auswahl).</summary>
internal sealed record ColorScheme(
    bool IsDark, Color Background, Color Surface, Color Border, Color Text, Color Dimmed,
    Color Accent, Color AccentDark, Color AccentHover, Color Red, Color Yellow, Color Green, Color Blue)
{
    public Color[] All => new[] { Background, Surface, Border, Text, Dimmed, Accent, AccentDark, AccentHover, Red, Yellow, Green, Blue };
}

/// <summary>
/// Farben für Hell und Dunkel (gleiche Werte wie Translate und Chat); die Akzentfarben kommen aus der gemeinsamen
/// Einstellung <see cref="Appearance"/> (Farbsatz oder „Wie Windows“). Alle Fenster lesen die Farben über diese Klasse;
/// <see cref="Recolor"/> färbt offene Fenster beim Wechsel um.
/// </summary>
internal static class ThemeColors
{
    /// <summary>Grundschema Dunkel mit Lila; daraus die festen Farben der Tray-LED.</summary>
    private static readonly ColorScheme DarkScheme = new(true,
        Background: Color.FromArgb(0x1C, 0x1A, 0x22), Surface: Color.FromArgb(0x26, 0x23, 0x2E), Border: Color.FromArgb(0x3A, 0x35, 0x45),
        Text: Color.FromArgb(0xE8, 0xE6, 0xED), Dimmed: Color.FromArgb(0x9A, 0x95, 0xA6), Accent: Color.FromArgb(0xA6, 0x6B, 0xFF),
        AccentDark: Color.FromArgb(0x4A, 0x33, 0x75), AccentHover: Color.FromArgb(0x5A, 0x40, 0x8C),
        Red: Color.FromArgb(0xE5, 0x53, 0x4B), Yellow: Color.FromArgb(0xE8, 0xC1, 0x3E), Green: Color.FromArgb(0x3F, 0xC3, 0x80),
        Blue: Color.FromArgb(0x4B, 0x9B, 0xFF));

    private static readonly ColorScheme LightScheme = new(false,
        Background: Color.FromArgb(0xF7, 0xF6, 0xFA), Surface: Color.FromArgb(0xFF, 0xFF, 0xFF), Border: Color.FromArgb(0xD6, 0xD2, 0xDE),
        Text: Color.FromArgb(0x1E, 0x1B, 0x24), Dimmed: Color.FromArgb(0x6B, 0x65, 0x77), Accent: Color.FromArgb(0x7B, 0x3F, 0xE4),
        AccentDark: Color.FromArgb(0xE9, 0xDF, 0xFC), AccentHover: Color.FromArgb(0xDC, 0xCB, 0xFA),
        Red: Color.FromArgb(0xC6, 0x2F, 0x28), Yellow: Color.FromArgb(0x8A, 0x61, 0x00), Green: Color.FromArgb(0x1E, 0x8A, 0x4C),
        Blue: Color.FromArgb(0x2F, 0x6F, 0xD6));

    /// <summary>Schema für Hell oder Dunkel mit dem eingestellten Akzent. Statusfarben (Rot, Gelb, Grün, Blau) bleiben fest.</summary>
    private static ColorScheme Scheme(bool dark)
    {
        AccentColors a = Appearance.AccentFor(dark);
        static Color C(Rgb c) => Color.FromArgb(c.R, c.G, c.B);
        return (dark ? DarkScheme : LightScheme) with { Accent = C(a.Accent), AccentDark = C(a.AccentDark), AccentHover = C(a.AccentHover) };
    }

    public static ColorScheme Current { get; private set; } = DarkScheme;
    public static bool IsDark => Current.IsDark;

    public static Color Background => Current.Background;
    public static Color Surface => Current.Surface;
    public static Color Border => Current.Border;
    public static Color Text => Current.Text;
    public static Color Dimmed => Current.Dimmed;
    public static Color Accent => Current.Accent;
    public static Color AccentDark => Current.AccentDark;
    public static Color AccentHover => Current.AccentHover;
    public static Color Red => Current.Red;
    public static Color Yellow => Current.Yellow;
    public static Color Green => Current.Green;
    public static Color Blue => Current.Blue;
    /// <summary>Festes Lila (Grund-Akzent) für Diagramme: Balken sehen bei jeder Akzentwahl gleich aus.</summary>
    public static Color Purple => IsDark ? DarkScheme.Accent : LightScheme.Accent;

    public static Color From(Led led) => led switch
    {
        Led.Red => Red,
        Led.Yellow => Yellow,
        Led.Blue => Blue,
        _ => Green,
    };

    /// <summary>LED im Tray-Symbol: immer die kräftigen Farben (die Taskleiste folgt nicht dem Design des Managers).</summary>
    public static Color TrayLed(Led led) => led switch
    {
        Led.Red => DarkScheme.Red,
        Led.Yellow => DarkScheme.Yellow,
        Led.Blue => DarkScheme.Blue,
        _ => DarkScheme.Green,
    };

    /// <summary>
    /// Schema nach der gemeinsamen Einstellung (<see cref="Appearance"/>: Design und Akzent) wählen. true = es hat sich geändert
    /// (offene Fenster dann mit <see cref="Recolor"/> umfärben).
    /// </summary>
    public static bool Use()
    {
        bool dark = Appearance.Theme switch { AppTheme.Light => false, AppTheme.Dark => true, _ => !SystemUsesLightTheme() };
        ColorScheme next = Scheme(dark);
        if (next == Current) return false;
        Current = next;
        return true;
    }

    /// <summary>Windows-Einstellung „Standard-App-Modus“ (Hell/Dunkel).</summary>
    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Färbt ein Fenster (oder Menü) samt allen Unterelementen von einem Schema ins andere um: Jede Farbe, die einer Farbe
    /// des alten Schemas entspricht, wird durch die gleichnamige des neuen ersetzt. Selbst gezeichnete Teile lesen die
    /// Farben beim Zeichnen und werden nur neu gezeichnet.
    /// </summary>
    public static void Recolor(Control control, ColorScheme from, ColorScheme to)
    {
        Color Map(Color c)
        {
            if (c.IsEmpty || c.A == 0) return c;
            int i = Array.FindIndex(from.All, x => x.ToArgb() == c.ToArgb());
            return i < 0 ? c : to.All[i];
        }

        Color back = Map(control.BackColor), fore = Map(control.ForeColor);
        if (back != control.BackColor) control.BackColor = back;
        if (fore != control.ForeColor) control.ForeColor = fore;
        if (control is ButtonBase { FlatStyle: FlatStyle.Flat } b)
        {
            b.FlatAppearance.BorderColor = Map(b.FlatAppearance.BorderColor);
            b.FlatAppearance.MouseOverBackColor = Map(b.FlatAppearance.MouseOverBackColor);
        }
        if (control is LinkLabel link)
        {
            link.LinkColor = Map(link.LinkColor);
            link.ActiveLinkColor = Map(link.ActiveLinkColor);
        }
        if (control is ListBox or TextBoxBase { Multiline: true }) Dwm.ThemedScrollBars(control);
        if (control is ToolStrip strip)
            foreach (ToolStripItem item in strip.Items)
                if (Map(item.ForeColor) is var itemFore && itemFore != item.ForeColor) item.ForeColor = itemFore;
        if (control is Form form && form.IsHandleCreated) Dwm.TitleBar(form.Handle);

        foreach (Control child in control.Controls) Recolor(child, from, to);
        control.Invalidate();
    }
}

internal static class Icons
{
    public static Icon Base()
    {
        try
        {
            string p = Path.Combine(Paths.Manager, "Local_AI.ico");
            if (File.Exists(p)) return new Icon(p, 32, 32);
        }
        catch { }
        try
        {
            Icon? i = Icon.ExtractAssociatedIcon(Paths.ExePath);
            if (i != null) return i;
        }
        catch { }
        return SystemIcons.Application;
    }

    /// <summary>Programm-Icon mit LED unten rechts.</summary>
    public static Icon WithLed(Icon basis, Color led)
    {
        const int n = 32;
        using var bmp = new Bitmap(n, n, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);
            g.DrawIcon(basis, new Rectangle(0, 0, n, n));

            var outer = new RectangleF(n - 17, n - 17, 16, 16);
            using (var margin = new SolidBrush(Color.FromArgb(255, 16, 14, 20)))
                g.FillEllipse(margin, outer);
            RectangleF inner = RectangleF.Inflate(outer, -2.5f, -2.5f);
            using var path = new GraphicsPath();
            path.AddEllipse(inner);
            using var history = new PathGradientBrush(path)
            {
                CenterColor = ControlPaint.Light(led, 0.8f),
                SurroundColors = new[] { led },
                CenterPoint = new PointF(inner.X + inner.Width * 0.38f, inner.Y + inner.Height * 0.32f),
            };
            g.FillEllipse(history, inner);
        }
        return Icon.FromHandle(bmp.GetHicon());   // Handle bleibt bis Programmende gültig (nur 4 Icons)
    }
}

/// <summary>Kontextmenü in den Farben von <see cref="ThemeColors"/> (hell oder dunkel).</summary>
internal sealed class MenuRenderer : ToolStripProfessionalRenderer
{
    public MenuRenderer() : base(new MenuColorTable()) { RoundedEdges = false; }

    /// <summary>Aufklappmenüs: Ecken und Rahmen über DWM (rund oder eckig nach der Form).</summary>
    protected override void Initialize(ToolStrip toolStrip)
    {
        base.Initialize(toolStrip);
        if (toolStrip is ToolStripDropDown menu) Skin.Menu(menu);
    }

    /// <summary>Gewählter Eintrag: abgesetzte Markierung, rund oder eckig wie in Listen.</summary>
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        var r = new Rectangle(Skin.Scale(e.ToolStrip!, 4), 1, e.Item.Width - Skin.Scale(e.ToolStrip!, 8), e.Item.Height - 2);
        Skin.FillFrame(e.Graphics, r, Skin.ControlRadius(e.ToolStrip!), ThemeColors.Surface, ThemeColors.AccentDark, Color.Empty);
    }

    /// <summary>Rahmen: bei „Rund“ zeichnet ihn Windows (mit runden Ecken), bei „Eckig“ hier.</summary>
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        if (e.ToolStrip is ToolStripDropDown && Appearance.Shape == AppShape.Round && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        base.OnRenderToolStripBorder(e);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? ThemeColors.Text : ThemeColors.Dimmed;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        Rectangle r = e.ImageRectangle;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(ThemeColors.Accent, Math.Max(2f, r.Height / 8f));
        e.Graphics.DrawLines(pen, new[]
        {
            new PointF(r.Left + r.Width * 0.2f, r.Top + r.Height * 0.55f),
            new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.76f),
            new PointF(r.Left + r.Width * 0.82f, r.Top + r.Height * 0.28f),
        });
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = ThemeColors.Text;
        base.OnRenderArrow(e);
    }
}

internal sealed class MenuColorTable : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground => ThemeColors.Surface;
    public override Color ImageMarginGradientBegin => ThemeColors.Surface;
    public override Color ImageMarginGradientMiddle => ThemeColors.Surface;
    public override Color ImageMarginGradientEnd => ThemeColors.Surface;
    public override Color MenuBorder => ThemeColors.Border;
    public override Color MenuItemBorder => ThemeColors.AccentDark;
    public override Color MenuItemSelected => ThemeColors.AccentDark;
    public override Color MenuItemSelectedGradientBegin => ThemeColors.AccentDark;
    public override Color MenuItemSelectedGradientEnd => ThemeColors.AccentDark;
    public override Color MenuItemPressedGradientBegin => ThemeColors.AccentDark;
    public override Color MenuItemPressedGradientEnd => ThemeColors.AccentDark;
    public override Color SeparatorDark => ThemeColors.Border;
    public override Color SeparatorLight => ThemeColors.Border;
    public override Color CheckBackground => Color.Transparent;
    public override Color CheckSelectedBackground => Color.Transparent;
    public override Color CheckPressedBackground => Color.Transparent;
}

internal static class Dwm
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? app, string? idList);

    /// <summary>Titelleiste passend zu <see cref="ThemeColors"/>: dunkel oder hell (dunkel ab Windows 10 20H1).</summary>
    public static void TitleBar(IntPtr hwnd)
    {
        int on = ThemeColors.IsDark ? 1 : 0;
        try { DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); } catch { }   // DWMWA_USE_IMMERSIVE_DARK_MODE
        // Fensterecken nach der Form: „Eckig“ = eckig, „Rund“ = wie Windows 11 (ältere Windows-Fassungen ignorieren das)
        int corners = Appearance.Shape == AppShape.Square ? 1 : 0;   // DWMWCP_DONOTROUND bzw. DWMWCP_DEFAULT
        try { DwmSetWindowAttribute(hwnd, 33, ref corners, sizeof(int)); } catch { }   // DWMWA_WINDOW_CORNER_PREFERENCE
    }

    /// <summary>Bildlaufleisten (Listen, mehrzeilige Textfelder) passend zu <see cref="ThemeColors"/>, auch nachträglich beim Wechsel.</summary>
    public static void ThemedScrollBars(Control c)
    {
        void Apply() { try { SetWindowTheme(c.Handle, ThemeColors.IsDark ? "DarkMode_Explorer" : "Explorer", null); } catch { } }
        if (c.IsHandleCreated) Apply();
        else c.HandleCreated += (_, _) => Apply();
    }
}
