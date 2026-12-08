using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Local_AI_Translate;

/// <summary>Ein Farbschema. AccentDark ist die Fläche für Hervorgehobenes (Hauptknopf, aktiver Reiter, Auswahl).</summary>
internal sealed record ColorScheme(
    bool IsDark, Color Background, Color Surface, Color Border, Color Text, Color Dimmed,
    Color Accent, Color AccentDark, Color AccentHover, Color Red, Color Yellow, Color Green)
{
    public Color[] All => new[] { Background, Surface, Border, Text, Dimmed, Accent, AccentDark, AccentHover, Red, Yellow, Green };
}

/// <summary>
/// Farben für Hell und Dunkel (wie Local AI Manager und Chat); die Akzentfarben kommen aus der gemeinsamen Einstellung
/// <see cref="Appearance"/> (Farbsatz oder „Wie Windows“). Alle Fenster lesen die Farben über diese Klasse;
/// <see cref="Recolor"/> färbt offene Fenster beim Wechsel um.
/// </summary>
internal static class Palette
{
    /// <summary>Schema für Hell oder Dunkel mit dem eingestellten Akzent. Statusfarben (Rot, Gelb, Grün) bleiben fest.</summary>
    private static ColorScheme Scheme(bool dark)
    {
        AccentColors a = Appearance.AccentFor(dark);
        static Color C(Rgb c) => Color.FromArgb(c.R, c.G, c.B);
        return dark
            ? new(true,
                Background: Color.FromArgb(0x1C, 0x1A, 0x22), Surface: Color.FromArgb(0x26, 0x23, 0x2E), Border: Color.FromArgb(0x3A, 0x35, 0x45),
                Text: Color.FromArgb(0xE8, 0xE6, 0xED), Dimmed: Color.FromArgb(0x9A, 0x95, 0xA6), Accent: C(a.Accent),
                AccentDark: C(a.AccentDark), AccentHover: C(a.AccentHover),
                Red: Color.FromArgb(0xE5, 0x53, 0x4B), Yellow: Color.FromArgb(0xE8, 0xC1, 0x3E), Green: Color.FromArgb(0x3F, 0xC3, 0x80))
            : new(false,
                Background: Color.FromArgb(0xF7, 0xF6, 0xFA), Surface: Color.FromArgb(0xFF, 0xFF, 0xFF), Border: Color.FromArgb(0xD6, 0xD2, 0xDE),
                Text: Color.FromArgb(0x1E, 0x1B, 0x24), Dimmed: Color.FromArgb(0x6B, 0x65, 0x77), Accent: C(a.Accent),
                AccentDark: C(a.AccentDark), AccentHover: C(a.AccentHover),
                Red: Color.FromArgb(0xC6, 0x2F, 0x28), Yellow: Color.FromArgb(0x8A, 0x61, 0x00), Green: Color.FromArgb(0x1E, 0x8A, 0x4C));
    }

    public static ColorScheme Current { get; private set; } = Scheme(true);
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
        if (control is TextBoxBase { Multiline: true } or PageStrip) Dwm.ThemedScrollBars(control);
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
    /// <summary>Programm-Icon aus der exe (ApplicationIcon = Manager\Local_AI.ico).</summary>
    public static Icon App()
    {
        try
        {
            if (Environment.ProcessPath is string p && Icon.ExtractAssociatedIcon(p) is Icon i) return i;
        }
        catch { }
        return SystemIcons.Application;
    }
}

/// <summary>Kontextmenü in den Farben der <see cref="Palette"/> (hell oder dunkel).</summary>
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
        Skin.FillFrame(e.Graphics, r, Skin.ControlRadius(e.ToolStrip!), Palette.Surface, Palette.AccentDark, Color.Empty);
    }

    /// <summary>Rahmen: bei „Rund“ zeichnet ihn Windows (mit runden Ecken), bei „Eckig“ hier.</summary>
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        if (e.ToolStrip is ToolStripDropDown && Appearance.Shape == AppShape.Round && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        base.OnRenderToolStripBorder(e);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Palette.Text : Palette.Dimmed;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        Rectangle r = e.ImageRectangle;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Palette.Accent, Math.Max(2f, r.Height / 8f));
        e.Graphics.DrawLines(pen, new[]
        {
            new PointF(r.Left + r.Width * 0.2f, r.Top + r.Height * 0.55f),
            new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.76f),
            new PointF(r.Left + r.Width * 0.82f, r.Top + r.Height * 0.28f),
        });
    }
}

internal sealed class MenuColorTable : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground => Palette.Surface;
    public override Color ImageMarginGradientBegin => Palette.Surface;
    public override Color ImageMarginGradientMiddle => Palette.Surface;
    public override Color ImageMarginGradientEnd => Palette.Surface;
    public override Color MenuBorder => Palette.Border;
    public override Color MenuItemBorder => Palette.AccentDark;
    public override Color MenuItemSelected => Palette.AccentDark;
    public override Color MenuItemSelectedGradientBegin => Palette.AccentDark;
    public override Color MenuItemSelectedGradientEnd => Palette.AccentDark;
    public override Color MenuItemPressedGradientBegin => Palette.AccentDark;
    public override Color MenuItemPressedGradientEnd => Palette.AccentDark;
    public override Color SeparatorDark => Palette.Border;
    public override Color SeparatorLight => Palette.Border;
    public override Color CheckBackground => Color.Transparent;
    public override Color CheckSelectedBackground => Color.Transparent;
    public override Color CheckPressedBackground => Color.Transparent;
}

/// <summary>Text an ein Textfeld anhängen, ohne dass es nach unten springt, wenn der Nutzer hochgescrollt hat.</summary>
internal static class TextFields
{
    private const int EM_GETFIRSTVISIBLELINE = 0xCE, EM_LINESCROLL = 0xB6, WM_SETREDRAW = 0x0B, SB_VERT = 1, SIF_ALL = 0x17;

    public static void Append(TextBox t, string s)
    {
        s = s.Replace("\r\n", "\n").Replace("\n", "\r\n");
        if (!t.IsHandleCreated || IsAtEnd(t)) { t.AppendText(s); return; }
        IntPtr h = t.Handle;
        int first = (int)Native.SendMessage(h, EM_GETFIRSTVISIBLELINE, 0, 0);
        int start = t.SelectionStart, length = t.SelectionLength;
        Native.SendMessage(h, WM_SETREDRAW, 0, 0);
        try
        {
            t.AppendText(s);
            t.Select(start, length);
            int now = (int)Native.SendMessage(h, EM_GETFIRSTVISIBLELINE, 0, 0);
            Native.SendMessage(h, EM_LINESCROLL, 0, first - now);
        }
        finally
        {
            Native.SendMessage(h, WM_SETREDRAW, 1, 0);
            t.Invalidate();
        }
    }

    /// <summary>Ist die letzte Zeile sichtbar (oder gibt es gar keine Bildlaufleiste)?</summary>
    private static bool IsAtEnd(TextBox t)
    {
        var si = new Native.SCROLLINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.SCROLLINFO>(), fMask = SIF_ALL };
        if (!Native.GetScrollInfo(t.Handle, SB_VERT, ref si) || si.nPage == 0) return true;
        return si.nPos + (int)si.nPage >= si.nMax;
    }
}

internal static class Dwm
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? app, string? idList);

    /// <summary>
    /// Titelleiste passend zur <see cref="Palette"/>: dunkel oder hell (dunkel ab Windows 10 20H1). Dazu die Fensterecken nach
    /// der Form (<see cref="Appearance.Shape"/>): „Eckig“ = eckig, „Rund“ = wie Windows 11 (ältere Windows-Fassungen ignorieren das).
    /// </summary>
    public static void TitleBar(IntPtr hwnd)
    {
        int on = Palette.IsDark ? 1 : 0;
        try { DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); } catch { }   // DWMWA_USE_IMMERSIVE_DARK_MODE
        // Fenster ohne Titelleiste (Popup) rundet Windows nicht von selbst: dort ausdrücklich rund, mit Rahmen in Akzentfarbe
        const int GWL_STYLE = -16, WS_CAPTION = 0x00C00000;
        bool popup = (GetWindowLong(hwnd, GWL_STYLE) & WS_CAPTION) != WS_CAPTION;
        bool square = Appearance.Shape == AppShape.Square;
        int corners = square ? 1 : popup ? 2 : 0;   // DWMWCP_DONOTROUND, DWMWCP_ROUND bzw. DWMWCP_DEFAULT
        try { DwmSetWindowAttribute(hwnd, 33, ref corners, sizeof(int)); } catch { }   // DWMWA_WINDOW_CORNER_PREFERENCE
        if (!popup) return;
        int color = square ? unchecked((int)0xFFFFFFFE) : ColorTranslator.ToWin32(Palette.Accent);   // DWMWA_COLOR_NONE: Rahmen zeichnet das Fenster
        try { DwmSetWindowAttribute(hwnd, 34, ref color, sizeof(int)); } catch { }   // DWMWA_BORDER_COLOR
    }

    /// <summary>Zeichnet Windows den Rahmen eines Fensters ohne Titelleiste (Windows 11, Form „Rund“)?</summary>
    public static bool DrawsPopupBorder => Appearance.Shape == AppShape.Round && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    /// <summary>Bildlaufleisten eines Fensters (Textfeld, Seitenansicht) passend zur <see cref="Palette"/> (auch nachträglich
    /// beim Wechsel). Wirkt nur auf die Leisten des Fensters selbst, nicht auf eigenständige ScrollBar-Steuerelemente.</summary>
    public static void ThemedScrollBars(Control c)
    {
        void Apply() { try { SetWindowTheme(c.Handle, Palette.IsDark ? "DarkMode_Explorer" : "Explorer", null); } catch { } }
        if (c.IsHandleCreated) Apply();
        else c.HandleCreated += (_, _) => Apply();
    }
}
