using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Local_AI_Translate;

/// <summary>
/// Texterkennung unter Linux mit Tesseract (Kommandozeilenprogramm, offline; Paket tesseract-ocr plus je Sprache
/// tesseract-ocr-deu, -eng, -jpn …). „Automatisch“ = Deutsch + Englisch, soweit installiert, dazu Japanisch/Chinesisch/
/// Koreanisch einzeln, falls installiert – das Ergebnis mit dem meisten Text gilt. Kleine Bilder werden
/// vergrößert, weil Tesseract Bildschirmschrift sonst schlecht liest.
/// </summary>
internal sealed class TesseractOcr : ISystemOcr
{
    private const string Install = "sudo apt install tesseract-ocr tesseract-ocr-deu tesseract-ocr-eng";

    /// <summary>Namen der häufigsten Tesseract-Sprachcodes (Deutsch, Englisch); andere erscheinen mit ihrem Code.</summary>
    private static readonly Dictionary<string, (string De, string En)> Names = new()
    {
        ["deu"] = ("Deutsch", "German"),
        ["eng"] = ("Englisch", "English"),
        ["jpn"] = ("Japanisch", "Japanese"),
        ["jpn_vert"] = ("Japanisch (senkrecht)", "Japanese (vertical)"),
        ["chi_sim"] = ("Chinesisch (vereinfacht)", "Chinese (simplified)"),
        ["chi_tra"] = ("Chinesisch (traditionell)", "Chinese (traditional)"),
        ["kor"] = ("Koreanisch", "Korean"),
        ["fra"] = ("Französisch", "French"),
        ["spa"] = ("Spanisch", "Spanish"),
        ["ita"] = ("Italienisch", "Italian"),
        ["nld"] = ("Niederländisch", "Dutch"),
        ["pol"] = ("Polnisch", "Polish"),
        ["por"] = ("Portugiesisch", "Portuguese"),
        ["rus"] = ("Russisch", "Russian"),
        ["tur"] = ("Türkisch", "Turkish"),
        ["ukr"] = ("Ukrainisch", "Ukrainian"),
        ["ces"] = ("Tschechisch", "Czech"),
        ["dan"] = ("Dänisch", "Danish"),
        ["swe"] = ("Schwedisch", "Swedish"),
        ["nor"] = ("Norwegisch", "Norwegian"),
        ["fin"] = ("Finnisch", "Finnish"),
    };

    public string Name => "Tesseract";

    /// <summary>Installierte Sprachen (bei jedem Aufruf neu gefragt: nachinstallierte Pakete gelten sofort).</summary>
    public IReadOnlyList<OcrLanguage> Languages =>
        InstalledCodes().Select(c => new OcrLanguage(c, Names.TryGetValue(c, out var n) ? $"{(Lang.IsGerman ? n.De : n.En)} ({c})" : c))
            .OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    public string LanguageHint =>
        Lang.T("ocr.tesseract.languageHint", Install);
        

    /// <summary>Tesseract-Codes der Sprachen aus <see cref="Languages.Sources"/> (ISO 639-1 → Tesseract).</summary>
    private static readonly Dictionary<string, string[]> Codes = new()
    {
        ["de"] = new[] { "deu" }, ["en"] = new[] { "eng" }, ["ja"] = new[] { "jpn" }, ["zh"] = new[] { "chi_sim", "chi_tra" },
        ["ko"] = new[] { "kor" }, ["fr"] = new[] { "fra" }, ["es"] = new[] { "spa" }, ["it"] = new[] { "ita" },
        ["pt"] = new[] { "por" }, ["nl"] = new[] { "nld" }, ["pl"] = new[] { "pol" }, ["cs"] = new[] { "ces" },
        ["sv"] = new[] { "swe" }, ["da"] = new[] { "dan" }, ["no"] = new[] { "nor" }, ["fi"] = new[] { "fin" },
        ["hu"] = new[] { "hun" }, ["ro"] = new[] { "ron" }, ["tr"] = new[] { "tur" }, ["ru"] = new[] { "rus" },
        ["uk"] = new[] { "ukr" }, ["el"] = new[] { "ell" }, ["ar"] = new[] { "ara" }, ["he"] = new[] { "heb" },
        ["th"] = new[] { "tha" }, ["hi"] = new[] { "hin" },
    };

    public bool Supports(string languageCode) =>
        !Codes.TryGetValue(languageCode, out string[]? codes) || codes.Any(InstalledCodes().Contains);

    public string HowToAdd(Language language) =>
        Lang.T("ocr.tesseract.howToAdd", AddCommand(language));
        

    public string? AddCommand(Language language) =>
        "sudo apt install " + string.Join(" ", (Codes.TryGetValue(language.Code, out string[]? codes) ? codes : new[] { language.Code })
            .Select(c => "tesseract-ocr-" + c.Replace('_', '-')));

    /// <summary>
    /// Wörter mit Lage aus der TSV-Ausgabe von Tesseract (Spalten: level, page, block, par, line, word, left, top, width,
    /// height, conf, text; level 5 = Wort), zu Zeilen gruppiert nach Block/Absatz/Zeile.
    /// </summary>
    public async Task<OcrLayout> RecognizeAsync(byte[] png, string language, CancellationToken ct)
    {
        (int width, int height) = TextRecognizer.PngSize(png);
        List<string> candidates = LanguagesFor(language);
        (byte[] input, double scale) = Enlarged(png);
        var results = new List<OcrLayout>();
        foreach (string lang in candidates)
            results.Add(ParseTsv(await RunAsync(input, lang, ct), scale, width, height));
        return OcrLayout.Best(results);
    }

    /// <summary>
    /// Die Sprachen, mit denen Tesseract liest: die gewählte – oder „automatisch“: Deutsch + Englisch (soweit installiert)
    /// und zusätzlich jede installierte ostasiatische Sprache einzeln; das Ergebnis mit dem meisten Text gilt.
    /// </summary>
    private static List<string> LanguagesFor(string language)
    {
        List<string> installed = InstalledCodes();
        if (installed.Count == 0)
            throw new OcrException(Lang.T("ocr.tesseract.missing", Install));
                                   
        if (language.Length > 0 && language.Split('+').All(installed.Contains)) return new() { language };
        var result = new List<string> { AutoLanguages(installed) };
        result.AddRange(installed.Where(c => c is "jpn" or "chi_sim" or "chi_tra" or "kor" && !result.Contains(c)));
        return result;
    }

    /// <param name="scale">Vergrößerung des an Tesseract gegebenen Bildes (die Lage wird auf das Original zurückgerechnet).</param>
    internal static OcrLayout ParseTsv(string tsv, double scale, int width, int height)
    {
        var lines = new Dictionary<(int, int, int, int), List<OcrWord>>();
        foreach (string row in tsv.Split('\n'))
        {
            string[] c = row.TrimEnd('\r').Split('\t');
            if (c.Length < 12 || c[0] != "5" || c[11].Trim().Length == 0) continue;
            if (!int.TryParse(c[1], out int page) || !int.TryParse(c[2], out int block) || !int.TryParse(c[3], out int par)
                || !int.TryParse(c[4], out int line) || !double.TryParse(c[6], System.Globalization.CultureInfo.InvariantCulture, out double left)
                || !double.TryParse(c[7], System.Globalization.CultureInfo.InvariantCulture, out double top)
                || !double.TryParse(c[8], System.Globalization.CultureInfo.InvariantCulture, out double w)
                || !double.TryParse(c[9], System.Globalization.CultureInfo.InvariantCulture, out double h)) continue;
            var key = (page, block, par, line);
            if (!lines.TryGetValue(key, out List<OcrWord>? words)) lines[key] = words = new List<OcrWord>();
            words.Add(new OcrWord(c[11].Trim(), new OcrBox(left / scale, top / scale, w / scale, h / scale)));
        }
        return new OcrLayout(width, height, lines.Values.Select(w => new OcrLine(w.OrderBy(x => x.Box.X).ToList())).ToList());
    }

    private async Task<string> RunAsync(byte[] png, string lang, CancellationToken ct)
    {
        string file = Path.Combine(Path.GetTempPath(), $"local-ai-translate-ocr-{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(file, png, ct);
            var start = new ProcessStartInfo("tesseract")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            // Bildschirmfotos haben keine Auflösung im Bild; ohne Angabe rät Tesseract 70 dpi und liest schlechter
            foreach (string a in new[] { file, "stdout", "-l", lang, "--dpi", "300", "tsv" }) start.ArgumentList.Add(a);
            using Process p = Process.Start(start) ?? throw new OcrException(Lang.T("ocr.tesseract.startFailed"));
            using CancellationTokenRegistration kill = ct.Register(() => { try { p.Kill(); } catch { } });
            Task<string> output = p.StandardOutput.ReadToEndAsync(ct);
            Task<string> errors = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            string text = await output, err = await errors;
            if (p.ExitCode != 0)
            {
                string last = err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
                throw new OcrException(Lang.T("ocr.tesseract.error", last));
            }
            return text;
        }
        catch (Win32Exception)
        {
            throw new OcrException(Lang.T("ocr.tesseract.notInstalled", Install));
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    /// <summary>Deutsch + Englisch, soweit installiert; sonst alle installierten Sprachen.</summary>
    private static string AutoLanguages(List<string> installed)
    {
        string[] preferred = installed.Where(c => c is "deu" or "eng").OrderBy(c => c == "deu" ? 0 : 1).ToArray();
        return string.Join("+", preferred.Length > 0 ? preferred : installed);
    }

    /// <summary>Sprachcodes aus „tesseract --list-langs“ (ohne die Hilfsdaten osd/equ); leer = nicht installiert.</summary>
    private static List<string> InstalledCodes()
    {
        try
        {
            var start = new ProcessStartInfo("tesseract", "--list-langs")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using Process? p = Process.Start(start);
            if (p == null) return new();
            Task<string> err = p.StandardError.ReadToEndAsync();   // ältere Versionen schreiben die Liste nach stderr
            string all = p.StandardOutput.ReadToEnd() + "\n" + err.Result;
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } }
            return all.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => !l.Contains(' ') && !l.Contains(':') && l is not ("osd" or "equ"))
                .Distinct().ToList();
        }
        catch { return new(); }
    }

    /// <summary>
    /// Kleine Bilder vergrößern – Tesseract braucht etwa 20 Pixel hohe Buchstaben: mindestens doppelt so groß, kleine Bilder
    /// (z. B. eine Manga-Seite in Bildschirmgröße, deren Schrift sonst zu klein ist) bis etwa 2400 Pixel, höchstens 4-fach.
    /// Liefert auch den Faktor, um die Lage der Wörter auf das Original zurückzurechnen.
    /// </summary>
    private static (byte[] Png, double Scale) Enlarged(byte[] png)
    {
        try
        {
            using var source = new Bitmap(new MemoryStream(png));
            PixelSize size = source.PixelSize;
            int longest = Math.Max(size.Width, size.Height);
            if (longest >= 2500) return (png, 1);
            double scale = Math.Clamp(2400.0 / longest, 2, 4);
            var target = new PixelSize((int)Math.Round(size.Width * scale), (int)Math.Round(size.Height * scale));
            using Bitmap scaled = source.CreateScaledBitmap(target, BitmapInterpolationMode.HighQuality);
            return (LinuxImages.ToPng(scaled), (double)target.Width / size.Width);
        }
        catch { return (png, 1); }
    }
}

/// <summary>Ausschnitte für das Bildmodell (Linux, Avalonia).</summary>
internal sealed class LinuxImageTools : IImageTools
{
    public byte[] CropPng(byte[] png, OcrBox box)
    {
        using var source = new Bitmap(new MemoryStream(png));
        PixelSize size = source.PixelSize;
        int x0 = Math.Clamp((int)Math.Floor(box.X), 0, size.Width), y0 = Math.Clamp((int)Math.Floor(box.Y), 0, size.Height);
        int x1 = Math.Clamp((int)Math.Ceiling(box.Right), 0, size.Width), y1 = Math.Clamp((int)Math.Ceiling(box.Bottom), 0, size.Height);
        if (x1 - x0 < 1 || y1 - y0 < 1) return png;
        // Kleine Ausschnitte vergrößern (Bildmodelle lesen winzige Schrift schlecht)
        double scale = y1 - y0 < 64 ? Math.Min(4, 64.0 / (y1 - y0)) : 1;
        var target = new PixelSize((int)Math.Ceiling((x1 - x0) * scale), (int)Math.Ceiling((y1 - y0) * scale));
        using var crop = new RenderTargetBitmap(target, new Vector(96, 96));
        using (DrawingContext dc = crop.CreateDrawingContext())
        {
            // Quellrechteck in geräteunabhängigen Einheiten des Bildes (bei Bildern mit eigener Auflösung ≠ Pixel)
            double fx = source.Size.Width / size.Width, fy = source.Size.Height / size.Height;
            using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
                dc.DrawImage(source, new Rect(x0 * fx, y0 * fy, (x1 - x0) * fx, (y1 - y0) * fy), new Rect(0, 0, target.Width, target.Height));
        }
        return LinuxImages.ToPng(crop);
    }

    public PixelImage Decode(byte[] png)
    {
        using var bitmap = new Bitmap(new MemoryStream(png));
        return Pixels(bitmap);
    }

    public byte[] Encode(PixelImage image)
    {
        using WriteableBitmap bitmap = ToBitmap(image);
        return LinuxImages.ToPng(bitmap);
    }

    public byte[] RenderTranslation(byte[] png, IReadOnlyList<TextRegion> blocks, out TextLayer layer)
    {
        using var original = new Bitmap(new MemoryStream(png));
        var chars = new List<LayerChar>();
        using Bitmap result = ImageRenderer.Render(original, blocks, chars);
        layer = new TextLayer(chars);
        return LinuxImages.ToPng(result);
    }

    /// <summary>Seitenbild für die PDF als JPEG (Qualität 90) über SkiaSharp, das Avalonia mitbringt; geht das nicht, bleibt es PNG.</summary>
    public byte[] ForDocument(byte[] png)
    {
        try
        {
            using SkiaSharp.SKBitmap? bitmap = SkiaSharp.SKBitmap.Decode(png);
            if (bitmap == null) return png;
            using SkiaSharp.SKData? data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 90);
            return data?.ToArray() ?? png;
        }
        catch { return png; }
    }

    /// <summary>Alle Bildpunkte als BGRA (CopyPixels wandelt das Format um).</summary>
    public static PixelImage Pixels(Bitmap bitmap)
    {
        PixelSize size = bitmap.PixelSize;
        using var copy = new WriteableBitmap(size, new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Unpremul);
        using Avalonia.Platform.ILockedFramebuffer fb = copy.Lock();
        bitmap.CopyPixels(fb);
        var pixels = new byte[fb.RowBytes * size.Height];
        System.Runtime.InteropServices.Marshal.Copy(fb.Address, pixels, 0, pixels.Length);
        return new PixelImage(pixels, fb.RowBytes, size.Width, size.Height);
    }

    /// <summary>Bildpunkte (BGRA) als Bild.</summary>
    public static WriteableBitmap ToBitmap(PixelImage image)
    {
        var bitmap = new WriteableBitmap(new PixelSize(image.Width, image.Height), new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Unpremul);
        using Avalonia.Platform.ILockedFramebuffer fb = bitmap.Lock();
        for (int y = 0; y < image.Height; y++)
            System.Runtime.InteropServices.Marshal.Copy(image.Pixels, y * image.Stride, fb.Address + y * fb.RowBytes, image.Width * 4);
        return bitmap;
    }
}

/// <summary>Bilder für die Texterkennung als PNG (aus Zwischenablage, Dateien, Ziehen &amp; Ablegen).</summary>
internal static class LinuxImages
{
    public static byte[] ToPng(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, PngBitmapEncoderOptions.Default);
        return ms.ToArray();
    }

    /// <summary>Bilddatei (PNG, JPG, WebP, BMP, GIF …) als PNG; null, wenn es kein lesbares Bild ist.</summary>
    public static byte[]? FromFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            using var bitmap = new Bitmap(path);
            return ToPng(bitmap);
        }
        catch { return null; }
    }
}
