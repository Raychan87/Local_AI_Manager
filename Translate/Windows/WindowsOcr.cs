using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Local_AI_Translate;

/// <summary>
/// Texterkennung mit Windows-OCR (Windows.Media.Ocr, offline). Erkennt die Sprachen, deren OCR-Paket in Windows
/// installiert ist; „automatisch“ = alle installierten, die mit dem meisten erkannten Text gilt. Kleine Bilder werden vergrößert (kleine Schrift
/// erkennt die OCR schlecht), zu große auf die erlaubte Höchstgröße verkleinert.
/// </summary>
internal sealed class WindowsOcr : ISystemOcr
{
    public string Name => "Windows-OCR";

    public IReadOnlyList<OcrLanguage> Languages
    {
        get
        {
            try
            {
                return OcrEngine.AvailableRecognizerLanguages
                    .Select(l => new OcrLanguage(l.LanguageTag, l.DisplayName))
                    .OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
            catch { return Array.Empty<OcrLanguage>(); }
        }
    }

    public string LanguageHint =>
        "Weitere Sprachen (z. B. Japanisch): Windows-Einstellungen → Zeit und Sprache → Sprache und Region → Sprache hinzufügen " +
        "(mit „Optische Zeichenerkennung“). Ohne Sprachpaket geht es auch mit einem bildfähigen Modell.";

    public bool Supports(string languageCode)
    {
        try
        {
            // Tags wie „ja“, „ja-JP“, „zh-Hans-CN“: verglichen wird die Sprache vor dem ersten Bindestrich
            return OcrEngine.AvailableRecognizerLanguages.Any(l =>
                l.LanguageTag.Split('-')[0].Equals(languageCode.Split('-')[0], StringComparison.OrdinalIgnoreCase));
        }
        catch { return true; }
    }

    public string HowToAdd(Language language) =>
        $"Abhilfe: Windows-Einstellungen → Zeit und Sprache → Sprache und Region → Sprache hinzufügen → {language.Name}, dabei " +
        "„Optische Zeichenerkennung“ anhaken (Anzeigesprache muss es nicht werden). Danach das Bild neu einfügen. " +
        "Ohne Sprachpaket: Verfahren „Bildmodell liefert Text und Lage“.";

    public string? AddCommand(Language language) => null;

    public async Task<OcrLayout> RecognizeAsync(byte[] png, string language, CancellationToken ct)
    {
        // Gewählte Sprache – oder „automatisch“: die Sprache des Benutzerprofils zuerst, dann alle anderen installierten
        // (TryCreateFromUserProfileLanguages nimmt nur die erste; Japanisch wäre sonst nie dran, wenn Deutsch vorn steht)
        var engines = new List<OcrEngine>();
        try
        {
            if (language.Length > 0 && OcrEngine.AvailableRecognizerLanguages.Any(l => l.LanguageTag == language))
            {
                if (OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language(language)) is OcrEngine chosen) engines.Add(chosen);
            }
            else
            {
                if (OcrEngine.TryCreateFromUserProfileLanguages() is OcrEngine standard) engines.Add(standard);
                foreach (var l in OcrEngine.AvailableRecognizerLanguages)
                    if (!engines.Any(e => e.RecognizerLanguage.LanguageTag == l.LanguageTag) && OcrEngine.TryCreateFromLanguage(l) is OcrEngine other)
                        engines.Add(other);
            }
        }
        catch { }
        if (engines.Count == 0) throw new OcrException("Windows-OCR: keine Erkennungssprache installiert. " + LanguageHint);

        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(png);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
        ct.ThrowIfCancellationRequested();

        // Größe: kleine Bilder bis etwa 2400 Pixel vergrößern, höchstens 4-fach (eine Manga-Seite in Bildschirmgröße hat sonst
        // zu kleine Schrift – bei 2-fach fand die OCR dort kaum etwas), nie über der Höchstgröße der OCR
        uint width = decoder.PixelWidth, height = decoder.PixelHeight, max = OcrEngine.MaxImageDimension;
        double scale = Math.Clamp(2400.0 / Math.Max(width, height), 1, 4);
        scale = Math.Min(scale, (double)max / Math.Max(width, height));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(width * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(height * scale)),
            InterpolationMode = BitmapInterpolationMode.Linear,
        };
        using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        ct.ThrowIfCancellationRequested();

        var results = new List<OcrLayout>();
        foreach (OcrEngine engine in engines)
        {
            OcrResult result = await engine.RecognizeAsync(bitmap);
            ct.ThrowIfCancellationRequested();
            // Lage zurück in Pixel des Originalbildes
            var lines = result.Lines
                .Select(l => new OcrLine(l.Words.Select(w => new OcrWord(w.Text, new OcrBox(
                    w.BoundingRect.X / scale, w.BoundingRect.Y / scale, w.BoundingRect.Width / scale, w.BoundingRect.Height / scale))).ToList()))
                .Where(l => l.Words.Count > 0).ToList();
            results.Add(new OcrLayout((int)width, (int)height, lines));
        }
        return OcrLayout.Best(results, engines.Select(e => e.RecognizerLanguage.LanguageTag).ToList());
    }
}
