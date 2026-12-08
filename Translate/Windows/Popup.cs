namespace Local_KI_Translate;

/// <summary>
/// Kleines Übersetzungsfenster am Mauszeiger: Eingangssprache (automatisch erkannt oder von Hand gewählt, gilt bis zum
/// Schließen) → Zielsprache (Auswahl wird gespeichert), Übersetzung live, Knöpfe Kopieren / Ersetzen / Im Fenster öffnen /
/// Nächste Markierung (der nächste mit der Maus markierte Text wird übernommen, das Popup bleibt stehen) / Live (jeder
/// markierte Text, bis Live ausgeschaltet oder das Popup geschlossen wird). Bleibt offen,
/// bis es mit ✕ oder Esc geschlossen wird (auch wenn man woanders weiterarbeitet); verschieben durch Ziehen am freien Rand.
/// Für einen Bildschirmausschnitt erkennt es zuerst den Text im Bild (dann ohne „Ersetzen“).
/// </summary>
/// <summary>Worauf das Popup wartet: nichts, die nächste Markierung oder jede Markierung („Live“).</summary>
internal enum SelectionWatch { Off, Once, Live }

internal sealed class Popup : Form
{
    private readonly Settings settings;
    private readonly Translator translator;
    private readonly TextRecognizer recognizer;
    private readonly Action<string, string, string> openInWindow;

    private readonly Label arrow, status;
    private readonly ComboBox source, target;
    private readonly AutoSource auto = new();
    private readonly Button closeButton, copyButton, replaceButton, openButton, nextButton, liveButton;
    private readonly TextFrame output, kanji;
    private readonly Label kanjiTitle;

    private CancellationTokenSource? run;
    private string original = "";
    private IntPtr sourceWindow;
    private bool kanjiVisible, filling, canReplace = true;
    private SelectionWatch watch;

    /// <summary>„Nächste Markierung“ / „Live“ geändert: der Tray schaltet das Warten auf Markierungen.</summary>
    public event Action<SelectionWatch>? WatchChanged;

    /// <summary>Erster Eintrag der Eingangssprache: automatisch, mit der erkannten Sprache in Klammern.</summary>
    private sealed class AutoSource
    {
        public string Text { get; set; } = "Automatisch";
        public override string ToString() => Text;
    }

    public Popup(Settings settings, LlmClient llm, TextRecognizer recognizer, Action<string, string, string> openInWindow)
    {
        this.settings = settings;
        this.recognizer = recognizer;
        this.openInWindow = openInWindow;
        translator = new Translator(llm);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Palette.Background;
        ForeColor = Palette.Text;
        Font = Ui.BaseFont;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        DoubleBuffered = true;
        Padding = new Padding(1);

        source = Ui.NewCombo(new object[] { auto }.Concat(Languages.Sources).ToArray());
        arrow = Ui.RowLabel("→", Palette.Dimmed, ContentAlignment.MiddleCenter);
        target = Ui.NewCombo(Languages.Targets.Cast<object>().ToArray());
        closeButton = Ui.NewButton("✕");
        closeButton.FlatAppearance.BorderSize = 0;
        closeButton.BackColor = Palette.Background;
        output = new TextFrame(true);
        kanjiTitle = Ui.RowLabel("Japanisch (Kanji)", Palette.Dimmed);
        kanji = new TextFrame(true);
        copyButton = Ui.NewButton("Kopieren", primary: true);
        replaceButton = Ui.NewButton("Ersetzen");
        openButton = Ui.NewButton("Im Fenster öffnen");
        nextButton = Ui.NewButton("Nächste Markierung");
        liveButton = Ui.NewButton("Live");
        status = Ui.RowLabel("", Palette.Dimmed);

        Controls.AddRange(new Control[] { source, arrow, target, closeButton, output, kanjiTitle, kanji, copyButton, replaceButton, openButton, nextButton, liveButton, status });

        closeButton.Click += (_, _) => HidePopup();
        copyButton.Click += (_, _) =>
        {
            if (output.Box.TextLength == 0) return;
            try { Clipboard.SetText(output.Box.Text); SetStatus("Kopiert.", Palette.Green); }
            catch { SetStatus("Kopieren hat nicht geklappt.", Palette.Red); }
        };
        replaceButton.Click += async (_, _) => await ReplaceAsync();
        openButton.Click += (_, _) =>
        {
            run?.Cancel();
            openInWindow(original, output.Box.Text, kanjiVisible ? kanji.Box.Text : "");
            HidePopup();
        };
        nextButton.Click += (_, _) =>
        {
            SetWatch(watch == SelectionWatch.Once ? SelectionWatch.Off : SelectionWatch.Once);
            SetStatus(watch == SelectionWatch.Once ? "Jetzt Text markieren (ziehen oder Doppelklick) – noch mal klicken bricht ab." : "",
                Palette.Dimmed);
        };
        liveButton.Click += (_, _) =>
        {
            SetWatch(watch == SelectionWatch.Live ? SelectionWatch.Off : SelectionWatch.Live);
            SetStatus(watch == SelectionWatch.Live ? "Live: jeder markierte Text wird sofort übersetzt – „Live“ noch mal klicken beendet." : "",
                Palette.Dimmed);
        };
        source.SelectedIndexChanged += (_, _) => { if (!filling) Start(); };   // falsch erkannt: von Hand wählen, neu übersetzen
        VisibleChanged += (_, _) => { if (!Visible) SetWatch(SelectionWatch.Off); };   // Schließen beendet auch Live
        target.SelectedIndexChanged += (_, _) =>
        {
            if (filling || target.SelectedItem is not Language t) return;
            settings.SetTarget(t.Code);
            Start();
        };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; HidePopup(); }
            else if (e.Control && e.KeyCode == Keys.C && !output.Box.Focused && !kanji.Box.Focused) { e.SuppressKeyPress = true; copyButton.PerformClick(); }
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ClassStyle |= 0x20000;   // CS_DROPSHADOW
            return cp;
        }
    }

    /// <summary>Freie Flächen des Fensters wirken wie eine Titelleiste: daran lässt sich das Popup verschieben.</summary>
    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x84, HTCLIENT = 1, HTCAPTION = 2;
        base.WndProc(ref m);
        if (m.Msg == WM_NCHITTEST && (int)m.Result == HTCLIENT) m.Result = HTCAPTION;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Dwm.TitleBar(Handle);
        Skin.Apply(this);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Dwm.DrawsPopupBorder) return;   // runde Ecken und Rahmen kommen von Windows
        using var pen = new Pen(Palette.Accent);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    private int S(int px) => Ui.S(this, px);

    /// <summary>Popup am Punkt zeigen und den Text übersetzen.</summary>
    public void ShowAt(Point point, string text, IntPtr window)
    {
        if (!Visible) ResetSource();
        if (watch == SelectionWatch.Once) SetWatch(SelectionWatch.Off);   // Live läuft weiter
        original = text;
        sourceWindow = window;
        Open(new Rectangle(point, Size.Empty), S(12), S(18), canReplaceText: true);
        Start();
    }

    /// <summary>Popup unter dem Bildschirmausschnitt zeigen, den Text im Bild (PNG) erkennen und übersetzen.</summary>
    public async void ShowImageAt(Rectangle area, byte[] png)
    {
        if (!Visible) ResetSource();
        if (watch == SelectionWatch.Once) SetWatch(SelectionWatch.Off);   // Live läuft weiter
        run?.Cancel();
        original = "";
        sourceWindow = IntPtr.Zero;
        output.Box.Clear();
        kanji.Box.Clear();
        ShowKanji(false);
        Open(area, 0, S(8), canReplaceText: false);

        var cts = new CancellationTokenSource();
        run = cts;
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested;
        SetStatus("Erkenne Text …", Palette.Dimmed);
        try
        {
            string text = await recognizer.RecognizeTextAsync(png, settings.SnipOcr, settings.ForPopup(), m => { if (active()) SetStatus(m, Palette.Dimmed); }, cts.Token);
            if (!active()) return;
            if (text.Trim().Length == 0)
            {
                output.Box.Text = recognizer.NothingFound(settings.SnipOcr);
                SetStatus("", Palette.Dimmed);
                return;
            }
            original = text;
            Start();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (!ReferenceEquals(run, cts)) return;
            output.Box.Text = TextRecognizer.Describe(ex);
            SetStatus("Texterkennung fehlgeschlagen.", Palette.Red);
        }
    }

    /// <summary>Zielsprache setzen, unter (sonst über) dem Bereich platzieren und anzeigen.</summary>
    private void Open(Rectangle anchor, int dx, int dy, bool canReplaceText)
    {
        canReplace = canReplaceText;
        replaceButton.Visible = canReplaceText;
        filling = true;
        target.SelectedItem = Languages.Target(settings.TargetLanguage);
        filling = false;

        Size = new Size(Math.Max(S(500), MinimumWidth()), S(320));
        Rectangle work = Screen.FromRectangle(anchor).WorkingArea;
        int x = Math.Clamp(anchor.Left + dx, work.Left + S(8), Math.Max(work.Left + S(8), work.Right - Width - S(8)));
        int y = anchor.Bottom + dy;
        if (y + Height > work.Bottom - S(8)) y = anchor.Top - Height - dy;
        if (y < work.Top + S(8)) y = Math.Max(work.Top + S(8), work.Bottom - Height - S(8));   // passt weder darunter noch darüber
        Location = new Point(x, y);
        Show();
        Activate();
        Native.SetForegroundWindow(Handle);
    }

    /// <summary>Kurze Meldung im Popup (z. B. „Kein markierter Text gefunden“).</summary>
    public void ShowMessage(Point point, string text)
    {
        if (!Visible) ResetSource();
        if (watch == SelectionWatch.Once) SetWatch(SelectionWatch.Off);   // Live läuft weiter
        run?.Cancel();
        original = "";
        sourceWindow = IntPtr.Zero;
        output.Box.Text = text;
        ShowKanji(false);
        SetStatus("", Palette.Dimmed);
        Size = new Size(Math.Max(S(420), MinimumWidth()), S(190));
        Rectangle area = Screen.FromPoint(point).WorkingArea;
        Location = new Point(Math.Clamp(point.X + S(12), area.Left, area.Right - Width), Math.Clamp(point.Y + S(18), area.Top, area.Bottom - Height));
        Show();
        Activate();
    }

    /// <summary>
    /// „Nächste Markierung“ / „Live“: der markierte Text aus <paramref name="window"/> ersetzt den bisherigen. Das Popup bleibt, wo es
    /// ist, und nimmt dem Programm den Fokus nicht weg.
    /// </summary>
    public void TakeSelection(string text, IntPtr window)
    {
        if (watch == SelectionWatch.Once) SetWatch(SelectionWatch.Off);   // Live läuft weiter
        original = text;
        sourceWindow = window;
        canReplace = true;
        replaceButton.Visible = true;
        if (Width < MinimumWidth()) Width = MinimumWidth();
        Arrange();
        Start();
    }

    /// <summary>Markierung hat keinen Text geliefert: Hinweis zeigen und weiter warten (bisherige Übersetzung bleibt stehen).</summary>
    public void SelectionFailed(string hint)
    {
        if (!Visible) return;
        if (watch == SelectionWatch.Off) SetWatch(SelectionWatch.Once);
        else Rearm();
        SetStatus(hint + (watch == SelectionWatch.Live ? " Live läuft weiter." : " Bitte noch einmal markieren."), Palette.Yellow);
    }

    /// <summary>Warten erneut einschalten (bei „Nächste Markierung“ hat sich der Hook nach der Markierung schon abgeschaltet).</summary>
    public void Rearm()
    {
        if (watch != SelectionWatch.Off) WatchChanged?.Invoke(watch);
    }

    /// <summary>Warten auf Markierungen umschalten; der Knopf der gewählten Art ist solange hervorgehoben.</summary>
    private void SetWatch(SelectionWatch mode)
    {
        if (watch == mode) return;
        watch = mode;
        Highlight(nextButton, mode == SelectionWatch.Once);
        Highlight(liveButton, mode == SelectionWatch.Live);
        WatchChanged?.Invoke(mode);
    }

    private static void Highlight(Button b, bool on)
    {
        b.BackColor = on ? Palette.AccentDark : Palette.Surface;
        b.FlatAppearance.BorderColor = on ? Palette.Accent : Palette.Border;
        b.FlatAppearance.MouseOverBackColor = on ? Palette.AccentHover : Palette.Border;
    }

    /// <summary>Eingangssprache wieder automatisch (beim Öffnen eines geschlossenen Popups).</summary>
    private void ResetSource()
    {
        filling = true;
        source.SelectedIndex = 0;
        filling = false;
    }

    /// <summary>Sichtbare Knöpfe der unteren Reihe.</summary>
    private Button[] BottomButtons() =>
        canReplace ? new[] { copyButton, replaceButton, openButton, nextButton, liveButton } : new[] { copyButton, openButton, nextButton, liveButton };

    /// <summary>Breite, die die Knopfreihe samt Rändern braucht.</summary>
    private int MinimumWidth() => BottomButtons().Sum(Ui.ButtonWidth) + (BottomButtons().Length - 1) * S(8) + 2 * S(12);

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        Arrange();
    }

    private void Arrange()
    {
        if (status == null) return;
        int r = S(12), g = S(8), h = Ui.RowHeight(this), w = ClientSize.Width, height = ClientSize.Height;
        int sb = h;
        closeButton.SetBounds(w - r - sb, r, sb, h);
        // Eingangssprache → Zielsprache, ganz rechts ✕
        int cw = Math.Max(S(120), Math.Min(S(210), (closeButton.Left - g - r - S(24)) / 2));
        source.SetBounds(r, r, cw, h);
        arrow.SetBounds(source.Right, r, S(24), h);
        target.SetBounds(arrow.Right, r, cw, h);

        int yBottom = height - r - h, x = r;
        foreach (Button b in BottomButtons())
        {
            b.SetBounds(x, yBottom, Ui.ButtonWidth(b), h);
            x = b.Right + g;
        }
        // Statuszeile über den Knöpfen (in der Knopfreihe ist kein Platz mehr)
        int sh = S(24);
        status.SetBounds(r, yBottom - S(4) - sh, w - 2 * r, sh);

        int y2 = r + h + g, fh = Math.Max(S(40), status.Top - S(4) - y2);
        if (kanjiVisible)
        {
            int kh = Math.Min(S(70), fh / 3), th = S(22);
            output.SetBounds(r, y2, w - 2 * r, fh - kh - th);
            kanjiTitle.SetBounds(r, output.Bottom, w - 2 * r, th);
            kanji.SetBounds(r, kanjiTitle.Bottom, w - 2 * r, kh);
        }
        else output.SetBounds(r, y2, w - 2 * r, fh);
    }

    private void ShowKanji(bool on)
    {
        kanjiVisible = on;
        kanjiTitle.Visible = kanji.Visible = on;
        Arrange();
    }

    private async void Start()
    {
        run?.Cancel();
        output.Box.Clear();
        kanji.Box.Clear();
        if (original.Trim().Length == 0) return;
        var cts = new CancellationTokenSource();
        run = cts;
        bool active() => ReferenceEquals(run, cts) && !cts.IsCancellationRequested;

        // Eingangssprache: von Hand gewählt (gilt bis zum Schließen), sonst am Text erkannt
        Language? detected = Languages.Detect(original);
        auto.Text = detected != null ? $"Automatisch ({detected.Name})" : "Automatisch";
        source.Invalidate();
        Language? src = source.SelectedIndex > 0 ? source.SelectedItem as Language : detected;
        Language chosen = Languages.Target(settings.TargetLanguage);
        Language effective = Languages.EffectiveTarget(src, chosen, Languages.Target(settings.PrimaryLanguage), Languages.Target(settings.SecondaryLanguage));
        string note = effective != chosen ? $"Schon {src!.Name} → {effective.Display}. " : "";
        ShowKanji(effective.Code == Languages.RomajiCode && src?.Code != "ja");
        SetStatus(note + "Übersetze …", Palette.Dimmed);
        try
        {
            await translator.TranslateAsync(new TranslationJob(original, src, effective, settings.ForPopup().Model, settings.Format),
                s => { if (active()) TextFields.Append(output.Box, s); },
                s => { if (active()) TextFields.Append(kanji.Box, s); },
                m => { if (active()) SetStatus(note + m, Palette.Dimmed); },
                cts.Token);
            if (active()) SetStatus(note.Trim(), Palette.Dimmed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (ReferenceEquals(run, cts)) SetStatus(Errors.Describe(ex), Palette.Red);
        }
    }

    private async Task ReplaceAsync()
    {
        string text = output.Box.Text;
        if (text.Length == 0 || sourceWindow == IntPtr.Zero) return;
        run?.Cancel();
        Hide();
        bool ok = await Selection.PasteAsync(sourceWindow, text);
        if (!ok)
        {
            Show();
            SetStatus("Einfügen hat nicht geklappt.", Palette.Red);
        }
    }

    private void HidePopup()
    {
        run?.Cancel();
        Hide();   // beendet auch das Warten auf Markierungen samt Live (VisibleChanged)
    }

    private void SetStatus(string text, Color color)
    {
        status.Text = text;
        status.ForeColor = color;
    }
}
