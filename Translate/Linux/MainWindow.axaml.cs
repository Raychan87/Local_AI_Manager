using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Local_KI_Translate;

/// <summary>
/// Hauptfenster unter Linux: links Eingabe, rechts Übersetzung (live gestreamt), bei Rōmaji darunter die Kanji-Zwischenstufe.
/// Ob Schließen das Fenster nur versteckt (Tray) oder das Programm beendet, entscheidet <see cref="App"/>.
/// Bilder (Strg+V oder hineinziehen): Bildmodus – links das Original, rechts das Bild mit der Übersetzung an Stelle des
/// Textes; „Text anzeigen“ zeigt erkannten Text und Übersetzung als Text. Text in den Bildern ist markierbar.
/// PDFs (hineinziehen oder Strg+O): Dokumentmodus – links alle Seiten des Originals, rechts die übersetzten, beide scrollen
/// und zoomen gemeinsam; „Seite übersetzen“ nimmt die Seite, die gerade am meisten zu sehen ist, „Alle Seiten übersetzen“
/// das ganze Dokument (danach gespeichert neben dem Original als „Name.de.pdf“).
/// Textdokumente (DOCX, DOC, ODT, TXT, Markdown, AsciiDoc; hineinziehen oder Strg+O): links der Text Absatz für Absatz,
/// rechts die Übersetzung, die Absatz für Absatz erscheint; danach gespeichert neben dem Original im selben Format
/// („Name.de.docx“, DOC wird DOCX) – mit Formatierung, Tabellen, Bildern, Kopf- und Fußzeilen.
/// „Bearbeiten“ (Bild- und Dokumentmodus): Rechteck ziehen = eigener Bereich (gelesen und übersetzt, ersetzt die überdeckten
/// Textstellen), rechts Übersetzungen verschieben und in der Größe ändern, Doppelklick = Text korrigieren, Entf = löschen.
/// </summary>
public partial class MainWindow : Window
{
    private const string EditHint =
        "Bearbeiten: Rechteck ziehen = eigener Bereich · Klick = wählen · Doppelklick = Text ändern · " +
        "rechts ziehen = verschieben, an den Ecken = Größe · Entf = löschen · Strg+Z = zurück · Esc = fertig";

    private readonly Settings settings = null!;
    private readonly Translator translator = null!;
    private readonly BlockTranslator blockTranslator = null!;
    private readonly DocumentTranslator documentTranslator = null!;
    private readonly LinuxImageTools imageTools = new();
    /// <summary>Befehl der Hinweisleiste zum Kopieren (z. B. apt install …).</summary>
    private string? hintCommand;
    private readonly TextRecognizer recognizer = null!;
    private readonly Language autoDetect = new("", "Automatisch erkennen", "");
    private readonly DispatcherTimer typingTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };

    private readonly ImageView originalView = null!, translatedView = null!;
    private readonly PageStrip originalPages = null!, translatedPages = null!;

    private CancellationTokenSource? run;
    private Language? detected;
    private bool filling;
    private int ownChanges;   // vom Programm gesetzte Eingabetexte, deren (nachgereichtes) TextChanged nicht übersetzen soll

    // Bildmodus
    private Bitmap? originalImage;
    private List<TextRegion>? blocks;
    private bool imageMode, imageText;   // imageText: im Bild- bzw. Dokumentmodus die Textansicht zeigen

    // Dokumentmodus
    private DocumentJob? document;
    private DocumentImages? originalImages, translatedImages;
    private readonly Dictionary<int, TextLayer> pdfText = new();   // Text, den die PDF selbst enthält (je Seite, bei Bedarf gelesen)
    private bool documentMode;

    // Textdokument (DOCX, ODT, TXT, Markdown …)
    private readonly TextDocumentTranslator textTranslator = null!;
    private TextDocument? textDocument;
    private Language? textDocumentTarget;   // Zielsprache der bisherigen Übersetzung (andere Sprache: neu übersetzen)

    // Bearbeiten (Bild- und Dokumentmodus)
    private readonly RegionChoice choice = new();
    private readonly RegionHistory history = new();
    private bool editMode;

    /// <summary>Nur für den Avalonia-Designer.</summary>
    public MainWindow() => InitializeComponent();

    internal MainWindow(Settings settings, LlmClient llm, TextRecognizer recognizer, Action openSettings)
    {
        InitializeComponent();
        Title = AppInfo.Title;
        this.settings = settings;
        this.recognizer = recognizer;
        translator = new Translator(llm);
        blockTranslator = new BlockTranslator(llm);
        documentTranslator = new DocumentTranslator(recognizer, blockTranslator, imageTools);
        textTranslator = new TextDocumentTranslator(blockTranslator);
        Width = Math.Max(MinWidth, settings.WindowWidth);
        Height = Math.Max(MinHeight, settings.WindowHeight);

        sourceBox.ItemsSource = new[] { autoDetect }.Concat(Languages.Sources).ToArray();
        sourceBox.SelectedIndex = 0;
        targetBox.ItemsSource = Languages.Targets;
        targetBox.SelectedItem = Languages.Target(settings.TargetLanguage);
        ShowKanji(false);

        // ---------- Bild- und Seitenansichten (Zeile 3 des Rasters, links und rechts)
        originalView = Place(new ImageView(), 0);
        translatedView = Place(new ImageView(), 2);
        originalPages = Place(new PageStrip { ImageFor = (i, w) => originalImages?.Get(i, w), Overlay = DrawFrames, LayerFor = OriginalLayer }, 0);
        translatedPages = Place(new PageStrip
        {
            ImageFor = (i, w) => document?.Pages[i].Translated != null ? translatedImages?.Get(i, w) : originalImages?.Get(i, w),
            Overlay = DrawPageState,
            LayerFor = TranslatedLayer,
        }, 2);
        foreach (PageStrip strip in new[] { originalPages, translatedPages }) strip.Copied += () => SetStatus("Text kopiert.", "green");
        foreach (ImageView view in new[] { originalView, translatedView }) view.Copied += () => SetStatus("Text kopiert.", "green");
        // Gemeinsam scrollen und zoomen: beide Leisten zeigen dieselbe Stelle im Dokument (Seite und Anteil der Seite)
        originalPages.Scrolled += () => translatedPages.CopyView(originalPages);
        translatedPages.Scrolled += () => originalPages.CopyView(translatedPages);

        // Bearbeiten: je Ansicht ein Editor, die gewählte Textstelle gilt für beide Seiten
        originalView.RegionsSource = translatedView.RegionsSource = () => blocks;
        originalPages.RegionsFor = translatedPages.RegionsFor = i =>
            document is DocumentJob job && i < job.Pages.Count ? (job.Pages[i].Blocks, DocumentTranslator.RenderWidth(job, job.Pages[i])) : null;
        originalView.Editor = WireEditor(new RegionEditor(originalView, choice, translated: false));
        translatedView.Editor = WireEditor(new RegionEditor(translatedView, choice, translated: true));
        originalPages.Editor = WireEditor(new RegionEditor(originalPages, choice, translated: false));
        translatedPages.Editor = WireEditor(new RegionEditor(translatedPages, choice, translated: true));
        choice.Changed += () =>
        {
            originalView.InvalidateVisual();
            translatedView.InvalidateVisual();
            originalPages.Redraw();
            translatedPages.Redraw();
        };
        UpdateMode();

        // ---------- Ereignisse
        settingsButton.Click += (_, _) => openSettings();
        // Avalonia meldet TextChanged erst nachträglich über den Dispatcher; vom Programm gesetzter Text zählt nicht als Tippen
        inputBox.TextChanged += (_, _) =>
        {
            if (ownChanges > 0) { ownChanges--; ShowDetected(); }
            else OnInputChanged();
        };
        sourceBox.SelectionChanged += (_, _) => { if (!filling) Restart(); };
        targetBox.SelectionChanged += (_, _) =>
        {
            if (filling || targetBox.SelectedItem is not Language t) return;
            filling = true;
            settings.SetTarget(t.Code);
            filling = false;
            Restart();
        };
        settings.TargetChanged += () =>
        {
            if (filling) return;
            filling = true;
            targetBox.SelectedItem = Languages.Target(settings.TargetLanguage);
            filling = false;
        };
        settings.Changed += () => Dispatcher.UIThread.Post(ShowModel);
        ModelList.Changed += () => Dispatcher.UIThread.Post(ShowModel);
        swapButton.Click += (_, _) => Swap();
        hintClose.Click += (_, _) => hintBar.IsVisible = false;
        hintAction.Click += async (_, _) =>
        {
            if (hintCommand == null || Clipboard == null) return;
            try { await Clipboard.SetTextAsync(hintCommand); SetStatus("Befehl kopiert – im Terminal einfügen.", "green"); }
            catch { SetStatus("Kopieren hat nicht geklappt.", "red"); }
        };
        translateButton.Click += (_, _) => Start();
        allButton.Click += (_, _) => TranslatePages(all: true);
        editButton.Click += (_, _) => SetEditMode(!editMode);
        cancelButton.Click += (_, _) => { run?.Cancel(); RunFinished(); SetStatus("Abgebrochen.", "dimmed"); };
        clearButton.Click += (_, _) => { run?.Cancel(); ExitImageMode(); ExitDocumentMode(); SetInput(""); OnInputChanged(); inputBox.Focus(); };
        copyButton.Click += async (_, _) => await CopyAsync();
        viewButton.Click += (_, _) =>
        {
            imageText = !imageText;
            if (documentMode && imageText) FillDocumentText();
            UpdateMode();
        };
        saveButton.Click += async (_, _) =>
        {
            if (documentMode) await SaveDocumentAsAsync();
            else if (textDocument != null) await SaveTextDocumentAsAsync();
            else await SaveImageAsync();
        };
        typingTimer.Tick += (_, _) => Start();
        // Strg+Enter, Strg+O und Esc vor dem Textfeld abfangen (das Textfeld nimmt Enter sonst als Zeilenumbruch)
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        // Bilder und PDFs hineinziehen (auch über den Textfeldern)
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, OnDrop, RoutingStrategies.Bubble, handledEventsToo: true);

        ShowModel();
    }

    /// <summary>Ansicht in Zeile 3 des Rasters setzen (Spalte 0 = links, 2 = rechts).</summary>
    private T Place<T>(T control, int column) where T : Control
    {
        Grid.SetRow(control, 3);
        Grid.SetColumn(control, column);
        control.IsVisible = false;
        layoutGrid.Children.Add(control);
        return control;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (e.Key == Key.Enter && ctrl) { e.Handled = true; Start(); }
        else if (e.Key == Key.O && ctrl) { e.Handled = true; _ = OpenFileDialogAsync(); }
        else if (e.Key == Key.Escape && editMode) { e.Handled = true; SetEditMode(false); }
        else if (editMode && ctrl && !e.KeyModifiers.HasFlag(KeyModifiers.Alt) && e.Key == Key.Z)
        { e.Handled = true; UndoEdit(redo: e.KeyModifiers.HasFlag(KeyModifiers.Shift)); }
        else if (editMode && ctrl && !e.KeyModifiers.HasFlag(KeyModifiers.Alt) && e.Key == Key.Y) { e.Handled = true; UndoEdit(redo: true); }
        else if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        else if ((e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control) || (e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Shift))
            _ = PasteImageAsync();   // Text fügt das Textfeld selbst ein; ein Bild wird hier erkannt
    }

    /// <summary>
    /// Strg+V: enthält die Zwischenablage keinen Text, aber ein Bild (oder eine Bilddatei), dessen Text erkennen.
    /// Im Bild- und Dokumentmodus (Eingabe gesperrt) beendet eingefügter Text den Modus.
    /// </summary>
    private async Task PasteImageAsync()
    {
        if (await ClipboardImageAsync() is byte[] png) { TranslateImage(png); return; }
        if ((!imageMode && !documentMode && textDocument == null) || Clipboard == null) return;
        string text = "";
        try { text = await Clipboard.TryGetTextAsync() ?? ""; } catch { }
        if (text.Trim().Length > 0) TranslateText(text);
    }

    /// <summary>Bild aus der Zwischenablage, wenn sie keinen Text enthält; null = keins.</summary>
    internal async Task<byte[]?> ClipboardImageAsync()
    {
        if (Clipboard == null) return null;
        try
        {
            if ((await Clipboard.TryGetTextAsync())?.Trim().Length > 0) return null;
            using (Bitmap? bitmap = await Clipboard.TryGetBitmapAsync())
                if (bitmap != null) return LinuxImages.ToPng(bitmap);
            foreach (IStorageItem item in await Clipboard.TryGetFilesAsync() ?? [])
                if (LinuxImages.FromFile(item.TryGetLocalPath()) is byte[] png) return png;
        }
        catch { }
        return null;
    }

    private static bool HasImage(IDataTransfer data) =>
        data.Contains(DataFormat.Bitmap) || data.Contains(DataFormat.File);

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = HasImage(e.DataTransfer) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        byte[]? png = null;
        string? pdf = null;   // PDF oder Textdokument
        try
        {
            List<string> files = (e.DataTransfer.TryGetFiles() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            pdf = files.FirstOrDefault(f => Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase) || TextDocument.IsSupported(f));
            if (pdf == null)
            {
                using (Bitmap? bitmap = e.DataTransfer.TryGetBitmap())
                    if (bitmap != null) png = LinuxImages.ToPng(bitmap);
                if (png == null)
                    foreach (string f in files)
                        if ((png = LinuxImages.FromFile(f)) != null) break;
            }
        }
        catch { }
        // Quelle (Dateimanager) nicht warten lassen
        if (pdf != null) Dispatcher.UIThread.Post(() => OpenDocument(pdf));
        else if (png != null) Dispatcher.UIThread.Post(() => TranslateImage(png));
        else SetStatus("Keine lesbare Datei (unterstützt: PDF, DOCX, DOC, ODT, TXT, MD, ADOC, PNG, JPG, WebP, BMP, GIF).", "yellow");
    }

    /// <summary>Strg+O: PDF, Textdokument oder Bild wählen.</summary>
    private async Task OpenFileDialogAsync()
    {
        try
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Dokument oder Bild öffnen",
                FileTypeFilter =
                [
                    new FilePickerFileType("Dokumente und Bilder")
                    {
                        Patterns = ["*.pdf", "*.PDF", .. App.DocumentPatterns, "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.gif"],
                    },
                    new FilePickerFileType("PDF") { Patterns = ["*.pdf", "*.PDF"] },
                    new FilePickerFileType("Textdokumente (Word, ODT, TXT, Markdown, AsciiDoc)") { Patterns = App.DocumentPatterns },
                    FilePickerFileTypes.All,
                ],
            });
            if (files.Count == 0 || files[0].TryGetLocalPath() is not string path) return;
            if (Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase) || TextDocument.IsSupported(path)) OpenDocument(path);
            else if (LinuxImages.FromFile(path) is byte[] png) TranslateImage(png);
            else SetStatus("Die Datei lässt sich nicht lesen (unterstützt: PDF, DOCX, DOC, ODT, TXT, MD, ADOC, PNG, JPG, WebP, BMP, GIF).", "yellow");
        }
        catch (Exception ex) { AppLog.Error(ex); SetStatus("Öffnen hat nicht geklappt: " + ex.Message, "red"); }
    }

    // ================================================================ öffentlich (Tray)

    internal void ShowAndFocus()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        if (!imageMode && !documentMode && textDocument == null) inputBox.Focus();
    }

    /// <summary>Text übernehmen und sofort übersetzen (Tray: „Zwischenablage übersetzen“).</summary>
    internal void TranslateText(string text)
    {
        ExitImageMode();
        ExitDocumentMode();
        SetInput(NormalizeLineBreaks(text));
        Start();
    }

    // ================================================================ Bilder

    /// <summary>Bildmodus: Text im Bild (PNG) samt Lage erkennen und die Übersetzung ins Bild schreiben.</summary>
    internal async void TranslateImage(byte[] png)
    {
        Bitmap image;
        try { image = new Bitmap(new MemoryStream(png)); }
        catch { SetStatus("Bild lässt sich nicht lesen.", "yellow"); return; }

        run?.Cancel();
        ExitDocumentMode();
        typingTimer.Stop();
        SetInput("");
        outputBox.Text = "";
        kanjiBox.Text = "";
        Bitmap? old = originalImage;
        originalImage = image;
        originalView.SetImage(image, keep: old);
        translatedView.SetImage(image, keep: old);
        old?.Dispose();
        originalView.Layer = translatedView.Layer = null;
        blocks = null;
        history.Clear();
        choice.Select(-1, null);
        hintBar.IsVisible = false;
        imageMode = true;
        imageText = false;
        UpdateMode();

        var cts = new CancellationTokenSource();
        run = cts;
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested;
        translateButton.IsEnabled = false;
        cancelButton.IsEnabled = true;
        SetStatus("Erkenne Text …", "dimmed");
        try
        {
            List<TextRegion> found = await recognizer.RecognizeBlocksAsync(png, settings.ImageOcr, settings,
                m => { if (active()) SetStatus(m, "dimmed"); }, cts.Token);
            if (!active()) return;
            if (recognizer.Hint is OcrHint hint) ShowHint(hint);
            if (found.Count == 0)
            {
                RunFinished();
                outputBox.Text = recognizer.NothingFound(settings.ImageOcr);
                SetStatus("Kein Text erkannt.", "yellow");
                return;
            }
            blocks = found;
            originalView.Layer = translatedView.Layer = TextLayers.Original(found);
            SetInput(NormalizeLineBreaks(TextRegions.Join(found)));   // erkannter Text für die Textansicht (und die Spracherkennung)
            StartImage();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (!ReferenceEquals(run, cts)) return;
            RunFinished();
            outputBox.Text = TextRecognizer.Describe(ex);
            SetStatus("Texterkennung fehlgeschlagen.", "red");
            imageText = true;   // Meldung sichtbar machen
            UpdateMode();
        }
    }

    /// <summary>Erkannte Textblöcke übersetzen; das Bild rechts wird nach jedem Block neu gezeichnet.</summary>
    private async void StartImage()
    {
        if (blocks == null || originalImage == null) return;
        typingTimer.Stop();
        run?.Cancel();
        var cts = new CancellationTokenSource();
        run = cts;
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested;
        List<TextRegion> list = blocks;
        Bitmap original = originalImage;

        Language? src = CurrentSource();
        Language chosen = targetBox.SelectedItem as Language ?? Languages.German;
        Language effective = Languages.EffectiveTarget(src, chosen, Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage));
        string prefix = effective != chosen ? $"Schon {src!.Name} → {effective.Display}. " : "";
        outputBox.Text = "";
        translatedView.SetImage(original, keep: originalImage);
        translatedView.Layer = originalView.Layer;
        translateButton.IsEnabled = false;
        cancelButton.IsEnabled = true;
        SetStatus(prefix + "Übersetze …", "dimmed");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (TextRegion b in list) b.State = RegionState.Pending;
        ShowFrames(original, list);
        try
        {
            await blockTranslator.TranslateAsync(list, src, effective, settings,
                _ => Dispatcher.UIThread.Post(() => { if (active()) RenderImage(); }),
                m => SetStatus(prefix + m, "dimmed", active),
                cts.Token);
            if (!active()) return;
            RenderImage();
            string done = prefix + $"Fertig in {clock.Elapsed.TotalSeconds:0.0} s · {TextRegions.Summary(list)}";
            SetStatus(done, hintBar.IsVisible || list.Any(b => b.State == RegionState.Failed) ? "yellow" : "dimmed");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + Errors.Describe(ex), "red");
        }
        finally
        {
            if (ReferenceEquals(run, cts)) RunFinished();
        }
    }

    /// <summary>Bildmodus: Übersetzung neu ins Bild schreiben (nach jeder Textstelle und nach jeder Änderung).</summary>
    private void RenderImage()
    {
        if (originalImage == null || blocks == null) return;
        var chars = new List<LayerChar>();
        translatedView.SetImage(ImageRenderer.Render(originalImage, blocks, chars), keep: originalImage);
        translatedView.Layer = new TextLayer(chars);
        originalView.Layer = TextLayers.Original(blocks);
        ShowFrames(originalImage, blocks);
        SetInput(NormalizeLineBreaks(TextRegions.Join(blocks)));
        outputBox.Text = NormalizeLineBreaks(TextRegions.JoinTranslations(blocks));
    }

    /// <summary>Hinweisleiste über den Bildern; „Befehl kopieren“ nur, wenn es einen Befehl gibt (apt).</summary>
    private void ShowHint(OcrHint hint)
    {
        hintText.Text = "⚠  " + hint.Message;
        hintCommand = hint.Command;
        hintAction.IsVisible = hint.Command != null;
        hintBar.IsVisible = true;
    }

    /// <summary>Links das Original – mit Rahmen um die gefundenen Textstellen, wenn eingeschaltet (Einstellungen → Texterkennung).</summary>
    private void ShowFrames(Bitmap original, IReadOnlyList<TextRegion> list)
    {
        if (!ReferenceEquals(original, originalImage)) return;
        // Beim Bearbeiten zeichnet der Editor die Rahmen selbst
        originalView.SetImage(settings.ShowRegionFrames && !editMode ? ImageRenderer.Frames(original, list) : original, keep: originalImage);
    }

    /// <summary>Zurück zur normalen Textansicht (Bild verwerfen).</summary>
    private void ExitImageMode()
    {
        if (!imageMode) return;
        imageMode = imageText = false;
        SetEditMode(false);
        choice.Select(-1, null);
        blocks = null;
        history.Clear();
        hintBar.IsVisible = false;
        originalView.SetImage(null, keep: originalImage);
        translatedView.SetImage(null, keep: originalImage);
        originalView.Layer = translatedView.Layer = null;
        originalImage?.Dispose();
        originalImage = null;
        UpdateMode();
    }

    private async Task SaveImageAsync()
    {
        if (translatedView.Image is not Bitmap image) return;
        try
        {
            IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Übersetztes Bild speichern",
                SuggestedFileName = "Übersetzung.png",
                DefaultExtension = "png",
                FileTypeChoices = [new FilePickerFileType("PNG-Bild") { Patterns = ["*.png"] }],
            });
            if (file == null) return;
            await using (Stream stream = await file.OpenWriteAsync()) image.Save(stream, PngBitmapEncoderOptions.Default);
            SetStatus("Bild gespeichert.", "green");
        }
        catch (Exception ex) { AppLog.Error(ex); SetStatus("Speichern hat nicht geklappt: " + ex.Message, "red"); }
    }

    // ================================================================ Dokumente (PDF)

    /// <summary>Dokumentmodus: PDF öffnen, links das Original, rechts (nach dem Übersetzen) die übersetzten Seiten.</summary>
    /// <summary>Textdokumente im Textdokument-Modus, PDFs im Dokumentmodus öffnen.</summary>
    internal void OpenDocument(string path)
    {
        if (TextDocument.IsSupported(path)) { OpenTextDocument(path); return; }
        PdfFile file;
        try { file = PdfFile.Open(path); }
        catch (DocumentException ex) { SetStatus(ex.Message, "yellow"); return; }

        run?.Cancel();
        RunFinished();
        ExitImageMode();
        ExitDocumentMode();
        typingTimer.Stop();
        SetInput("");
        outputBox.Text = "";
        kanjiBox.Text = "";

        DocumentJob job = document = new DocumentJob(file);
        pdfText.Clear();
        originalImages = new DocumentImages(job, translated: false);
        translatedImages = new DocumentImages(job, translated: true);
        originalImages.Ready += i => OnPageImageReady(job, i);
        translatedImages.Ready += i => OnPageImageReady(job, i);
        var sizes = job.Pages.Select(p => (p.Width, p.Height)).ToList();
        originalPages.SetPages(sizes);
        translatedPages.SetPages(sizes);
        documentMode = true;
        imageText = false;
        hintBar.IsVisible = false;
        UpdateMode();
        SetStatus($"{job.Name}: {job.Pages.Count} Seite{(job.Pages.Count == 1 ? "" : "n")}.", "dimmed");
    }

    /// <summary>
    /// Markierbarer Text links: der erkannte Text (nach dem Übersetzen), sonst der Text, den die PDF selbst enthält
    /// (bei Scans keiner).
    /// </summary>
    private (TextLayer, double)? OriginalLayer(int index)
    {
        if (document?.Pages[index] is not DocumentPage page) return null;
        if (page.OriginalLayer is TextLayer recognized && page.RenderWidth > 0) return (recognized, page.RenderWidth);
        if (!pdfText.TryGetValue(index, out TextLayer? embedded)) pdfText[index] = embedded = document.File.Characters(index);
        return (embedded, page.Width);
    }

    /// <summary>Markierbarer Text rechts: die Übersetzung, solange die Seite nicht übersetzt ist wie links.</summary>
    private (TextLayer, double)? TranslatedLayer(int index)
    {
        if (document?.Pages[index] is not DocumentPage page) return null;
        if (page.Translated != null && page.TranslatedLayer is TextLayer layer && page.RenderWidth > 0) return (layer, page.RenderWidth);
        return OriginalLayer(index);
    }

    /// <summary>Ein Seitenbild ist fertig gerendert (aus einem Hintergrund-Thread).</summary>
    private void OnPageImageReady(DocumentJob job, int page) => Dispatcher.UIThread.Post(() =>
    {
        if (!ReferenceEquals(document, job)) return;
        originalPages.InvalidatePage(page);
        translatedPages.InvalidatePage(page);
    });

    private void ExitDocumentMode()
    {
        ExitTextDocument();
        if (!documentMode) return;
        documentMode = imageText = false;
        SetEditMode(false);
        choice.Select(-1, null);
        history.Clear();
        originalPages.SetPages(Array.Empty<(double, double)>());
        translatedPages.SetPages(Array.Empty<(double, double)>());
        originalImages?.Dispose();
        translatedImages?.Dispose();
        originalImages = translatedImages = null;
        document?.Dispose();
        document = null;
        hintBar.IsVisible = false;
        UpdateMode();
    }

    /// <summary>
    /// Seiten übersetzen: die gerade sichtbare oder alle noch nicht übersetzten (sind alle schon übersetzt: alle neu).
    /// Nach „Alle Seiten“ wird das Ergebnis neben dem Original gespeichert. Abbrechen behält die fertigen Seiten.
    /// </summary>
    private async void TranslatePages(bool all)
    {
        if (document is not DocumentJob job) return;
        typingTimer.Stop();
        run?.Cancel();
        var cts = new CancellationTokenSource();
        run = cts;
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested && ReferenceEquals(document, job);

        List<DocumentPage> list = all
            ? job.Pages.Where(p => p.State != PageState.Done).ToList()
            : new List<DocumentPage> { job.Pages[originalPages.CurrentPage] };
        if (all && list.Count == 0) list = job.Pages.ToList();
        Language? src = sourceBox.SelectedIndex > 0 ? sourceBox.SelectedItem as Language : null;   // automatisch: je Seite erkennen
        Language chosen = targetBox.SelectedItem as Language ?? Languages.German;

        translateButton.IsEnabled = allButton.IsEnabled = false;
        cancelButton.IsEnabled = true;
        hintBar.IsVisible = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            for (int n = 0; n < list.Count; n++)
            {
                DocumentPage page = list[n];
                string prefix = list.Count > 1 ? $"Seite {page.Index + 1} ({n + 1}/{list.Count}) · " : $"Seite {page.Index + 1} · ";
                if (list.Count > 1) originalPages.ShowPage(page.Index);
                await documentTranslator.TranslatePageAsync(job, page, src, chosen, settings,
                    m => SetStatus(prefix + m, "dimmed", active),
                    p => Dispatcher.UIThread.Post(() =>
                    {
                        if (!ReferenceEquals(document, job)) return;
                        originalPages.InvalidatePage(p.Index);
                        translatedPages.InvalidatePage(p.Index);
                    }),
                    live: true, cts.Token);
                if (!active()) return;
                if (page.Hint is OcrHint hint && !hintBar.IsVisible) ShowHint(hint);
            }
            int failed = list.Count(p => p.State == PageState.Failed);
            string done = $"Fertig in {clock.Elapsed.TotalSeconds:0} s · {list.Count} Seite{(list.Count == 1 ? "" : "n")}" +
                          (failed > 0 ? $" · {failed} fehlgeschlagen" : "");
            if (failed > 0 && list.FirstOrDefault(p => p.State == PageState.Failed)?.Error is string error) done += $" ({error})";
            if (all)
            {
                string? saved = await SaveDocumentAsync(job, job.OutputPath(chosen, ".pdf"));
                if (saved == null) return;
                done += " · gespeichert: " + Path.GetFileName(saved);
            }
            SetStatus(done, failed > 0 || hintBar.IsVisible ? "yellow" : all ? "green" : "dimmed");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + Errors.Describe(ex), "red");
        }
        finally
        {
            if (ReferenceEquals(run, cts)) RunFinished();
        }
    }

    /// <summary>Übersetzte PDF schreiben (und den Text, wenn eingeschaltet); null = fehlgeschlagen (Meldung steht in der Statuszeile).</summary>
    private async Task<string?> SaveDocumentAsync(DocumentJob job, string path)
    {
        SetStatus("Speichere …", "dimmed");
        try
        {
            await Task.Run(() =>
            {
                job.Save(path, imageTools);
                if (settings.DocumentTextFile) job.SaveText(Path.ChangeExtension(path, ".txt"));
            });
            return path;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            SetStatus($"Speichern hat nicht geklappt ({ex.Message}). „PDF speichern unter …“ wählt einen anderen Ort.", "red");
            return null;
        }
    }

    private async Task SaveDocumentAsAsync()
    {
        if (document is not DocumentJob job) return;
        if (!job.AnyTranslated) { SetStatus("Noch keine Seite übersetzt.", "yellow"); return; }
        Language chosen = targetBox.SelectedItem as Language ?? Languages.German;
        string suggested = job.OutputPath(chosen, ".pdf");
        try
        {
            IStorageFolder? folder = Path.GetDirectoryName(suggested) is string dir ? await StorageProvider.TryGetFolderFromPathAsync(dir) : null;
            IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Übersetzte PDF speichern",
                SuggestedFileName = Path.GetFileName(suggested),
                SuggestedStartLocation = folder,
                DefaultExtension = "pdf",
                FileTypeChoices = [new FilePickerFileType("PDF") { Patterns = ["*.pdf"] }],
            });
            if (file?.TryGetLocalPath() is not string path) return;
            if (await SaveDocumentAsync(job, path) is string saved)
                SetStatus("Gespeichert: " + Path.GetFileName(saved) + (job.Pages.All(p => p.Translated != null) ? "" : " (nicht übersetzte Seiten wie im Original)"),
                    "green");
        }
        catch (Exception ex) { AppLog.Error(ex); SetStatus("Speichern hat nicht geklappt: " + ex.Message, "red"); }
    }

    // ================================================================ Textdokumente (DOCX, ODT, TXT, Markdown …)

    /// <summary>Textdokument öffnen: links der Text Absatz für Absatz; „Dokument übersetzen“ übersetzt das ganze Dokument.</summary>
    private async void OpenTextDocument(string path)
    {
        SetStatus($"Öffne {Path.GetFileName(path)} …", "dimmed");
        TextDocument doc;
        try { doc = await Task.Run(() => TextDocument.Open(path)); }
        catch (DocumentException ex) { SetStatus(ex.Message, "yellow"); return; }

        run?.Cancel();
        RunFinished();
        ExitImageMode();
        ExitDocumentMode();
        typingTimer.Stop();
        kanjiBox.Text = "";
        textDocument = doc;
        textDocumentTarget = null;
        hintBar.IsVisible = false;
        SetInput(string.Join("\n\n", doc.Visible.Select(s => s.Plain)));
        outputBox.Text = "";
        UpdateMode();
        SetStatus($"{doc.Name}: {doc.Visible.Count()} Absätze. „Dokument übersetzen“ übersetzt das ganze Dokument und speichert es als " +
                  $"{Path.GetFileName(doc.OutputPath(targetBox.SelectedItem as Language ?? Languages.German))}.", "dimmed");
    }

    private void ExitTextDocument()
    {
        if (textDocument == null) return;
        textDocument = null;
        textDocumentTarget = null;
        SetInput("");
        outputBox.Text = "";
        UpdateMode();
    }

    /// <summary>
    /// Ganzes Textdokument übersetzen; rechts erscheint Absatz für Absatz die Übersetzung. Danach gespeichert neben dem
    /// Original. Nach „Abbrechen“ geht es beim nächsten Mal mit dem nächsten Absatz weiter; ist alles übersetzt (oder die
    /// Zielsprache eine andere), wird neu übersetzt.
    /// </summary>
    private async void TranslateTextDocument()
    {
        if (textDocument is not TextDocument doc) return;
        var cts = BeginWork();
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested && ReferenceEquals(textDocument, doc);
        Language? src = sourceBox.SelectedIndex > 0 ? sourceBox.SelectedItem as Language : null;   // automatisch: am Dokument erkennen
        Language chosen = targetBox.SelectedItem as Language ?? Languages.German;
        if (doc.AllDone || textDocumentTarget?.Code != chosen.Code) doc.Reset();
        foreach (TextSegment s in doc.Segments.Where(s => s.State == SegmentState.Failed)) s.State = SegmentState.Open;
        textDocumentTarget = chosen;

        // Rechts: fertige Absätze der Reihe nach, neue werden angehängt
        List<TextSegment> visible = doc.Visible.ToList();
        int shown = 0;
        outputBox.Text = "";
        void ShowDone()
        {
            var sb = new System.Text.StringBuilder();
            while (shown < visible.Count && visible[shown].State != SegmentState.Open)
            {
                if (shown > 0) sb.Append("\n\n");
                sb.Append(visible[shown].PlainResult);
                shown++;
            }
            if (sb.Length > 0) Append(outputBox, sb.ToString());
        }
        ShowDone();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await textTranslator.TranslateAsync(doc, src, chosen, settings,
                _ => Dispatcher.UIThread.Post(() => { if (active()) ShowDone(); }),
                m => SetStatus(m, "dimmed", active),
                cts.Token);
            if (!active()) return;
            ShowDone();
            int translated = visible.Count(s => s.State == SegmentState.Translated);
            int failed = visible.Count(s => s.State == SegmentState.Failed);
            string done = $"Fertig in {clock.Elapsed.TotalSeconds:0} s · {translated} von {visible.Count} Absätzen übersetzt" +
                          (failed > 0 ? $" · {failed} ohne brauchbare Übersetzung (wie im Original)" : "");
            if (await SaveTextDocumentAsync(doc, doc.OutputPath(chosen)) is not string saved) return;
            SetStatus(done + " · gespeichert: " + Path.GetFileName(saved), failed > 0 ? "yellow" : "green");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + Errors.Describe(ex), "red");
        }
        finally
        {
            if (ReferenceEquals(run, cts)) RunFinished();
        }
    }

    /// <summary>Übersetztes Textdokument schreiben; null = fehlgeschlagen (Meldung steht in der Statuszeile).</summary>
    private async Task<string?> SaveTextDocumentAsync(TextDocument doc, string path)
    {
        SetStatus("Speichere …", "dimmed");
        try
        {
            await Task.Run(() => doc.Save(path));
            return path;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            SetStatus($"Speichern hat nicht geklappt ({ex.Message}). „Speichern unter …“ wählt einen anderen Ort.", "red");
            return null;
        }
    }

    private async Task SaveTextDocumentAsAsync()
    {
        if (textDocument is not TextDocument doc) return;
        if (!doc.AnyTranslated) { SetStatus("Noch nichts übersetzt.", "yellow"); return; }
        string suggested = doc.OutputPath(textDocumentTarget ?? targetBox.SelectedItem as Language ?? Languages.German);
        string ext = doc.OutputExtension;
        try
        {
            IStorageFolder? folder = Path.GetDirectoryName(suggested) is string dir ? await StorageProvider.TryGetFolderFromPathAsync(dir) : null;
            IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Übersetztes Dokument speichern",
                SuggestedFileName = Path.GetFileName(suggested),
                SuggestedStartLocation = folder,
                DefaultExtension = ext.TrimStart('.'),
                FileTypeChoices = [new FilePickerFileType(ext.TrimStart('.').ToUpperInvariant()) { Patterns = ["*" + ext] }],
            });
            if (file?.TryGetLocalPath() is not string path) return;
            if (await SaveTextDocumentAsync(doc, path) is string saved)
                SetStatus("Gespeichert: " + Path.GetFileName(saved) + (doc.AllDone ? "" : " (nicht übersetzte Absätze wie im Original)"), "green");
        }
        catch (Exception ex) { AppLog.Error(ex); SetStatus("Speichern hat nicht geklappt: " + ex.Message, "red"); }
    }

    /// <summary>Textansicht im Dokumentmodus: erkannter Text und Übersetzung aller bisher übersetzten Seiten.</summary>
    private void FillDocumentText()
    {
        if (document is not DocumentJob job) return;
        var pages = job.Pages.Where(p => p.Blocks is { Count: > 0 }).ToList();
        string Join(Func<List<TextRegion>, string> text) =>
            string.Join("\n\n", pages.Select(p => $"--- Seite {p.Index + 1} ---\n\n" + text(p.Blocks!)));
        SetInput(NormalizeLineBreaks(pages.Count == 0 ? "" : Join(TextRegions.Join)));
        outputBox.Text = NormalizeLineBreaks(pages.Count == 0 ? "Noch keine Seite übersetzt." : Join(TextRegions.JoinTranslations));
    }

    /// <summary>Links: Rahmen um die gefundenen Textstellen (wenn eingeschaltet), umgerechnet auf die angezeigte Größe.</summary>
    private void DrawFrames(DrawingContext g, int index, Rect r)
    {
        if (!settings.ShowRegionFrames || editMode || document?.Pages[index] is not { Blocks: { } list, RenderWidth: > 0 } page) return;
        double scale = r.Width / page.RenderWidth;
        const double width = 2;
        foreach (TextRegion b in list)
        {
            var pen = new Pen(new SolidColorBrush(Color.FromUInt32(TextRegions.FrameColor(b.State))), width);
            g.DrawRectangle(null, pen, new Rect(r.X + b.Box.X * scale - width, r.Y + b.Box.Y * scale - width,
                b.Box.Width * scale + 2 * width, b.Box.Height * scale + 2 * width));
        }
    }

    /// <summary>Rechts: Seiten ohne Übersetzung abgeblendet mit Hinweis; Fehler rot.</summary>
    private void DrawPageState(DrawingContext g, int index, Rect r)
    {
        if (document?.Pages[index] is not DocumentPage page) return;
        string? text = page.State switch
        {
            PageState.Working => page.Translated == null ? "Wird übersetzt …" : null,
            PageState.Failed => "Fehlgeschlagen" + (page.Error != null ? ": " + page.Error : ""),
            _ => page.Translated == null ? "Noch nicht übersetzt" : null,
        };
        if (text == null) return;
        Color surface = Themed.Get(this, "LkSurface", Colors.White);
        g.FillRectangle(new SolidColorBrush(Color.FromArgb(150, surface.R, surface.G, surface.B)), r);
        IBrush color = page.State == PageState.Failed ? Themed.Brush(this, "LkRed", Colors.Red) : Themed.Brush(this, "SystemControlForegroundBaseHighBrush", Colors.Black);
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 14, color)
        {
            MaxTextWidth = Math.Max(10, r.Width - 32),
            TextAlignment = TextAlignment.Center,
        };
        g.DrawText(formatted, new Point(r.X + 16, r.Y + (r.Height - formatted.Height) / 2));
    }

    // ================================================================ Bearbeiten

    private RegionEditor WireEditor(RegionEditor editor)
    {
        editor.AreaDrawn += (page, box) => AddRegion(page, box);
        editor.Placed += (page, region, box) =>
        {
            if (Busy()) return;
            if (BlocksOf(page) is { } list) history.Record(page, list);
            region.Placement = box;
            region.Fitted = null;
            region.Manual = true;   // bearbeitet: bleibt beim erneuten Übersetzen der Seite erhalten
            _ = RerenderAsync(page);
        };
        editor.Delete += (page, region) => DeleteRegion(page, region);
        editor.Open += (page, region) => OpenRegion(page, region);
        return editor;
    }

    private void SetEditMode(bool on)
    {
        if (editMode == on) return;
        editMode = on;
        editButton.Content = on ? "Bearbeiten beenden" : "Bearbeiten";
        if (!on) choice.Select(-1, null);
        originalView.EditMode = translatedView.EditMode = originalPages.EditMode = translatedPages.EditMode = on;
        if (imageMode && originalImage != null && blocks != null) ShowFrames(originalImage, blocks);
        originalPages.Redraw();
        SetStatus(on ? EditHint : "", "dimmed");
    }

    /// <summary>Läuft gerade eine Erkennung oder Übersetzung? Dann wird nicht bearbeitet (Meldung in der Statuszeile).</summary>
    private bool Busy()
    {
        if (!cancelButton.IsEnabled) return false;
        SetStatus("Bitte warten, bis die laufende Übersetzung fertig ist (oder „Abbrechen“).", "yellow");
        return true;
    }

    private CancellationTokenSource BeginWork()
    {
        typingTimer.Stop();
        run?.Cancel();
        var cts = new CancellationTokenSource();
        run = cts;
        translateButton.IsEnabled = allButton.IsEnabled = false;
        cancelButton.IsEnabled = true;
        return cts;
    }

    /// <summary>Quellsprache (gewählt oder am Text erkannt) und Zielsprache für eine einzelne Textstelle.</summary>
    private (Language? Source, Language Target) LanguagesFor(string text)
    {
        Language? src = sourceBox.SelectedIndex > 0 ? sourceBox.SelectedItem as Language : Languages.Detect(text);
        Language chosen = targetBox.SelectedItem as Language ?? Languages.German;
        return (src, Languages.EffectiveTarget(src, chosen, Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage)));
    }

    /// <summary>Selbst aufgezogenen Bereich lesen, statt der überdeckten Textstellen einsetzen und übersetzen.</summary>
    private async void AddRegion(int pageIndex, OcrBox box)
    {
        if (Busy()) return;
        RegionHistory.Snapshot before = RegionHistory.Capture(BlocksOf(pageIndex));
        var cts = BeginWork();
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested;
        void Status(string m) => SetStatus(m, "dimmed", active);
        try
        {
            TextRegion? region;
            if (documentMode && document is DocumentJob job && pageIndex < job.Pages.Count)
            {
                DocumentPage page = job.Pages[pageIndex];
                // Der Kasten bezieht sich auf die erwartete Größe des Seitenbildes – nach dem Rendern genau umrechnen
                double expected = DocumentTranslator.RenderWidth(job, page);
                await documentTranslator.SourceAsync(job, page, cts.Token);
                double f = page.RenderWidth / expected;
                box = new OcrBox(box.X * f, box.Y * f, box.Width * f, box.Height * f);
                Language? src = sourceBox.SelectedIndex > 0 ? sourceBox.SelectedItem as Language : null;
                Language chosen = targetBox.SelectedItem as Language ?? Languages.German;
                region = await documentTranslator.AddRegionAsync(job, page, box, src, chosen, settings, Status, cts.Token);
                if (!ReferenceEquals(document, job)) return;
                if (region != null && page.Blocks != null) history.Commit(pageIndex, page.Blocks, before);
                originalPages.InvalidatePage(pageIndex);
                translatedPages.InvalidatePage(pageIndex);
            }
            else if (imageMode && originalImage != null)
            {
                byte[] png = LinuxImages.ToPng(originalImage);
                region = await recognizer.ReadRegionAsync(png, box, settings, Status, cts.Token);
                if (region != null && active())
                {
                    blocks ??= new List<TextRegion>();
                    RegionEdits.Insert(blocks, region);
                    history.Commit(pageIndex, blocks, before);
                    (Language? src, Language effective) = LanguagesFor(region.Text);
                    await blockTranslator.TranslateRegionAsync(region, src, effective, settings, Status, cts.Token);
                    if (active()) RenderImage();
                }
            }
            else return;
            if (!active()) return;
            if (region == null) { SetStatus("In diesem Bereich wurde kein Text gefunden.", "yellow"); return; }
            choice.Select(pageIndex, region);
            SetStatus(region.State == RegionState.Translated
                ? "Bereich übersetzt. Doppelklick darauf, um den Text zu korrigieren."
                : "Bereich gelesen, aber nicht übersetzt (schon in der Zielsprache oder ohne Buchstaben). Doppelklick zum Bearbeiten.",
                region.State == RegionState.Translated ? "green" : "yellow");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + TextRecognizer.Describe(ex), "red");
        }
        finally
        {
            if (ReferenceEquals(run, cts)) RunFinished();
        }
    }

    private void DeleteRegion(int pageIndex, TextRegion region)
    {
        if (Busy()) return;
        List<TextRegion>? list = BlocksOf(pageIndex);
        if (list == null || !list.Contains(region)) return;
        history.Record(pageIndex, list);
        list.Remove(region);
        choice.Select(-1, null);
        _ = RerenderAsync(pageIndex);
        SetStatus("Bereich gelöscht – dort steht wieder das Original.", "dimmed");
    }

    /// <summary>Doppelklick: Bearbeiten-Feld für die Textstelle.</summary>
    private async void OpenRegion(int pageIndex, TextRegion region)
    {
        if (Busy()) return;
        double unitsPerPixel = 1;
        string unit = "px";
        if (documentMode && document?.Pages.ElementAtOrDefault(pageIndex) is { RenderWidth: > 0 } page)
        {
            unitsPerPixel = page.Width / page.RenderWidth;
            unit = "pt";
        }
        var dialog = new RegionDialog(region, unitsPerPixel, unit, Icon, (text, ct) =>
        {
            (Language? src, Language effective) = LanguagesFor(text);
            return blockTranslator.TranslateTextAsync(text, src, effective, settings, _ => { }, ct);
        });
        await dialog.ShowDialog(this);
        if (dialog.Choice == RegionDialogResult.Delete) { DeleteRegion(pageIndex, region); return; }
        if (dialog.Choice != RegionDialogResult.Apply) return;
        if (BlocksOf(pageIndex) is { } blocksBefore) history.Record(pageIndex, blocksBefore);

        string text = dialog.OriginalText;
        if (text.Length > 0 && text != region.Text.Trim())
        {
            region.Text = text;
            region.Lines = null;   // Lage der Wörter passt nicht mehr: Textebene verteilt den Text über den Kasten
        }
        region.Manual = true;   // bearbeitet: bleibt beim erneuten Übersetzen der Seite erhalten
        region.KeepOriginal = dialog.KeepOriginal;
        region.FontSize = dialog.ChosenFontSize;
        if (dialog.ResetPlacement) region.Placement = null;
        region.Fitted = null;
        if (region.KeepOriginal)
        {
            region.Translation = null;
            region.State = RegionState.Unchanged;
        }
        else if (dialog.TranslationText.Length > 0)
        {
            region.Translation = dialog.TranslationText;
            region.State = RegionState.Translated;
        }
        else
        {
            // Keine Übersetzung eingetragen (z. B. „Nicht übersetzen“ wieder ausgeschaltet): jetzt übersetzen
            var cts = BeginWork();
            try
            {
                (Language? src, Language effective) = LanguagesFor(region.Text);
                await blockTranslator.TranslateRegionAsync(region, src, effective, settings,
                    m => SetStatus(m, "dimmed", () => ReferenceEquals(run, cts)), cts.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                AppLog.Error(ex);
                if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + Errors.Describe(ex), "red");
                return;
            }
            finally
            {
                if (ReferenceEquals(run, cts)) RunFinished();
            }
        }
        await RerenderAsync(pageIndex);
        SetStatus("Textstelle geändert.", "green");
    }

    /// <summary>Textstellen einer Seite (Bildmodus: die des Bildes); null = noch keine.</summary>
    private List<TextRegion>? BlocksOf(int pageIndex) =>
        documentMode ? document?.Pages.ElementAtOrDefault(pageIndex)?.Blocks : imageMode ? blocks : null;

    /// <summary>Strg+Z / Strg+Y (Strg+Umschalt+Z) im Bearbeiten-Modus: letzte Änderung an den Textstellen zurücknehmen bzw. wiederherstellen.</summary>
    private void UndoEdit(bool redo)
    {
        if (Busy()) return;
        int? changed = redo ? history.Redo(BlocksOf) : history.Undo(BlocksOf);
        if (changed is not int page)
        {
            SetStatus(redo ? "Nichts wiederherzustellen." : "Nichts rückgängig zu machen.", "dimmed");
            return;
        }
        choice.Select(-1, null);
        if (documentMode) originalPages.RevealPage(page);
        _ = RerenderAsync(page);
        SetStatus(redo ? "Wiederhergestellt (Strg+Z nimmt es wieder zurück)." : "Rückgängig gemacht (Strg+Y stellt es wieder her).", "dimmed");
    }

    /// <summary>Nach einer Änderung: Bild bzw. Seite mit der Übersetzung neu zeichnen.</summary>
    private async Task RerenderAsync(int pageIndex)
    {
        if (imageMode) { RenderImage(); return; }
        if (document is not DocumentJob job || pageIndex < 0 || pageIndex >= job.Pages.Count) return;
        try
        {
            await documentTranslator.RenderAsync(job, job.Pages[pageIndex], CancellationToken.None);
            if (!ReferenceEquals(document, job)) return;
            originalPages.InvalidatePage(pageIndex);
            translatedPages.InvalidatePage(pageIndex);
        }
        catch (Exception ex) { AppLog.Error(ex); SetStatus("Fehler beim Zeichnen: " + Errors.Describe(ex), "red"); }
    }

    /// <summary>Sichtbarkeit nach Modus: Textfelder, Bilder oder Seiten; Knöpfe des Modus.</summary>
    private void UpdateMode()
    {
        bool images = (imageMode || documentMode) && !imageText;
        inputBox.IsVisible = !images;
        outputPanel.IsVisible = !images;
        originalView.IsVisible = translatedView.IsVisible = images && imageMode;
        originalPages.IsVisible = translatedPages.IsVisible = images && documentMode;
        viewButton.IsVisible = imageMode || documentMode;
        saveButton.IsVisible = imageMode || documentMode || textDocument != null;
        editButton.IsVisible = images;
        allButton.IsVisible = documentMode;
        viewButton.Content = imageText ? (documentMode ? "Seiten anzeigen" : "Bild anzeigen") : "Text anzeigen";
        translateButton.Content = documentMode ? "Seite übersetzen" : textDocument != null ? "Dokument übersetzen" : "Übersetzen";
        saveButton.Content = documentMode ? "PDF speichern unter …" : textDocument != null ? "Speichern unter …" : "Bild speichern";
        swapButton.IsEnabled = !imageMode && !documentMode && textDocument == null;
        inputBox.IsReadOnly = imageMode || documentMode || textDocument != null;
        if (imageMode || documentMode || textDocument != null) ShowKanji(false);
        if (!images) SetEditMode(false);
    }

    /// <summary>Fenstergröße merken (beim Verstecken und Schließen).</summary>
    internal void SaveSize()
    {
        if (WindowState != WindowState.Normal || settings == null) return;
        settings.WindowWidth = (int)Math.Round(Bounds.Width);
        settings.WindowHeight = (int)Math.Round(Bounds.Height);
        settings.Save();
    }

    // ================================================================ Übersetzen

    private string InputText => inputBox.Text ?? "";

    /// <summary>Eingabetext vom Programm setzen (ohne Übersetzen beim Tippen auszulösen).</summary>
    private void SetInput(string text)
    {
        if ((inputBox.Text ?? "") == text) return;
        ownChanges++;
        inputBox.Text = text;
        ShowDetected();
    }

    private void ShowDetected()
    {
        detected = Languages.Detect(InputText);
        detectedLabel.Text = sourceBox.SelectedIndex == 0 && InputText.Length > 0
            ? (detected != null ? "erkannt: " + detected.Name : "Sprache unklar – das Modell bestimmt sie")
            : "";
    }

    private void OnInputChanged()
    {
        ShowDetected();
        typingTimer.Stop();
        if (InputText.Length == 0)
        {
            run?.Cancel();
            RunFinished();
            outputBox.Text = "";
            kanjiBox.Text = "";
            SetStatus("", "dimmed");
            return;
        }
        if (settings.TranslateWhileTyping && !imageMode && !documentMode && textDocument == null) typingTimer.Start();
    }

    /// <summary>Nach Wechsel von Quelle/Ziel: neu übersetzen, wenn schon Text da ist (nicht im Dokumentmodus: dort per Knopf).</summary>
    private void Restart()
    {
        if (documentMode || textDocument != null) return;
        OnInputChanged();
        if (InputText.Length > 0) Start();
    }

    private Language? CurrentSource() => sourceBox.SelectedIndex > 0 ? sourceBox.SelectedItem as Language : detected;

    private async void Start()
    {
        if (documentMode) { TranslatePages(all: false); return; }
        if (imageMode) { StartImage(); return; }
        if (textDocument != null) { TranslateTextDocument(); return; }
        typingTimer.Stop();
        run?.Cancel();
        string text = InputText;
        outputBox.Text = "";
        kanjiBox.Text = "";
        if (string.IsNullOrWhiteSpace(text)) { ShowKanji(false); RunFinished(); return; }

        var cts = new CancellationTokenSource();
        run = cts;
        Language? src = CurrentSource();
        Language chosen = targetBox.SelectedItem as Language ?? Languages.German;
        Language effective = Languages.EffectiveTarget(src, chosen, Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage));
        string prefix = effective != chosen ? $"Schon {src!.Name} → {effective.Display}. " : "";
        ShowKanji(effective.Code == Languages.RomajiCode && src?.Code != "ja");
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested;

        translateButton.IsEnabled = false;
        cancelButton.IsEnabled = true;
        SetStatus(prefix + "Übersetze …", "dimmed");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            double? tokS = await translator.TranslateAsync(new TranslationJob(text, src, effective, settings.Model, settings.Format),
                s => Dispatcher.UIThread.Post(() => { if (active()) Append(outputBox, s); }),
                s => Dispatcher.UIThread.Post(() => { if (active()) Append(kanjiBox, s); }),
                m => SetStatus(prefix + m, "dimmed", active),
                cts.Token);
            if (active())
                SetStatus(prefix + $"Fertig in {clock.Elapsed.TotalSeconds:0.0} s" + (tokS is double t ? $" · {t:0} Token/s" : ""), "dimmed");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + Errors.Describe(ex), "red");
        }
        finally
        {
            if (ReferenceEquals(run, cts)) RunFinished();
        }
    }

    private void RunFinished()
    {
        translateButton.IsEnabled = true;
        allButton.IsEnabled = true;
        cancelButton.IsEnabled = false;
    }

    /// <summary>Quelle ↔ Ziel tauschen, die Übersetzung wird zum neuen Eingabetext (und zurückübersetzt).</summary>
    private void Swap()
    {
        Language? src = CurrentSource();
        Language chosen = targetBox.SelectedItem as Language ?? Languages.German;
        Language? newTarget = src == null ? null : Languages.Targets.FirstOrDefault(s => s.Code == src.Code);
        if (newTarget == null)
        {
            SetStatus(src == null ? "Quellsprache unklar – bitte links wählen." : $"{src.Name} ist keine Zielsprache.", "yellow");
            return;
        }
        string newText = outputBox.Text ?? "";
        filling = true;
        // Neue Quelle ist die Sprache, in die wirklich übersetzt wurde (bei Text schon in der Zielsprache die Zweitsprache).
        // „Automatisch erkennen“ bleibt eingestellt, die Erkennung findet die Sprache des neuen Textes selbst.
        Language translatedTo = Languages.EffectiveTarget(src, chosen, Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage));
        if (sourceBox.SelectedIndex > 0)
            sourceBox.SelectedItem = translatedTo.Code == Languages.RomajiCode ? autoDetect : (object?)Languages.Source(translatedTo.Code) ?? autoDetect;
        targetBox.SelectedItem = newTarget;
        settings.SetTarget(newTarget.Code);
        filling = false;
        if (newText.Length > 0) SetInput(newText);
        Restart();
    }

    /// <summary>Übersetzung kopieren – im Bildmodus das übersetzte Bild, im Dokumentmodus die Seite, in der Textansicht den Text.</summary>
    private async Task CopyAsync()
    {
        if (Clipboard == null) return;
        try
        {
            if (documentMode && !imageText && document != null)
            {
                DocumentPage page = document.Pages[translatedPages.CurrentPage];
                if (page.Translated == null) { SetStatus("Diese Seite ist noch nicht übersetzt.", "yellow"); return; }
                using var bitmap = new Bitmap(new MemoryStream(page.Translated));
                await Clipboard.SetBitmapAsync(bitmap);
                SetStatus($"Seite {page.Index + 1} als Bild kopiert.", "green");
                return;
            }
            if (imageMode && !imageText && translatedView.Image is Bitmap image)
            {
                await Clipboard.SetBitmapAsync(image);
                SetStatus("Bild kopiert.", "green");
                return;
            }
            string text = outputBox.Text ?? "";
            if (text.Length == 0) return;
            await Clipboard.SetTextAsync(text);
            SetStatus("Übersetzung kopiert.", "green");
        }
        catch { SetStatus("Kopieren hat nicht geklappt.", "red"); }
    }

    private void ShowKanji(bool on) => kanjiTitle.IsVisible = kanjiBox.IsVisible = on;

    private void ShowModel() => modelLabel.Text = "Modell: " + ModelList.DisplayName(settings.Model);

    /// <summary>
    /// Statuszeile; die Farbe kommt über die Klasse (dimmed, green, yellow, red) aus dem Design. Darf aus jedem Thread
    /// kommen; <paramref name="onlyIf"/> wird im UI-Thread geprüft (z. B. „Lauf noch aktiv?“).
    /// </summary>
    private void SetStatus(string text, string color, Func<bool>? onlyIf = null)
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetStatus(text, color, onlyIf)); return; }
        if (onlyIf != null && !onlyIf()) return;
        statusLabel.Text = text;
        ToolTip.SetTip(statusLabel, text.Length > 0 ? text : null);   // gekürzte Meldungen ganz lesbar
        statusLabel.Classes.Set("dimmed", color == "dimmed");
        statusLabel.Classes.Set("green", color == "green");
        statusLabel.Classes.Set("yellow", color == "yellow");
        statusLabel.Classes.Set("red", color == "red");
    }

    /// <summary>Teilstück anhängen; ans Ende scrollen nur, wenn der Nutzer nicht weiter oben liest.</summary>
    private static void Append(TextBox box, string s)
    {
        string current = box.Text ?? "";
        bool atEnd = box.CaretIndex >= current.Length;
        box.Text = current + NormalizeLineBreaks(s);
        if (atEnd) box.CaretIndex = box.Text.Length;
    }

    private static string NormalizeLineBreaks(string s) => s.Replace("\r\n", "\n");
}
