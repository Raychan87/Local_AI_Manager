using System.Drawing.Drawing2D;

namespace Local_AI_Manager;

/// <summary>
/// Umschalter für die Betriebsart: Nur VRAM · RAM + VRAM · Nur CPU (llama.cpp) bzw. Nur VRAM · RAM + VRAM (exllamav3). Jedes Feld zeigt unter dem Titel,
/// ob das Modell bei den aktuellen Einstellungen (Kontext, KV-Cache) dafür geeignet ist – grün, gelb, rot.
/// </summary>
internal sealed class PlacementSwitch : Control
{
    private string[] titles = { Lang.T("models.vramOnly"), "RAM + VRAM", Lang.T("models.cpuOnly") };
    private (Fitness Fit, string Text)?[] checks = new (Fitness, string)?[3];
    private int selected, hover = -1;

    /// <summary>Feld angeklickt (0 = VRAM, 1 = RAM + VRAM, 2 = CPU).</summary>
    public event Action<int>? Chosen;

    public PlacementSwitch()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Selected
    {
        get => selected;
        set { if (selected != value) { selected = value; Invalidate(); } }
    }

    /// <summary>Titel der Felder (2 oder 3).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string[] Titles
    {
        get => titles;
        set { titles = value; checks = new (Fitness, string)?[value.Length]; Invalidate(); }
    }

    public void SetChecks(ModeCheck?[] value) => SetChecks(value.Select(c => c == null ? ((Fitness, string)?)null : (c.Fit, c.Text)).ToArray());

    public void SetChecks(ExlModeCheck?[] value) => SetChecks(value.Select(c => c == null ? ((Fitness, string)?)null : (c.Fit, c.Text)).ToArray());

    private void SetChecks((Fitness Fit, string Text)?[] value)
    {
        checks = value.Length == titles.Length ? value : new (Fitness, string)?[titles.Length];
        Invalidate();
    }

    private int S(int px) => (int)Math.Round(px * DeviceDpi / 96f);

    private Rectangle Segment(int i)
    {
        int gap = S(6);
        int n = titles.Length;
        int w = (Width - (n - 1) * gap - 1) / n;
        return new Rectangle(i * (w + gap), 0, w, Height - 1);
    }

    private int HitTest(Point p)
    {
        for (int i = 0; i < titles.Length; i++) if (Segment(i).Contains(p)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int h = HitTest(e.Location);
        if (h != hover) { hover = h; Invalidate(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        hover = -1;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        int i = HitTest(e.Location);
        if (i >= 0 && Enabled) Chosen?.Invoke(i);
        base.OnMouseClick(e);
    }

    public static Color ColorOf(Fitness f) => f switch
    {
        Fitness.Good => ThemeColors.Green,
        Fitness.Tight => ThemeColors.Yellow,
        Fitness.Bad => ThemeColors.Red,
        _ => ThemeColors.Dimmed,
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var bold = new Font(Font, FontStyle.Bold);
        using var small = new Font(Font.FontFamily, Font.Size * 0.85f);
        float radius = Skin.ControlRadius(this);
        var tf = TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        for (int i = 0; i < titles.Length; i++)
        {
            Rectangle r = Segment(i);
            bool sel = i == selected;
            Color back = sel ? ThemeColors.AccentDark : i == hover && Enabled ? ThemeColors.AccentHover : ThemeColors.Surface;
            using (GraphicsPath path = Skin.RoundedRect(r, radius))
            {
                using (var b = new SolidBrush(back)) g.FillPath(b, path);
                using var pen = new Pen(sel ? ThemeColors.Accent : ThemeColors.Border, sel ? S(2) : 1);
                g.DrawPath(pen, path);
            }
            int half = r.Height / 2;
            TextRenderer.DrawText(g, titles[i], bold, new Rectangle(r.X + S(4), r.Y + S(5), r.Width - S(8), half - S(3)), Enabled ? ThemeColors.Text : ThemeColors.Dimmed, tf | TextFormatFlags.Bottom);
            if (checks[i] is (Fitness fit, string text))
                TextRenderer.DrawText(g, text, small, new Rectangle(r.X + S(4), r.Y + half + S(1), r.Width - S(8), half - S(4)), ColorOf(fit), tf | TextFormatFlags.Top);
        }
    }
}
