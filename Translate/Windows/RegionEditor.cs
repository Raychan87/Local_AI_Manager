using System.Drawing.Drawing2D;

namespace Local_AI_Translate;

/// <summary>Ansicht, in der sich Textstellen bearbeiten lassen (Bild oder Seitenleiste): Umrechnung Bildschirm ↔ Bildpunkte.</summary>
internal interface IRegionView
{
    /// <summary>Seite unter dem Punkt (Bild: immer 0); -1 = keine.</summary>
    int PageAt(Point p);
    /// <summary>Bildschirmpunkt → Bildpunkte der Seite (auch außerhalb der Seite); false = Seite nicht da.</summary>
    bool ToUnits(int page, Point p, out double x, out double y);
    /// <summary>Kasten in Bildpunkten → Bildschirm.</summary>
    RectangleF ToScreen(int page, OcrBox box);
    /// <summary>Größe der Seite in Bildpunkten.</summary>
    (double Width, double Height) PageSize(int page);
    /// <summary>Textstellen der Seite; null = noch keine.</summary>
    IReadOnlyList<TextRegion>? Regions(int page);
    void Repaint();
}

/// <summary>Gewählte Textstelle – gemeinsam für Original und Übersetzung (beide Seiten heben sie hervor).</summary>
internal sealed class RegionChoice
{
    public int Page { get; private set; } = -1;
    public TextRegion? Region { get; private set; }

    public event Action? Changed;

    public void Select(int page, TextRegion? region)
    {
        if (Page == page && ReferenceEquals(Region, region)) return;
        Page = region == null ? -1 : page;
        Region = region;
        Changed?.Invoke();
    }
}

/// <summary>
/// Bearbeiten der Textstellen mit der Maus (Hauptfenster, „Bearbeiten“). Links (Original): Rechteck ziehen = neuer Bereich,
/// Klick = Textstelle wählen. Rechts (Übersetzung): Kasten ziehen = verschieben, an den Ecken = Größe ändern, Ziehen auf
/// freier Fläche = neuer Bereich. Doppelklick öffnet das Bearbeiten-Feld, Entf löscht die gewählte Textstelle.
/// </summary>
internal sealed class RegionEditor(IRegionView view, RegionChoice choice, bool translated)
{
    private enum Drag { None, Pending, NewArea, Move, Resize }

    private Drag drag;
    private int dragPage = -1;
    private Point downAt;
    private double startX, startY;
    private TextRegion? dragRegion;
    private OcrBox startBox;
    private int corner;   // 0 oben links, 1 oben rechts, 2 unten rechts, 3 unten links
    private OcrBox? preview;

    public bool Translated => translated;
    public bool Dragging => drag != Drag.None;

    /// <summary>Neuer Bereich aufgezogen (Seite, Kasten in Bildpunkten).</summary>
    public event Action<int, OcrBox>? AreaDrawn;
    /// <summary>Übersetzung verschoben oder in der Größe geändert (Seite, Textstelle, neuer Kasten).</summary>
    public event Action<int, TextRegion, OcrBox>? Placed;
    /// <summary>Doppelklick: Bearbeiten-Feld öffnen.</summary>
    public event Action<int, TextRegion>? Open;
    /// <summary>Entf: Textstelle löschen.</summary>
    public event Action<int, TextRegion>? Delete;

    private float Handle => 7f;

    public void MouseDown(Point p, MouseButtons button, int clicks)
    {
        if (button != MouseButtons.Left) return;
        int page = view.PageAt(p);
        if (page < 0 || !view.ToUnits(page, p, out double x, out double y)) return;
        IReadOnlyList<TextRegion> regions = view.Regions(page) ?? Array.Empty<TextRegion>();
        (double w, _) = view.PageSize(page);
        double tolerance = Math.Max(1, w / Math.Max(1, view.ToScreen(page, new OcrBox(0, 0, w, 1)).Width) * 3);

        // Ecke der gewählten Übersetzung: Größe ändern
        if (translated && choice.Page == page && choice.Region is { Translation: not null } chosen && CornerAt(page, chosen, p) is int c)
        {
            Begin(Drag.Resize, page, p, x, y, chosen);
            corner = c;
            return;
        }
        TextRegion? hit = RegionEdits.At(regions, x, y, translated, tolerance);
        if (clicks >= 2 && hit != null)
        {
            choice.Select(page, hit);
            drag = Drag.None;
            Open?.Invoke(page, hit);
            return;
        }
        choice.Select(page, hit);
        Begin(Drag.Pending, page, p, x, y, translated && hit?.Translation != null ? hit : null);
        view.Repaint();
    }

    private void Begin(Drag mode, int page, Point p, double x, double y, TextRegion? region)
    {
        drag = mode;
        dragPage = page;
        downAt = p;
        startX = x;
        startY = y;
        dragRegion = region;
        startBox = region != null ? RegionEdits.TranslatedBox(region) : default;
        preview = null;
    }

    /// <summary>Maus bewegt; liefert den passenden Mauszeiger.</summary>
    public Cursor MouseMove(Point p, MouseButtons buttons)
    {
        if (drag != Drag.None && buttons.HasFlag(MouseButtons.Left))
        {
            if (!view.ToUnits(dragPage, p, out double x, out double y)) return Cursors.Cross;
            if (drag == Drag.Pending)
            {
                if (Math.Abs(p.X - downAt.X) + Math.Abs(p.Y - downAt.Y) < 5) return Cursors.Default;
                drag = dragRegion != null ? Drag.Move : Drag.NewArea;
            }
            (double pw, double ph) = view.PageSize(dragPage);
            double cx = Math.Clamp(x, 0, pw), cy = Math.Clamp(y, 0, ph);
            preview = drag switch
            {
                Drag.NewArea => OcrBox.FromEdges(Math.Min(startX, cx), Math.Min(startY, cy), Math.Max(startX, cx), Math.Max(startY, cy)),
                Drag.Move => Moved(startBox, x - startX, y - startY, pw, ph),
                Drag.Resize => Resized(startBox, corner, cx, cy),
                _ => null,
            };
            view.Repaint();
            return drag == Drag.Move ? Cursors.SizeAll : Cursors.Cross;
        }
        int page = view.PageAt(p);
        if (page < 0 || !view.ToUnits(page, p, out double hx, out double hy)) return Cursors.Default;
        if (translated && choice.Page == page && choice.Region is { Translation: not null } chosen && CornerAt(page, chosen, p) is int c)
            return c is 0 or 2 ? Cursors.SizeNWSE : Cursors.SizeNESW;
        if (translated && RegionEdits.At(view.Regions(page) ?? Array.Empty<TextRegion>(), hx, hy, true, 0) is { Translation: not null })
            return Cursors.SizeAll;
        return Cursors.Cross;
    }

    public void MouseUp()
    {
        Drag mode = drag;
        OcrBox? box = preview;
        TextRegion? region = dragRegion;
        int page = dragPage;
        drag = Drag.None;
        preview = null;
        dragRegion = null;
        view.Repaint();
        if (box is not OcrBox b || b.Width < 4 || b.Height < 4) return;
        if (mode == Drag.NewArea) AreaDrawn?.Invoke(page, b);
        else if (mode is Drag.Move or Drag.Resize && region != null) Placed?.Invoke(page, region, b);
    }

    public bool KeyDown(KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Delete || choice.Region is not TextRegion r || choice.Page < 0) return false;
        Delete?.Invoke(choice.Page, r);
        return true;
    }

    /// <summary>Rahmen der Textstellen einer Seite, die gewählte hervorgehoben, beim Ziehen der neue Kasten.</summary>
    public void Paint(Graphics g, int page)
    {
        IReadOnlyList<TextRegion> regions = view.Regions(page) ?? Array.Empty<TextRegion>();
        var smoothing = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.None;
        foreach (TextRegion b in regions)
        {
            bool chosen = choice.Page == page && ReferenceEquals(choice.Region, b);
            if (translated && b.Translation == null && !chosen) continue;
            RectangleF r = view.ToScreen(page, translated && b.Translation != null ? RegionEdits.TranslatedBox(b) : b.Box);
            if (chosen)
            {
                using var fill = new SolidBrush(Color.FromArgb(40, Palette.Accent));
                using var pen = new Pen(Palette.Accent, 2.5f);
                g.FillRectangle(fill, r);
                g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
                if (translated && b.Translation != null)
                    foreach (RectangleF h in Handles(r))
                    {
                        using var white = new SolidBrush(Color.White);
                        g.FillRectangle(white, h);
                        using var border = new Pen(Palette.Accent, 1.5f);
                        g.DrawRectangle(border, h.X, h.Y, h.Width, h.Height);
                    }
            }
            else if (translated)
            {
                using var pen = new Pen(Color.FromArgb(170, Palette.Accent), 1.2f) { DashStyle = DashStyle.Dash };
                g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            }
            else
            {
                using var pen = new Pen(Color.FromArgb((int)TextRegions.FrameColor(b.State)), 1.5f);
                g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            }
        }
        if (preview is OcrBox p && page == dragPage)
        {
            RectangleF r = view.ToScreen(page, p);
            using var fill = new SolidBrush(Color.FromArgb(50, Palette.Accent));
            using var pen = new Pen(Palette.Accent, 2f) { DashStyle = DashStyle.Dash };
            g.FillRectangle(fill, r);
            g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
        }
        g.SmoothingMode = smoothing;
    }

    private IEnumerable<RectangleF> Handles(RectangleF r)
    {
        float h = Handle;
        yield return new RectangleF(r.Left - h / 2, r.Top - h / 2, h, h);
        yield return new RectangleF(r.Right - h / 2, r.Top - h / 2, h, h);
        yield return new RectangleF(r.Right - h / 2, r.Bottom - h / 2, h, h);
        yield return new RectangleF(r.Left - h / 2, r.Bottom - h / 2, h, h);
    }

    private int? CornerAt(int page, TextRegion b, Point p)
    {
        RectangleF r = view.ToScreen(page, RegionEdits.TranslatedBox(b));
        int i = 0;
        foreach (RectangleF h in Handles(r))
        {
            if (RectangleF.Inflate(h, 3, 3).Contains(p)) return i;
            i++;
        }
        return null;
    }

    private static OcrBox Moved(OcrBox box, double dx, double dy, double pw, double ph) => box with
    {
        X = Math.Clamp(box.X + dx, 0, Math.Max(0, pw - box.Width)),
        Y = Math.Clamp(box.Y + dy, 0, Math.Max(0, ph - box.Height)),
    };

    private static OcrBox Resized(OcrBox box, int corner, double x, double y)
    {
        double left = box.X, top = box.Y, right = box.Right, bottom = box.Bottom;
        if (corner is 0 or 3) left = x; else right = x;
        if (corner is 0 or 1) top = y; else bottom = y;
        return OcrBox.FromEdges(Math.Min(left, right), Math.Min(top, bottom), Math.Max(left, right), Math.Max(top, bottom));
    }
}
