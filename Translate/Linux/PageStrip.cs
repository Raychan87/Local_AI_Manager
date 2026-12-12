using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Local_AI_Translate;

/// <summary>
/// Seiten eines Dokuments untereinander, auf die Breite eingepasst, mit eigenen Bildlaufleisten (Mausrad, Bild auf/ab,
/// Pos1/Ende). Die Bilder liefert <see cref="ImageFor"/> (darf null liefern, solange eine Seite noch gerendert wird –
/// dann steht dort ein Platzhalter). Zwei Leisten lassen sich koppeln: <see cref="Scrolled"/> meldet jede Bewegung,
/// <see cref="CopyView"/> setzt die andere auf dieselbe Stelle im Dokument (Seite und Anteil der Seite).
/// Text auf den Seiten ist markierbar (<see cref="LayerFor"/>): Ziehen markiert Zeichen für Zeichen innerhalb einer Seite,
/// Doppelklick ein Wort, Strg+A die ganze Seite, Strg+C oder Rechtsklick → „Kopieren“.
/// Zoom: Strg+Mausrad (um die Maus), Strg+Plus/Minus, Strg+0 = auf die Breite eingepasst; ist die Seite breiter als die
/// Ansicht, gibt es eine waagerechte Bildlaufleiste (auch Umschalt+Mausrad).
/// Im Bearbeitungsmodus (<see cref="EditMode"/>) gehen Maus und Entf an den <see cref="Editor"/> (Textstellen bearbeiten).
/// </summary>
internal sealed class PageStrip : Grid, IRegionView
{
    private const double MinZoom = 0.25, MaxZoom = 4, Gap = 10, Step = 60;
    private readonly PageCanvas canvas;
    private readonly ScrollBar bar = new() { Orientation = Orientation.Vertical, AllowAutoHide = false };
    private readonly ScrollBar hbar = new() { Orientation = Orientation.Horizontal, AllowAutoHide = false, IsVisible = false };
    private readonly TextSelection selection = new();
    private readonly MenuItem copyItem;
    private IReadOnlyList<(double Width, double Height)> pages = Array.Empty<(double, double)>();
    private double zoom = 1, offset, hoffset;
    private bool editMode, syncing;
    private int selectionPage = -1, menuPage;

    public PageStrip()
    {
        ColumnDefinitions = new ColumnDefinitions("*,Auto");
        RowDefinitions = new RowDefinitions("*,Auto");
        canvas = new PageCanvas(this);
        Children.Add(canvas);
        SetColumn(bar, 1);
        Children.Add(bar);
        SetRow(hbar, 1);
        Children.Add(hbar);
        bar.ValueChanged += (_, e) => { if (!syncing) { offset = e.NewValue; OnMoved(); } };
        hbar.ValueChanged += (_, e) => { if (!syncing) { hoffset = e.NewValue; OnMoved(); } };
        canvas.SizeChanged += (_, e) => OnResized(e.PreviousSize.Width);

        copyItem = new MenuItem { Header = Lang.T("common.copy") };
        copyItem.Click += (_, _) => _ = CopySelectionAsync();
        var all = new MenuItem { Header = Lang.T("pages.selectPage") };
        all.Click += (_, _) => SelectPage(menuPage);
        var menu = new ContextMenu();
        menu.Items.Add(copyItem);
        menu.Items.Add(all);
        menu.Opening += (_, _) => copyItem.IsEnabled = selection.HasSelection;
        canvas.ContextMenu = menu;
    }

    /// <summary>Bild einer Seite (Index) für die angegebene Breite in Bildschirmpixeln; null = noch nicht da.</summary>
    public Func<int, int, Bitmap?>? ImageFor { get; set; }

    /// <summary>Zusätzlich auf eine Seite zeichnen (Rahmen, „Noch nicht übersetzt“): Seite, Zielrechteck.</summary>
    public Action<DrawingContext, int, Rect>? Overlay { get; set; }

    /// <summary>Markierbarer Text einer Seite und die Breite (in Einheiten der Textebene), auf die er sich bezieht; null = keiner.</summary>
    public Func<int, (TextLayer Layer, double Width)?>? LayerFor { get; set; }

    /// <summary>Textstellen einer Seite und die Breite der Seite in Bildpunkten (Bearbeiten); null = keine.</summary>
    public Func<int, (IReadOnlyList<TextRegion>? Blocks, double Width)?>? RegionsFor { get; set; }

    public RegionEditor? Editor { get; set; }

    /// <summary>Die Ansicht wurde verschoben oder gezoomt (Bildlauf, Mausrad, Größe).</summary>
    public event Action? Scrolled;

    /// <summary>Markierter Text wurde kopiert (für die Statuszeile).</summary>
    public event Action? Copied;

    /// <summary>Bearbeitungsmodus: Textstellen statt Text markieren.</summary>
    public bool EditMode
    {
        get => editMode;
        set
        {
            editMode = value;
            selection.Clear();
            canvas.Cursor = Cursor.Default;
            Redraw();
        }
    }

    private bool Editing => editMode && Editor != null;

    /// <summary>Seitengrößen (beliebige Einheit, nur das Verhältnis zählt); setzt Ansicht und Zoom zurück.</summary>
    public void SetPages(IReadOnlyList<(double Width, double Height)> sizes)
    {
        pages = sizes;
        zoom = 1;
        offset = hoffset = 0;
        selection.SetLayer(null);
        selectionPage = -1;
        UpdateBars();
        Redraw();
    }

    public void Redraw() => canvas.InvalidateVisual();

    /// <summary>Eine Seite neu zeichnen (ihr Bild hat sich geändert).</summary>
    public void InvalidatePage(int index) => canvas.InvalidateVisual();

    /// <summary>Zoom und Verschiebung einer anderen Leiste übernehmen (gekoppelte Leisten), ohne <see cref="Scrolled"/>.</summary>
    public void CopyView(PageStrip other)
    {
        zoom = other.zoom;
        (int page, double fraction) = other.TopPosition();
        offset = page < pages.Count ? PageTop(page) + fraction * PageHeight(page) : other.offset;
        hoffset = other.hoffset * PageWidth / Math.Max(1, other.PageWidth);
        UpdateBars();
        Redraw();
    }

    /// <summary>
    /// Stelle im Dokument am oberen Rand der Ansicht: Seite und Anteil ihrer Höhe. Gekoppelt wird über diese Stelle, nicht
    /// über Pixel: Die beiden Leisten sind oft um ein Pixel verschieden breit, die Seiten damit verschieden hoch – Pixel
    /// übernommen liefen sie über viele Seiten auseinander.
    /// </summary>
    private (int Page, double Fraction) TopPosition()
    {
        double top = Gap;
        for (int i = 0; i < pages.Count; i++)
        {
            double h = PageHeight(i);
            if (offset < top + h + Gap || i == pages.Count - 1) return (i, (offset - top) / Math.Max(1, h));
            top += h + Gap;
        }
        return (0, 0);
    }

    /// <summary>Zoom ändern; der Punkt <paramref name="anchor"/> (in der Ansicht) bleibt an seiner Stelle im Dokument.</summary>
    public void SetZoom(double value, Point? anchor = null)
    {
        value = Math.Clamp(value, MinZoom, MaxZoom);
        if (Math.Abs(value - zoom) < 0.001 || pages.Count == 0) return;
        Point a = anchor ?? new Point(ViewWidth / 2, ViewHeight / 2);
        double fx = (a.X - PageX) / Math.Max(1, PageWidth);
        double fy = (a.Y + offset) / Math.Max(1, TotalHeight);
        zoom = value;
        hoffset = Gap + fx * PageWidth - a.X;
        offset = fy * TotalHeight - a.Y;
        UpdateBars();
        Redraw();
        Scrolled?.Invoke();
    }

    /// <summary>Die Seite, von der gerade am meisten zu sehen ist.</summary>
    public int CurrentPage
    {
        get
        {
            int best = 0;
            double bestVisible = -1;
            for (int i = 0; i < pages.Count; i++)
            {
                Rect r = PageRect(i);
                double visible = Math.Min(r.Bottom, ViewHeight) - Math.Max(r.Top, 0);
                if (visible > bestVisible) { bestVisible = visible; best = i; }
            }
            return best;
        }
    }

    /// <summary>Zu einer Seite blättern (ihr oberer Rand oben in der Ansicht).</summary>
    public void ShowPage(int index)
    {
        if (index < 0 || index >= pages.Count) return;
        offset = PageTop(index) - Gap;
        UpdateBars();
        Redraw();
        Scrolled?.Invoke();
    }

    /// <summary>Zu einer Seite blättern, wenn nichts von ihr zu sehen ist (z. B. nach Rückgängig auf einer anderen Seite).</summary>
    public void RevealPage(int index)
    {
        if (index < 0 || index >= pages.Count) return;
        Rect r = PageRect(index);
        if (r.Bottom <= 0 || r.Top >= ViewHeight) ShowPage(index);
    }

    public async Task<bool> CopySelectionAsync()
    {
        if (!await selection.CopyAsync(this)) return false;
        Copied?.Invoke();
        return true;
    }

    // ---------------------------------------------------------------- Maße

    private double ViewWidth => Math.Max(1, canvas.Bounds.Width);
    private double ViewHeight => Math.Max(1, canvas.Bounds.Height);
    private double FitWidth => Math.Max(1, ViewWidth - 2 * Gap);
    private double PageWidth => Math.Max(1, Math.Round(FitWidth * zoom));
    /// <summary>Linker Rand der Seiten: kleiner gezoomt mittig, größer mit waagerechter Verschiebung.</summary>
    private double PageX => PageWidth < FitWidth ? Gap + (FitWidth - PageWidth) / 2 : Gap - hoffset;
    private double PageHeight(int i) => Math.Round(PageWidth * pages[i].Height / Math.Max(1, pages[i].Width));

    private double PageTop(int index)
    {
        double y = Gap;
        for (int i = 0; i < index; i++) y += PageHeight(i) + Gap;
        return y;
    }

    private Rect PageRect(int index) => new(PageX, PageTop(index) - offset, PageWidth, PageHeight(index));

    private double TotalHeight => pages.Count == 0 ? 0 : PageTop(pages.Count - 1) + PageHeight(pages.Count - 1) + Gap;

    /// <summary>Bildlaufleisten an Inhalt und Ansicht anpassen; Verschiebungen in den gültigen Bereich holen.</summary>
    private void UpdateBars()
    {
        bool wide = PageWidth + 2 * Gap > ViewWidth + 0.5;
        double hmax = wide ? PageWidth + 2 * Gap - ViewWidth : 0;
        double vmax = Math.Max(0, TotalHeight - ViewHeight);
        hoffset = Math.Clamp(hoffset, 0, hmax);
        offset = Math.Clamp(offset, 0, vmax);
        syncing = true;
        hbar.IsVisible = wide;
        hbar.Maximum = hmax;
        hbar.ViewportSize = ViewWidth;
        hbar.LargeChange = ViewWidth;
        hbar.SmallChange = Step;
        hbar.Value = hoffset;
        bar.Maximum = vmax;
        bar.ViewportSize = ViewHeight;
        bar.LargeChange = ViewHeight;
        bar.SmallChange = Step;
        bar.Value = offset;
        bar.IsEnabled = vmax > 0;
        syncing = false;
    }

    private void ScrollTo(double vertical, double horizontal)
    {
        offset = vertical;
        hoffset = horizontal;
        UpdateBars();
        OnMoved();
    }

    private void OnMoved()
    {
        Redraw();
        Scrolled?.Invoke();
    }

    private void OnResized(double oldWidth)
    {
        // Beim Verbreitern wachsen alle Seiten: die gleiche Stelle im Dokument oben halten
        double oldTotal = TotalHeightFor(oldWidth);
        double share = oldTotal > 0 ? offset / oldTotal : 0;
        offset = share * TotalHeight;
        UpdateBars();
        Redraw();
        Scrolled?.Invoke();
    }

    private double TotalHeightFor(double viewWidth)
    {
        if (pages.Count == 0 || viewWidth <= 0) return 0;
        double pw = Math.Max(1, Math.Round(Math.Max(1, viewWidth - 2 * Gap) * zoom));
        return Gap + pages.Sum(p => Math.Round(pw * p.Height / Math.Max(1, p.Width)) + Gap);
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
        Rect r = PageRect(page);
        double scale = w / r.Width;
        (x, y) = ((p.X - r.X) * scale, (p.Y - r.Y) * scale);
        return true;
    }

    Rect IRegionView.ToScreen(int page, OcrBox b)
    {
        double w = UnitsWidth(page);
        Rect r = PageRect(page);
        double f = w <= 0 ? 1 : r.Width / w;
        return new Rect(r.X + b.X * f, r.Y + b.Y * f, b.Width * f, b.Height * f);
    }

    (double Width, double Height) IRegionView.PageSize(int page)
    {
        double w = UnitsWidth(page);
        return (w, w * pages[page].Height / Math.Max(1, pages[page].Width));
    }

    IReadOnlyList<TextRegion>? IRegionView.Regions(int page) => RegionsFor?.Invoke(page)?.Blocks;

    Color IRegionView.Accent => Themed.Get(this, "LkAccent", Colors.MediumPurple);

    void IRegionView.Repaint() => Redraw();

    // ---------------------------------------------------------------- Markieren

    /// <summary>Seite unter dem Punkt (oder die nächste darüber/darunter); -1 = keine Seiten.</summary>
    private int PageAt(Point p)
    {
        int best = -1;
        double bestDistance = double.MaxValue;
        for (int i = 0; i < pages.Count; i++)
        {
            Rect r = PageRect(i);
            double d = p.Y < r.Top ? r.Top - p.Y : p.Y > r.Bottom ? p.Y - r.Bottom : 0;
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
        Rect r = PageRect(page);
        return ((p.X - r.X) * scale, (p.Y - r.Y) * scale);
    }

    private void SelectPage(int page)
    {
        if (!Layer(page, out TextLayer layer, out _)) return;
        selectionPage = page;
        selection.SetLayer(layer);
        selection.SelectAll();
        Redraw();
    }

    private void PointerDown(PointerPressedEventArgs e)
    {
        canvas.Focus();
        PointerPoint point = e.GetCurrentPoint(canvas);
        int page = PageAt(point.Position);
        menuPage = page;
        if (!point.Properties.IsLeftButtonPressed) return;
        if (Editing)
        {
            Editor!.MouseDown(point.Position, e.ClickCount);
            if (Editor.Dragging) e.Pointer.Capture(canvas);
            e.Handled = true;
            return;
        }
        if (!Layer(page, out TextLayer layer, out double scale)) return;
        bool extend = e.KeyModifiers.HasFlag(KeyModifiers.Shift) && page == selectionPage;
        if (page != selectionPage) selection.SetLayer(null);
        selectionPage = page;
        selection.SetLayer(layer);
        (double x, double y) = ToLayer(page, point.Position, scale);
        if (e.ClickCount == 2) selection.SelectWord(x, y);
        else selection.Begin(x, y, extend);
        if (selection.Dragging) e.Pointer.Capture(canvas);
        Redraw();
    }

    private void PointerMove(PointerEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(canvas);
        Point p = point.Position;
        bool left = point.Properties.IsLeftButtonPressed;
        if (Editing)
        {
            if (Editor!.Dragging && left) AutoScroll(p);
            canvas.Cursor = new Cursor(Editor.MouseMove(p, left));
            return;
        }
        if (selection.Dragging && left)
        {
            // Beim Ziehen über den Rand hinaus die Ansicht mitlaufen lassen
            AutoScroll(p);
            if (Layer(selectionPage, out _, out double s))
            {
                (double x, double y) = ToLayer(selectionPage, p, s);
                if (selection.Extend(x, y)) Redraw();
            }
            return;
        }
        int page = PageAt(p);
        bool over = Layer(page, out TextLayer layer, out double scale) && PageRect(page).Contains(p) &&
                    layer.IsOverText(ToLayer(page, p, scale).X, ToLayer(page, p, scale).Y, 2 * scale);
        canvas.Cursor = over ? new Cursor(StandardCursorType.Ibeam) : Cursor.Default;
    }

    private void AutoScroll(Point p)
    {
        if (p.Y < 0) ScrollTo(offset - Step / 3, hoffset);
        else if (p.Y > ViewHeight) ScrollTo(offset + Step / 3, hoffset);
    }

    private void PointerUp(PointerReleasedEventArgs e)
    {
        if (Editing) Editor!.MouseUp();
        selection.Dragging = false;
        e.Pointer.Capture(null);
    }

    private void Wheel(PointerWheelEventArgs e)
    {
        e.Handled = true;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) { SetZoom(zoom * Math.Pow(1.1, e.Delta.Y), e.GetPosition(canvas)); return; }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) ScrollTo(offset, hoffset - (e.Delta.Y + e.Delta.X) * Step);
        else ScrollTo(offset - e.Delta.Y * Step, hoffset - e.Delta.X * Step);
    }

    private void Key(KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (Editing && Editor!.KeyDown(e.Key)) { e.Handled = true; return; }
        if (ctrl && e.Key is Avalonia.Input.Key.OemPlus or Avalonia.Input.Key.Add) { SetZoom(zoom * 1.25); e.Handled = true; return; }
        if (ctrl && e.Key is Avalonia.Input.Key.OemMinus or Avalonia.Input.Key.Subtract) { SetZoom(zoom / 1.25); e.Handled = true; return; }
        if (ctrl && e.Key is Avalonia.Input.Key.D0 or Avalonia.Input.Key.NumPad0) { SetZoom(1); e.Handled = true; return; }
        if (ctrl && e.Key == Avalonia.Input.Key.C && selection.HasSelection) { _ = CopySelectionAsync(); e.Handled = true; return; }
        if (ctrl && e.Key == Avalonia.Input.Key.A)
        {
            SelectPage(selectionPage >= 0 ? selectionPage : CurrentPage);
            e.Handled = true;
            return;
        }
        double? to = e.Key switch
        {
            Avalonia.Input.Key.Down => offset + Step,
            Avalonia.Input.Key.Up => offset - Step,
            Avalonia.Input.Key.PageDown => offset + ViewHeight,
            Avalonia.Input.Key.PageUp => offset - ViewHeight,
            Avalonia.Input.Key.Home => 0,
            Avalonia.Input.Key.End => TotalHeight,
            _ => null,
        };
        if (to is not double v) return;
        ScrollTo(v, hoffset);
        e.Handled = true;
    }

    // ---------------------------------------------------------------- Zeichnen

    private void Paint(DrawingContext g)
    {
        var view = new Rect(canvas.Bounds.Size);
        g.FillRectangle(Themed.Brush(this, "LkSurface", Colors.White), view);
        double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var border = new Pen(Themed.Brush(this, "LkBorder", Colors.Gray));
        using (g.PushClip(view))
        {
            for (int i = 0; i < pages.Count; i++)
            {
                Rect r = PageRect(i);
                if (r.Bottom < 0) continue;
                if (r.Top > ViewHeight) break;
                if (ImageFor?.Invoke(i, (int)Math.Ceiling(r.Width * scaling)) is Bitmap image) g.DrawImage(image, r);
                else
                {
                    g.FillRectangle(Brushes.White, r);
                    var text = new FormattedText(Lang.T("main.pageN", i + 1) + " …", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        Typeface.Default, 14, Brushes.Gray);
                    g.DrawText(text, new Point(r.X + (r.Width - text.Width) / 2, r.Y + (r.Height - text.Height) / 2));
                }
                Overlay?.Invoke(g, i, r);
                if (Editing) Editor!.Paint(g, i);
                else if (i == selectionPage && Layer(i, out TextLayer layer, out double scale))
                {
                    // Seite neu gezeichnet (neue Ebene): Markierung verfällt
                    selection.SetLayer(layer);
                    double f = 1 / scale;
                    selection.Paint(g, b => new Rect(r.X + b.X * f, r.Y + b.Y * f, b.Width * f, b.Height * f));
                }
                g.DrawRectangle(null, border, r.Inflate(0.5));
            }
        }
        g.DrawRectangle(null, border, view.Deflate(0.5));
    }

    /// <summary>Zeichenfläche der Leiste: zeichnet über <see cref="Paint"/> und reicht Maus und Tasten weiter.</summary>
    private sealed class PageCanvas : Control
    {
        private readonly PageStrip strip;

        public PageCanvas(PageStrip strip)
        {
            this.strip = strip;
            Focusable = true;
            ClipToBounds = true;
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        }

        public override void Render(DrawingContext context) => strip.Paint(context);

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            strip.PointerDown(e);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            strip.PointerMove(e);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            strip.PointerUp(e);
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            strip.Wheel(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!e.Handled) strip.Key(e);
        }
    }
}
