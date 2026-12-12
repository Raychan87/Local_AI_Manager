namespace Local_AI_Translate;

/// <summary>
/// Seiten eines Dokuments untereinander, auf die Breite eingepasst, mit eigener Bildlaufleiste (Mausrad, Bild auf/ab,
/// Pos1/Ende). Die Bilder liefert <see cref="ImageFor"/> (darf null liefern, solange eine Seite noch gerendert wird –
/// dann steht dort ein Platzhalter). Zwei Leisten lassen sich koppeln: <see cref="Scrolled"/> meldet jede Bewegung,
/// <see cref="Offset"/> setzt die andere gleich (beide haben dieselben Seiten, also dieselbe Höhe).
/// Text auf den Seiten ist markierbar (<see cref="LayerFor"/>): Ziehen markiert Zeichen für Zeichen innerhalb einer Seite,
/// Doppelklick ein Wort, Strg+A die ganze Seite, Strg+C oder Rechtsklick → „Kopieren“.
/// Zoom: Strg+Mausrad (um die Maus), Strg+Plus/Minus, Strg+0 = auf die Breite eingepasst; ist die Seite breiter als die
/// Ansicht, gibt es eine waagerechte Bildlaufleiste (auch Umschalt+Mausrad).
/// Im Bearbeitungsmodus (<see cref="EditMode"/>) gehen Maus und Entf an den <see cref="Editor"/> (Textstellen bearbeiten).
/// </summary>
internal sealed class PageStrip : Control, IRegionView
{
    private const double MinZoom = 0.25, MaxZoom = 4;
    private readonly WindowScrollBar bar, hbar;
    private double zoom = 1;
    private bool editMode;
    private IReadOnlyList<(double Width, double Height)> pages = Array.Empty<(double, double)>();
    private readonly TextSelection selection = new();
    private readonly ContextMenuStrip menu;
    private readonly ToolStripMenuItem copyItem;
    private int selectionPage = -1;
    private bool syncing;

    public PageStrip()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Palette.Surface;
        // Bildlaufleisten des Fensters selbst: nur sie zeichnet Windows im dunklen Design dunkel
        bar = new WindowScrollBar(this, vertical: true);
        hbar = new WindowScrollBar(this, vertical: false) { Visible = false };
        Dwm.ThemedScrollBars(this);
        bar.ValueChanged += OnOffsetChanged;
        hbar.ValueChanged += OnOffsetChanged;
        HandleCreated += (_, _) => { bar.Apply(); hbar.Apply(); };
        menu = new ContextMenuStrip { Renderer = new MenuRenderer(), ShowImageMargin = false };
        copyItem = new ToolStripMenuItem(Lang.T("common.copy")) { ForeColor = Palette.Text };
        copyItem.Click += (_, _) => CopySelection();
        var all = new ToolStripMenuItem(Lang.T("pages.selectPage")) { ForeColor = Palette.Text };
        all.Click += (_, _) => SelectPage(menuPage);
        menu.Items.AddRange(new ToolStripItem[] { copyItem, all });
        menu.Opening += (_, _) => copyItem.Enabled = selection.HasSelection;
        ContextMenuStrip = menu;
    }

    private int menuPage;

    /// <summary>Markierbarer Text einer Seite und die Breite (in Einheiten der Textebene), auf die er sich bezieht; null = keiner.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<int, (TextLayer Layer, double Width)?>? LayerFor { get; set; }

    /// <summary>Markierter Text wurde kopiert (für die Statuszeile).</summary>
    public event Action? Copied;

    /// <summary>Textstellen einer Seite und die Breite der Seite in Bildpunkten (Bearbeiten); null = keine.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<int, (IReadOnlyList<TextRegion>? Blocks, double Width)?>? RegionsFor { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public RegionEditor? Editor { get; set; }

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

    private bool Editing => editMode && Editor != null;

    /// <summary>Zoom (1 = Seitenbreite = Ansichtsbreite).</summary>
    public double Zoom => zoom;

    /// <summary>Waagerechte Verschiebung in Pixeln.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int HOffset
    {
        get => hbar.Visible ? hbar.Value : 0;
        set
        {
            if (!hbar.Visible) return;
            int v = Math.Clamp(value, 0, Math.Max(0, hbar.Maximum - hbar.LargeChange + 1));
            if (v == hbar.Value) return;
            syncing = true;
            hbar.Value = v;
            syncing = false;
            Invalidate();
        }
    }

    /// <summary>Zoom und Stelle im Dokument einer anderen Leiste übernehmen (gekoppelte Leisten), ohne <see cref="Scrolled"/>.</summary>
    public void CopyView(PageStrip other)
    {
        if (zoom != other.zoom)
        {
            zoom = other.zoom;
            UpdateBar();
        }
        (int page, double fraction) = other.TopPosition();
        Offset = page < pages.Count ? PageTop(page) + (int)Math.Round(fraction * PageHeight(page)) : other.Offset;
        HOffset = (int)Math.Round((double)other.HOffset * PageWidth / Math.Max(1, other.PageWidth));
        Invalidate();
    }

    /// <summary>
    /// Stelle im Dokument am oberen Rand der Ansicht: Seite und Anteil ihrer Höhe. Gekoppelt wird über diese Stelle, nicht
    /// über Pixel: Die beiden Leisten sind oft um ein Pixel verschieden breit, die Seiten damit verschieden hoch – Pixel
    /// übernommen liefen sie über viele Seiten auseinander.
    /// </summary>
    private (int Page, double Fraction) TopPosition() => TopPosition(PageWidth);

    /// <summary>Wie <see cref="TopPosition()"/>, aber mit den Seitenhöhen bei einer bestimmten Seitenbreite (beim Größenwechsel: der alten).</summary>
    private (int Page, double Fraction) TopPosition(int pageWidth)
    {
        int top = Gap;
        for (int i = 0; i < pages.Count; i++)
        {
            int h = PageHeightFor(i, pageWidth);
            if (bar.Value < top + h + Gap || i == pages.Count - 1) return (i, (double)(bar.Value - top) / Math.Max(1, h));
            top += h + Gap;
        }
        return (0, 0);
    }

    /// <summary>Zoom ändern; der Punkt <paramref name="anchor"/> (Bildschirm) bleibt an seiner Stelle im Dokument.</summary>
    public void SetZoom(double value, Point? anchor = null)
    {
        value = Math.Clamp(value, MinZoom, MaxZoom);
        if (Math.Abs(value - zoom) < 0.001 || pages.Count == 0) return;
        Point a = anchor ?? new Point(ViewWidth / 2, ViewHeight / 2);
        // Lage des Ankers im Dokument (Anteil der Inhaltsbreite/-höhe)
        double fx = (a.X - PageX) / (double)Math.Max(1, PageWidth);
        double fy = (a.Y + Offset) / (double)Math.Max(1, TotalHeight);
        zoom = value;
        UpdateBar();
        HOffset = (int)Math.Round(Gap + fx * PageWidth - a.X);
        Offset = (int)Math.Round(fy * TotalHeight - a.Y);
        Invalidate();
        Scrolled?.Invoke();
    }

    public bool CopySelection()
    {
        if (!selection.Copy()) return false;
        Copied?.Invoke();
        return true;
    }

    /// <summary>Bild einer Seite (Index) für die angegebene Breite in Pixeln; null = noch nicht da.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<int, int, Image?>? ImageFor { get; set; }

    /// <summary>Zusätzlich auf eine Seite zeichnen (Rahmen, „Noch nicht übersetzt“): Seite, Zielrechteck.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Action<Graphics, int, Rectangle>? Overlay { get; set; }

    /// <summary>Die Ansicht wurde verschoben (Bildlauf, Mausrad, Größe).</summary>
    public event Action? Scrolled;

    /// <summary>Seitengrößen (beliebige Einheit, nur das Verhältnis zählt); setzt die Ansicht an den Anfang.</summary>
    public void SetPages(IReadOnlyList<(double Width, double Height)> sizes)
    {
        pages = sizes;
        zoom = 1;
        selection.SetLayer(null);
        selectionPage = -1;
        bar.Value = 0;
        UpdateBar();
        Invalidate();
    }

    /// <summary>Verschiebung in Pixeln von oben.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Offset
    {
        get => bar.Value;
        set
        {
            int max = Math.Max(0, bar.Maximum - bar.LargeChange + 1);
            int v = Math.Clamp(value, 0, max);
            if (v == bar.Value) return;
            syncing = true;
            bar.Value = v;
            syncing = false;
            Invalidate();
        }
    }

    /// <summary>Die Seite, von der gerade am meisten zu sehen ist.</summary>
    public int CurrentPage
    {
        get
        {
            int best = 0, bestVisible = -1;
            for (int i = 0; i < pages.Count; i++)
            {
                Rectangle r = PageRect(i);
                int visible = Math.Min(r.Bottom, ViewHeight) - Math.Max(r.Top, 0);
                if (visible > bestVisible) { bestVisible = visible; best = i; }
            }
            return best;
        }
    }

    /// <summary>Zu einer Seite blättern (ihr oberer Rand oben in der Ansicht).</summary>
    public void ShowPage(int index)
    {
        if (index < 0 || index >= pages.Count) return;
        Offset = PageTop(index) - Gap;
        Scrolled?.Invoke();
    }

    /// <summary>Zu einer Seite blättern, wenn nichts von ihr zu sehen ist (z. B. nach Rückgängig auf einer anderen Seite).</summary>
    public void RevealPage(int index)
    {
        if (index < 0 || index >= pages.Count) return;
        Rectangle r = PageRect(index);
        if (r.Bottom <= 0 || r.Top >= ViewHeight) ShowPage(index);
    }

    /// <summary>Eine Seite neu zeichnen (ihr Bild hat sich geändert).</summary>
    public void InvalidatePage(int index)
    {
        if (index >= 0 && index < pages.Count) Invalidate(PageRect(index));
    }

    private int Gap => Ui.S(this, 10);
    // Die Leisten liegen außerhalb des Client-Bereichs
    private int ViewWidth => Math.Max(1, ClientSize.Width);
    private int ViewHeight => Math.Max(1, ClientSize.Height);
    private int FitWidth => Math.Max(1, ViewWidth - 2 * Gap);
    private int PageWidth => Math.Max(1, (int)Math.Round(FitWidth * zoom));
    /// <summary>Linker Rand der Seiten: kleiner gezoomt mittig, größer mit waagerechter Verschiebung.</summary>
    private int PageX => PageWidth < FitWidth ? Gap + (FitWidth - PageWidth) / 2 : Gap - HOffset;
    private int PageHeight(int i) => PageHeightFor(i, PageWidth);
    private int PageHeightFor(int i, int pageWidth) => (int)Math.Round(pageWidth * pages[i].Height / Math.Max(1, pages[i].Width));

    /// <summary>Seitenbreite, mit der die Bildlaufleiste zuletzt eingerichtet wurde (vor einem Größenwechsel also die alte).</summary>
    private int laidOutWidth;

    private int PageTop(int index)
    {
        int y = Gap;
        for (int i = 0; i < index; i++) y += PageHeight(i) + Gap;
        return y;
    }

    private Rectangle PageRect(int index) => new(PageX, PageTop(index) - bar.Value, PageWidth, PageHeight(index));

    private int TotalHeight => pages.Count == 0 ? 0 : PageTop(pages.Count - 1) + PageHeight(pages.Count - 1) + Gap;

    private void UpdateBar()
    {
        bool wide = PageWidth + 2 * Gap > ViewWidth;
        hbar.Visible = wide;
        if (wide)
        {
            hbar.LargeChange = ViewWidth;
            hbar.SmallChange = Math.Max(1, Ui.S(this, 60));
            hbar.Maximum = PageWidth + 2 * Gap - 1;
            if (hbar.Value > Math.Max(0, hbar.Maximum - hbar.LargeChange + 1)) hbar.Value = Math.Max(0, hbar.Maximum - hbar.LargeChange + 1);
        }
        else if (hbar.Value != 0) hbar.Value = 0;
        int view = ViewHeight;
        bar.LargeChange = view;
        bar.SmallChange = Math.Max(1, Ui.S(this, 60));
        bar.Maximum = Math.Max(0, TotalHeight - 1);
        if (bar.Value > Math.Max(0, bar.Maximum - bar.LargeChange + 1)) bar.Value = Math.Max(0, bar.Maximum - bar.LargeChange + 1);
        laidOutWidth = PageWidth;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.Style |= Native.WS_VSCROLL;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_VSCROLL && bar.HandleScroll(m.WParam)) return;
        if (m.Msg == Native.WM_HSCROLL && hbar.HandleScroll(m.WParam)) return;
        base.WndProc(ref m);
    }

    private void OnOffsetChanged()
    {
        Invalidate();
        if (!syncing) Scrolled?.Invoke();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) menu.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnResize(EventArgs e)
    {
        // Beim Verbreitern wachsen alle Seiten: die gleiche Stelle im Dokument oben halten. ClientSize ist hier schon neu –
        // die Stelle (Seite + Anteil) daher mit der alten Seitenbreite bestimmen, sonst springt die Ansicht (z. B. beim Maximieren)
        (int page, double fraction) = pages.Count > 0 && laidOutWidth > 0 ? TopPosition(laidOutWidth) : (0, 0);
        base.OnResize(e);
        UpdateBar();
        if (pages.Count > 0) Offset = PageTop(page) + (int)Math.Round(fraction * PageHeight(page));
        Scrolled?.Invoke();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (ModifierKeys.HasFlag(Keys.Control)) { SetZoom(zoom * Math.Pow(1.1, e.Delta / 120.0), e.Location); return; }
        if (ModifierKeys.HasFlag(Keys.Shift)) HOffset -= e.Delta * hbar.SmallChange / 120;
        else Offset -= e.Delta * bar.SmallChange / 120;
        Scrolled?.Invoke();
    }

    // ---------------------------------------------------------------- IRegionView (Bildpunkte der Seite)

    int IRegionView.PageAt(Point p) => PageAt(p);

    private double UnitsWidth(int page) =>
        page >= 0 && page < pages.Count && RegionsFor?.Invoke(page) is (_, double w) && w > 0 ? w : 0;

    bool IRegionView.ToUnits(int page, Point p, out double x, out double y)
    {
        x = y = 0;
        double w = UnitsWidth(page);
        if (w <= 0) return false;
        Rectangle r = PageRect(page);
        double scale = w / r.Width;
        (x, y) = ((p.X - r.X) * scale, (p.Y - r.Y) * scale);
        return true;
    }

    RectangleF IRegionView.ToScreen(int page, OcrBox b)
    {
        double w = UnitsWidth(page);
        Rectangle r = PageRect(page);
        float f = w <= 0 ? 1 : (float)(r.Width / w);
        return new RectangleF(r.X + (float)b.X * f, r.Y + (float)b.Y * f, (float)b.Width * f, (float)b.Height * f);
    }

    (double Width, double Height) IRegionView.PageSize(int page)
    {
        double w = UnitsWidth(page);
        return (w, w * pages[page].Height / Math.Max(1, pages[page].Width));
    }

    IReadOnlyList<TextRegion>? IRegionView.Regions(int page) => RegionsFor?.Invoke(page)?.Blocks;

    void IRegionView.Repaint() => Invalidate();

    // ---------------------------------------------------------------- Markieren

    /// <summary>Seite unter dem Punkt (oder die nächste darüber/darunter); -1 = keine Seiten.</summary>
    private int PageAt(Point p)
    {
        int best = -1, bestDistance = int.MaxValue;
        for (int i = 0; i < pages.Count; i++)
        {
            Rectangle r = PageRect(i);
            int d = p.Y < r.Top ? r.Top - p.Y : p.Y > r.Bottom ? p.Y - r.Bottom : 0;
            if (d < bestDistance) { bestDistance = d; best = i; }
        }
        return best;
    }

    /// <summary>Textebene der Seite und Umrechnung Bildschirm → Ebene; false = kein Text auf der Seite.</summary>
    private bool Layer(int page, out TextLayer layer, out double scale)
    {
        layer = TextLayer.Empty;
        scale = 1;
        if (page < 0 || LayerFor?.Invoke(page) is not (TextLayer l, double width) || width <= 0) return false;
        layer = l;
        scale = width / PageRect(page).Width;
        return l.Chars.Count > 0;
    }

    private (double X, double Y) ToLayer(int page, Point p, double scale)
    {
        Rectangle r = PageRect(page);
        return ((p.X - r.X) * scale, (p.Y - r.Y) * scale);
    }

    private void SelectPage(int page)
    {
        if (!Layer(page, out TextLayer layer, out _)) return;
        selectionPage = page;
        selection.SetLayer(layer);
        selection.SelectAll();
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        int page = PageAt(e.Location);
        menuPage = page;
        if (Editing)
        {
            Editor!.MouseDown(e.Location, e.Button, e.Clicks);
            Capture = Editor.Dragging;
            return;
        }
        if (e.Button != MouseButtons.Left || !Layer(page, out TextLayer layer, out double scale)) return;
        bool extend = ModifierKeys.HasFlag(Keys.Shift) && page == selectionPage;
        if (page != selectionPage) selection.SetLayer(null);
        selectionPage = page;
        selection.SetLayer(layer);
        (double x, double y) = ToLayer(page, e.Location, scale);
        if (e.Clicks == 2) selection.SelectWord(x, y);
        else selection.Begin(x, y, extend);
        Capture = selection.Dragging;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Editing)
        {
            if (Editor!.Dragging && e.Button == MouseButtons.Left)
            {
                if (e.Y < 0) { Offset -= bar.SmallChange / 3; Scrolled?.Invoke(); }
                else if (e.Y > ViewHeight) { Offset += bar.SmallChange / 3; Scrolled?.Invoke(); }
            }
            Cursor = Editor.MouseMove(e.Location, e.Button);
            return;
        }
        if (selection.Dragging && e.Button == MouseButtons.Left)
        {
            // Beim Ziehen über den Rand hinaus die Ansicht mitlaufen lassen
            if (e.Y < 0) Offset -= bar.SmallChange / 3;
            else if (e.Y > ViewHeight) Offset += bar.SmallChange / 3;
            if (Layer(selectionPage, out _, out double s))
            {
                (double x, double y) = ToLayer(selectionPage, e.Location, s);
                if (selection.Extend(x, y)) Invalidate();
            }
            return;
        }
        int page = PageAt(e.Location);
        bool over = Layer(page, out TextLayer layer, out double scale) && PageRect(page).Contains(e.Location) &&
                    layer.IsOverText(ToLayer(page, e.Location, scale).X, ToLayer(page, e.Location, scale).Y, 2 * scale);
        Cursor = over ? Cursors.IBeam : Cursors.Default;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (Editing) Editor!.MouseUp();
        selection.Dragging = false;
        Capture = false;
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Editing && Editor!.KeyDown(e)) { e.Handled = e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode is Keys.Oemplus or Keys.Add) { SetZoom(zoom * 1.25); e.Handled = e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode is Keys.OemMinus or Keys.Subtract) { SetZoom(zoom / 1.25); e.Handled = e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode is Keys.D0 or Keys.NumPad0) { SetZoom(1); e.Handled = e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.C && selection.HasSelection) { CopySelection(); e.Handled = e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.A)
        {
            SelectPage(selectionPage >= 0 ? selectionPage : CurrentPage);
            e.Handled = e.SuppressKeyPress = true;
            return;
        }
        int? to = e.KeyCode switch
        {
            Keys.Down => Offset + bar.SmallChange,
            Keys.Up => Offset - bar.SmallChange,
            Keys.PageDown => Offset + bar.LargeChange,
            Keys.PageUp => Offset - bar.LargeChange,
            Keys.Home => 0,
            Keys.End => TotalHeight,
            _ => null,
        };
        if (to is not int v) return;
        Offset = v;
        Scrolled?.Invoke();
        e.Handled = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        for (int i = 0; i < pages.Count; i++)
        {
            Rectangle r = PageRect(i);
            if (r.Bottom < 0) continue;
            if (r.Top > ViewHeight) break;
            if (!r.IntersectsWith(e.ClipRectangle)) continue;
            if (ImageFor?.Invoke(i, r.Width) is Image image) g.DrawImage(image, r);
            else
            {
                using var back = new SolidBrush(Color.White);
                g.FillRectangle(back, r);
                TextRenderer.DrawText(g, Lang.T("main.pageN", i + 1) + " …", Font, r, Color.Gray, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            Overlay?.Invoke(g, i, r);
            if (Editing) Editor!.Paint(g, i);
            else if (i == selectionPage && Layer(i, out TextLayer layer, out double scale))
            {
                // Seite neu gezeichnet (neue Ebene): Markierung verfällt
                selection.SetLayer(layer);
                float f = (float)(1 / scale);
                selection.Paint(g, b => new RectangleF(r.X + (float)b.X * f, r.Y + (float)b.Y * f, (float)b.Width * f, (float)b.Height * f));
            }
            using var pen = new Pen(Palette.Border);
            g.DrawRectangle(pen, r.X - 1, r.Y - 1, r.Width + 1, r.Height + 1);
        }
        Skin.FrameOver(g, ClientRectangle, Skin.SurfaceRadius(this), Skin.BackOf(Parent), Palette.Border);
    }
}

/// <summary>
/// Bildlaufleiste des Fensters selbst (WS_VSCROLL/WS_HSCROLL) mit den Eigenschaften einer ScrollBar. Nur diese Leisten
/// zeichnet Windows im dunklen Design dunkel – eigenständige ScrollBar-Steuerelemente bleiben immer hell. Der Besitzer
/// reicht WM_VSCROLL bzw. WM_HSCROLL an <see cref="HandleScroll"/> weiter. Die senkrechte Leiste ist immer zu sehen
/// (ohne Bildlauf ausgegraut), damit sich die Breite der Ansicht nicht ändert.
/// </summary>
internal sealed class WindowScrollBar(Control owner, bool vertical)
{
    private int value, maximum, largeChange = 1;
    private bool visible = true;

    /// <summary>Wert geändert (vom Nutzer an der Leiste oder per <see cref="Value"/>).</summary>
    public event Action? ValueChanged;

    public int SmallChange { get; set; } = 1;

    public int Value
    {
        get => value;
        set
        {
            int v = Math.Clamp(value, 0, Math.Max(0, maximum - largeChange + 1));
            if (v == this.value) return;
            this.value = v;
            Apply();
            ValueChanged?.Invoke();
        }
    }

    public int Maximum
    {
        get => maximum;
        set { maximum = Math.Max(0, value); Apply(); }
    }

    public int LargeChange
    {
        get => largeChange;
        set { largeChange = Math.Max(1, value); Apply(); }
    }

    public bool Visible
    {
        get => visible;
        set
        {
            if (visible == value) return;
            visible = value;
            Apply();
        }
    }

    /// <summary>Bereich, Seite und Stand an Windows übergeben.</summary>
    public void Apply()
    {
        if (!owner.IsHandleCreated) return;
        int which = vertical ? Native.SB_VERT : Native.SB_HORZ;
        if (!vertical) Native.ShowScrollBar(owner.Handle, which, visible);
        if (!visible) return;
        var info = new Native.SCROLLINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.SCROLLINFO>(),
            fMask = Native.SIF_RANGE | Native.SIF_PAGE | Native.SIF_POS | (vertical ? Native.SIF_DISABLENOSCROLL : 0),
            nMin = 0, nMax = maximum, nPage = (uint)largeChange, nPos = value,
        };
        Native.SetScrollInfo(owner.Handle, which, ref info, true);
    }

    /// <summary>WM_VSCROLL bzw. WM_HSCROLL: Pfeile, Seite vor/zurück, Ziehen des Schiebers.</summary>
    public bool HandleScroll(IntPtr wParam)
    {
        int code = (int)((long)wParam & 0xFFFF);
        int end = Math.Max(0, maximum - largeChange + 1);
        int? next = code switch
        {
            0 => value - SmallChange,                 // SB_LINEUP / SB_LINELEFT
            1 => value + SmallChange,                 // SB_LINEDOWN / SB_LINERIGHT
            2 => value - largeChange,                 // SB_PAGEUP / SB_PAGELEFT
            3 => value + largeChange,                 // SB_PAGEDOWN / SB_PAGERIGHT
            4 or 5 => TrackPosition(),                // SB_THUMBPOSITION, SB_THUMBTRACK (32 Bit über GetScrollInfo)
            6 => 0,                                   // SB_TOP
            7 => end,                                 // SB_BOTTOM
            _ => null,                                // SB_ENDSCROLL
        };
        if (next is int v) Value = v;
        return true;
    }

    private int TrackPosition()
    {
        var info = new Native.SCROLLINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.SCROLLINFO>(),
            fMask = Native.SIF_TRACKPOS,
        };
        return Native.GetScrollInfo(owner.Handle, vertical ? Native.SB_VERT : Native.SB_HORZ, ref info) ? info.nTrackPos : value;
    }
}
