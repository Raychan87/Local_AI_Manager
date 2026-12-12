using System.Diagnostics;

namespace Local_AI_Translate;

/// <summary>
/// Bild im Hauptfenster: ganz sichtbar, auf die Fläche eingepasst (nie größer als 100 %), Rahmen wie die Textfelder.
/// Der Text im Bild ist markierbar (<see cref="Layer"/>): Ziehen markiert Zeichen für Zeichen, Doppelklick ein Wort,
/// Strg+A alles, Strg+C oder Rechtsklick → „Kopieren“. Rechtsklick → „In der Bildanzeige öffnen“ zeigt das Bild in voller Größe.
/// Im Bearbeitungsmodus (<see cref="EditMode"/>) gehen Maus und Entf an den <see cref="Editor"/> (Textstellen bearbeiten).
/// </summary>
internal sealed class ImageView : Control, IRegionView
{
    private readonly TextSelection selection = new();
    private readonly ContextMenuStrip menu;
    private readonly ToolStripMenuItem copyItem;
    private Image? image;
    private RectangleF dest;   // wo das Bild gerade steht (Bildschirmpunkte)

    public ImageView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Palette.Surface;
        menu = new ContextMenuStrip { Renderer = new MenuRenderer(), ShowImageMargin = false };
        copyItem = Item(Lang.T("common.copy"), () => CopySelection());
        menu.Items.Add(copyItem);
        menu.Items.Add(Item(Lang.T("common.selectAll"), () => { selection.SelectAll(); Invalidate(); }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item(Lang.T("image.openExternally"), OpenExternally));
        menu.Opening += (_, _) => copyItem.Enabled = selection.HasSelection;
        ContextMenuStrip = menu;
    }

    /// <summary>Markierter Text wurde kopiert (für die Statuszeile).</summary>
    public event Action? Copied;

    /// <summary>Angezeigtes Bild; das alte wird freigegeben.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Image? Image
    {
        get => image;
        set
        {
            if (ReferenceEquals(image, value)) return;
            image?.Dispose();
            image = value;
            Invalidate();
        }
    }

    /// <summary>Markierbarer Text des Bildes (Lage in Bildpunkten des Bildes); null = keiner.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public TextLayer? Layer
    {
        get => selection.Layer;
        set
        {
            selection.SetLayer(value);
            Invalidate();
        }
    }

    /// <summary>Textstellen des Bildes (Bearbeiten); null = keine.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<IReadOnlyList<TextRegion>?>? RegionsSource { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public RegionEditor? Editor { get; set; }

    private bool editMode;

    /// <summary>Bearbeitungsmodus: Textstellen statt Text markieren.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool EditMode
    {
        get => editMode;
        set
        {
            editMode = value;
            selection.Clear();
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    private bool Editing => editMode && Editor != null && image != null;

    // IRegionView: Bildpunkte des Bildes
    int IRegionView.PageAt(Point p) => image == null ? -1 : 0;
    bool IRegionView.ToUnits(int page, Point p, out double x, out double y)
    {
        (x, y) = ToImage(p);
        return image != null;
    }
    RectangleF IRegionView.ToScreen(int page, OcrBox b)
    {
        float s = (float)ViewScale;
        return new RectangleF(dest.X + (float)b.X * s, dest.Y + (float)b.Y * s, (float)b.Width * s, (float)b.Height * s);
    }
    (double Width, double Height) IRegionView.PageSize(int page) => image == null ? (1, 1) : (image.Width, image.Height);
    IReadOnlyList<TextRegion>? IRegionView.Regions(int page) => RegionsSource?.Invoke();
    void IRegionView.Repaint() => Invalidate();

    public bool CopySelection()
    {
        if (!selection.Copy()) return false;
        Copied?.Invoke();
        return true;
    }

    // ---------------------------------------------------------------- Maus und Tasten

    private double ViewScale => image == null || dest.Width <= 0 ? 1 : dest.Width / image.Width;
    private (double X, double Y) ToImage(Point p) => ((p.X - dest.X) / ViewScale, (p.Y - dest.Y) / ViewScale);

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (Editing)
        {
            Editor!.MouseDown(e.Location, e.Button, e.Clicks);
            Capture = Editor.Dragging;
            return;
        }
        if (e.Button != MouseButtons.Left || image == null) return;
        (double x, double y) = ToImage(e.Location);
        if (e.Clicks == 2) selection.SelectWord(x, y);
        else selection.Begin(x, y, extend: ModifierKeys.HasFlag(Keys.Shift));
        Capture = selection.Dragging;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (image == null) return;
        if (Editing) { Cursor = Editor!.MouseMove(e.Location, e.Button); return; }
        (double x, double y) = ToImage(e.Location);
        if (selection.Dragging && e.Button == MouseButtons.Left)
        {
            if (selection.Extend(x, y)) Invalidate();
            return;
        }
        Cursor = selection.Layer.IsOverText(x, y, 2 / ViewScale) ? Cursors.IBeam : Cursors.Default;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (Editing) Editor!.MouseUp();
        selection.Dragging = false;
        Capture = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Editing && Editor!.KeyDown(e)) { e.Handled = e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.C && selection.HasSelection) { CopySelection(); e.Handled = e.SuppressKeyPress = true; }
        else if (e.Control && e.KeyCode == Keys.A) { selection.SelectAll(); Invalidate(); e.Handled = e.SuppressKeyPress = true; }
    }

    // ---------------------------------------------------------------- Zeichnen

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);
        if (image != null)
        {
            Rectangle inner = Rectangle.Inflate(ClientRectangle, -Ui.S(this, 6), -Ui.S(this, 6));
            double scale = Math.Min(1, Math.Min((double)inner.Width / image.Width, (double)inner.Height / image.Height));
            if (scale > 0)
            {
                int w = (int)(image.Width * scale), h = (int)(image.Height * scale);
                var target = new Rectangle(inner.X + (inner.Width - w) / 2, inner.Y + (inner.Height - h) / 2, w, h);
                dest = target;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(image, target);
                float s = (float)ViewScale;
                if (Editing) Editor!.Paint(g, 0);
                else selection.Paint(g, b => new RectangleF(dest.X + (float)b.X * s, dest.Y + (float)b.Y * s, (float)b.Width * s, (float)b.Height * s));
            }
        }
        Skin.FrameOver(g, ClientRectangle, Skin.SurfaceRadius(this), Skin.BackOf(Parent), Palette.Border);
    }

    private void OpenExternally()
    {
        if (image == null) return;
        try
        {
            string file = Path.Combine(Path.GetTempPath(), $"Local AI Translate {DateTime.Now:yyyy-MM-dd HH-mm-ss}.png");
            image.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
        }
        catch { }
    }

    private static ToolStripMenuItem Item(string text, Action action)
    {
        var item = new ToolStripMenuItem(text) { ForeColor = Palette.Text };
        item.Click += (_, _) => action();
        return item;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            image?.Dispose();
            menu.Dispose();
        }
        base.Dispose(disposing);
    }
}
