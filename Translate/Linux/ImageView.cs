using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Local_AI_Translate;

/// <summary>
/// Bild im Hauptfenster: ganz sichtbar, auf die Fläche eingepasst (nie größer als 100 %), Rahmen wie die Textfelder.
/// Der Text im Bild ist markierbar (<see cref="Layer"/>): Ziehen markiert Zeichen für Zeichen, Doppelklick ein Wort,
/// Strg+A alles, Strg+C oder Rechtsklick → „Kopieren“. Rechtsklick → „In der Bildanzeige öffnen“ zeigt das Bild in voller
/// Größe (auch Doppelklick außerhalb von Text). Im Bearbeitungsmodus (<see cref="EditMode"/>) gehen Maus und Entf an den
/// <see cref="Editor"/>.
/// </summary>
internal sealed class ImageView : Control, IRegionView
{
    private readonly TextSelection selection = new();
    private readonly MenuItem copyItem;
    private Bitmap? image;
    private Rect dest;   // wo das Bild gerade steht
    private bool editMode;

    public ImageView()
    {
        Focusable = true;
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        copyItem = Item(Lang.T("common.copy"), () => _ = CopySelectionAsync());
        var menu = new ContextMenu();
        menu.Items.Add(copyItem);
        menu.Items.Add(Item(Lang.T("common.selectAll"), () => { selection.SelectAll(); InvalidateVisual(); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Lang.T("image.openExternally"), () => OpenExternally(image)));
        menu.Opening += (_, _) => copyItem.IsEnabled = selection.HasSelection;
        ContextMenu = menu;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>Markierter Text wurde kopiert (für die Statuszeile).</summary>
    public event Action? Copied;

    /// <summary>Angezeigtes Bild; das alte wird freigegeben, außer es ist <paramref name="keep"/> (siehe <see cref="SetImage"/>).</summary>
    public Bitmap? Image => image;

    /// <summary>Bild setzen; das bisherige wird freigegeben, wenn es nicht <paramref name="keep"/> ist (z. B. das Original).</summary>
    public void SetImage(Bitmap? value, Bitmap? keep = null)
    {
        if (ReferenceEquals(image, value)) return;
        Bitmap? old = image;
        image = value;
        if (old != null && !ReferenceEquals(old, keep)) old.Dispose();
        InvalidateVisual();
    }

    /// <summary>Markierbarer Text des Bildes (Lage in Bildpunkten des Bildes); null = keiner.</summary>
    public TextLayer? Layer
    {
        get => selection.Layer;
        set
        {
            selection.SetLayer(value);
            InvalidateVisual();
        }
    }

    /// <summary>Textstellen des Bildes (Bearbeiten); null = keine.</summary>
    public Func<IReadOnlyList<TextRegion>?>? RegionsSource { get; set; }

    public RegionEditor? Editor { get; set; }

    /// <summary>Bearbeitungsmodus: Textstellen statt Text markieren.</summary>
    public bool EditMode
    {
        get => editMode;
        set
        {
            editMode = value;
            selection.Clear();
            Cursor = Cursor.Default;
            InvalidateVisual();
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
    Rect IRegionView.ToScreen(int page, OcrBox b) => ToScreen(b);
    (double Width, double Height) IRegionView.PageSize(int page) => image == null ? (1, 1) : (image.PixelSize.Width, image.PixelSize.Height);
    IReadOnlyList<TextRegion>? IRegionView.Regions(int page) => RegionsSource?.Invoke();
    Color IRegionView.Accent => Themed.Get(this, "LkAccent", Colors.MediumPurple);
    void IRegionView.Repaint() => InvalidateVisual();

    public async Task<bool> CopySelectionAsync()
    {
        if (!await selection.CopyAsync(this)) return false;
        Copied?.Invoke();
        return true;
    }

    // ---------------------------------------------------------------- Maus und Tasten

    private double ViewScale => image == null || dest.Width <= 0 ? 1 : dest.Width / image.PixelSize.Width;
    private (double X, double Y) ToImage(Point p) => ((p.X - dest.X) / ViewScale, (p.Y - dest.Y) / ViewScale);
    private Rect ToScreen(OcrBox b)
    {
        double s = ViewScale;
        return new Rect(dest.X + b.X * s, dest.Y + b.Y * s, b.Width * s, b.Height * s);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        PointerPoint point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || image == null) return;
        if (Editing)
        {
            Editor!.MouseDown(point.Position, e.ClickCount);
            if (Editor.Dragging) e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        (double x, double y) = ToImage(point.Position);
        if (e.ClickCount == 2)
        {
            // Doppelklick auf Text: Wort markieren, sonst das Bild in voller Größe öffnen
            if (selection.Layer.IsOverText(x, y, 2 / ViewScale)) selection.SelectWord(x, y);
            else OpenExternally(image);
        }
        else selection.Begin(x, y, extend: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        if (selection.Dragging) e.Pointer.Capture(this);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (image == null) return;
        PointerPoint point = e.GetCurrentPoint(this);
        if (Editing)
        {
            Cursor = new Cursor(Editor!.MouseMove(point.Position, point.Properties.IsLeftButtonPressed));
            return;
        }
        (double x, double y) = ToImage(point.Position);
        if (selection.Dragging && point.Properties.IsLeftButtonPressed)
        {
            if (selection.Extend(x, y)) InvalidateVisual();
            return;
        }
        Cursor = selection.Layer.IsOverText(x, y, 2 / ViewScale) ? new Cursor(StandardCursorType.Ibeam) : Cursor.Default;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (Editing) Editor!.MouseUp();
        selection.Dragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (Editing && Editor!.KeyDown(e.Key)) e.Handled = true;
        else if (ctrl && e.Key == Key.C && selection.HasSelection) { _ = CopySelectionAsync(); e.Handled = true; }
        else if (ctrl && e.Key == Key.A) { selection.SelectAll(); InvalidateVisual(); e.Handled = true; }
    }

    // ---------------------------------------------------------------- Zeichnen

    public override void Render(DrawingContext g)
    {
        var bounds = new Rect(Bounds.Size);
        g.DrawRectangle(Themed.Brush(this, "LkSurface", Colors.White), null, bounds, 4, 4);
        if (image != null)
        {
            Rect inner = bounds.Deflate(6);
            double scale = Math.Min(1, Math.Min(inner.Width / image.Size.Width, inner.Height / image.Size.Height));
            if (scale > 0)
            {
                double w = image.Size.Width * scale, h = image.Size.Height * scale;
                dest = new Rect(inner.X + (inner.Width - w) / 2, inner.Y + (inner.Height - h) / 2, w, h);
                g.DrawImage(image, dest);
                if (Editing) Editor!.Paint(g, 0);
                else selection.Paint(g, ToScreen);
            }
        }
        g.DrawRectangle(null, new Pen(Themed.Brush(this, "LkBorder", Colors.Gray)), bounds.Deflate(0.5), 4, 4);
    }

    /// <summary>Bild in der Bildanzeige des Systems öffnen (in voller Größe), über eine Datei im Temp-Ordner.</summary>
    public static void OpenExternally(Bitmap? image)
    {
        if (image == null) return;
        try
        {
            string file = Path.Combine(Path.GetTempPath(), $"Local AI Translate {DateTime.Now:yyyy-MM-dd HH-mm-ss}.png");
            File.WriteAllBytes(file, LinuxImages.ToPng(image));
            Desktop.Open(file);
        }
        catch { }
    }

    private static MenuItem Item(string text, Action action)
    {
        var item = new MenuItem { Header = text };
        item.Click += (_, _) => action();
        return item;
    }
}
