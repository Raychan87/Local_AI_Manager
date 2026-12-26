using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Local_AI_Manager;

/// <summary>Farbschlüssel aus App.axaml (Hell/Dunkel) – wie ThemeColors unter Windows.</summary>
internal static class K
{
    public const string Background = "LkBackground", Surface = "LkSurface", Border = "LkBorder", Text = "LkText", Dimmed = "LkDimmed",
                        Accent = "LkAccent", AccentDark = "LkAccentDark", AccentHover = "LkAccentHover",
                        Red = "LkRed", Yellow = "LkYellow", Green = "LkGreen", Blue = "LkBlue",
                        Purple = "LkPurple";   // festes Lila für Diagramme (folgt nicht dem Akzent)

    /// <summary>Vordergrund an eine Theme-Farbe binden (folgt dem Wechsel Hell/Dunkel).</summary>
    public static T Fg<T>(this T c, string key) where T : Control
    {
        c.Bind(TextElement.ForegroundProperty, c.GetResourceObservable(key));
        return c;
    }

    /// <summary>Hintergrund an eine Theme-Farbe binden.</summary>
    public static T Bg<T>(this T c, string key) where T : Control
    {
        AvaloniaProperty p = c switch
        {
            Avalonia.Controls.Border => Avalonia.Controls.Border.BackgroundProperty,
            Panel => Panel.BackgroundProperty,
            _ => Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty,
        };
        c.Bind(p, c.GetResourceObservable(key));
        return c;
    }
}

/// <summary>Text zeichnen wie TextRenderer unter Windows: einzeilig, mit „…“ am Ende, links/rechts, oben/mittig.</summary>
internal static class Draw
{
    public const double FontSize = 13, Small = FontSize * 0.88;
    private static readonly Typeface Regular = new(FontFamily.Default);
    private static readonly Typeface SemiBold = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    public static FormattedText Format(string text, double size, IBrush brush, bool bold = false, double maxWidth = double.PositiveInfinity)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? SemiBold : Regular, size, brush)
        {
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        if (double.IsFinite(maxWidth)) ft.MaxTextWidth = Math.Max(1, maxWidth);
        return ft;
    }

    public static double Width(string text, double size = FontSize, bool bold = false) => Format(text, size, Brushes.Black, bold).Width;

    public static void Text(DrawingContext g, string text, Rect r, string color, double size = FontSize, bool bold = false,
                            bool right = false, bool vcenter = false, bool center = false)
    {
        if (text.Length == 0 || r.Width <= 1) return;
        FormattedText ft = Format(text, size, Ui.Brush(color), bold, r.Width);
        double x = right ? r.Right - ft.Width : center ? r.X + (r.Width - ft.Width) / 2 : r.X;
        double y = vcenter ? r.Y + (r.Height - ft.Height) / 2 : r.Y;
        g.DrawText(ft, new Point(x, y));
    }

    public static IBrush WithAlpha(string color, double opacity) =>
        Ui.Brush(color) is ISolidColorBrush b ? new SolidColorBrush(b.Color, opacity) : Brushes.Transparent;
}

/// <summary>Selbst gezeichneter Listeneintrag (wie DrawMode.OwnerDraw unter Windows).</summary>
internal sealed class DrawnRow : Control
{
    private readonly Action<DrawingContext, Rect> draw;

    public DrawnRow(double height, Action<DrawingContext, Rect> draw)
    {
        Height = height;
        this.draw = draw;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public override void Render(DrawingContext context) => draw(context, new Rect(Bounds.Size));
}

/// <summary>Fläche mit dünnem Rahmen – Karte im festen Raster. Inhalt mit festen Koordinaten in <see cref="Inner"/>.</summary>
internal sealed class Card : Border
{
    public Canvas Inner { get; } = new();

    public Card()
    {
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Child = Inner;
        Bind(BorderBrushProperty, this.GetResourceObservable(K.Border));
    }
}

/// <summary>
/// Umschalter für die Betriebsart: Nur VRAM · RAM + VRAM · Nur CPU (llama.cpp) bzw. Nur VRAM · RAM + VRAM (exllamav3). Jedes Feld zeigt
/// unter dem Titel, ob das Modell bei den aktuellen Einstellungen (Kontext, KV-Cache) dafür geeignet ist – grün, gelb, rot.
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
        Cursor = new Cursor(StandardCursorType.Hand);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        PropertyChanged += (_, e) => { if (e.Property == IsEnabledProperty) InvalidateVisual(); };
    }

    public int Selected
    {
        get => selected;
        set { if (selected != value) { selected = value; InvalidateVisual(); } }
    }

    /// <summary>Titel der Felder (2 oder 3).</summary>
    public string[] Titles
    {
        get => titles;
        set { titles = value; checks = new (Fitness, string)?[value.Length]; InvalidateVisual(); }
    }

    public void SetChecks(ModeCheck?[] value) => SetChecks(value.Select(c => c == null ? ((Fitness, string)?)null : (c.Fit, c.Text)).ToArray());

    public void SetChecks(ExlModeCheck?[] value) => SetChecks(value.Select(c => c == null ? ((Fitness, string)?)null : (c.Fit, c.Text)).ToArray());

    private void SetChecks((Fitness Fit, string Text)?[] value)
    {
        checks = value.Length == titles.Length ? value : new (Fitness, string)?[titles.Length];
        InvalidateVisual();
    }

    public static string ColorOf(Fitness f) => f switch
    {
        Fitness.Good => K.Green,
        Fitness.Tight => K.Yellow,
        Fitness.Bad => K.Red,
        _ => K.Dimmed,
    };

    private Rect Segment(int i)
    {
        const double gap = 6;
        int n = titles.Length;
        double w = (Bounds.Width - (n - 1) * gap - 1) / n;
        return new Rect(i * (w + gap) + 0.5, 0.5, Math.Max(0, w), Math.Max(0, Bounds.Height - 1));
    }

    private int HitTest(Point p)
    {
        for (int i = 0; i < titles.Length; i++) if (Segment(i).Contains(p)) return i;
        return -1;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        int h = HitTest(e.GetPosition(this));
        if (h != hover) { hover = h; InvalidateVisual(); }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        hover = -1;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        int i = HitTest(e.GetPosition(this));
        if (i >= 0 && IsEffectivelyEnabled) Chosen?.Invoke(i);
    }

    public override void Render(DrawingContext g)
    {
        for (int i = 0; i < titles.Length; i++)
        {
            Rect r = Segment(i);
            bool sel = i == selected;
            string back = sel ? K.AccentDark : i == hover && IsEffectivelyEnabled ? K.AccentHover : K.Surface;
            g.DrawRectangle(Ui.Brush(back), new Pen(Ui.Brush(sel ? K.Accent : K.Border), sel ? 2 : 1), r, 6, 6);
            double half = r.Height / 2;
            FormattedText t = Draw.Format(titles[i], Draw.FontSize, Ui.Brush(IsEffectivelyEnabled ? K.Text : K.Dimmed), true, r.Width - 8);
            g.DrawText(t, new Point(r.X + (r.Width - t.Width) / 2, r.Y + half - 1 - t.Height));
            if (checks[i] is (Fitness fit, string text))
            {
                FormattedText c = Draw.Format(text, Draw.FontSize * 0.85, Ui.Brush(ColorOf(fit)), false, r.Width - 8);
                g.DrawText(c, new Point(r.X + (r.Width - c.Width) / 2, r.Y + half + 1));
            }
        }
    }
}

/// <summary>
/// Zwei gestapelte Balken: oben der Grafikspeicher (Gewichte, Kontext, Puffer, Bild gegen den VRAM der Karte), darunter der
/// Arbeitsspeicher (Gewichte und Kontext, die im RAM liegen, gegen den RAM des PCs; gestrichelt: jetzt frei). So sieht man,
/// wie sich das Modell bei der gewählten Betriebsart auf VRAM und RAM verteilt. Gelbe Dreiecke: gemessene Werte.
/// </summary>
internal sealed class MemoryBar : Control
{
    private Estimate? s;
    private long gpuTotal, ramTotal, ramFree;
    private long? measuredGpu, measuredRam;
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo(Lang.IsGerman ? "de-DE" : "en-US");   // Zahlen wie in der Sprache der Oberfläche
    private static readonly DashStyle Dashes = new(new double[] { 3, 3 }, 0);

    public MemoryBar() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public void Set(Estimate? estimate, long gpuTotalBytes, long? measuredGpuBytes, long ramTotalBytes = 0, long ramFreeBytes = 0, long? measuredRamBytes = null)
    {
        s = estimate;
        gpuTotal = gpuTotalBytes;
        measuredGpu = measuredGpuBytes;
        ramTotal = ramTotalBytes;
        ramFree = ramFreeBytes;
        measuredRam = measuredRamBytes;
        InvalidateVisual();
    }

    private static string G(long b) => (b / 1073741824.0).ToString("0.0", De);

    private static void Triangle(DrawingContext g, IBrush b, Point a, Point c, Point d)
    {
        var geo = new StreamGeometry();
        using (StreamGeometryContext ctx = geo.Open())
        {
            ctx.BeginFigure(a, true);
            ctx.LineTo(c);
            ctx.LineTo(d);
            ctx.EndFigure(true);
        }
        g.DrawGeometry(b, null, geo);
    }

    public override void Render(DrawingContext g)
    {
        double width = Bounds.Width;
        const double small = Draw.FontSize * 0.85, labelW = 42, sumW = 96, h = 14;
        double trackW = Math.Max(60, width - labelW - sumW);

        var vram = s == null ? Array.Empty<(string, long, IBrush)>() : new (string Name, long Bytes, IBrush Color)[]
        {
            (Lang.T("models.weights"), s.Weights, Ui.Brush(K.Purple)), (Lang.T("models.context"), s.Context, Ui.Brush(K.Blue)),
            (Lang.T("models.buffer"), s.Buffer, Ui.Brush(K.Yellow)), (Lang.T(s.WithLora ? "lora.imageAndLora" : "models.image"), s.Image, Ui.Brush(K.Green)),
        };
        long gpuUse = s?.Gpu ?? 0;
        Row(0, "VRAM", vram, gpuUse, gpuTotal, gpuTotal > 0 ? gpuTotal - LlamaModels.Reserve : 0, measuredGpu,
            gpuTotal > 0 ? $"{G(gpuUse)} / {G(gpuTotal)} GB" : $"{G(gpuUse)} GB", gpuUse == 0 ? Lang.T("models.notUsed") : null);

        var ram = s == null ? Array.Empty<(string, long, IBrush)>() : new (string Name, long Bytes, IBrush Color)[]
        {
            (Lang.T("models.weights"), s.WeightsRam, Ui.Brush(K.Purple)), (Lang.T("models.context"), s.ContextRam, Ui.Brush(K.Blue)),
        };
        long ramUse = s?.Ram ?? 0;
        Row(32, "RAM", ram, ramUse, ramTotal, ramTotal > 0 ? ramFree : 0, measuredRam,
            ramTotal > 0 ? $"{G(ramUse)} / {G(ramTotal)} GB" : $"{G(ramUse)} GB", ramUse < (64L << 20) ? Lang.T("models.hardlyUsed") : null);

        // Legende: je Speicher eine Zeile mit den Anteilen in GB (bricht bei Platzmangel um), dann die Messwerte
        double lx = 0, ly = 66;
        const double lineH = 18;
        void NewLine() { lx = labelW; ly += lineH; }
        void Lead(string t)
        {
            g.DrawText(Draw.Format(t, small, Ui.Brush(K.Dimmed), true), new Point(0, ly + 2));
            lx = labelW;
        }
        void Item(Action<double> mark, string t)
        {
            double w = 14 + Draw.Width(t, small);
            if (lx > labelW && lx + w > width) NewLine();
            mark(lx);
            g.DrawText(Draw.Format(t, small, Ui.Brush(K.Dimmed)), new Point(lx + 14, ly + 2));
            lx += w + 8;
        }
        void Dot(IBrush c, string name, long bytes) =>
            Item(x => g.DrawRectangle(c, null, new Rect(x, ly + 5, 10, 10), 3, 3), $"{name} {G(bytes)}");
        if (s != null)
        {
            Lead("VRAM");
            Dot(Ui.Brush(K.Purple), Lang.T("models.weights"), s.Weights);
            Dot(Ui.Brush(K.Blue), Lang.T("models.context"), s.Context);
            Dot(Ui.Brush(K.Yellow), Lang.T("models.buffer"), s.Buffer);
            if (s.Image > 0) Dot(Ui.Brush(K.Green), Lang.T(s.WithLora ? "lora.imageAndLora" : "models.image"), s.Image);
            ly += lineH;
            Lead("RAM");
            Dot(Ui.Brush(K.Purple), Lang.T("models.weights"), s.WeightsRam);
            Dot(Ui.Brush(K.Blue), Lang.T("models.context"), s.ContextRam);
            if (ramTotal > 0)
                Item(x => g.DrawLine(new Pen(Ui.Brush(K.Dimmed), 1) { DashStyle = Dashes }, new Point(x + 5, ly + 3), new Point(x + 5, ly + 16)), Lang.T("models.freeNow"));
            ly += lineH;
        }
        if (measuredGpu != null || measuredRam != null)
        {
            Triangle(g, Ui.Brush(K.Yellow), new Point(0, ly + 15), new Point(10, ly + 15), new Point(5, ly + 5));
            string t = Lang.T("models.measured") + (measuredGpu is long mg ? $" VRAM {G(mg)} GB" : "") + (measuredGpu != null && measuredRam != null ? " ·" : "") +
                       (measuredRam is long mr ? $" RAM {G(mr)} GB" : "");
            g.DrawText(Draw.Format(t, small, Ui.Brush(K.Yellow)), new Point(14, ly + 2));
        }

        void Row(double y, string label, (string Name, long Bytes, IBrush Color)[] parts, long use, long total, long mark, long? measured, string sum, string? empty)
        {
            Draw.Text(g, label, new Rect(0, y, labelW, h + 4), K.Text, small, bold: true, vcenter: true);
            var track = new Rect(labelW, y + 2, trackW, h);
            var rounded = new RoundedRect(track, h / 2);
            g.DrawRectangle(Ui.Brush(Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light ? K.Border : K.Surface), null, rounded);
            Draw.Text(g, sum, new Rect(track.Right + 6, y, sumW - 6, h + 4), total > 0 && use > total ? K.Red : K.Text, small, right: true, vcenter: true);
            double scale = Math.Max(Math.Max(total, use), measured ?? 0) * 1.02;
            if (empty != null)
                Draw.Text(g, empty, new Rect(track.X + 8, track.Y, track.Width, h), K.Dimmed, small, vcenter: true);
            else if (scale > 0)
            {
                double x = track.X;
                using (g.PushClip(rounded))
                {
                    foreach (var (_, bytes, color) in parts)
                    {
                        double w = bytes / scale * track.Width;
                        if (w <= 0) continue;
                        g.DrawRectangle(color, null, new Rect(x, track.Y, w, h));
                        x += w;
                    }
                    if (total > 0 && use > total)
                    {
                        double gx0 = track.X + total / scale * track.Width;
                        g.DrawRectangle(Draw.WithAlpha(K.Red, 0.47), null, new Rect(gx0, track.Y, Math.Max(0, x - gx0), h));
                    }
                }
                if (total > 0)
                {
                    double gx = track.X + total / scale * track.Width;
                    g.DrawLine(new Pen(Ui.Brush(K.Text), 2), new Point(gx, track.Y - 2), new Point(gx, track.Bottom + 2));
                    if (mark > 0)
                    {
                        double rx = track.X + mark / scale * track.Width;
                        g.DrawLine(new Pen(Ui.Brush(K.Dimmed), 1) { DashStyle = Dashes }, new Point(rx, track.Y), new Point(rx, track.Bottom));
                    }
                }
            }
            // Gemessen: gelbes Dreieck unter dem Balken, Wert daneben (links davon, wenn rechts kein Platz ist)
            if (measured is long m && m > 0 && scale > 0)
            {
                double mx = track.X + m / scale * track.Width;
                Triangle(g, Ui.Brush(K.Yellow), new Point(mx - 5, track.Bottom + 9), new Point(mx + 5, track.Bottom + 9), new Point(mx, track.Bottom + 2));
                FormattedText ft = Draw.Format(G(m) + " GB", small, Ui.Brush(K.Yellow));
                double tx = mx + 8 + ft.Width <= width ? mx + 7 : mx - 7 - ft.Width;
                g.DrawText(ft, new Point(tx, track.Bottom + 1));
            }
        }
    }
}

/// <summary>
/// Alias anlegen: Name (hinter dem festen Präfix der Engine) und ID für die API. Die ID folgt dem Namen, bis man sie selbst ändert.
/// Ergebnis: Name und ID, null = abgebrochen.
/// </summary>
internal sealed class AliasWindow : Window
{
    private readonly TaskCompletionSource<(string Name, string Id)?> result = new();

    private AliasWindow(string prefix, string baseName, string baseId, ISet<string> usedIds)
    {
        Title = AppInfo.Versioned(Lang.T("models.createAlias"));
        Icon = Ui.AppIcon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 10, Width = 540 };
        panel.Children.Add(Ui.Text(Lang.T("models.copyOf0With", baseName) +
                                   Lang.T("models.differentContextAppearsIn") +
                                   Lang.T("models.aliasReloads")));
        var name = new TextBox { Width = 300 };
        var id = new TextBox { Width = 300 };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 14, RowSpacing = 6 };
        TextBlock Caption(string t, int row)
        {
            TextBlock c = Ui.Text(t, "dimmed");
            c.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(c, row);
            grid.Children.Add(c);
            return c;
        }
        Caption(Lang.T("models.name"), 0);
        Caption(Lang.T("models.idForTheApi"), 1);
        TextBlock pre = Ui.Text(prefix.Trim(), "dimmed");
        pre.VerticalAlignment = VerticalAlignment.Center;
        StackPanel nameRow = Ui.Row(pre, name);
        nameRow.Spacing = 6;
        Grid.SetColumn(nameRow, 1);
        grid.Children.Add(nameRow);
        Grid.SetColumn(id, 1);
        Grid.SetRow(id, 1);
        id.HorizontalAlignment = HorizontalAlignment.Left;
        grid.Children.Add(id);
        panel.Children.Add(grid);
        TextBlock error = Ui.Text("", "red");
        panel.Children.Add(error);

        // ID folgt dem Namen, bis sie von Hand geändert wird
        bool idTouched = false, setting = false;
        string Suggest(string n) => ConfigFile.FreeId(baseId + "-" + (n.Trim().Length > 0 ? n : "alias"), usedIds);
        name.OnText(() => { if (idTouched) return; setting = true; id.Text = Suggest(name.Text ?? ""); setting = false; });
        id.OnText(() => { if (!setting) idTouched = true; });
        name.Text = ModelBlock.WithoutPrefix(baseName) + " ";
        setting = true;
        id.Text = Suggest("");
        setting = false;

        Button cancel = Ui.Button(Lang.T("models.cancel"), Close);
        cancel.IsCancel = true;
        Button ok = Ui.Button(Lang.T("models.createAlias"), () =>
        {
            string n = (name.Text ?? "").Trim(), i = (id.Text ?? "").Trim();
            if (n.Length == 0) { error.Text = Lang.T("models.pleaseEnterAName"); return; }
            if (!Regex.IsMatch(i, @"^[A-Za-z0-9][A-Za-z0-9._-]*$")) { error.Text = Lang.T("models.theIdMayOnly"); return; }
            if (usedIds.Contains(i)) { error.Text = Lang.T("models.theId0Already", i); return; }
            result.TrySetResult((prefix + n, i));
            Close();
        }, accent: true);
        ok.IsDefault = true;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(cancel);
        row.Children.Add(ok);
        panel.Children.Add(row);
        Content = panel;
        Opened += (_, _) => { name.Focus(); name.CaretIndex = name.Text?.Length ?? 0; };
        Closed += (_, _) => result.TrySetResult(null);
    }

    public static Task<(string Name, string Id)?> ShowAsync(Window owner, string prefix, string baseName, string baseId, ISet<string> usedIds)
    {
        var w = new AliasWindow(prefix, baseName, baseId, usedIds);
        _ = w.ShowDialog(owner);
        return w.result.Task;
    }
}

/// <summary>Dateien und Ordner: Papierkorb (gio trash) und Verschieben über Laufwerksgrenzen hinweg.</summary>
internal static class FileOps
{
    /// <summary>Datei oder Ordner in den Papierkorb des Desktops legen (gio trash); Fehler als Ausnahme.</summary>
    public static void Trash(string path)
    {
        var info = new ProcessStartInfo("gio") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "trash", "--", path }) info.ArgumentList.Add(a);
        Process? p;
        try { p = Process.Start(info); }
        catch (Exception ex) { throw new Exception(Lang.T("models.recycleBinNotPossible") + ex.Message); }
        using (p)
        {
            if (p == null) throw new Exception(Lang.T("models.recycleBinNotPossible2"));
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new Exception(Lang.T("models.0CouldNotBe", Path.GetFileName(path), err.Trim()));
        }
        ManagerLog.Event($"Papierkorb: {path}");
    }

    /// <summary>
    /// Datei im Dateimanager markieren (org.freedesktop.FileManager1, z. B. Nautilus, Dolphin, Nemo); sonst den Ordner öffnen.
    /// Bei einem Ordner wird er selbst geöffnet.
    /// </summary>
    public static void ShowInFolder(string path)
    {
        if (Directory.Exists(path)) { Shell.Open(path); return; }
        if (!File.Exists(path)) return;
        string uri = new Uri(path).AbsoluteUri;
        if (Shell.Output("dbus-send", "--session", "--print-reply", "--dest=org.freedesktop.FileManager1", "--type=method_call",
                         "/org/freedesktop/FileManager1", "org.freedesktop.FileManager1.ShowItems", "array:string:" + uri, "string:") != null) return;
        if (Path.GetDirectoryName(path) is string folder) Shell.Open(folder);
    }

    /// <summary>Ordner verschieben; liegt das Ziel auf einem anderen Laufwerk, wird kopiert und danach gelöscht.</summary>
    public static void MoveDirectory(string source, string target)
    {
        try { Directory.Move(source, target); return; }
        catch (IOException) when (!Directory.Exists(target)) { }
        Copy(source, target);
        Directory.Delete(source, true);

        static void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
            foreach (string d in Directory.GetDirectories(from)) Copy(d, Path.Combine(to, Path.GetFileName(d)));
        }
    }
}
