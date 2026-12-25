using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;

namespace Local_AI_Manager;

/// <summary>
/// Rahmenloses Fenster mit durchsichtigem Hintergrund und weichen Kanten (UpdateLayeredWindow): nimmt nie den Fokus, steht nicht in
/// der Taskleiste. Klicks auf durchsichtige Stellen gehen an das Fenster darunter.
/// </summary>
internal abstract class LayeredWindow : Form
{
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeSize { public int Width, Height; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BlendFunction { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant, Colors;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr screen, ref NativePoint position, ref NativeSize size, IntPtr source,
                                                   ref NativePoint sourcePosition, int colorKey, ref BlendFunction blend, int flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    private const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000;
    private const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;

    private IntPtr memory, dib, oldBitmap, bits;
    private Size dibSize;

    protected LayeredWindow()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        MinimumSize = Size.Empty;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            p.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return p;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE) { m.Result = MA_NOACTIVATE; return; }
        base.WndProc(ref m);
    }

    // das Bild kommt nur über UpdateLayeredWindow
    protected override void OnPaintBackground(PaintEventArgs e) { }

    /// <summary>Bild (32 Bit, Farben schon mit der Deckkraft verrechnet, oberste Zeile zuerst) an dieser Bildschirmstelle zeigen.</summary>
    protected void Present(byte[] pixels, Size size, Point position)
    {
        if (!IsHandleCreated || size.Width < 1 || size.Height < 1) return;
        if (memory == IntPtr.Zero) memory = CreateCompatibleDC(IntPtr.Zero);
        if (dibSize != size)
        {
            ReleaseBitmap();
            var info = new BitmapInfo { Size = 40, Width = size.Width, Height = -size.Height, Planes = 1, BitCount = 32 };
            dib = CreateDIBSection(memory, ref info, 0, out bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) return;
            oldBitmap = SelectObject(memory, dib);
            dibSize = size;
        }
        Marshal.Copy(pixels, 0, bits, size.Width * size.Height * 4);
        var p = new NativePoint { X = position.X, Y = position.Y };
        var s = new NativeSize { Width = size.Width, Height = size.Height };
        var zero = new NativePoint();
        var blend = new BlendFunction { Alpha = 255, Format = 1 };   // AC_SRC_OVER, AC_SRC_ALPHA
        UpdateLayeredWindow(Handle, IntPtr.Zero, ref p, ref s, memory, ref zero, 0, ref blend, 2);   // ULW_ALPHA
    }

    private void ReleaseBitmap()
    {
        if (dib == IntPtr.Zero) return;
        SelectObject(memory, oldBitmap);
        DeleteObject(dib);
        dib = IntPtr.Zero;
        dibSize = Size.Empty;
    }

    protected override void Dispose(bool disposing)
    {
        ReleaseBitmap();
        if (memory != IntPtr.Zero) { DeleteDC(memory); memory = IntPtr.Zero; }
        base.Dispose(disposing);
    }

    /// <summary>Pixel eines Bildes im Format von <see cref="Present"/>.</summary>
    protected static byte[] Pixels(Bitmap b)
    {
        BitmapData d = b.LockBits(new Rectangle(Point.Empty, b.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            var data = new byte[b.Width * b.Height * 4];
            for (int y = 0; y < b.Height; y++) Marshal.Copy(d.Scan0 + y * d.Stride, data, y * b.Width * 4, b.Width * 4);
            return data;
        }
        finally { b.UnlockBits(d); }
    }
}

/// <summary>
/// Der Fuchs: zeigt, was die lokale KI gerade tut (<see cref="AssistantDirector"/>). Ist das Statusfenster offen, sitzt er auf dessen
/// Oberkante, sonst auf der Taskleiste oder, wenn man ihn wegzieht, frei auf dem Desktop. Ziehen verschiebt ihn, Linksklick öffnet oder schließt das Statusfenster, Rechtsklick zeigt das
/// Tray-Menü. Läuft auf seinem Bildschirm etwas im Vollbild (Spiele, Filme, Bilder), liegt er wie die Taskleiste dahinter;
/// nur im Präsentationsmodus verschwindet er.
/// </summary>
internal sealed class AssistantWindow : LayeredWindow
{
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int size);

    /// <summary>Eine geladene Animation: fertige Einzelbilder in Bildschirmgröße, auf den belegten Bereich zugeschnitten.</summary>
    private sealed record Clip(string Name, float Scale, float Legs, Size Size, Point Offset, byte[][] Frames);

    private readonly AssistantCatalog catalog;
    private readonly AssistantDirector director = new(DateTime.Now);
    private readonly System.Windows.Forms.Timer timer = new();
    private readonly AssistantBubble bubble = new();
    private readonly Func<StatusWindow?> statusWindow;
    private Clip? clip;
    private Clip? previous;        // geht gerade in clip über
    private long changeStart, previousStart;
    private DateTime shownSince;   // seit wann die jetzige Animation läuft
    private byte[] mixed = Array.Empty<byte>();
    private IntPtr fullscreenWindow;
    private string? loading;       // Animation, die gerade im Hintergrund geladen wird
    private DateTime retryLoad;
    private long clipStart;
    private bool hover, closing, seated;
    private bool lowered;          // liegt gerade hinter einem Vollbild-Fenster
    private Point? pressed;        // Maus gedrückt: Startpunkt, danach evtl. Ziehen
    private bool dragging;
    private Point dragOrigin;      // Körpermitte und Boden bzw. Kante beim Drücken
    private (int X, int Y)? free = AssistantSettings.FreePlace, taskbar = AssistantSettings.TaskbarPlace;   // free null = Taskleiste
    private int edgeOffset = AssistantSettings.EdgeOffset;

    /// <summary>Linksklick auf den Fuchs.</summary>
    public event Action? Clicked;

    /// <param name="statusWindow">Liefert das Statusfenster (null, solange es noch nie geöffnet wurde).</param>
    public AssistantWindow(ContextMenuStrip menu, Icon icon, Func<StatusWindow?> statusWindow)
    {
        this.statusWindow = statusWindow;
        Icon = icon;
        Text = "Local AI Manager";
        ContextMenuStrip = menu;
        Cursor = Cursors.Hand;
        TopMost = true;
        using (Stream s = Resource("animations.json")) catalog = new AssistantCatalog(s);
        bubble.Click += (_, _) => { director.DismissBubble(DateTime.Now); bubble.Hide(); };
        LoadIdle();
        AssistantSettings.IdleChanged += LoadIdle;
        timer.Interval = 1000 / catalog.Fps;
        timer.Tick += (_, _) => Step();
        timer.Start();
    }

    private bool onlyWithStatus;

    private void LoadIdle()
    {
        director.SetIdle(AssistantSettings.Idle, DateTime.Now);
        onlyWithStatus = AssistantSettings.OnlyWithStatus;
    }

    private static Stream Resource(string name) =>
        typeof(AssistantWindow).Assembly.GetManifestResourceStream("Assistant/" + name) ?? throw new FileNotFoundException("Assistant/" + name);

    /// <summary>Neuer Zustand des Managers (aus dem Takt des Tray-Programms).</summary>
    public void Update(AppState z) => director.Update(z, DateTime.Now);

    /// <summary>Fehler in der Sprechblase zeigen.</summary>
    public void ReportError(string text) => director.ReportError(text, DateTime.Now);

    // ------------------------------------------------------------------ Takt

    private void Step()
    {
        if (closing || IsDisposed) return;
        DateTime now = DateTime.Now;
        StatusWindow? host = Host();
        int state = 0;
        if (host == null) SHQueryUserNotificationState(out state);
        // auf der Kante gehört er zum Statusfenster: ein Vollbild-Programm verdeckt beide; sonst legt er sich dahinter, wie die Taskleiste
        bool covered = host == null && Fullscreen();
        if (state == 4 || onlyWithStatus && !StatusOpen())   // 4 = Präsentationsmodus
        {
            if (Visible) Hide();
            if (bubble.Visible) bubble.Hide();
            return;
        }

        Seat(host);
        float scale = (host?.DeviceDpi ?? ScreenDpi()) / 96f;
        Rectangle? bar = host == null && free == null ? Taskbar(TaskbarScreen()) : null;
        bool edge = host != null || bar != null;
        // Beine auf den Platz bis zum Bildschirmrand kürzen (die Taskleiste ist etwas niedriger als die Beine lang)
        float legs = bar is Rectangle b ? Math.Clamp(b.Height / (LegLength * scale), 0.5f, 1) : 1;
        Lower(covered);
        if (covered && state == 3) return;   // Spiel im Vollbild: nicht weiter zeichnen
        if (bar != null && !covered) StayAboveTaskbar();
        if (Pointed()) pointedUntil = now.AddSeconds(0.6);   // etwas Nachlauf für den Weg zwischen Fenster, Fuchs und Blase
        bool pointed = now < pointedUntil;
        director.Point(pointed);
        AssistantAnimation wanted = catalog.Find(dragging && host == null ? "listening" : director.Scene(now, hover, edge), edge);
        if ((clip == null || clip.Name != wanted.Name || clip.Scale != scale || clip.Legs != legs) && loading == null && previous == null && now >= retryLoad
            && (now - shownSince >= MinShown || clip == null || clip.Scale != scale || Edge(clip) != edge || wanted.Name.StartsWith("error") || hover || pointed || dragging))
            _ = LoadAsync(wanted, scale, legs);
        if (clip == null) return;

        // Beim Wechsel zwischen Kante und Boden bis zur neuen Animation das alte Bild am alten Platz lassen
        if (Edge(clip) == edge || dragging) anchor = Place(host, clip.Scale);
        if (!Visible) Show();
        double change = previous == null ? 1 : Stopwatch.GetElapsedTime(changeStart).TotalMilliseconds / ChangeMs;
        if (change < 1) PresentChange(previous!, clip, (float)change);
        else
        {
            if (previous != null) { previous = null; timer.Interval = 1000 / catalog.Fps; }
            Present(clip.Frames[Frame(clip, clipStart)], clip.Size, new Point(anchor.X + clip.Offset.X, anchor.Y + clip.Offset.Y));
        }

        if (covered) return;   // niemand sieht sie: Meldungen warten
        string? text = director.Bubble(now);
        if (text == null) { if (bubble.Visible) bubble.Hide(); }
        else bubble.ShowText(text, director.ErrorShown(now) ? ThemeColors.Red : ThemeColors.Accent, clip.Scale, new Rectangle(anchor.X + clip.Offset.X, anchor.Y + clip.Offset.Y, clip.Size.Width, clip.Size.Height));
    }

    private int Frame(Clip c, long start) => (int)(Stopwatch.GetElapsedTime(start).TotalSeconds * catalog.Fps) % c.Frames.Length;
    private static bool Edge(Clip c) => c.Name.EndsWith("_edge");

    // ------------------------------------------------------------------ Übergang

    private const double ChangeMs = 380;
    private const float Squash = 0.055f;   // so weit duckt er sich in der Mitte des Übergangs
    private static readonly TimeSpan MinShown = TimeSpan.FromSeconds(1.5);   // kürzer zeigt er nichts (Fehler und Maus gehen vor)

    /// <summary>
    /// Zwischenbild beim Wechsel der Animation: Er duckt sich kurz zur Sitzfläche hin, dabei blendet das alte Bild in das neue über.
    /// </summary>
    /// <param name="t">Fortschritt 0 bis 1.</param>
    private void PresentChange(Clip from, Clip to, float t)
    {
        float blend = Math.Clamp((t - 0.3f) / 0.4f, 0, 1);
        blend = blend * blend * (3 - 2 * blend);
        float dip = MathF.Sin(MathF.PI * t);
        float sy = 1 - Squash * dip, sx = 1 + Squash * 0.5f * dip;
        // gemeinsamer Bereich beider Bilder um den Sitzpunkt, mit etwas Rand fürs Breiterwerden
        Rectangle area = Rectangle.Union(new Rectangle(from.Offset, from.Size), new Rectangle(to.Offset, to.Size));
        area.Inflate((int)(6 * to.Scale), 0);
        int length = area.Width * area.Height * 4;
        if (mixed.Length < length) mixed = new byte[length];
        Array.Clear(mixed, 0, length);
        AddScaled(mixed, area, from, from.Frames[Frame(from, previousStart)], sx, sy, 1 - blend);
        AddScaled(mixed, area, to, to.Frames[Frame(to, clipStart)], sx, sy, blend);
        Present(mixed, area.Size, new Point(anchor.X + area.X, anchor.Y + area.Y));
    }

    /// <summary>Einzelbild um den Sitzpunkt (0, 0) gestaucht und mit dieser Deckkraft dazurechnen (Farben schon mit Deckkraft verrechnet).</summary>
    private static void AddScaled(byte[] target, Rectangle area, Clip c, byte[] source, float sx, float sy, float opacity)
    {
        int weight = (int)(opacity * 256);
        if (weight <= 0) return;
        int w = c.Size.Width, h = c.Size.Height, stepX = (int)(65536 / sx);
        for (int y = 0; y < area.Height; y++)
        {
            int v = (int)(((area.Y + y + 0.5f) / sy - c.Offset.Y - 0.5f) * 256);
            int y0 = v >> 8, fy = v & 255;
            if (y0 < 0 || y0 >= h - 1) continue;
            int row = y0 * w * 4, o = y * area.Width * 4;
            int u = (int)(((area.X + 0.5f) / sx - c.Offset.X - 0.5f) * 65536);
            for (int x = 0; x < area.Width; x++, u += stepX, o += 4)
            {
                int x0 = u >> 16;
                if (x0 < 0 || x0 >= w - 1) continue;
                int fx = (u >> 8) & 255, i = row + x0 * 4, below = i + w * 4;
                if ((source[i + 3] | source[i + 7] | source[below + 3] | source[below + 7]) == 0) continue;
                for (int k = 0; k < 4; k++)
                {
                    int top = source[i + k] * (256 - fx) + source[i + 4 + k] * fx, bottom = source[below + k] * (256 - fx) + source[below + 4 + k] * fx;
                    int value = (int)(((long)top * (256 - fy) + (long)bottom * fy) * weight >> 24);
                    target[o + k] = (byte)Math.Min(255, target[o + k] + value);
                }
            }
        }
    }

    // ---------------- Maus

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, int kind);
    private DateTime pointedUntil;

    private bool StatusOpen() => statusWindow() is { IsDisposed: false, Visible: true } w && w.WindowState != FormWindowState.Minimized;

    /// <summary>Maus auf dem Fuchs, der Sprechblase oder dem Statusfenster (und nichts anderes davor)?</summary>
    private bool Pointed()
    {
        IntPtr top = GetAncestor(WindowFromPoint(Cursor.Position), 2);   // GA_ROOT
        return top != IntPtr.Zero && (top == Handle || bubble.IsHandleCreated && top == bubble.Handle || StatusOpen() && top == statusWindow()!.Handle);
    }

    private Point anchor;   // Bildschirmpunkt, auf dem Körpermitte und Boden bzw. Kante liegen

    /// <summary>Animation im Hintergrund entpacken und in Bildschirmgröße bringen; bis dahin läuft die bisherige weiter.</summary>
    private async Task LoadAsync(AssistantAnimation a, float scale, float legs)
    {
        loading = a.Name;
        try
        {
            Clip loaded = await Task.Run(() => LoadClip(a, scale, legs));
            if (closing || IsDisposed) return;
            long now = Stopwatch.GetTimestamp();
            bool change = clip != null && Visible && clip.Scale == loaded.Scale;   // Übergang nur in derselben Größe
            if (change)
            {
                previous = clip;
                previousStart = clipStart;
                changeStart = now;
                timer.Interval = 25;
            }
            // gleich lange Animationen atmen im selben Takt: dort weitermachen, sonst springen Beine und Schweif
            if (!change || clip!.Frames.Length != loaded.Frames.Length) clipStart = now;
            clip = loaded;
            shownSince = DateTime.Now;
        }
        catch (Exception ex)
        {
            retryLoad = DateTime.Now.AddSeconds(30);
            ManagerLog.Write($"Fuchs: Animation {a.Name} lädt nicht: {ex.Message}");
        }
        finally { loading = null; }
    }

    private Clip LoadClip(AssistantAnimation a, float scale, float legs)
    {
        int set = scale > 1f ? 2 : 1;   // über 100 % aus dem doppelt so großen Satz verkleinern bzw. direkt nehmen
        float zoom = scale / set;
        using Stream s = Resource($"{set}x/{a.Name}.png");
        using var sheet = new Bitmap(s);
        // belegter Bereich, 2 Pixel Rand für die Glättung
        int left = Math.Max(0, a.Left - 2), top = Math.Max(0, a.Top - 2);
        int right = Math.Min(catalog.FrameWidth, a.Right + 2), bottom = Math.Min(catalog.FrameHeight, a.Bottom + 2);
        var size = new Size((int)Math.Ceiling((right - left) * scale), (int)Math.Ceiling((bottom - top) * scale));
        int anchorY = a.Name.EndsWith("_edge") ? catalog.EdgeY : catalog.FloorY;
        var offset = new Point((int)Math.Round((left - catalog.CenterX) * scale), (int)Math.Round((top - anchorY) * scale));
        var frames = new byte[a.Frames][];
        using var target = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(target);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = zoom == 1f ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        for (int i = 0; i < a.Frames; i++)
        {
            var source = new RectangleF((i % catalog.Columns * catalog.FrameWidth + left) * set, (i / catalog.Columns * catalog.FrameHeight + top) * set,
                                        size.Width / zoom, size.Height / zoom);
            g.Clear(Color.Transparent);
            g.DrawImage(sheet, new RectangleF(0, 0, size.Width, size.Height), source, GraphicsUnit.Pixel);
            g.Flush();
            frames[i] = Pixels(target);
            if (legs < 1 && anchorY == catalog.EdgeY) ShortenLegs(frames[i], size, -offset.Y, legs);
        }
        return new Clip(a.Name, scale, legs, size, offset, frames);
    }

    private const float LegLength = 53;   // Kante bis Fußspitze bei 96 dpi

    /// <summary>Alles unterhalb der Kante (Zeile edge) auf diesen Anteil stauchen.</summary>
    private static void ShortenLegs(byte[] pixels, Size size, int edge, float part)
    {
        int stride = size.Width * 4;
        for (int y = edge; y < size.Height; y++)   // von oben nach unten: gelesen wird immer weiter unten, nie Überschriebenes
        {
            float from = edge + (y - edge) / part;
            int y0 = (int)from, weight = (int)((from - y0) * 256);
            for (int x = 0; x < stride; x++)
            {
                int a = y0 < size.Height ? pixels[y0 * stride + x] : 0, b = y0 + 1 < size.Height ? pixels[(y0 + 1) * stride + x] : 0;
                pixels[y * stride + x] = (byte)((a * (256 - weight) + b * weight) >> 8);
            }
        }
    }

    // ------------------------------------------------------------------ Platz

    /// <summary>Läuft auf seinem Bildschirm etwas im Vollbild (<see cref="fullscreenWindow"/>)?</summary>
    private bool Fullscreen()
    {
        Screen screen = Screen.FromPoint(Place(null, ScreenDpi() / 96f));
        IntPtr active = GetForegroundWindow();
        if (Covers(active, screen.Bounds)) { fullscreenWindow = active; return true; }
        // Film auf dem einen, Arbeit auf dem anderen Bildschirm: das Vollbild bleibt, auch wenn es gerade nicht aktiv ist
        if (fullscreenWindow != IntPtr.Zero && Covers(fullscreenWindow, screen.Bounds) && !Screen.FromHandle(active).Equals(screen)) return true;
        fullscreenWindow = IntPtr.Zero;
        return false;
    }

    /// <summary>Hinter das Vollbild-Fenster legen bzw. danach wieder nach vorn.</summary>
    private void Lower(bool value)
    {
        const int NoSizeMoveActivate = 0x1 | 0x2 | 0x10;
        if (!value)
        {
            if (!lowered) return;
            lowered = false;
            if (seated) return;   // auf der Kante liegt er mit dem Statusfenster
            foreach (Form f in new Form[] { this, bubble })
                if (f.IsHandleCreated) SetWindowPos(f.Handle, new IntPtr(-1), 0, 0, 0, 0, NoSizeMoveActivate);   // HWND_TOPMOST
            return;
        }
        lowered = true;
        foreach (Form f in new Form[] { this, bubble })
            if (f.IsHandleCreated && f.Visible && !Above(fullscreenWindow, f.Handle)) SetWindowPos(f.Handle, fullscreenWindow, 0, 0, 0, 0, NoSizeMoveActivate);
    }

    /// <summary>Liegt upper irgendwo über lower?</summary>
    private static bool Above(IntPtr upper, IntPtr lower)
    {
        int steps = 0;
        for (IntPtr w = GetWindow(lower, 3); w != IntPtr.Zero && steps < 500; w = GetWindow(w, 3), steps++) if (w == upper) return true;   // GW_HWNDPREV
        return false;
    }

    private static bool Covers(IntPtr window, Rectangle screen)
    {
        if (window == IntPtr.Zero || window == GetShellWindow() || window == GetDesktopWindow() || !IsWindowVisible(window) || IsIconic(window) || !GetWindowRect(window, out NativeRect r)) return false;
        var name = new StringBuilder(64);
        GetClassName(window, name, name.Capacity);
        if (name.ToString() is "Progman" or "WorkerW" or "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "ForegroundStaging") return false;   // Desktop, Alt+Tab
        var bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        if (bounds == screen) return true;
        const int GWL_STYLE = -16, WS_CAPTION = 0xC00000;
        // nur maximiert (bei ausgeblendeter Taskleiste ragt so ein Fenster über den ganzen Bildschirm) ist kein Vollbild
        return bounds.Contains(screen) && !(IsZoomed(window) && (GetWindowLong(window, GWL_STYLE) & WS_CAPTION) == WS_CAPTION);
    }

    /// <summary>Statusfenster, auf dem er sitzen kann: sichtbar, nicht minimiert und mit genug Platz darüber.</summary>
    private StatusWindow? Host()
    {
        if (statusWindow() is not { IsDisposed: false, Visible: true } w || w.WindowState == FormWindowState.Minimized) return null;
        int needed = (int)(catalog.EdgeY * w.DeviceDpi / 96f);
        return w.Top - needed >= Screen.FromControl(w).Bounds.Top ? w : null;
    }

    /// <summary>
    /// Auf der Kante gehört er zum Statusfenster (liegt genau darüber und mit ihm hinter anderen Fenstern), frei liegt er über allen.
    /// </summary>
    private void Seat(StatusWindow? host)
    {
        if (seated == (host != null) && Owner == host) return;
        seated = host != null;
        previous = null;
        timer.Interval = 1000 / catalog.Fps;
        if (Visible) Hide();   // mit einem minimierten Besitzer blendet Windows das Fenster selbst aus: danach neu zeigen
        if (bubble.Visible) bubble.Hide();
        TopMost = host == null;
        Owner = host;
        bubble.TopMost = host == null;
        bubble.Owner = host;
    }

    // ---------------- Taskleiste

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string name, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string name, string? title);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, int flags);

    private Screen TaskbarScreen() => taskbar is var (x, y) ? Screen.FromPoint(new Point(x, y - 1)) : Screen.PrimaryScreen ?? Screen.AllScreens[0];

    /// <summary>Taskleiste unten auf diesem Bildschirm; null, wenn es dort keine gibt oder sie automatisch ausgeblendet wird.</summary>
    private static Rectangle? Taskbar(Screen screen)
    {
        Rectangle all = screen.Bounds, work = screen.WorkingArea;
        return all.Bottom - work.Bottom >= 20 ? Rectangle.FromLTRB(all.Left, work.Bottom, all.Right, all.Bottom) : null;
    }

    /// <summary>Ein Klick auf die Taskleiste holt sie nach vorn: den Fuchs wieder direkt darüber setzen (nicht über Startmenü und Kalender).</summary>
    private void StayAboveTaskbar()
    {
        if (!Visible) return;
        const int Above = 3, NoSizeMoveActivate = 0x1 | 0x2 | 0x10;   // GW_HWNDPREV, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
        int steps = 0;
        for (IntPtr w = GetWindow(Handle, Above); w != IntPtr.Zero && steps < 200; w = GetWindow(w, Above), steps++)
        {
            var name = new StringBuilder(64);
            GetClassName(w, name, name.Capacity);
            if (name.ToString() is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd")) continue;
            SetWindowPos(Handle, GetWindow(w, Above), 0, 0, 0, 0, NoSizeMoveActivate);   // kein Fenster darüber: 0 = ganz nach vorn
            return;
        }
    }

    /// <summary>Sitzplatz auf der Taskleiste; von selbst links neben Uhr und Infobereich.</summary>
    private Point TaskbarPoint(Rectangle bar, float scale)
    {
        int x;
        if (taskbar is var (saved, _)) x = saved;
        else
        {
            IntPtr tray = FindWindowEx(FindWindow("Shell_TrayWnd", null), IntPtr.Zero, "TrayNotifyWnd", null);
            x = tray != IntPtr.Zero && GetWindowRect(tray, out NativeRect r) && r.Left > bar.Left + bar.Width / 2 && r.Left < bar.Right
                ? r.Left - (int)(80 * scale) : bar.Right - (int)(420 * scale);
        }
        int margin = (int)(75 * scale);
        return new Point(Math.Clamp(x, bar.Left + margin, Math.Max(bar.Left + margin, bar.Right - margin)), bar.Top);
    }

    private Point Place(StatusWindow? host, float scale)
    {
        if (host != null)
        {
            int margin = (int)(90 * scale);
            int x = Math.Clamp((int)(edgeOffset * scale), margin, Math.Max(margin, host.Width - margin));
            return new Point(host.Left + x, host.Top);
        }
        if (free == null && Taskbar(TaskbarScreen()) is Rectangle bar) return TaskbarPoint(bar, scale);
        Rectangle area;
        Point p;
        if (free is var (fx, fy))
        {
            area = Screen.FromPoint(new Point(fx, fy)).WorkingArea;
            p = new Point(fx, fy);
        }
        else
        {
            area = TaskbarScreen().WorkingArea;
            p = new Point(area.Right - (int)(170 * scale), area.Bottom - (int)(8 * scale));
        }
        if (dragging) return p;
        // ganz auf dem Bildschirm bleiben (z. B. nach dem Abstecken eines Monitors)
        p.X = Math.Clamp(p.X, area.Left + (int)(100 * scale), Math.Max(area.Left, area.Right - (int)(100 * scale)));
        p.Y = Math.Clamp(p.Y, area.Top + (int)(200 * scale), Math.Max(area.Top, area.Bottom));
        // Statusfenster offen, aber ohne Platz auf der Kante: daneben statt darunter
        if (statusWindow() is { IsDisposed: false, Visible: true } w && w.WindowState != FormWindowState.Minimized)
        {
            var body = new Rectangle(p.X - (int)(130 * scale), p.Y - (int)(200 * scale), (int)(260 * scale), (int)(200 * scale));
            if (body.IntersectsWith(w.Bounds) && w.Left - (int)(150 * scale) > area.Left) p.X = w.Left - (int)(150 * scale);
        }
        return p;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point p, int flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    /// <summary>dpi des Bildschirms, auf dem er frei sitzt.</summary>
    private int ScreenDpi()
    {
        Point p = free is var (x, y) ? new Point(x, y) : TaskbarScreen().WorkingArea.Location + new Size(10, 10);
        try { return GetDpiForMonitor(MonitorFromPoint(p, 2), 0, out uint dpi, out _) == 0 ? (int)dpi : 96; }
        catch (EntryPointNotFoundException) { return 96; }
        catch (DllNotFoundException) { return 96; }
    }

    /// <summary>Position und Größe setzt nur <see cref="LayeredWindow.Present"/>; Windows soll beim Monitorwechsel nichts skalieren.</summary>
    protected override void OnDpiChanged(DpiChangedEventArgs e) => e.Cancel = true;

    // ------------------------------------------------------------------ Maus

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        pressed = Cursor.Position;
        dragOrigin = anchor;
        dragging = false;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (pressed is not Point start) return;
        if ((MouseButtons & MouseButtons.Left) == 0) { EndDrag(); return; }
        Point now = Cursor.Position;
        int dx = now.X - start.X, dy = now.Y - start.Y;
        if (!dragging && Math.Abs(dx) + Math.Abs(dy) < 6 * DeviceDpi / 96) return;
        dragging = true;
        if (seated && Owner is Form host) edgeOffset = (int)((dragOrigin.X + dx - host.Left) * 96f / host.DeviceDpi);   // an der Kante entlang
        else if (!seated)
        {
            // in der Nähe der Taskleiste setzt er sich darauf
            var p = new Point(dragOrigin.X + dx, dragOrigin.Y + dy);
            Screen screen = Screen.FromPoint(now);
            if (Taskbar(screen) is Rectangle bar && p.Y > bar.Top - 45 * DeviceDpi / 96) (free, taskbar) = (null, (p.X, bar.Top));
            else free = (p.X, p.Y);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || pressed == null) return;
        bool moved = dragging;
        EndDrag();
        if (!moved) Clicked?.Invoke();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && dragging) EndDrag();
    }

    private void EndDrag()
    {
        pressed = null;
        if (!dragging) return;
        dragging = false;
        try
        {
            if (seated) AssistantSettings.EdgeOffset = edgeOffset;
            else (AssistantSettings.FreePlace, AssistantSettings.TaskbarPlace) = (free, taskbar);
        }
        catch (Exception ex) { ManagerLog.Write("Fuchs: Platz nicht gespeichert: " + ex.Message); }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }   // Alt+F4
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        closing = true;
        AssistantSettings.IdleChanged -= LoadIdle;
        if (disposing)
        {
            timer.Dispose();
            bubble.Dispose();
            ContextMenuStrip = null;   // gehört dem Tray-Programm
        }
        base.Dispose(disposing);
    }
}

/// <summary>Sprechblase des Fuchses (Fehler mit rotem Rahmen, Updates in der Akzentfarbe): folgt Design und Form, ein Klick schließt sie.</summary>
internal sealed class AssistantBubble : LayeredWindow
{
    private string? shown;
    private Color shownBackground, shownBorder;
    private float shownScale;
    private bool shownBelow;
    private byte[] pixels = Array.Empty<byte>();
    private Size size;

    public AssistantBubble()
    {
        TopMost = true;
        Cursor = Cursors.Hand;
    }

    /// <summary>Text über dem Kopf des Fuchses zeigen; ist dort kein Platz, daneben.</summary>
    public void ShowText(string text, Color border, float scale, Rectangle fox)
    {
        Rectangle area = Screen.FromRectangle(fox).WorkingArea;
        int S(float v) => (int)Math.Round(v * scale);
        bool Draw(bool below)
        {
            if (text == shown && scale == shownScale && shownBackground == ThemeColors.Surface && shownBorder == border && shownBelow == below) return true;
            (shown, shownScale, shownBackground, shownBorder, shownBelow) = (text, scale, ThemeColors.Surface, border, below);
            using Bitmap b = Render(text, border, scale, below);
            pixels = Pixels(b);
            size = b.Size;
            return true;
        }
        Draw(true);
        int center = fox.Left + fox.Width / 2;
        var p = new Point(center - S(40), fox.Top - size.Height + S(6));
        if (p.Y < area.Top)
        {
            Draw(false);   // neben dem Kopf, ohne Zipfel
            p = new Point(fox.Left - size.Width - S(4) >= area.Left ? fox.Left - size.Width - S(4) : fox.Right + S(4), Math.Max(area.Top, fox.Top));
        }
        p.X = Math.Clamp(p.X, area.Left, Math.Max(area.Left, area.Right - size.Width));
        if (!Visible) Show();
        Present(pixels, size, p);
    }

    /// <param name="tail">Zipfel unten (Blase steht über dem Fuchs).</param>
    private static Bitmap Render(string text, Color border, float scale, bool tail)
    {
        float pad = 14 * scale, tailHeight = tail ? 14 * scale : 0, line = 1.5f * scale;
        using var font = new Font("Segoe UI", 13.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisWord };
        SizeF measured;
        bool single;   // jede Zeile passt: einzeln zeichnen, nichts bricht um
        using (var probe = new Bitmap(1, 1))
        using (Graphics m = Graphics.FromImage(probe))
        {
            m.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            // Breite je Zeile messen, damit keine kurze Zeile umbricht
            float widest = text.Split('\n').Max(t => m.MeasureString(t, font, new SizeF(270 * scale, 220 * scale), format).Width);
            measured = m.MeasureString(text, font, new SizeF(MathF.Ceiling(widest) + 6 * scale, 220 * scale), format);
            measured.Width = widest;
            single = widest < 260 * scale;
            if (single) measured.Height = text.Split('\n').Length * font.GetHeight(m);
        }
        int width = (int)Math.Ceiling(Math.Max(measured.Width + 6 * scale, 60 * scale) + 2 * pad + 2 * line), height = (int)Math.Ceiling(measured.Height + 2 * pad * 0.8f + tailHeight + 2 * line);
        var b = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(b);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;   // ClearType geht auf durchsichtigem Grund nicht
        var box = new RectangleF(line, line, width - 2 * line, height - tailHeight - 2 * line);
        using GraphicsPath shape = Skin.RoundedRect(box, Appearance.SurfaceRadius * scale);
        using var fill = new SolidBrush(ThemeColors.Surface);
        using var pen = new Pen(border, line) { LineJoin = LineJoin.Round };
        g.FillPath(fill, shape);
        g.DrawPath(pen, shape);
        if (tail)
        {
            float x = 30 * scale, w = 16 * scale;
            PointF[] tip = { new(x, box.Bottom), new(x + w * 0.35f, box.Bottom + tailHeight - line), new(x + w, box.Bottom) };
            using var inner = new GraphicsPath();
            inner.AddPolygon(new[] { new PointF(tip[0].X, tip[0].Y - 2 * line), tip[0], tip[1], tip[2], new PointF(tip[2].X, tip[2].Y - 2 * line) });
            g.FillPath(fill, inner);
            g.DrawLines(pen, tip);
        }
        using var ink = new SolidBrush(ThemeColors.Text);
        if (single)
        {
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++) g.DrawString(lines[i], font, ink, box.X + pad, box.Y + pad * 0.8f + i * font.GetHeight(g), format);
        }
        else g.DrawString(text, font, ink, new RectangleF(box.X + pad, box.Y + pad * 0.8f, box.Width - 2 * pad + 2, measured.Height + 6 * scale), format);
        return b;
    }
}
