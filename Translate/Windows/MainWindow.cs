namespace Local_AI_Translate;

/// <summary>
/// Hauptfenster: links Eingabe, rechts Übersetzung (live gestreamt). Alle Elemente werden in <see cref="Arrange"/>
/// pixelgenau gesetzt: gleiche Höhe je Zeile, Tausch-Knopf mittig, Beschriftungen senkrecht zentriert, nichts ragt hinaus.
/// Schließen versteckt das Fenster nur – das Programm bleibt im Tray.
/// Bilder (Strg+V oder hineinziehen): Bildmodus – links das Original, rechts das Bild mit der Übersetzung an Stelle des
/// Textes; „Text anzeigen“ wechselt zu erkanntem Text und Übersetzung als Text. „Leeren“ oder neuer Text beendet den Bildmodus.
/// PDFs (hineinziehen oder Strg+O): Dokumentmodus – links alle Seiten des Originals, rechts die übersetzten, beide scrollen
/// gemeinsam; „Seite übersetzen“ nimmt die Seite, die gerade am meisten zu sehen ist, „Alle Seiten übersetzen“ das ganze
/// Dokument (danach gespeichert neben dem Original als „Name.de.pdf“).
/// Textdokumente (DOCX, DOC, ODT, TXT, Markdown, AsciiDoc; hineinziehen oder Strg+O): links der Text Absatz für Absatz,
/// rechts die Übersetzung, die Absatz für Absatz erscheint; danach gespeichert neben dem Original im selben Format
/// („Name.de.docx“, DOC wird DOCX) – mit Formatierung, Tabellen, Bildern, Kopf- und Fußzeilen.
/// „Bearbeiten“ (Bild- und Dokumentmodus): Rechteck ziehen = eigener Bereich (gelesen und übersetzt, ersetzt die überdeckten
/// Textstellen), rechts Übersetzungen verschieben und in der Größe ändern, Doppelklick = Text korrigieren, Entf = löschen.
/// </summary>
internal sealed class MainWindow : Form
{
    private readonly Settings settings;
    private readonly Translator translator;
    private readonly TextRecognizer recognizer;
    private readonly BlockTranslator blockTranslator;
    private readonly DocumentTranslator documentTranslator;
    private readonly WindowsImageTools imageTools = new();

    private readonly Label title;
    private readonly Button settingsButton, swapButton, translateButton, cancelButton, clearButton, copyButton, viewButton, saveButton, allButton, editButton;
    private readonly ComboBox source, target;
    private readonly Label detectedLabel, modelLabel, status, kanjiTitle;
    private readonly TextFrame left, right, kanjiFrame;
    private readonly ImageView originalView, translatedView;
    private readonly HintBar hintBar;
    private readonly PageStrip originalPages, translatedPages;
    private readonly System.Windows.Forms.Timer typingTimer = new() { Interval = 900 };

    private CancellationTokenSource? run;
    private Language? detected;
    private bool filling, skipAuto, kanjiVisible;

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
    private readonly TextDocumentTranslator textTranslator;
    private TextDocument? textDocument;
    private Language? textDocumentTarget;   // Zielsprache der bisherigen Übersetzung (andere Sprache: neu übersetzen)

    // Bearbeiten (Bild- und Dokumentmodus)
    private readonly RegionChoice choice = new();
    private readonly RegionHistory history = new();
    private bool editMode;

    private TextBox Input => left.Box;
    private TextBox Output => right.Box;

    public MainWindow(Settings settings, LlmClient llm, TextRecognizer recognizer, Icon icon, Action openSettings)
    {
        this.settings = settings;
        this.recognizer = recognizer;
        translator = new Translator(llm);
        blockTranslator = new BlockTranslator(llm);
        documentTranslator = new DocumentTranslator(recognizer, blockTranslator, imageTools);
        textTranslator = new TextDocumentTranslator(blockTranslator);

        Text = AppInfo.Title;
        Icon = icon;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Palette.Background;
        ForeColor = Palette.Text;
        Font = Ui.BaseFont;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        DoubleBuffered = true;
        MinimumSize = new Size(S(780), S(460));
        Size = new Size(Math.Max(S(780), S(settings.WindowWidth)), Math.Max(S(460), S(settings.WindowHeight)));
        HandleCreated += (_, _) => Dwm.TitleBar(Handle);
        Load += (_, _) => Skin.Apply(this);   // Form (Rund/Eckig) für alle Bedienelemente

        title = new Label { Text = "Local AI Translate", Font = Ui.TitleFont, AutoSize = true, ForeColor = Palette.Text, BackColor = Color.Transparent };
        settingsButton = Ui.NewButton("Einstellungen");

        source = Ui.NewCombo();
        source.Items.Add(new Language("", "Automatisch erkennen", ""));
        source.Items.AddRange(Languages.Sources.Cast<object>().ToArray());
        source.SelectedIndex = 0;
        detectedLabel = Ui.RowLabel("", Palette.Dimmed);
        swapButton = Ui.NewButton("⇄");
        swapButton.Font = new Font("Segoe UI Symbol", 12f);
        target = Ui.NewCombo(Languages.Targets.Cast<object>().ToArray());
        target.SelectedItem = Languages.Target(settings.TargetLanguage);
        modelLabel = Ui.RowLabel("", Palette.Dimmed, ContentAlignment.MiddleRight);

        left = new TextFrame(false);
        Input.PlaceholderText = "Text eingeben oder einfügen …  (Strg+Enter übersetzt sofort)\r\n\r\n" +
                                "Oder ein Bild mit Text: mit Strg+V einfügen oder hineinziehen.\r\n" +
                                "Oder eine PDF oder ein Textdokument (Word, ODT, TXT, Markdown, AsciiDoc): hineinziehen oder mit Strg+O öffnen.";
        right = new TextFrame(true);
        kanjiTitle = Ui.RowLabel("Japanisch (Kanji)", Palette.Dimmed);
        kanjiFrame = new TextFrame(true);

        translateButton = Ui.NewButton("Übersetzen", primary: true);
        cancelButton = Ui.NewButton("Abbrechen");
        cancelButton.Enabled = false;
        clearButton = Ui.NewButton("Leeren");
        copyButton = Ui.NewButton("Kopieren");
        viewButton = Ui.NewButton("Text anzeigen");
        saveButton = Ui.NewButton("Bild speichern");
        status = Ui.RowLabel("", Palette.Dimmed);
        originalView = new ImageView();
        translatedView = new ImageView();
        hintBar = new HintBar();
        allButton = Ui.NewButton("Alle Seiten übersetzen");
        editButton = Ui.NewButton("Bearbeiten");
        originalPages = new PageStrip { ImageFor = (i, w) => originalImages?.Get(i, w), Overlay = DrawFrames, LayerFor = OriginalLayer };
        translatedPages = new PageStrip
        {
            ImageFor = (i, w) => document?.Pages[i].Translated != null ? translatedImages?.Get(i, w) : originalImages?.Get(i, w),
            Overlay = DrawPageState,
            LayerFor = TranslatedLayer,
        };
        foreach (PageStrip strip in new[] { originalPages, translatedPages }) strip.Copied += () => SetStatus("Text kopiert.", Palette.Green);
        foreach (ImageView view in new[] { originalView, translatedView }) view.Copied += () => SetStatus("Text kopiert.", Palette.Green);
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
        choice.Changed += () => { foreach (Control c in new Control[] { originalView, translatedView, originalPages, translatedPages }) c.Invalidate(); };

        Controls.AddRange(new Control[]
        {
            title, settingsButton, source, detectedLabel, swapButton, target, modelLabel, left, right, kanjiTitle, kanjiFrame,
            originalView, translatedView, originalPages, translatedPages, translateButton, allButton, cancelButton, clearButton,
            viewButton, editButton, copyButton, saveButton, status, hintBar,
        });
        ShowKanji(false);
        UpdateMode();

        // ---------- Ereignisse
        settingsButton.Click += (_, _) => openSettings();
        Input.TextChanged += (_, _) => OnInputChanged();
        source.SelectedIndexChanged += (_, _) => { if (!filling) Restart(); };
        target.SelectedIndexChanged += (_, _) =>
        {
            if (filling || target.SelectedItem is not Language t) return;
            filling = true;
            settings.SetTarget(t.Code);
            filling = false;
            Restart();
        };
        settings.TargetChanged += () =>
        {
            if (filling) return;
            filling = true;
            target.SelectedItem = Languages.Target(settings.TargetLanguage);
            filling = false;
        };
        settings.Changed += () => BeginInvoke(ShowModel);
        ModelList.Changed += () => { if (IsHandleCreated) BeginInvoke(ShowModel); };
        swapButton.Click += (_, _) => Swap();
        translateButton.Click += (_, _) => Start();
        cancelButton.Click += (_, _) => { run?.Cancel(); RunFinished(); SetStatus("Abgebrochen.", Palette.Dimmed); };
        clearButton.Click += (_, _) => { run?.Cancel(); ExitImageMode(); ExitDocumentMode(); Input.Clear(); Input.Focus(); };
        allButton.Click += (_, _) => TranslatePages(all: true);
        editButton.Click += (_, _) => SetEditMode(!editMode);
        copyButton.Click += (_, _) =>
        {
            try
            {
                if (documentMode && !imageText && document != null)
                {
                    DocumentPage page = document.Pages[translatedPages.CurrentPage];
                    if (page.Translated == null) { SetStatus("Diese Seite ist noch nicht übersetzt.", Palette.Yellow); return; }
                    using var image = new Bitmap(new MemoryStream(page.Translated));
                    Clipboard.SetImage(image);
                    SetStatus($"Seite {page.Index + 1} als Bild kopiert.", Palette.Green);
                }
                else if (imageMode && !imageText && translatedView.Image != null)
                {
                    Clipboard.SetImage(translatedView.Image);
                    SetStatus("Bild kopiert.", Palette.Green);
                }
                else if (Output.TextLength > 0)
                {
                    Clipboard.SetText(Output.Text);
                    SetStatus("Übersetzung kopiert.", Palette.Green);
                }
            }
            catch { SetStatus("Kopieren hat nicht geklappt.", Palette.Red); }
        };
        viewButton.Click += (_, _) =>
        {
            imageText = !imageText;
            if (documentMode && imageText) FillDocumentText();
            UpdateMode();
        };
        hintBar.VisibleChanged += (_, _) => Arrange();
        hintBar.Action.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true }); }
            catch { SetStatus("Windows-Einstellungen ließen sich nicht öffnen.", Palette.Red); }
        };
        saveButton.Click += (_, _) =>
        {
            if (documentMode) SaveDocumentAs();
            else if (textDocument != null) SaveTextDocumentAs();
            else SaveImage();
        };
        typingTimer.Tick += (_, _) => Start();
        KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Start(); }
            else if (e.Control && e.KeyCode == Keys.O) { e.SuppressKeyPress = true; OpenFileDialog(); }
            else if (e.KeyCode == Keys.Escape && editMode) { e.SuppressKeyPress = true; SetEditMode(false); }
            else if (editMode && e.Control && !e.Alt && e.KeyCode == Keys.Z) { e.SuppressKeyPress = true; UndoEdit(redo: e.Shift); }
            else if (editMode && e.Control && !e.Alt && e.KeyCode == Keys.Y) { e.SuppressKeyPress = true; UndoEdit(redo: true); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Close(); }
            else if ((e.Control && !e.Alt && e.KeyCode == Keys.V) || (e.Shift && e.KeyCode == Keys.Insert))
            {
                // Bild in der Zwischenablage (und kein Text): Text darin erkennen statt einzufügen
                if (ClipboardImage() is byte[] png) { e.SuppressKeyPress = true; TranslateImage(png); }
                else if (imageMode || documentMode || textDocument != null)
                {
                    // Text einfügen beendet den Bild- bzw. Dokumentmodus
                    e.SuppressKeyPress = true;
                    string text = "";
                    try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch { }
                    if (text.Length > 0) TranslateText(text);
                }
            }
        };
        foreach (Control c in new Control[] { this, left, Input, right, Output, originalView, translatedView, originalPages, translatedPages })
        {
            c.AllowDrop = true;
            c.DragEnter += (_, e) => e.Effect = Images.HasImage(e.Data) || Images.DocumentFile(e.Data) != null ? DragDropEffects.Copy : DragDropEffects.None;
            c.DragDrop += (_, e) =>
            {
                // Quelle (z. B. Explorer) nicht warten lassen
                if (Images.DocumentFile(e.Data) is string file) BeginInvoke(() => OpenDocument(file));
                else if (Images.FromData(e.Data) is byte[] png) BeginInvoke(() => TranslateImage(png));
                else SetStatus("Bild lässt sich nicht lesen (unterstützt: PNG, JPG, BMP, GIF, TIFF).", Palette.Yellow);
            };
        }
        ResizeEnd += (_, _) =>
        {
            if (WindowState != FormWindowState.Normal) return;
            settings.WindowWidth = (int)Math.Round(Width * 96f / DeviceDpi);
            settings.WindowHeight = (int)Math.Round(Height * 96f / DeviceDpi);
            settings.Save();
        };

        ShowModel();
    }

    // ================================================================ Anordnung

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        Arrange();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        Arrange();
    }

    private void Arrange()
    {
        if (source == null) return;   // OnLayout kommt schon im Basiskonstruktor
        int r = S(16), g = S(8), h = Ui.RowHeight(this), w = ClientSize.Width, height = ClientSize.Height;
        int gap = S(52), middle = w / 2;
        int leftEnd = middle - gap / 2, rightStart = middle + gap / 2;

        // Kopf: Titel links, „Einstellungen“ rechts – beide senkrecht mittig in derselben Zeile
        int headerH = Math.Max(title.PreferredHeight, h);
        title.Location = new Point(r - S(2), S(12) + (headerH - title.PreferredHeight) / 2);
        settingsButton.SetBounds(w - r - Ui.ButtonWidth(settingsButton), S(12) + (headerH - h) / 2, Ui.ButtonWidth(settingsButton), h);

        // Sprachzeile: Auswahlfelder bündig mit den Textfeldern darunter, Tausch-Knopf genau in der Mitte
        int y1 = S(12) + headerH + S(12);
        int cw = Math.Min(S(220), (leftEnd - r) / 2);
        source.SetBounds(r, y1, cw, h);
        detectedLabel.SetBounds(source.Right + g, y1, Math.Max(0, leftEnd - source.Right - g), h);
        int sw = S(36);
        swapButton.SetBounds(middle - sw / 2, y1, sw, h);
        target.SetBounds(rightStart, y1, cw, h);
        modelLabel.SetBounds(target.Right + g, y1, Math.Max(0, w - r - target.Right - g), h);

        // Knopfzeile unten
        int yBottom = height - r - h;
        int x = r;
        Button[] leftButtons = documentMode ? new[] { translateButton, allButton, cancelButton, clearButton, viewButton, editButton }
            : imageMode ? new[] { translateButton, cancelButton, clearButton, viewButton, editButton }
            : textDocument != null ? new[] { translateButton, cancelButton, clearButton }
            : new[] { translateButton, cancelButton, clearButton };
        foreach (Button b in leftButtons.Where(b => b != editButton || !imageText))
        {
            b.SetBounds(x, yBottom, Ui.ButtonWidth(b), h);
            x = b.Right + g;
        }
        int xr = w - r;
        foreach (Button b in imageMode || documentMode || textDocument != null ? new[] { copyButton, saveButton } : new[] { copyButton })
        {
            int bw = Ui.ButtonWidth(b);
            b.SetBounds(xr - bw, yBottom, bw, h);
            xr = b.Left - g;
        }
        // Statuszeile: eigene Zeile über der Knopfleiste, ganze Breite (in der Knopfleiste ist im PDF-Modus kein Platz)
        int sh = S(24);
        status.SetBounds(r, yBottom - S(4) - sh, w - 2 * r, sh);

        // Hinweisleiste (fehlende Erkennungssprache) über Textfeldern bzw. Bildern
        int y2 = y1 + h + S(10);
        if (hintBar.Visible)
        {
            int hh = hintBar.HeightFor(w - 2 * r);
            hintBar.SetBounds(r, y2, w - 2 * r, hh);
            y2 += hh + S(8);
        }

        // Textfelder
        int fh = Math.Max(S(60), status.Top - S(6) - y2);
        left.SetBounds(r, y2, leftEnd - r, fh);
        originalView.SetBounds(r, y2, leftEnd - r, fh);
        translatedView.SetBounds(rightStart, y2, w - r - rightStart, fh);
        originalPages.SetBounds(r, y2, leftEnd - r, fh);
        translatedPages.SetBounds(rightStart, y2, w - r - rightStart, fh);
        if (kanjiVisible)
        {
            int kh = Math.Min(S(110), fh / 3), th = S(24);
            right.SetBounds(rightStart, y2, w - r - rightStart, fh - kh - th - S(4));
            kanjiTitle.SetBounds(rightStart, right.Bottom + S(4), right.Width, th);
            kanjiFrame.SetBounds(rightStart, kanjiTitle.Bottom, right.Width, kh);
        }
        else
        {
            right.SetBounds(rightStart, y2, w - r - rightStart, fh);
        }
    }

    private void ShowKanji(bool on)
    {
        kanjiVisible = on;
        kanjiTitle.Visible = kanjiFrame.Visible = on;
        Arrange();
    }

    private int S(int px) => Ui.S(this, px);

    // ================================================================ öffentlich (Tray, Popup)

    public void ShowAndFocus()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Show();
        Activate();
        Input.Focus();
    }

    /// <summary>Text übernehmen und sofort übersetzen (Tray: „Zwischenablage übersetzen“).</summary>
    public void TranslateText(string text)
    {
        ExitImageMode();
        ExitDocumentMode();
        skipAuto = true;
        Input.Text = NormalizeLineBreaks(text);
        Start();
    }

    /// <summary>Bildmodus: Text im Bild (PNG) samt Lage erkennen und die Übersetzung ins Bild schreiben.</summary>
    public async void TranslateImage(byte[] png)
    {
        Bitmap image;
        try
        {
            using var ms = new MemoryStream(png);
            using var loaded = Image.FromStream(ms);
            image = new Bitmap(loaded);
        }
        catch { SetStatus("Bild lässt sich nicht lesen.", Palette.Yellow); return; }

        run?.Cancel();
        ExitDocumentMode();
        typingTimer.Stop();
        if (Input.TextLength > 0) { skipAuto = true; Input.Clear(); }
        Output.Clear();
        kanjiFrame.Box.Clear();
        originalImage?.Dispose();
        originalImage = image;
        blocks = null;
        history.Clear();
        choice.Select(-1, null);
        hintBar.Visible = false;
        originalView.Image = new Bitmap(image);
        translatedView.Image = new Bitmap(image);
        imageMode = true;
        imageText = false;
        UpdateMode();

        var cts = new CancellationTokenSource();
        run = cts;
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested;
        translateButton.Enabled = false;
        cancelButton.Enabled = true;
        SetStatus("Erkenne Text …", Palette.Dimmed);
        try
        {
            List<TextRegion> found = await recognizer.RecognizeBlocksAsync(png, settings.ImageOcr, settings,
                m => { if (active()) SetStatus(m, Palette.Dimmed); }, cts.Token);
            if (!active()) return;
            if (recognizer.Hint is OcrHint hint) hintBar.ShowHint(hint.Message, "Spracheinstellungen öffnen");
            if (found.Count == 0)
            {
                RunFinished();
                Output.Text = recognizer.NothingFound(settings.ImageOcr);
                SetStatus("Kein Text erkannt.", Palette.Yellow);
                return;
            }
            blocks = found;
            originalView.Layer = translatedView.Layer = TextLayers.Original(found);
            skipAuto = true;
            Input.Text = NormalizeLineBreaks(TextRegions.Join(found));   // erkannter Text für die Textansicht (und die Spracherkennung)
            StartImage();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (!ReferenceEquals(run, cts)) return;
            RunFinished();
            Output.Text = TextRecognizer.Describe(ex);
            SetStatus("Texterkennung fehlgeschlagen.", Palette.Red);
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
        Language chosen = target.SelectedItem as Language ?? Languages.German;
        Language effective = Languages.EffectiveTarget(src, chosen, Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage));
        string prefix = effective != chosen ? $"Schon {src!.Name} → {effective.Display}. " : "";
        Output.Clear();
        translatedView.Image = new Bitmap(original);
        translatedView.Layer = originalView.Layer;
        translateButton.Enabled = false;
        cancelButton.Enabled = true;
        SetStatus(prefix + "Übersetze …", Palette.Dimmed);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (TextRegion b in list) b.State = RegionState.Pending;
        ShowFrames(original, list);
        void Show()
        {
            var chars = new List<LayerChar>();
            translatedView.Image = ImageRenderer.Render(original, list, chars);
            translatedView.Layer = new TextLayer(chars);
            ShowFrames(original, list);
            Output.Text = NormalizeLineBreaks(TextRegions.JoinTranslations(list));
        }
        try
        {
            await blockTranslator.TranslateAsync(list, src, effective, settings,
                _ => { if (active()) Show(); },
                m => { if (active()) SetStatus(prefix + m, Palette.Dimmed); },
                cts.Token);
            if (!active()) return;
            Show();
            string done = prefix + $"Fertig in {clock.Elapsed.TotalSeconds:0.0} s · {TextRegions.Summary(list)}";
            SetStatus(done, hintBar.Visible || list.Any(b => b.State == RegionState.Failed) ? Palette.Yellow : Palette.Dimmed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + Errors.Describe(ex), Palette.Red);
        }
        finally
        {
            if (ReferenceEquals(run, cts)) RunFinished();
        }
    }

    /// <summary>Links das Original – mit Rahmen um die gefundenen Textstellen, wenn eingeschaltet (Einstellungen → Texterkennung).</summary>
    private void ShowFrames(Bitmap original, IReadOnlyList<TextRegion> list)
    {
        if (!ReferenceEquals(original, originalImage)) return;
        // Beim Bearbeiten zeichnet der Editor die Rahmen selbst
        originalView.Image = settings.ShowRegionFrames && !editMode ? ImageRenderer.Frames(original, list) : new Bitmap(original);
    }

    // ================================================================ Dokumente (PDF)

    /// <summary>Strg+O: PDF, Textdokument oder Bild wählen.</summary>
    private void OpenFileDialog()
    {
        string texts = string.Join(";", TextDocument.Extensions.Select(e => "*" + e));
        using var dialog = new OpenFileDialog
        {
            Title = "Dokument oder Bild öffnen",
            Filter = $"Dokumente und Bilder|*.pdf;{texts};*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|PDF (*.pdf)|*.pdf|" +
                     $"Textdokumente (Word, ODT, TXT, Markdown, AsciiDoc)|{texts}|Bilder|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|Alle Dateien (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (Path.GetExtension(dialog.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase) || TextDocument.IsSupported(dialog.FileName))
            OpenDocument(dialog.FileName);
        else if (Images.FromFile(dialog.FileName) is byte[] png) TranslateImage(png);
        else SetStatus("Die Datei lässt sich nicht lesen (unterstützt: PDF, DOCX, DOC, ODT, TXT, MD, ADOC, PNG, JPG, BMP, GIF, TIFF).", Palette.Yellow);
    }

    /// <summary>
    /// Dokument öffnen: Textdokumente im Textdokument-Modus, PDFs im Dokumentmodus (links das Original, rechts nach dem
    /// Übersetzen die übersetzten Seiten).
    /// </summary>
    public void OpenDocument(string path)
    {
        if (TextDocument.IsSupported(path)) { OpenTextDocument(path); return; }
        PdfFile file;
        try { file = PdfFile.Open(path); }
        catch (DocumentException ex) { SetStatus(ex.Message, Palette.Yellow); return; }

        run?.Cancel();
        RunFinished();
        ExitImageMode();
        ExitDocumentMode();
        typingTimer.Stop();
        if (Input.TextLength > 0) { skipAuto = true; Input.Clear(); }
        Output.Clear();
        kanjiFrame.Box.Clear();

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
        hintBar.Visible = false;
        UpdateMode();
        SetStatus($"{job.Name}: {job.Pages.Count} Seite{(job.Pages.Count == 1 ? "" : "n")}.", Palette.Dimmed);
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
    private void OnPageImageReady(DocumentJob job, int page)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            if (!ReferenceEquals(document, job)) return;
            originalPages.InvalidatePage(page);
            translatedPages.InvalidatePage(page);
        });
    }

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
        hintBar.Visible = false;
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
        Language? src = source.SelectedIndex > 0 ? source.SelectedItem as Language : null;   // automatisch: je Seite erkennen
        Language chosen = target.SelectedItem as Language ?? Languages.German;

        translateButton.Enabled = allButton.Enabled = false;
        cancelButton.Enabled = true;
        hintBar.Visible = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            for (int n = 0; n < list.Count; n++)
            {
                DocumentPage page = list[n];
                string prefix = list.Count > 1 ? $"Seite {page.Index + 1} ({n + 1}/{list.Count}) · " : $"Seite {page.Index + 1} · ";
                if (list.Count > 1) originalPages.ShowPage(page.Index);
                await documentTranslator.TranslatePageAsync(job, page, src, chosen, settings,
                    m => { if (active()) SetStatus(prefix + m, Palette.Dimmed); },
                    p =>
                    {
                        if (!ReferenceEquals(document, job)) return;
                        originalPages.InvalidatePage(p.Index);
                        translatedPages.InvalidatePage(p.Index);
                    },
                    live: true, cts.Token);
                if (!active()) return;
                if (page.Hint is OcrHint hint && !hintBar.Visible) hintBar.ShowHint(hint.Message, "Spracheinstellungen öffnen");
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
            SetStatus(done, failed > 0 || hintBar.Visible ? Palette.Yellow : all ? Palette.Green : Palette.Dimmed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + Errors.Describe(ex), Palette.Red);
        }
        finally
        {
            if (ReferenceEquals(run, cts)) RunFinished();
        }
    }

    /// <summary>Übersetzte PDF schreiben (und den Text, wenn eingeschaltet); null = fehlgeschlagen (Meldung steht in der Statuszeile).</summary>
    private async Task<string?> SaveDocumentAsync(DocumentJob job, string path)
    {
        SetStatus("Speichere …", Palette.Dimmed);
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
            SetStatus($"Speichern hat nicht geklappt ({ex.Message}). „PDF speichern unter …“ wählt einen anderen Ort.", Palette.Red);
            return null;
        }
    }

    private async void SaveDocumentAs()
    {
        if (document is not DocumentJob job) return;
        if (!job.AnyTranslated) { SetStatus("Noch keine Seite übersetzt.", Palette.Yellow); return; }
        Language chosen = target.SelectedItem as Language ?? Languages.German;
        string suggested = job.OutputPath(chosen, ".pdf");
        using var dialog = new SaveFileDialog
        {
            Filter = "PDF (*.pdf)|*.pdf", Title = "Übersetzte PDF speichern",
            FileName = Path.GetFileName(suggested), InitialDirectory = Path.GetDirectoryName(suggested),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (await SaveDocumentAsync(job, dialog.FileName) is string saved)
            SetStatus("Gespeichert: " + Path.GetFileName(saved) + (job.Pages.All(p => p.Translated != null) ? "" : " (nicht übersetzte Seiten wie im Original)"),
                Palette.Green);
    }

    // ================================================================ Textdokumente (DOCX, ODT, TXT, Markdown …)

    /// <summary>Textdokument öffnen: links der Text Absatz für Absatz; „Übersetzen“ übersetzt das ganze Dokument.</summary>
    private async void OpenTextDocument(string path)
    {
        SetStatus($"Öffne {Path.GetFileName(path)} …", Palette.Dimmed);
        TextDocument doc;
        try { doc = await Task.Run(() => TextDocument.Open(path)); }
        catch (DocumentException ex) { SetStatus(ex.Message, Palette.Yellow); return; }

        run?.Cancel();
        RunFinished();
        ExitImageMode();
        ExitDocumentMode();
        typingTimer.Stop();
        kanjiFrame.Box.Clear();
        textDocument = doc;
        textDocumentTarget = null;
        hintBar.Visible = false;
        skipAuto = true;
        Input.Text = NormalizeLineBreaks(string.Join("\n\n", doc.Visible.Select(s => s.Plain)));
        Output.Clear();
        UpdateMode();
        int count = doc.Visible.Count();
        SetStatus($"{doc.Name}: {count} Absätze. „Übersetzen“ übersetzt das ganze Dokument und speichert es als " +
                  $"{Path.GetFileName(doc.OutputPath(target.SelectedItem as Language ?? Languages.German))}.", Palette.Dimmed);
    }

    private void ExitTextDocument()
    {
        if (textDocument == null) return;
        textDocument = null;
        textDocumentTarget = null;
        if (Input.TextLength > 0) { skipAuto = true; Input.Clear(); }
        Output.Clear();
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
        Language? src = source.SelectedIndex > 0 ? source.SelectedItem as Language : null;   // automatisch: am Dokument erkennen
        Language chosen = target.SelectedItem as Language ?? Languages.German;
        if (doc.AllDone || textDocumentTarget?.Code != chosen.Code) doc.Reset();
        foreach (TextSegment s in doc.Segments.Where(s => s.State == SegmentState.Failed)) s.State = SegmentState.Open;
        textDocumentTarget = chosen;

        // Rechts: fertige Absätze der Reihe nach, neue werden angehängt
        List<TextSegment> visible = doc.Visible.ToList();
        int shown = 0;
        Output.Clear();
        void ShowDone()
        {
            var sb = new System.Text.StringBuilder();
            while (shown < visible.Count && visible[shown].State != SegmentState.Open)
            {
                if (shown > 0) sb.Append("\n\n");
                sb.Append(visible[shown].PlainResult);
                shown++;
            }
            if (sb.Length > 0) TextFields.Append(Output, sb.ToString());
        }
        ShowDone();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await textTranslator.TranslateAsync(doc, src, chosen, settings,
                _ => { if (active()) ShowDone(); },
                m => { if (active()) SetStatus(m, Palette.Dimmed); },
                cts.Token);
            if (!active()) return;
            int translated = visible.Count(s => s.State == SegmentState.Translated);
            int failed = visible.Count(s => s.State == SegmentState.Failed);
            string done = $"Fertig in {clock.Elapsed.TotalSeconds:0} s · {translated} von {visible.Count} Absätzen übersetzt" +
                          (failed > 0 ? $" · {failed} ohne brauchbare Übersetzung (wie im Original)" : "");
            if (await SaveTextDocumentAsync(doc, doc.OutputPath(chosen)) is not string saved) return;
            SetStatus(done + " · gespeichert: " + Path.GetFileName(saved), failed > 0 ? Palette.Yellow : Palette.Green);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + Errors.Describe(ex), Palette.Red);
        }
        finally
        {
            if (ReferenceEquals(run, cts)) RunFinished();
        }
    }

    /// <summary>Übersetztes Textdokument schreiben; null = fehlgeschlagen (Meldung steht in der Statuszeile).</summary>
    private async Task<string?> SaveTextDocumentAsync(TextDocument doc, string path)
    {
        SetStatus("Speichere …", Palette.Dimmed);
        try
        {
            await Task.Run(() => doc.Save(path));
            return path;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            SetStatus($"Speichern hat nicht geklappt ({ex.Message}). „Speichern unter …“ wählt einen anderen Ort.", Palette.Red);
            return null;
        }
    }

    private async void SaveTextDocumentAs()
    {
        if (textDocument is not TextDocument doc) return;
        if (!doc.AnyTranslated) { SetStatus("Noch nichts übersetzt.", Palette.Yellow); return; }
        string suggested = doc.OutputPath(textDocumentTarget ?? target.SelectedItem as Language ?? Languages.German);
        string ext = doc.OutputExtension;
        using var dialog = new SaveFileDialog
        {
            Filter = $"{ext.TrimStart('.').ToUpperInvariant()} (*{ext})|*{ext}", Title = "Übersetztes Dokument speichern",
            FileName = Path.GetFileName(suggested), InitialDirectory = Path.GetDirectoryName(suggested),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (await SaveTextDocumentAsync(doc, dialog.FileName) is string saved)
            SetStatus("Gespeichert: " + Path.GetFileName(saved) + (doc.AllDone ? "" : " (nicht übersetzte Absätze wie im Original)"), Palette.Green);
    }

    /// <summary>Textansicht im Dokumentmodus: erkannter Text und Übersetzung aller bisher übersetzten Seiten.</summary>
    private void FillDocumentText()
    {
        if (document is not DocumentJob job) return;
        var pages = job.Pages.Where(p => p.Blocks is { Count: > 0 }).ToList();
        string Join(Func<List<TextRegion>, string> text) =>
            string.Join("\n\n", pages.Select(p => $"--- Seite {p.Index + 1} ---\n\n" + text(p.Blocks!)));
        skipAuto = true;
        Input.Text = NormalizeLineBreaks(pages.Count == 0 ? "" : Join(TextRegions.Join));
        Output.Text = NormalizeLineBreaks(pages.Count == 0 ? "Noch keine Seite übersetzt." : Join(TextRegions.JoinTranslations));
    }

    /// <summary>Links: Rahmen um die gefundenen Textstellen (wenn eingeschaltet), umgerechnet auf die angezeigte Größe.</summary>
    private void DrawFrames(Graphics g, int index, Rectangle r)
    {
        if (!settings.ShowRegionFrames || editMode || document?.Pages[index] is not { Blocks: { } blocks, RenderWidth: > 0 } page) return;
        float scale = (float)r.Width / page.RenderWidth;
        float width = Math.Max(1.5f, S(2));
        foreach (TextRegion b in blocks)
        {
            using var pen = new Pen(Color.FromArgb((int)TextRegions.FrameColor(b.State)), width);
            float pad = width;
            g.DrawRectangle(pen, r.X + (float)b.Box.X * scale - pad, r.Y + (float)b.Box.Y * scale - pad,
                (float)b.Box.Width * scale + 2 * pad, (float)b.Box.Height * scale + 2 * pad);
        }
    }

    /// <summary>Rechts: Seiten ohne Übersetzung abgeblendet mit Hinweis; Fehler rot.</summary>
    private void DrawPageState(Graphics g, int index, Rectangle r)
    {
        if (document?.Pages[index] is not DocumentPage page) return;
        string? text = page.State switch
        {
            PageState.Working => page.Translated == null ? "Wird übersetzt …" : null,
            PageState.Failed => "Fehlgeschlagen" + (page.Error != null ? ": " + page.Error : ""),
            _ => page.Translated == null ? "Noch nicht übersetzt" : null,
        };
        if (text == null) return;
        using (var veil = new SolidBrush(Color.FromArgb(150, Palette.Surface))) g.FillRectangle(veil, r);
        Color color = page.State == PageState.Failed ? Palette.Red : Palette.Text;
        var area = Rectangle.Inflate(r, -S(16), -S(16));
        TextRenderer.DrawText(g, text, Ui.BaseFont, area, color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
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
        originalView.Image = null;
        translatedView.Image = null;
        originalView.Layer = translatedView.Layer = null;
        originalImage?.Dispose();
        originalImage = null;
        hintBar.Visible = false;
        UpdateMode();
    }

    // ================================================================ Bearbeiten

    private const string EditHint =
        "Bearbeiten: Rechteck ziehen = eigener Bereich · Klick = wählen · Doppelklick = Text ändern · " +
        "rechts ziehen = verschieben, an den Ecken = Größe · Entf = löschen · Strg+Z = zurück · Esc = fertig";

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
        editButton.Text = on ? "Bearbeiten beenden" : "Bearbeiten";
        if (!on) choice.Select(-1, null);
        originalView.EditMode = translatedView.EditMode = originalPages.EditMode = translatedPages.EditMode = on;
        if (imageMode && originalImage != null && blocks != null) ShowFrames(originalImage, blocks);
        originalPages.Invalidate();
        SetStatus(on ? EditHint : "", Palette.Dimmed);
        Arrange();
    }

    /// <summary>Läuft gerade eine Erkennung oder Übersetzung? Dann wird nicht bearbeitet (Meldung in der Statuszeile).</summary>
    private bool Busy()
    {
        if (!cancelButton.Enabled) return false;
        SetStatus("Bitte warten, bis die laufende Übersetzung fertig ist (oder „Abbrechen“).", Palette.Yellow);
        return true;
    }

    private CancellationTokenSource BeginWork()
    {
        typingTimer.Stop();
        run?.Cancel();
        var cts = new CancellationTokenSource();
        run = cts;
        translateButton.Enabled = allButton.Enabled = false;
        cancelButton.Enabled = true;
        return cts;
    }

    /// <summary>Quellsprache (gewählt oder am Text erkannt) und Zielsprache für eine einzelne Textstelle.</summary>
    private (Language? Source, Language Target) LanguagesFor(string text)
    {
        Language? src = source.SelectedIndex > 0 ? source.SelectedItem as Language : Languages.Detect(text);
        Language chosen = target.SelectedItem as Language ?? Languages.German;
        return (src, Languages.EffectiveTarget(src, chosen, Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage)));
    }

    /// <summary>Selbst aufgezogenen Bereich lesen, statt der überdeckten Textstellen einsetzen und übersetzen.</summary>
    private async void AddRegion(int pageIndex, OcrBox box)
    {
        if (Busy()) return;
        RegionHistory.Snapshot before = RegionHistory.Capture(BlocksOf(pageIndex));
        var cts = BeginWork();
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested;
        void Status(string m) { if (active()) SetStatus(m, Palette.Dimmed); }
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
                Language? src = source.SelectedIndex > 0 ? source.SelectedItem as Language : null;
                Language chosen = target.SelectedItem as Language ?? Languages.German;
                region = await documentTranslator.AddRegionAsync(job, page, box, src, chosen, settings, Status, cts.Token);
                if (!ReferenceEquals(document, job)) return;
                if (region != null && page.Blocks != null) history.Commit(pageIndex, page.Blocks, before);
                originalPages.InvalidatePage(pageIndex);
                translatedPages.InvalidatePage(pageIndex);
            }
            else if (imageMode && originalImage != null)
            {
                byte[] png = Images.ToPng(originalImage);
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
            if (region == null) { SetStatus("In diesem Bereich wurde kein Text gefunden.", Palette.Yellow); return; }
            choice.Select(pageIndex, region);
            SetStatus(region.State == RegionState.Translated
                ? "Bereich übersetzt. Doppelklick darauf, um den Text zu korrigieren."
                : "Bereich gelesen, aber nicht übersetzt (schon in der Zielsprache oder ohne Buchstaben). Doppelklick zum Bearbeiten.",
                region.State == RegionState.Translated ? Palette.Green : Palette.Yellow);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + TextRecognizer.Describe(ex), Palette.Red);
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
        SetStatus("Bereich gelöscht – dort steht wieder das Original.", Palette.Dimmed);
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
        using var dialog = new RegionDialog(region, unitsPerPixel, unit, Icon, (text, ct) =>
        {
            (Language? src, Language effective) = LanguagesFor(text);
            return blockTranslator.TranslateTextAsync(text, src, effective, settings, _ => { }, ct);
        });
        dialog.ShowDialog(this);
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
        region.FontSize = dialog.FontSize;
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
                    m => { if (ReferenceEquals(run, cts)) SetStatus(m, Palette.Dimmed); }, cts.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                AppLog.Error(ex);
                if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + Errors.Describe(ex), Palette.Red);
                return;
            }
            finally
            {
                if (ReferenceEquals(run, cts)) RunFinished();
            }
        }
        await RerenderAsync(pageIndex);
        SetStatus("Textstelle geändert.", Palette.Green);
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
            SetStatus(redo ? "Nichts wiederherzustellen." : "Nichts rückgängig zu machen.", Palette.Dimmed);
            return;
        }
        choice.Select(-1, null);
        if (documentMode) originalPages.RevealPage(page);
        _ = RerenderAsync(page);
        SetStatus(redo ? "Wiederhergestellt (Strg+Z nimmt es wieder zurück)." : "Rückgängig gemacht (Strg+Y stellt es wieder her).", Palette.Dimmed);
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
        catch (Exception ex) { AppLog.Error(ex); SetStatus("Fehler beim Zeichnen: " + Errors.Describe(ex), Palette.Red); }
    }

    /// <summary>Bildmodus: Übersetzung neu ins Bild schreiben (nach dem Übersetzen und nach jeder Änderung).</summary>
    private void RenderImage()
    {
        if (originalImage == null || blocks == null) return;
        var chars = new List<LayerChar>();
        translatedView.Image = ImageRenderer.Render(originalImage, blocks, chars);
        translatedView.Layer = new TextLayer(chars);
        originalView.Layer = TextLayers.Original(blocks);
        ShowFrames(originalImage, blocks);
        string recognized = NormalizeLineBreaks(TextRegions.Join(blocks));
        if (Input.Text != recognized) { skipAuto = true; Input.Text = recognized; }
        Output.Text = NormalizeLineBreaks(TextRegions.JoinTranslations(blocks));
    }

    /// <summary>Sichtbarkeit nach Modus: Textfelder oder Bilder, Knöpfe des Bildmodus.</summary>
    private void UpdateMode()
    {
        bool images = (imageMode || documentMode) && !imageText;
        left.Visible = right.Visible = !images;
        originalView.Visible = translatedView.Visible = images && imageMode;
        originalPages.Visible = translatedPages.Visible = images && documentMode;
        viewButton.Visible = saveButton.Visible = imageMode || documentMode;
        editButton.Visible = images;
        allButton.Visible = documentMode;
        viewButton.Text = imageText ? (documentMode ? "Seiten anzeigen" : "Bild anzeigen") : "Text anzeigen";
        translateButton.Text = documentMode ? "Seite übersetzen" : "Übersetzen";
        saveButton.Text = documentMode ? "PDF speichern unter …" : textDocument != null ? "Speichern unter …" : "Bild speichern";
        if (textDocument != null) { saveButton.Visible = true; translateButton.Text = "Dokument übersetzen"; }
        swapButton.Enabled = !imageMode && !documentMode && textDocument == null;
        Input.ReadOnly = imageMode || documentMode || textDocument != null;
        Input.BackColor = Palette.Surface;   // ReadOnly würde sonst den grauen Systemhintergrund nehmen
        if (imageMode || documentMode || textDocument != null) ShowKanji(false);
        Arrange();
    }

    private void SaveImage()
    {
        if (translatedView.Image is not Image image) return;
        using var dialog = new SaveFileDialog
        {
            Filter = "PNG-Bild (*.png)|*.png", FileName = "Übersetzung.png", Title = "Übersetztes Bild speichern",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            image.Save(dialog.FileName, System.Drawing.Imaging.ImageFormat.Png);
            SetStatus("Bild gespeichert.", Palette.Green);
        }
        catch (Exception ex) { AppLog.Error(ex); SetStatus("Speichern hat nicht geklappt: " + ex.Message, Palette.Red); }
    }

    /// <summary>Bild aus der Zwischenablage, wenn sie keinen Text enthält (Text hat Vorrang, z. B. bei Excel-Zellen).</summary>
    public static byte[]? ClipboardImage()
    {
        try
        {
            if (Clipboard.ContainsText()) return null;
            if (Images.FromData(Clipboard.GetDataObject()) is byte[] png) return png;
            if (!Clipboard.ContainsImage()) return null;
            using Image? image = Clipboard.GetImage();   // letzter Versuch (andere Bildformate der Zwischenablage)
            return image == null ? null : Images.ToPng(image);
        }
        catch { return null; }
    }

    /// <summary>Fertige Übersetzung aus dem Popup übernehmen, ohne neu zu übersetzen.</summary>
    public void ApplyResult(string original, string translation, string kanji)
    {
        run?.Cancel();
        ExitImageMode();
        ExitDocumentMode();
        RunFinished();
        skipAuto = true;
        Input.Text = NormalizeLineBreaks(original);
        Output.Text = NormalizeLineBreaks(translation);
        kanjiFrame.Box.Text = NormalizeLineBreaks(kanji);
        ShowKanji(kanji.Length > 0);
        SetStatus("Aus dem Popup übernommen.", Palette.Dimmed);
    }

    // ================================================================ Übersetzen

    private void OnInputChanged()
    {
        detected = Languages.Detect(Input.Text);
        detectedLabel.Text = source.SelectedIndex == 0 && Input.TextLength > 0
            ? (detected != null ? "erkannt: " + detected.Name : "Sprache unklar – das Modell bestimmt sie")
            : "";
        typingTimer.Stop();
        if (skipAuto) { skipAuto = false; return; }
        if (Input.TextLength == 0)
        {
            run?.Cancel();
            RunFinished();
            Output.Clear();
            kanjiFrame.Box.Clear();
            SetStatus("", Palette.Dimmed);
            return;
        }
        if (settings.TranslateWhileTyping) typingTimer.Start();
    }

    /// <summary>Nach Wechsel von Quelle/Ziel: neu übersetzen, wenn schon Text da ist.</summary>
    private void Restart()
    {
        if (textDocument != null) return;   // ganzes Dokument nur auf Knopfdruck neu übersetzen
        OnInputChanged();
        if (Input.TextLength > 0) Start();
    }

    private Language? CurrentSource() => source.SelectedIndex > 0 ? source.SelectedItem as Language : detected;

    private async void Start()
    {
        if (documentMode) { TranslatePages(all: false); return; }
        if (imageMode) { StartImage(); return; }
        if (textDocument != null) { TranslateTextDocument(); return; }
        typingTimer.Stop();
        skipAuto = false;
        run?.Cancel();
        string text = Input.Text;
        Output.Clear();
        kanjiFrame.Box.Clear();
        if (string.IsNullOrWhiteSpace(text)) { ShowKanji(false); RunFinished(); return; }

        var cts = new CancellationTokenSource();
        run = cts;
        Language? src = CurrentSource();
        Language chosen = target.SelectedItem as Language ?? Languages.German;
        Language effective = Languages.EffectiveTarget(src, chosen, Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage));
        string prefix = effective != chosen ? $"Schon {src!.Name} → {effective.Display}. " : "";
        ShowKanji(effective.Code == Languages.RomajiCode && src?.Code != "ja");
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested;

        translateButton.Enabled = false;
        cancelButton.Enabled = true;
        SetStatus(prefix + "Übersetze …", Palette.Dimmed);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            double? tokS = await translator.TranslateAsync(new TranslationJob(text, src, effective, settings.Model, settings.Format),
                s => { if (active()) TextFields.Append(Output, s); },
                s => { if (active()) TextFields.Append(kanjiFrame.Box, s); },
                m => { if (active()) SetStatus(prefix + m, Palette.Dimmed); },
                cts.Token);
            if (active())
                SetStatus(prefix + $"Fertig in {clock.Elapsed.TotalSeconds:0.0} s" + (tokS is double t ? $" · {t:0} Token/s" : ""), Palette.Dimmed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus("Fehler: " + Errors.Describe(ex), Palette.Red);
        }
        finally
        {
            if (ReferenceEquals(run, cts)) RunFinished();
        }
    }

    private void RunFinished()
    {
        translateButton.Enabled = true;
        allButton.Enabled = true;
        cancelButton.Enabled = false;
    }

    /// <summary>Quelle ↔ Ziel tauschen, die Übersetzung wird zum neuen Eingabetext (und zurückübersetzt).</summary>
    private void Swap()
    {
        Language? src = CurrentSource();
        Language chosen = target.SelectedItem as Language ?? Languages.German;
        Language? newTarget = src == null ? null : Languages.Targets.FirstOrDefault(s => s.Code == src.Code);
        if (newTarget == null)
        {
            SetStatus(src == null ? "Quellsprache unklar – bitte links wählen." : $"{src.Name} ist keine Zielsprache.", Palette.Yellow);
            return;
        }
        string newText = Output.Text;
        filling = true;
        // Neue Quelle ist die Sprache, in die wirklich übersetzt wurde (bei Text schon in der Zielsprache die Zweitsprache).
        // „Automatisch erkennen“ bleibt eingestellt, die Erkennung findet die Sprache des neuen Textes selbst.
        Language translatedTo = Languages.EffectiveTarget(src, chosen, Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage));
        if (source.SelectedIndex > 0)
            source.SelectedItem = translatedTo.Code == Languages.RomajiCode ? source.Items[0] : (object?)Languages.Source(translatedTo.Code) ?? source.Items[0];
        target.SelectedItem = newTarget;
        settings.SetTarget(newTarget.Code);
        filling = false;
        if (newText.Length > 0) { skipAuto = true; Input.Text = newText; }
        Restart();
    }

    private void ShowModel() => modelLabel.Text = "Modell: " + ModelList.DisplayName(settings.Model);

    private void SetStatus(string text, Color color)
    {
        status.Text = text;
        status.ForeColor = color;
    }

    private static string NormalizeLineBreaks(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");
}
