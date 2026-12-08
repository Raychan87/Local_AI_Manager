using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Palette = Local_AI_Manager.ThemeColors;

namespace Local_AI_Manager;

// Gleicher Inhalt in Translate/Windows/Skin.cs und Manager/Windows/Skin.cs (dort mit „using Palette = ThemeColors;“) –
// Änderungen bitte in beiden Dateien machen.

/// <summary>
/// Form (Rund/Eckig, <see cref="Appearance.Shape"/>) und stimmige Farben für die Standard-Steuerelemente von WinForms:
/// <see cref="Apply"/> geht einmal durch ein Fenster (und später hinzugefügte Elemente) und zeichnet Knöpfe, Häkchenfelder,
/// einzeilige Textfelder, Listen und mehrzeilige Textfelder selbst; Bildlaufleisten werden hell bzw. dunkel. Die Farben
/// werden beim Zeichnen gelesen – ein Wechsel von Design, Form oder Akzent braucht nur ein Neuzeichnen
/// (<see cref="Refresh"/>). Design-Regeln: docs/todo/project.md („Einheitliches Design“).
/// </summary>
internal static class Skin
{
    // ================================================================ Maße und Zeichnen

    /// <summary>Pixel bei 96 dpi → Pixel auf dem Bildschirm des Elements.</summary>
    public static int Scale(Control c, int px) => (int)Math.Round(px * c.DeviceDpi / 96f);

    /// <summary>Radius der Bedienelemente (Knöpfe, Felder, Auswahl, Listeneinträge, Reiter, Chips) in Gerätepixeln.</summary>
    public static int ControlRadius(Control c) => Scale(c, Appearance.ControlRadius);

    /// <summary>Radius von Flächen (Listen, mehrzeilige Felder, Gruppen, Karten, Menüs) in Gerätepixeln.</summary>
    public static int SurfaceRadius(Control c) => Scale(c, Appearance.SurfaceRadius);

    /// <summary>Rechteck mit runden Ecken (Radius in Gerätepixeln; 0 = eckig).</summary>
    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { path.AddRectangle(r); return path; }
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Farbe hinter einem Element: die erste nicht durchsichtige Hintergrundfarbe von ihm selbst oder seinen Eltern.</summary>
    public static Color BackOf(Control? c)
    {
        for (; c != null; c = c.Parent)
            if (c.BackColor.A == 255) return c.BackColor;
        return Palette.Background;
    }

    /// <summary>
    /// Fläche mit 1-px-Rahmen in <paramref name="bounds"/>: außerhalb der Rundung <paramref name="back"/> (die Farbe dahinter),
    /// innen <paramref name="fill"/>. <paramref name="border"/> leer = ohne Rahmen.
    /// </summary>
    public static void FillFrame(Graphics g, Rectangle bounds, int radius, Color back, Color fill, Color border)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        SmoothingMode old = g.SmoothingMode;
        if (radius <= 0)
        {
            using (var f = new SolidBrush(fill)) g.FillRectangle(f, bounds);
            if (!border.IsEmpty)
                using (var p = new Pen(border)) g.DrawRectangle(p, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
            return;
        }
        using (var b = new SolidBrush(back)) g.FillRectangle(b, bounds);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool framed = !border.IsEmpty;
        RectangleF r = framed ? new RectangleF(bounds.X + 0.5f, bounds.Y + 0.5f, bounds.Width - 1, bounds.Height - 1) : bounds;
        using (var path = RoundedRect(r, radius))
        {
            using (var f = new SolidBrush(fill)) g.FillPath(f, path);
            if (framed)
                using (var p = new Pen(border)) g.DrawPath(p, path);
        }
        g.SmoothingMode = old;
    }

    /// <summary>
    /// Rahmen über bereits gezeichneten Inhalt legen (große Ansichten wie Seitenleiste und Bildansicht): Ecken außerhalb der
    /// Rundung in <paramref name="back"/>, dazu der 1-px-Rahmen.
    /// </summary>
    public static void FrameOver(Graphics g, Rectangle bounds, int radius, Color back, Color border)
    {
        SmoothingMode old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(bounds.X + 0.5f, bounds.Y + 0.5f, bounds.Width - 1, bounds.Height - 1);
        using var path = RoundedRect(r, radius);
        if (radius > 0)
        {
            using var outside = new Region(bounds);
            outside.Exclude(path);
            using var b = new SolidBrush(back);
            g.FillRegion(b, outside);
        }
        using (var p = new Pen(border)) g.DrawPath(p, path);
        g.SmoothingMode = old;
    }

    /// <summary>
    /// Hintergrund eines Listeneintrags (selbst gezeichnete Listen): Fläche in der Listenfarbe, gewählt mit abgesetzter
    /// Markierung in AccentDark (rund oder eckig, wie im Chat).
    /// </summary>
    public static void FillItem(Graphics g, Rectangle bounds, Control list, bool selected, Color? back = null)
    {
        using (var b = new SolidBrush(back ?? list.BackColor)) g.FillRectangle(b, bounds);
        if (!selected) return;
        var r = Rectangle.Inflate(bounds, -Scale(list, 4), -Scale(list, 1));
        FillFrame(g, r, ControlRadius(list), back ?? list.BackColor, Palette.AccentDark, Color.Empty);
    }

    // ================================================================ Anwenden

    private static readonly ConditionalWeakTable<Control, object> Done = new();

    /// <summary>
    /// Fenster (oder Teilbaum) gestalten; auch Elemente, die später hinzukommen. Mehrfaches Aufrufen schadet nicht.
    /// Elemente mit <c>Tag = Skin.Keep</c> bleiben, wie sie sind.
    /// </summary>
    public static void Apply(Control root)
    {
        if (ReferenceEquals(root.Tag, Keep) || Done.TryGetValue(root, out _)) return;
        Done.Add(root, Keep);
        switch (root)
        {
            case Button { FlatStyle: FlatStyle.Flat } b:
                SkinButton(b);
                break;
            case CheckBox { Appearance: System.Windows.Forms.Appearance.Normal } cb:
                SkinCheckBox(cb);
                break;
            case TextBox { Multiline: false, BorderStyle: not BorderStyle.None } t:
                _ = new FieldFrame(t, surface: false);
                break;
            case TextBox { Multiline: true, BorderStyle: not BorderStyle.None } t:
                _ = new FieldFrame(t, surface: true);
                break;
            case ListBox { BorderStyle: not BorderStyle.None } l:
                _ = new FieldFrame(l, surface: true);
                break;
            case ListBox l when l.BackColor != BackOf(l.Parent):
                _ = new FieldFrame(l, surface: true, border: false);   // abgesetzte Fläche: runde Ecken, ohne Linie
                break;
            case ListBox l:
                ThemedScrollBars(l);
                break;
            case TextBoxBase { Multiline: true } t:
                ThemedScrollBars(t);
                break;
            case DataGridView grid:
                SkinGrid(grid);
                break;
            case ScrollableControl { AutoScroll: true } s:
                ThemedScrollBars(s);
                break;
        }
        foreach (Control c in root.Controls) Apply(c);
        root.ControlAdded += (_, e) => { if (e.Control != null) Apply(e.Control); };
        if (root is ScrollableControl and not Form) root.HandleCreated += (_, _) => { if (root is ScrollableControl { AutoScroll: true }) ThemedScrollBars(root); };
    }

    /// <summary>Markierung für <see cref="Control.Tag"/>: dieses Element (samt Inhalt) nicht gestalten.</summary>
    public static readonly object Keep = new();

    /// <summary>Nach einem Wechsel von Design, Form oder Akzent: Rahmen und Bildlaufleisten neu, alles neu zeichnen.</summary>
    public static void Refresh(Control root)
    {
        if (root.IsDisposed) return;
        if (root is Form { IsHandleCreated: true } f) Dwm.TitleBar(f.Handle);
        if (FieldFrame.Of(root) is FieldFrame frame) frame.Update();
        if (root.IsHandleCreated && root is ListBox or TextBoxBase { Multiline: true } or ScrollableControl { AutoScroll: true } or DataGridView)
            ThemedScrollBars(root);
        foreach (Control c in root.Controls) Refresh(c);
        root.Invalidate();
    }

    // ================================================================ Knöpfe

    private sealed class ButtonState
    {
        public bool Hover, Pressed;
    }

    private static readonly PropertyInfo? FocusCuesProperty =
        typeof(Control).GetProperty("ShowFocusCues", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>Tastatur-Fokus sichtbar (wie :focus-visible): nur, wenn Windows die Fokusmarkierung gerade zeigt.</summary>
    private static bool FocusVisible(Control c) => c.Focused && FocusCuesProperty?.GetValue(c) is true;

    private static void SkinButton(Button b)
    {
        var st = new ButtonState();
        b.MouseEnter += (_, _) => { st.Hover = true; b.Invalidate(); };
        b.MouseLeave += (_, _) => { st.Hover = false; st.Pressed = false; b.Invalidate(); };
        // Sofort zeichnen (Update): sonst sieht man das Drücken nicht, wenn der Klick danach länger arbeitet
        b.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { st.Pressed = true; b.Invalidate(); b.Update(); } };
        b.MouseUp += (_, _) => { st.Pressed = false; b.Invalidate(); };
        b.GotFocus += (_, _) => b.Invalidate();
        b.LostFocus += (_, _) => b.Invalidate();
        b.EnabledChanged += (_, _) => b.Invalidate();
        b.Paint += (_, e) => PaintButton(b, st, e.Graphics);
    }

    /// <summary>Farbe <paramref name="a"/> um den Anteil <paramref name="t"/> (0…1) in Richtung <paramref name="b"/> gemischt.</summary>
    public static Color Mix(Color a, Color b, float t) => Color.FromArgb(255,
        (int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));

    private static void PaintButton(Button b, ButtonState st, Graphics g)
    {
        Color fill = b.BackColor;
        if (fill.A < 255) fill = BackOf(b.Parent);
        Color border = b.FlatAppearance.BorderSize <= 0 ? Color.Empty
            : b.FlatAppearance.BorderColor.IsEmpty ? Palette.Border : b.FlatAppearance.BorderColor;
        // Rückmeldung: Überfahren hellt (dunkles Design) bzw. dunkelt (helles) leicht ab, Drücken deutlicher und mit Akzentrahmen
        if (b.Enabled && st.Hover && !st.Pressed)
            fill = b.FlatAppearance.MouseOverBackColor.IsEmpty ? Mix(fill, Palette.Text, 0.08f) : b.FlatAppearance.MouseOverBackColor;
        else if (b.Enabled && st.Pressed)
        {
            fill = b.FlatAppearance.MouseDownBackColor.IsEmpty ? Mix(fill, Palette.Text, 0.18f) : b.FlatAppearance.MouseDownBackColor;
            border = Palette.Accent;
        }
        if (FocusVisible(b)) border = Palette.Accent;
        FillFrame(g, b.ClientRectangle, ControlRadius(b), BackOf(b.Parent), fill, border);

        Rectangle content = Rectangle.Inflate(b.ClientRectangle, -1, -1);
        content = new Rectangle(content.X + b.Padding.Left, content.Y + b.Padding.Top,
            content.Width - b.Padding.Horizontal, content.Height - b.Padding.Vertical);
        if (b.Image != null)
        {
            var size = b.Image.Size;
            var at = new Point(content.X + (content.Width - size.Width) / 2, content.Y + (content.Height - size.Height) / 2);
            g.DrawImage(b.Image, new Rectangle(at, size));
        }
        if (b.Text.Length == 0) return;
        var flags = TextFlags(b.TextAlign) | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
        if (!b.UseMnemonic) flags |= TextFormatFlags.NoPrefix;
        else if (FocusCuesProperty?.GetValue(b) is not true) flags |= TextFormatFlags.HidePrefix;
        TextRenderer.DrawText(g, b.Text, b.Font, content, b.Enabled ? b.ForeColor : Palette.Dimmed, flags);
    }

    private static TextFormatFlags TextFlags(ContentAlignment a)
    {
        TextFormatFlags f = a switch
        {
            ContentAlignment.TopLeft or ContentAlignment.MiddleLeft or ContentAlignment.BottomLeft => TextFormatFlags.Left,
            ContentAlignment.TopRight or ContentAlignment.MiddleRight or ContentAlignment.BottomRight => TextFormatFlags.Right,
            _ => TextFormatFlags.HorizontalCenter,
        };
        f |= a switch
        {
            ContentAlignment.TopLeft or ContentAlignment.TopCenter or ContentAlignment.TopRight => TextFormatFlags.Top,
            ContentAlignment.BottomLeft or ContentAlignment.BottomCenter or ContentAlignment.BottomRight => TextFormatFlags.Bottom,
            _ => TextFormatFlags.VerticalCenter,
        };
        return f;
    }

    // ================================================================ Häkchenfelder

    /// <summary>
    /// Kästchen 16 px, Abstand 8 px zum Text. Das ist breiter als das System-Kästchen: Bei automatischer Größe wird rechts so
    /// viel Innenabstand ergänzt, dass der ganze Text Platz hat (auch nach Textänderungen).
    /// </summary>
    private static void SkinCheckBox(CheckBox c)
    {
        bool hover = false;
        int extra = 0;
        void Fit()
        {
            if (!c.AutoSize) return;
            int need = Scale(c, 16) + Scale(c, 8) + TextRenderer.MeasureText(c.Text, c.Font).Width + Scale(c, 2);
            var p = c.Padding;
            int without = c.GetPreferredSize(Size.Empty).Width - extra;
            int add = Math.Max(0, need - without);
            if (add == extra) return;
            c.Padding = new Padding(p.Left, p.Top, p.Right - extra + add, p.Bottom);
            extra = add;
        }
        Fit();
        c.TextChanged += (_, _) => Fit();
        c.FontChanged += (_, _) => Fit();
        c.DpiChangedAfterParent += (_, _) => Fit();
        c.MouseEnter += (_, _) => { hover = true; c.Invalidate(); };
        c.MouseLeave += (_, _) => { hover = false; c.Invalidate(); };
        c.GotFocus += (_, _) => c.Invalidate();
        c.LostFocus += (_, _) => c.Invalidate();
        c.Paint += (_, e) => PaintCheckBox(c, hover, e.Graphics);
    }

    /// <summary>Häkchenfeld (16 px) wie bei <see cref="CheckBox"/>; auch für Häkchen-Listen (<see cref="CheckList"/>).</summary>
    public static void DrawCheck(Graphics g, Control c, Rectangle box, CheckState state, Color back, bool enabled, bool focus, bool hover)
    {
        int size = box.Width;
        bool on = state != CheckState.Unchecked;
        Color border = !enabled ? Palette.Border : focus || on ? Palette.Accent : hover ? Palette.Dimmed : Palette.Border;
        FillFrame(g, box, Math.Max(0, ControlRadius(c) / 2), back, on ? Palette.AccentDark : Palette.Surface, border);
        if (!on) return;
        SmoothingMode old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(enabled ? Palette.Text : Palette.Dimmed, Math.Max(1.6f, Scale(c, 2) * 0.85f))
        {
            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round,
        };
        if (state == CheckState.Indeterminate)
            g.DrawLine(pen, box.Left + size * 0.28f, box.Top + size * 0.5f, box.Right - size * 0.28f, box.Top + size * 0.5f);
        else
            g.DrawLines(pen, new[]
            {
                new PointF(box.Left + size * 0.26f, box.Top + size * 0.52f),
                new PointF(box.Left + size * 0.44f, box.Top + size * 0.70f),
                new PointF(box.Left + size * 0.76f, box.Top + size * 0.32f),
            });
        g.SmoothingMode = old;
    }

    private static void PaintCheckBox(CheckBox c, bool hover, Graphics g)
    {
        Color back = BackOf(c);
        using (var b = new SolidBrush(back)) g.FillRectangle(b, c.ClientRectangle);
        int size = Scale(c, 16), gap = Scale(c, 8);
        var box = new Rectangle(0, (c.Height - size) / 2, size, size);
        DrawCheck(g, c, box, c.CheckState, back, c.Enabled, FocusVisible(c), hover);
        var text = new Rectangle(size + gap, 0, Math.Max(0, c.Width - size - gap), c.Height);
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
        if (!c.UseMnemonic) flags |= TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(g, c.Text, c.Font, text, c.Enabled ? c.ForeColor : Palette.Dimmed, flags);
    }

    // ================================================================ Rahmen um Textfelder und Listen

    /// <summary>
    /// Zeichnet den Rahmen eines Textfelds oder einer Liste selbst (im Nicht-Client-Bereich des Fensters): rund oder eckig,
    /// mit Innenabstand – die Größe des Elements und damit das Layout bleiben unverändert. Einzeilige Felder: Text senkrecht
    /// mittig, Rahmen in Akzentfarbe bei Fokus. Listen und mehrzeilige Felder (<c>surface</c>): Flächen-Radius, Bildlaufleiste
    /// innerhalb des Rahmens.
    /// </summary>
    private sealed class FieldFrame : NativeWindow
    {
        private const int WM_NCCALCSIZE = 0x83, WM_NCPAINT = 0x85, WM_NCHITTEST = 0x84, WM_SETFOCUS = 0x07, WM_KILLFOCUS = 0x08,
            WM_ENABLE = 0x0A, WM_SIZE = 0x05, HTCLIENT = 1, HTBORDER = 18, HTNOWHERE = 0;
        private static readonly ConditionalWeakTable<Control, FieldFrame> Frames = new();
        private readonly Control owner;
        private readonly bool surface, border;

        public FieldFrame(Control owner, bool surface, bool border = true)
        {
            this.owner = owner;
            this.surface = surface;
            this.border = border;
            Frames.AddOrUpdate(owner, this);
            if (owner is TextBoxBase t && t.BorderStyle != BorderStyle.None)
            {
                // WinForms zeichnet bei FixedSingle selbst einen Rahmen in den Textbereich – den ersetzt unserer.
                // Größe festhalten, sonst schrumpft ein einzeiliges Feld auf die Schrifthöhe.
                Size size = t.Size;
                t.AutoSize = false;
                t.BorderStyle = BorderStyle.None;
                t.Size = size;
            }
            owner.HandleCreated += (_, _) => Attach();
            owner.HandleDestroyed += (_, _) => ReleaseHandle();
            owner.EnabledChanged += (_, _) => Redraw();
            owner.BackColorChanged += (_, _) => Redraw();
            owner.ParentChanged += (_, _) => Redraw();
            if (surface) ThemedScrollBars(owner);
            if (owner.IsHandleCreated) Attach();
        }

        public static FieldFrame? Of(Control c) => Frames.TryGetValue(c, out FieldFrame? f) ? f : null;

        private void Attach()
        {
            if (Handle == owner.Handle) return;
            AssignHandle(owner.Handle);
            Update();
        }

        /// <summary>Innenabstände neu berechnen lassen (Form oder Schrift geändert) und Rahmen neu zeichnen.</summary>
        public void Update()
        {
            if (!owner.IsHandleCreated) return;
            const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
            SetWindowPos(owner.Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            Redraw();
        }

        private void Redraw()
        {
            if (!owner.IsHandleCreated) return;
            const uint RDW_INVALIDATE = 0x1, RDW_FRAME = 0x400, RDW_UPDATENOW = 0x100;
            RedrawWindow(owner.Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_FRAME | RDW_UPDATENOW);
        }

        /// <summary>Abstand vom Rand bis zum Inhalt: links/rechts, oben/unten.</summary>
        private (int X, int Y) Insets(int height)
        {
            if (surface)
            {
                int p = Math.Max(Scale(owner, 1) + 1, (int)Math.Ceiling(SurfaceRadius(owner) * 0.3) + 1);
                return (p, p);
            }
            int x = Scale(owner, 8);
            int line = owner.Font.Height;
            int y = Math.Max(1, (height - line) / 2);
            return (x, y);
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_NCCALCSIZE:
                {
                    // Vorgeschlagenes Rechteck (Fensterkoordinaten der Eltern) um unseren Rand verkleinern; Listen und
                    // mehrzeilige Felder danach wie gewohnt (Bildlaufleiste kommt dann innerhalb unseres Rahmens).
                    RECT r = Marshal.PtrToStructure<RECT>(m.LParam);
                    (int x, int y) = Insets(r.Bottom - r.Top);
                    r.Left += x; r.Right -= x; r.Top += y; r.Bottom -= y;
                    if (r.Right < r.Left) r.Right = r.Left;
                    if (r.Bottom < r.Top) r.Bottom = r.Top;
                    Marshal.StructureToPtr(r, m.LParam, false);
                    RemoveOwnBorder();   // den Rahmen zeichnen wir
                    if (surface) base.WndProc(ref m);   // Bildlaufleiste (kommt innerhalb unseres Rahmens)
                    else m.Result = IntPtr.Zero;
                    return;
                }
                case WM_NCPAINT:
                    if (surface) base.WndProc(ref m);   // Bildlaufleiste
                    PaintFrame();
                    m.Result = IntPtr.Zero;
                    return;
                case WM_NCHITTEST:
                    base.WndProc(ref m);
                    if (!surface && (m.Result == HTBORDER || m.Result == HTNOWHERE)) m.Result = HTCLIENT;
                    return;
                case WM_SETFOCUS:
                case WM_KILLFOCUS:
                case WM_ENABLE:
                    base.WndProc(ref m);
                    Redraw();
                    return;
                case WM_SIZE:
                    base.WndProc(ref m);
                    if (!surface) Update();   // senkrechte Mitte hängt von der Höhe ab
                    return;
            }
            base.WndProc(ref m);
        }

        /// <summary>Eigenen 1-px-Rand des Fensters abschalten (sonst zeichnet das Textfeld ihn zusätzlich innen).</summary>
        private void RemoveOwnBorder()
        {
            const int GWL_STYLE = -16, GWL_EXSTYLE = -20, WS_BORDER = 0x00800000, WS_EX_CLIENTEDGE = 0x200;
            int style = GetWindowLong(owner.Handle, GWL_STYLE), ex = GetWindowLong(owner.Handle, GWL_EXSTYLE);
            if ((style & WS_BORDER) != 0) SetWindowLong(owner.Handle, GWL_STYLE, style & ~WS_BORDER);
            if ((ex & WS_EX_CLIENTEDGE) != 0) SetWindowLong(owner.Handle, GWL_EXSTYLE, ex & ~WS_EX_CLIENTEDGE);
        }

        private void PaintFrame()
        {
            IntPtr dc = GetWindowDC(owner.Handle);
            if (dc == IntPtr.Zero) return;
            try
            {
                GetWindowRect(owner.Handle, out RECT w);
                var window = new Rectangle(0, 0, w.Right - w.Left, w.Bottom - w.Top);
                // Client-Bereich in Fensterkoordinaten ausnehmen
                GetClientRect(owner.Handle, out RECT c);
                var pt = new POINT();
                ClientToScreen(owner.Handle, ref pt);
                var client = new Rectangle(pt.X - w.Left, pt.Y - w.Top, c.Right, c.Bottom);
                using Graphics g = Graphics.FromHdc(dc);
                if (surface)
                {
                    // Bildlaufleiste (rechts/unten vom Client) nicht übermalen
                    int sbW = window.Width - (client.Right) - Insets(window.Height).X;
                    int sbH = window.Height - (client.Bottom) - Insets(window.Height).Y;
                    var inner = new Rectangle(client.X, client.Y, client.Width + Math.Max(0, sbW), client.Height + Math.Max(0, sbH));
                    g.ExcludeClip(inner);
                }
                else g.ExcludeClip(client);
                Color fill = owner.Enabled ? owner.BackColor : Palette.Background;
                bool focus = !surface && owner.Focused;
                FillFrame(g, window, surface ? SurfaceRadius(owner) : ControlRadius(owner), BackOf(owner.Parent), fill,
                    !border ? Color.Empty : focus ? Palette.Accent : Palette.Border);
            }
            finally { ReleaseDC(owner.Handle, dc); }
        }
    }

    // ================================================================ Tabellen (DataGridView)

    private static void SkinGrid(DataGridView grid)
    {
        if (grid.BorderStyle != BorderStyle.None)
        {
            grid.BorderStyle = BorderStyle.None;
            _ = new FieldFrame(grid, surface: true);
        }
        foreach (Control c in grid.Controls)
            if (c is ScrollBar) ThemedScrollBars(c);
        grid.ControlAdded += (_, e) => { if (e.Control is ScrollBar) ThemedScrollBars(e.Control); };
    }

    // ================================================================ Bildlaufleisten, Tooltips, Menüs, Aufklapplisten

    /// <summary>Bildlaufleisten eines Fensters passend zum Design (auch nachträglich beim Wechsel).</summary>
    public static void ThemedScrollBars(Control c)
    {
        void Apply()
        {
            try { SetWindowTheme(c.Handle, Palette.IsDark ? "DarkMode_Explorer" : "Explorer", null); } catch { }
        }
        if (c.IsHandleCreated) Apply();
        else c.HandleCreated += (_, _) => Apply();
    }

    /// <summary>Tooltip in den Farben des Designs (statt des hellen Systemtooltips).</summary>
    public static ToolTip Tip(ToolTip tip)
    {
        tip.OwnerDraw = true;
        tip.Popup += (_, e) =>
        {
            if (e.AssociatedControl == null) return;
            string text = tip.GetToolTip(e.AssociatedControl) ?? "";
            Font font = e.AssociatedControl.FindForm()?.Font ?? SystemFonts.MessageBoxFont!;
            int pad = Scale(e.AssociatedControl, 8);
            Size size = TextRenderer.MeasureText(text, font, new Size(Scale(e.AssociatedControl, 480), int.MaxValue), TextFormatFlags.WordBreak);
            e.ToolTipSize = new Size(size.Width + 2 * pad, size.Height + pad);
        };
        tip.Draw += (_, e) =>
        {
            Control? c = e.AssociatedControl;
            Font font = c?.FindForm()?.Font ?? SystemFonts.MessageBoxFont!;
            using (var b = new SolidBrush(Palette.Surface)) e.Graphics.FillRectangle(b, e.Bounds);
            using (var p = new Pen(Palette.Border)) e.Graphics.DrawRectangle(p, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
            int pad = c != null ? Scale(c, 8) : 8;
            var r = new Rectangle(pad, pad / 2, e.Bounds.Width - 2 * pad, e.Bounds.Height - pad);
            TextRenderer.DrawText(e.Graphics, e.ToolTipText, font, r, Palette.Text, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        };
        return tip;
    }

    /// <summary>
    /// Aufgeklapptes Fenster (Menü, Aufklappliste eines Auswahlfelds): unter Windows 11 runde bzw. eckige Ecken und ein
    /// Rahmen in der Rahmenfarbe; Bildlaufleisten passend zum Design.
    /// </summary>
    public static void PopupWindow(IntPtr hwnd, bool removeOwnBorder)
    {
        if (hwnd == IntPtr.Zero) return;
        try { SetWindowTheme(hwnd, Palette.IsDark ? "DarkMode_Explorer" : "Explorer", null); } catch { }
        int corners = Appearance.Shape == AppShape.Square ? 1 : 3;   // DWMWCP_DONOTROUND bzw. DWMWCP_ROUNDSMALL
        try { DwmSetWindowAttribute(hwnd, 33, ref corners, sizeof(int)); } catch { }
        int color = ColorTranslator.ToWin32(Palette.Border);
        try { DwmSetWindowAttribute(hwnd, 34, ref color, sizeof(int)); } catch { }   // DWMWA_BORDER_COLOR
        if (!removeOwnBorder) return;
        const int GWL_STYLE = -16, WS_BORDER = 0x00800000;
        int style = GetWindowLong(hwnd, GWL_STYLE);
        if ((style & WS_BORDER) == 0) return;
        SetWindowLong(hwnd, GWL_STYLE, style & ~WS_BORDER);
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    /// <summary>Menü (Tray, Kontextmenü): Ecken und Rahmen beim Öffnen, auch für Untermenüs.</summary>
    public static void Menu(ToolStripDropDown menu)
    {
        menu.Opened += (_, _) => PopupWindow(menu.Handle, removeOwnBorder: false);
        foreach (ToolStripItem item in menu.Items)
            if (item is ToolStripDropDownItem { HasDropDown: true } d) Menu(d.DropDown);
    }

    // ================================================================ Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")] private static extern IntPtr GetWindowDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
    [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr region, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] private static extern int SetWindowTheme(IntPtr hwnd, string? app, string? idList);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
