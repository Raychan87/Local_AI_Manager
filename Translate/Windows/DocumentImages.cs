namespace Local_AI_Translate;

/// <summary>
/// Seitenbilder für die Dokumentansicht, passend zur angezeigten Breite. Gerendert bzw. entpackt wird im Hintergrund;
/// bis dahin liefert <see cref="Get"/> null (die Ansicht zeigt einen Platzhalter) und <see cref="Ready"/> meldet,
/// wenn ein Bild fertig ist. Es bleiben nur die zuletzt gebrauchten Bilder im Speicher (lange PDFs).
/// </summary>
internal sealed class DocumentImages : IDisposable
{
    private const int Keep = 16;
    private readonly DocumentJob job;
    private readonly bool translated;
    private readonly Dictionary<int, (int Width, byte[]? Source, Bitmap Image)> cache = new();
    private readonly LinkedList<int> recent = new();
    private readonly HashSet<int> pending = new();
    // Ersetzte und verdrängte Bilder: erst beim nächsten Get (im UI-Thread) freigeben – die Ansicht zeichnet sie evtl. gerade
    private readonly List<Bitmap> retired = new();
    private bool disposed;

    /// <param name="translated">true: übersetzte Seiten (ohne Übersetzung: das Original); false: das Original.</param>
    public DocumentImages(DocumentJob job, bool translated)
    {
        this.job = job;
        this.translated = translated;
    }

    /// <summary>Ein Bild ist fertig (Seitenindex). Kommt aus einem Hintergrund-Thread.</summary>
    public event Action<int>? Ready;

    /// <summary>Bild der Seite für die Breite; null = wird gerade erzeugt.</summary>
    public Bitmap? Get(int page, int width)
    {
        // Breite in Stufen von 256 Pixeln: beim Ziehen am Fensterrand nicht ständig neu rendern
        int bucket = Math.Max(256, (width + 255) / 256 * 256);
        byte[]? source = translated ? job.Pages[page].Translated : null;
        lock (cache)
        {
            foreach (Bitmap old in retired) old.Dispose();
            retired.Clear();
            if (cache.TryGetValue(page, out var hit) && ReferenceEquals(hit.Source, source) && hit.Width >= bucket)
            {
                recent.Remove(page);
                recent.AddFirst(page);
                return hit.Image;
            }
            if (!pending.Add(page)) return hit.Image;   // wird schon erzeugt: solange das alte Bild (falls da)
        }
        _ = Task.Run(() =>
        {
            Bitmap? image = null;
            try { image = source != null ? Scaled(source, bucket) : Render(page, bucket); }
            catch { }
            lock (cache)
            {
                pending.Remove(page);
                if (image == null || disposed) { image?.Dispose(); return; }
                if (cache.TryGetValue(page, out var old)) retired.Add(old.Image);
                cache[page] = (bucket, source, image);
                recent.Remove(page);
                recent.AddFirst(page);
                while (recent.Count > Keep)
                {
                    int last = recent.Last!.Value;
                    recent.RemoveLast();
                    if (cache.Remove(last, out var gone)) retired.Add(gone.Image);
                }
            }
            Ready?.Invoke(page);
        });
        lock (cache) return cache.TryGetValue(page, out var stale) ? stale.Image : null;
    }

    private Bitmap Render(int page, int width)
    {
        double scale = width / Math.Max(1, job.Pages[page].Width);
        return WindowsImageTools.ToBitmap(job.File.Render(page, scale));
    }

    private static Bitmap Scaled(byte[] png, int width)
    {
        using var full = new Bitmap(new MemoryStream(png));
        if (full.Width <= width) return new Bitmap(full);
        int height = (int)Math.Round((double)full.Height * width / full.Width);
        var result = new Bitmap(width, height);
        using Graphics g = Graphics.FromImage(result);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.DrawImage(full, 0, 0, width, height);
        return result;
    }

    public void Dispose()
    {
        lock (cache)
        {
            disposed = true;
            foreach (var entry in cache.Values) entry.Image.Dispose();
            foreach (Bitmap old in retired) old.Dispose();
            cache.Clear();
            retired.Clear();
            recent.Clear();
        }
    }
}
