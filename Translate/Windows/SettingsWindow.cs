namespace Local_AI_Translate;

/// <summary>
/// Einstellungen als eigenes Fenster (nicht modal, mit Taskleisten-Eintrag). Oben eine Reiterleiste (wie im Manager-Fenster
/// „Bilder &amp; Rezepte“), darunter je Reiter eine zweispaltige Tabelle: links Beschriftungen, rechts Eingaben – alles
/// senkrecht mittig je Zeile, Hinweise brechen um statt hinauszuragen. Ein „Speichern“ unten gilt für alle Reiter.
/// </summary>
internal sealed class SettingsWindow : Form
{
    private static readonly string[] TabNames = { Lang.T("settings.tab.connection"), Lang.T("settings.tab.model"), Lang.T("settings.tab.providers"), Lang.T("settings.tab.selection"), Lang.T("settings.tab.ocr"), Lang.T("settings.tab.documents"), Lang.T("settings.tab.general") };

    /// <summary>Erster Eintrag der Bildmodell-Auswahl: kein festes Modell.</summary>
    private static readonly string AutoVisionModel = Lang.T("settings.visionModel.auto");

    private readonly Settings settings;
    private readonly LlmClient llm;
    private readonly ISystemOcr systemOcr;
    private TableLayoutPanel table = null!;   // Tabelle der Seite, die gerade aufgebaut wird
    private readonly List<TableLayoutPanel> tables = new();
    private readonly List<Panel> pages = new();
    private readonly List<Button> tabs = new();
    private int activeTab;
    private readonly Panel content, bar;
    private readonly List<Label> hints = new();
    private readonly int h;

    private readonly TextBox server, key;
    private readonly NumberBox port, ccTime;
    private static readonly string SameAsMain = Lang.T("settings.sameAsMain");
    private readonly ComboBox popupModel, popupOcrModel;
    private readonly ComboBox model, format, primary, secondary, clickModifier, clickButton, theme, shape, language, snipMethod, imageMethod, ocrLanguage, ocrModel, snipLanguage;
    private readonly CheckBox ccEnabled, hotkeyEnabled, clickEnabled, joinLines, translateWhileTyping, autostart, showKey, snipEnabled, showFrames,
        documentText, explorerMenu;
    private readonly HotkeyBox hotkey, snipHotkey;
    private readonly AccentPicker accent;
    private readonly TextBox exclusions;
    private readonly Label connection, formatHint, status;
    private readonly ListBox providerList;
    private readonly Button addProvider, editProvider, removeProvider;
    private readonly Icon icon;
    private readonly Button saveButton, closeButton;

    public SettingsWindow(Settings settings, LlmClient llm, ISystemOcr systemOcr, Icon icon)
    {
        this.settings = settings;
        this.llm = llm;
        this.systemOcr = systemOcr;
        this.icon = icon;
        Text = AppInfo.Versioned("Local AI Translate – " + Lang.T("settings.title"));
        Icon = icon;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        BackColor = Palette.Background;
        ForeColor = Palette.Text;
        Font = Ui.BaseFont;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        MinimumSize = new Size(S(680), S(420));
        Size = new Size(S(760), S(560));
        HandleCreated += (_, _) => Dwm.TitleBar(Handle);
        Load += (_, _) => Skin.Apply(this);   // Form (Rund/Eckig) für alle Bedienelemente

        // Steuerelemente
        model = Ui.NewCombo();
        h = Ui.RowHeight(this);   // einheitliche Zeilenhöhe für Knöpfe, Auswahlfelder und Beschriftungen
        model.DropDownStyle = ComboBoxStyle.DropDown;
        server = Ui.NewInput(Lang.T("settings.server.placeholder"));
        port = Ui.NewNumber(1, 65535, 9292);
        server.TextChanged += (_, _) => UpdatePortField();
        key = Ui.NewInput(Lang.T("settings.key.placeholder"));
        key.UseSystemPasswordChar = true;
        showKey = Ui.NewCheckBox(Lang.T("settings.key.show"));
        var testButton = Ui.NewButton(Lang.T("settings.testConnection"));
        connection = Ui.RowLabel("", Palette.Dimmed);
        var reloadButton = Ui.NewButton(Lang.T("settings.reloadList"));
        format = Ui.NewCombo(Lang.T("settings.format.auto"), "TranslateGemma", Lang.T("settings.format.chat"));
        formatHint = Ui.RowLabel("", Palette.Dimmed);
        primary = Ui.NewCombo(Languages.Targets.Cast<object>().ToArray());
        secondary = Ui.NewCombo(Languages.Targets.Cast<object>().ToArray());

        ccEnabled = Ui.NewCheckBox(Lang.T("settings.ccc"));
        ccTime = Ui.NewNumber(200, 1500, 400);
        ccTime.Increment = 50;
        hotkeyEnabled = Ui.NewCheckBox(Lang.T("settings.hotkey"));
        hotkey = new HotkeyBox();
        clickEnabled = Ui.NewCheckBox(Lang.T("settings.keyClick"));
        clickModifier = Ui.NewCombo("Alt", Lang.T("key.ctrl"), Lang.T("key.shift"));
        clickButton = Ui.NewCombo(Lang.T("settings.rightClick"), Lang.T("settings.middleClick"));
        language = Ui.NewCombo(Lang.Choices.Select(c => c.Text).ToArray());   // Reihenfolge wie Lang.Choices
        theme = Ui.NewCombo(Lang.T("settings.theme.system"), Lang.T("settings.theme.light"), Lang.T("settings.theme.dark"));   // Reihenfolge wie AppTheme
        shape = Ui.NewCombo(Lang.T("settings.shape.round"), Lang.T("settings.shape.square"));   // Reihenfolge wie AppShape
        accent = new AccentPicker();
        snipEnabled = Ui.NewCheckBox(Lang.T("settings.hotkey"));
        snipHotkey = new HotkeyBox();
        // Reihenfolge wie OcrMethod
        snipMethod = Ui.NewCombo(Lang.T("settings.ocr.system", systemOcr.Name), Lang.T("settings.ocr.hybrid", systemOcr.Name), Lang.T("settings.ocr.visionWhole"));
        imageMethod = Ui.NewCombo(Lang.T("settings.ocr.system", systemOcr.Name), Lang.T("settings.ocr.hybrid", systemOcr.Name), Lang.T("settings.ocr.visionLayout"));
        ocrLanguage = Ui.NewCombo();
        ocrLanguage.Items.Add(new OcrLanguage("", Lang.T("settings.ocrLanguage.auto")));
        ocrLanguage.Items.AddRange(systemOcr.Languages.Cast<object>().ToArray());
        snipLanguage = Ui.NewCombo();
        snipLanguage.Items.AddRange(ocrLanguage.Items.Cast<object>().ToArray());
        ocrModel = Ui.NewCombo();
        ocrModel.DropDownStyle = ComboBoxStyle.DropDown;
        popupModel = Ui.NewCombo();
        popupModel.DropDownStyle = ComboBoxStyle.DropDown;
        popupOcrModel = Ui.NewCombo();
        popupOcrModel.DropDownStyle = ComboBoxStyle.DropDown;
        exclusions = Ui.NewInput(Lang.T("settings.exclusions.placeholder"));
        showFrames = Ui.NewCheckBox(Lang.T("settings.showFrames"));
        joinLines = Ui.NewCheckBox(Lang.T("settings.joinLines"));
        translateWhileTyping = Ui.NewCheckBox(Lang.T("settings.translateWhileTyping"));
        autostart = Ui.NewCheckBox(Lang.T("settings.autostart"));
        documentText = Ui.NewCheckBox(Lang.T("settings.documentText"));
        explorerMenu = Ui.NewCheckBox(Lang.T("settings.explorerMenu"));

        foreach (Control c in new Control[] { server, port, key, model, format, primary, secondary, ccTime, hotkey, clickModifier, clickButton, exclusions, theme, shape, snipHotkey, snipMethod, imageMethod, ocrLanguage, snipLanguage, ocrModel, popupModel, popupOcrModel })
            c.Margin = new Padding(0, S(3), S(8), S(3));
        server.Width = S(220);
        port.Width = S(90);
        key.Width = S(320);
        model.Width = S(330);
        format.Width = S(320);
        primary.Width = secondary.Width = S(200);
        ccTime.Width = S(90);
        hotkey.Width = S(240);
        clickModifier.Width = S(120);
        clickButton.Width = S(150);
        theme.Width = shape.Width = S(200);
        snipHotkey.Width = S(240);
        snipMethod.Width = imageMethod.Width = S(330);
        ocrLanguage.Width = snipLanguage.Width = S(330);
        ocrModel.Width = popupModel.Width = popupOcrModel.Width = S(330);
        exclusions.Width = S(380);
        providerList = new ListBox
        {
            BackColor = Palette.Surface, ForeColor = Palette.Text, BorderStyle = BorderStyle.FixedSingle, IntegralHeight = false,
            Width = S(560), Height = S(150), Font = Ui.BaseFont,
        };
        addProvider = Ui.NewButton(Lang.T("common.addEllipsis"));
        editProvider = Ui.NewButton(Lang.T("common.editEllipsis"));
        removeProvider = Ui.NewButton(Lang.T("common.remove"));
        foreach (Button b in new[] { testButton, reloadButton })
        {
            b.Size = new Size(Ui.ButtonWidth(b), h);
            b.Margin = new Padding(0, S(3), S(8), S(3));
        }

        // Seiten (eine je Reiter) im Inhaltsbereich; sichtbar ist immer nur eine
        content = new Panel { Dock = DockStyle.Fill };

        NewPage();   // Verbindung
        Hint(Lang.T("settings.connection.hint"));
        Field(Lang.T("settings.server"), server, Caption(Lang.T("settings.port")), port);
        Field(Lang.T("settings.apiKey"), key, showKey);
        Field("", testButton, connection);

        NewPage();   // Modell & Sprachen
        Section(Lang.T("settings.section.model"));
        Hint(Lang.T("settings.model.hint"));
        Field(Lang.T("settings.mainWindow"), model, reloadButton);
        Field(Lang.T("settings.miniWindow"), popupModel);
        Field(Lang.T("settings.promptFormat"), format);
        Field("", formatHint);

        Section(Lang.T("settings.section.languages"));
        Hint(Lang.T("settings.languages.hint"));
        Field(Lang.T("settings.primaryLanguage"), primary);
        Field(Lang.T("settings.secondaryLanguage"), secondary);

        NewPage();   // Anbieter
        Hint(Lang.T("settings.providers.hint"));
        Field(Lang.T("settings.providers"), providerList);
        Field("", addProvider, editProvider, removeProvider);

        NewPage();   // Markierter Text
        Hint(Lang.T("settings.selection.hint"));
        Field(ccEnabled, Caption(Lang.T("settings.secondCWithin")), ccTime, Caption(Lang.T("settings.ms")));
        Field(hotkeyEnabled, hotkey, Caption(Lang.T("settings.hotkey.hint")));
        Field(clickEnabled, clickModifier, Caption("+"), clickButton);
        Field("", joinLines);
        Field(Lang.T("settings.exclusions"), exclusions);
        Hint(Lang.T("settings.exclusions.hint"));

        NewPage();   // Texterkennung
        // Jeder Bereich hat alle seine Einstellungen selbst (Verfahren, Sprache, Bildmodell) – nichts gilt für beide
        Section(Lang.T("settings.section.snip"));
        Hint(Lang.T("settings.snip.hint"));
        Field(snipEnabled, snipHotkey, Caption(Lang.T("settings.hotkey.hint")));
        Field(Lang.T("settings.recognition"), snipMethod);
        Field(Lang.T("settings.language"), snipLanguage, Caption(Lang.T("settings.forOcr", systemOcr.Name)));
        Field(Lang.T("settings.visionModel"), popupOcrModel, Caption(Lang.T("settings.forVisionMethod")));

        Section(Lang.T("settings.section.image"));
        Hint(Lang.T("settings.image.hint"));
        Field(Lang.T("settings.recognition"), imageMethod);
        Field(Lang.T("settings.language"), ocrLanguage, Caption(Lang.T("settings.forOcr", systemOcr.Name)));
        Field(Lang.T("settings.visionModel"), ocrModel, Caption(Lang.T("settings.forVisionMethod")));
        Field("", showFrames);
        Hint(Lang.T("settings.frames.hint"));

        Section(Lang.T("settings.section.goodToKnow"));
        Hint(Lang.T("settings.languageHint", systemOcr.LanguageHint));
        Hint(Lang.T("settings.visionModel.hint", systemOcr.Name));

        NewPage();   // Dokumente
        Hint(Lang.T("settings.pdf.hint"));
        Hint(Lang.T("settings.textDocs.hint"));
        Hint(Lang.T("settings.pdfSave.hint"));
        Field("", documentText);
        Hint(Lang.T("settings.documentText.hint"));
        Section(Lang.T("settings.section.background"));
        Hint(Lang.T("settings.background.hint"));
        Field("", explorerMenu);
        Hint(Lang.T("settings.win11.hint"));

        NewPage();   // Allgemein
        Field("", translateWhileTyping);
        Field("", autostart);
        Section(Lang.T("settings.section.language"));
        Hint(Lang.T("settings.language.hint"));
        Field(Lang.T("settings.language"), language);
        Section(Lang.T("settings.section.appearance"));
        Hint(Lang.T("settings.appearance.hint"));
        Field(Lang.T("settings.theme"), theme);
        Field(Lang.T("settings.shape"), shape);
        Field(Lang.T("settings.accent"), accent);

        content.Resize += (_, _) => { WrapHints(); FitHeight(); };
        Load += (_, _) => FitHeight();

        // Reiterleiste oben
        var tabBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = h + S(12), ColumnCount = TabNames.Length, RowCount = 1,
            Padding = new Padding(S(20), S(12), S(20), S(0)),
        };
        for (int i = 0; i < TabNames.Length; i++)
        {
            // Breite je Reiter nach Textlänge, damit auch „Modell & Sprachen“ ganz hineinpasst
            tabBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, TabWidth(i)));
            var b = Ui.NewButton(TabNames[i]);
            b.UseMnemonic = false;   // „&“ als Zeichen zeigen, nicht als Tastenkürzel-Markierung
            b.Dock = DockStyle.Fill;
            b.Margin = new Padding(i == 0 ? 0 : S(3), 0, i == TabNames.Length - 1 ? 0 : S(3), 0);
            int index = i;
            b.Click += (_, _) => ShowTab(index);
            tabs.Add(b);
            tabBar.Controls.Add(b, i, 0);
        }

        // Knopfleiste unten
        saveButton = Ui.NewButton(Lang.T("common.save"), primary: true);
        closeButton = Ui.NewButton(Lang.T("common.close"));
        status = Ui.RowLabel("", Palette.Dimmed);
        bar = new Panel { Dock = DockStyle.Bottom, Height = h + S(28), BackColor = Palette.Surface };
        bar.Controls.AddRange(new Control[] { status, saveButton, closeButton });
        bar.Resize += (_, _) => ArrangeBar();
        bar.Paint += (_, e) => { using var p = new Pen(Palette.Border); e.Graphics.DrawLine(p, 0, 0, bar.Width, 0); };

        Controls.Add(content);
        Controls.Add(tabBar);
        Controls.Add(bar);
        ShowTab(0);

        // Ereignisse
        showKey.CheckedChanged += (_, _) => key.UseSystemPasswordChar = !showKey.Checked;
        testButton.Click += async (_, _) => await TestConnectionAsync();
        reloadButton.Click += async (_, _) => await TestConnectionAsync();
        model.TextChanged += (_, _) => UpdateFormatHint();
        format.SelectedIndexChanged += (_, _) => UpdateFormatHint();
        foreach (CheckBox c in new[] { ccEnabled, hotkeyEnabled, clickEnabled, snipEnabled }) c.CheckedChanged += (_, _) => UpdateEnabled();
        saveButton.Click += (_, _) => Apply();
        addProvider.Click += async (_, _) => await EditProviderAsync(null);
        editProvider.Click += async (_, _) => { if (providerList.SelectedItem is ProviderItem item) await EditProviderAsync(item.Provider); };
        providerList.DoubleClick += async (_, _) => { if (providerList.SelectedItem is ProviderItem item) await EditProviderAsync(item.Provider); };
        removeProvider.Click += async (_, _) => await RemoveProviderAsync();
        providerList.SelectedIndexChanged += (_, _) => editProvider.Enabled = removeProvider.Enabled = providerList.SelectedItem != null;
        closeButton.Click += (_, _) => Close();
        KeyDown += (_, e) =>
        {
            if (hotkey.Focused || snipHotkey.Focused) return;
            if (e.KeyCode == Keys.Escape) Close();
            else if (e.KeyCode == Keys.Tab && e.Control)   // Strg+Tab / Strg+Umschalt+Tab: nächster / voriger Reiter
            {
                ShowTab((activeTab + (e.Shift ? pages.Count - 1 : 1)) % pages.Count);
                e.Handled = true;
            }
        };
        ModelList.Changed += OnModelListChanged;
        FormClosed += (_, _) => ModelList.Changed -= OnModelListChanged;

        Fill();
        Load += (_, _) => FitToContent();
        Shown += (_, _) =>
        {
            WrapHints();
            ActiveControl = null;   // kein vorausgewähltes (blau markiertes) Feld
            _ = TestConnectionAsync(Providers.RecentAge);
        };
    }

    private int S(int px) => Ui.S(this, px);

    /// <summary>Platz, den ein Reiter braucht (Text ungekürzt, „&amp;“ als Zeichen).</summary>
    private int TabWidth(int i) => TextRenderer.MeasureText(TabNames[i], Ui.BaseFont, Size.Empty, TextFormatFlags.NoPrefix).Width + S(36);

    /// <summary>
    /// Fenster so groß machen, dass alle Reiter ungekürzt in die Leiste passen und die längste Seite ohne Bildlaufleiste
    /// Platz hat – höchstens so groß wie der Bildschirm (passt es dann nicht, bleibt die Bildlaufleiste).
    /// </summary>
    private void FitToContent()
    {
        Rectangle screen = Screen.FromControl(this).WorkingArea;
        int frameW = Width - ClientSize.Width;
        int tabsW = Enumerable.Range(0, TabNames.Length).Sum(TabWidth) + S(40) + S(6) * (TabNames.Length - 1);
        int width = Math.Min(screen.Width, Math.Max(Width, tabsW + frameW));
        if (width != Width) Width = width;

        WrapHints();
        int pageH = tables.Max(t => t.GetPreferredSize(new Size(content.ClientSize.Width, 0)).Height);
        int height = Math.Min(screen.Height, Math.Max(Height, Height - content.ClientSize.Height + pageH + S(4)));
        if (height != Height) Height = height;
        MinimumSize = new Size(Math.Min(screen.Width, Math.Max(MinimumSize.Width, tabsW + frameW)), MinimumSize.Height);
        Location = new Point(screen.X + (screen.Width - Width) / 2, screen.Y + (screen.Height - Height) / 2);
        WrapHints();
    }

    // ================================================================ Aufbau

    /// <summary>Neue Seite (für den nächsten Reiter) mit eigener Tabelle; Section/Hint/Field füllen ab jetzt diese.</summary>
    private void NewPage()
    {
        table = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2,
            Padding = new Padding(S(20), S(8), S(20), S(16)),
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(170)));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var page = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Visible = false };
        page.Controls.Add(table);
        tables.Add(table);
        pages.Add(page);
        content.Controls.Add(page);
    }

    private void ShowTab(int index)
    {
        activeTab = index;
        for (int i = 0; i < pages.Count; i++)
        {
            bool active = i == index;
            pages[i].Visible = active;
            tabs[i].BackColor = active ? Palette.AccentDark : Palette.Surface;
            tabs[i].FlatAppearance.BorderColor = active ? Palette.Accent : Palette.Border;
            tabs[i].FlatAppearance.MouseOverBackColor = active ? Palette.AccentHover : Palette.Border;
        }
        WrapHints();
    }

    private void Section(string text)
    {
        var l = new Label
        {
            Text = text, AutoSize = true, Font = Ui.SectionFont, ForeColor = Palette.Accent,
            Margin = new Padding(0, S(table.RowCount == 0 ? 8 : 22), 0, S(2)),
        };
        table.Controls.Add(l, 0, table.RowCount);
        table.SetColumnSpan(l, 2);
        table.RowCount++;
    }

    private void Hint(string text)
    {
        var l = new Label { Text = text, AutoSize = true, ForeColor = Palette.Dimmed, Margin = new Padding(0, S(2), 0, S(6)) };
        hints.Add(l);
        table.Controls.Add(l, 0, table.RowCount);
        table.SetColumnSpan(l, 2);
        table.RowCount++;
    }

    private void Field(string label, params Control[] rightSide) =>
        Field(Ui.TextLabel(label), rightSide);

    /// <summary>Zeile: links Beschriftung oder Haken, rechts ein oder mehrere Elemente nebeneinander (senkrecht mittig).</summary>
    private void Field(Control leftSide, params Control[] rightSide)
    {
        leftSide.Anchor = AnchorStyles.Left;   // in einer Tabellenzelle: links und senkrecht mittig
        leftSide.Margin = new Padding(0, S(3), S(8), S(3));
        if (rightSide is [AccentPicker picker])
        {
            // mehrzeilig: Beschriftung auf Höhe der ersten Reihe (Auswahlrahmen 3 px um die Felder)
            leftSide.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            leftSide.Margin = new Padding(0, S(3) + S(3) + Math.Max(0, (h - leftSide.PreferredSize.Height) / 2), S(8), S(3));
            picker.Margin = Padding.Empty;
        }
        table.Controls.Add(leftSide, 0, table.RowCount);

        // Alle Elemente der Zeile in einer Reihe mit fester Höhe h, jedes senkrecht mittig darin
        var row = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, Padding = Padding.Empty, Margin = new Padding(0, S(3), 0, S(3)), Anchor = AnchorStyles.Left,
        };
        foreach (Control c in rightSide)
        {
            int rightMargin = S(8);
            switch (c)
            {
                case Label l:
                    l.AutoSize = false;
                    l.Height = h;
                    if (!l.AutoEllipsis) l.Width = TextRenderer.MeasureText(l.Text, l.Font).Width + S(4);
                    l.TextAlign = ContentAlignment.MiddleLeft;
                    c.Margin = new Padding(0, 0, rightMargin, 0);
                    break;
                case Button b:
                    b.Size = new Size(Ui.ButtonWidth(b), h);
                    c.Margin = new Padding(0, 0, rightMargin, 0);
                    break;
                case ThemedComboBox combo:
                    combo.SetHeight(h);
                    c.Margin = new Padding(0, Math.Max(0, (h - combo.Height) / 2), rightMargin, 0);
                    break;
                case CheckBox:
                    c.Margin = new Padding(0, Math.Max(0, (h - c.PreferredSize.Height) / 2), rightMargin, 0);
                    break;
                default:   // Textfelder, Zahlenfelder
                    c.Margin = new Padding(0, Math.Max(0, (h - c.Height) / 2), rightMargin, 0);
                    break;
            }
            row.Controls.Add(c);
        }
        table.Controls.Add(row, 1, table.RowCount);
        table.RowCount++;
    }

    private static Label Caption(string text) => Ui.TextLabel(text, Palette.Dimmed);

    private void WrapHints()
    {
        int width = Math.Max(S(200), content.ClientSize.Width - table.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
        foreach (Label l in hints) l.MaximumSize = new Size(width, 0);
        int column2 = width - S(170);
        formatHint.Width = Math.Max(S(100), column2 - S(8));
        connection.Width = Math.Max(S(100), column2 - S(180));
    }

    /// <summary>
    /// Fenster mindestens so hoch, dass die längste Seite bei der aktuellen Breite ganz hineinpasst – keine Bildlaufleiste
    /// (die Seiten wachsen nicht mit Nutzereinträgen). Nur auf sehr kleinen Bildschirmen bleibt die Bildlaufleiste als Notlösung.
    /// </summary>
    private void FitHeight()
    {
        if (fitting || !IsHandleCreated || content.ClientSize.Width <= 0) return;
        fitting = true;
        try
        {
            int page = tables.Max(t => t.GetPreferredSize(new Size(content.ClientSize.Width, 0)).Height);
            int need = page + (Height - content.ClientSize.Height);
            int screen = Screen.FromControl(this).WorkingArea.Height;
            need = Math.Min(Math.Max(need, S(420)), screen);
            if (MinimumSize.Height != need) MinimumSize = new Size(MinimumSize.Width, need);
            if (Height < need) Height = need;
        }
        finally { fitting = false; }
    }

    private bool fitting;

    private void ArrangeBar()
    {
        int r = S(16), g = S(8), y = (bar.Height - h) / 2;
        int cw = Ui.ButtonWidth(closeButton), sw = Ui.ButtonWidth(saveButton);
        closeButton.SetBounds(bar.Width - r - cw, y, cw, h);
        saveButton.SetBounds(closeButton.Left - g - sw, y, sw, h);
        status.SetBounds(r, y, Math.Max(0, saveButton.Left - g - r), h);
    }

    // ================================================================ Werte

    private void Fill()
    {
        ownPort = Math.Clamp(settings.SwapPort, 1, 65535);
        port.Value = ownPort;
        server.Text = settings.Server;
        UpdatePortField();
        key.Text = settings.EncryptedKey != null ? settings.Key : "";
        OnModelListChanged();
        format.SelectedIndex = (int)settings.Format;
        primary.SelectedItem = Languages.Target(settings.PrimaryLanguage);
        secondary.SelectedItem = Languages.Target(settings.SecondaryLanguage);
        ccEnabled.Checked = settings.CtrlCCEnabled;
        ccTime.Value = Math.Clamp(settings.CtrlCCWindowMs, 200, 1500);
        hotkeyEnabled.Checked = settings.HotkeyEnabled;
        hotkey.Value = settings.HotkeyKeys;
        clickEnabled.Checked = settings.ClickEnabled;
        clickModifier.SelectedIndex = (int)settings.ClickModifier;
        clickButton.SelectedIndex = (int)settings.ClickButton;
        exclusions.Text = settings.Exclusions;
        joinLines.Checked = settings.JoinLines;
        translateWhileTyping.Checked = settings.TranslateWhileTyping;
        theme.SelectedIndex = (int)Appearance.Theme;
        language.SelectedIndex = Math.Max(0, Lang.Choices.ToList().FindIndex(c => c.Value == Lang.Setting));
        shape.SelectedIndex = (int)Appearance.Shape;
        accent.Selected = Appearance.Accent;
        autostart.Checked = Autostart.IsEnabled;
        documentText.Checked = settings.DocumentTextFile;
        explorerMenu.Checked = ExplorerMenu.IsEnabled;
        snipEnabled.Checked = settings.SnipHotkeyEnabled;
        snipHotkey.Value = settings.SnipHotkeyKeys;
        snipMethod.SelectedIndex = (int)settings.SnipOcr;
        imageMethod.SelectedIndex = (int)settings.ImageOcr;
        showFrames.Checked = settings.ShowRegionFrames;
        ocrLanguage.SelectedItem = ocrLanguage.Items.Cast<OcrLanguage>().FirstOrDefault(l => l.Code == settings.OcrLanguage) ?? ocrLanguage.Items[0];
        string snipCode = settings.SnipOcrLanguage ?? settings.OcrLanguage;
        snipLanguage.SelectedItem = snipLanguage.Items.Cast<OcrLanguage>().FirstOrDefault(l => l.Code == snipCode) ?? snipLanguage.Items[0];
        UpdateEnabled();
        UpdateFormatHint();
    }

    private void UpdateEnabled()
    {
        ccTime.Enabled = ccEnabled.Checked;
        hotkey.Enabled = hotkeyEnabled.Checked;
        clickModifier.Enabled = clickButton.Enabled = clickEnabled.Checked;
        snipHotkey.Enabled = snipEnabled.Checked;
    }

    private void OnModelListChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(OnModelListChanged); return; }
        string current = model.SelectedItem is ModelInfo m ? m.Id : (model.Text.Length > 0 ? ModelId(model.Text) : settings.Model);
        model.BeginUpdate();
        model.Items.Clear();
        model.Items.AddRange(ModelList.Items.Cast<object>().ToArray());
        model.EndUpdate();
        if (ModelList.Items.FirstOrDefault(x => x.Id == current) is ModelInfo match) model.SelectedItem = match;
        else model.Text = current;
        model.SelectionLength = 0;
        FillVisionModels();
        FillChoice(popupModel, ModelList.Items, settings.PopupModel);
        FillProviders();
        if (ModelList.Error != null) SetConnection(Lang.T("settings.noConnection") + ": " + ModelList.Error, Palette.Red);
        else if (ModelList.Items.Count > 0) SetConnection(Lang.T("settings.connected", ModelList.Items.Count), Palette.Green);
    }

    /// <summary>Bildmodell-Auswahl: „Automatisch“ und die bildfähigen Modelle; ein eingetipptes Modell bleibt erhalten.</summary>
    private void FillVisionModels()
    {
        FillVisionBox(ocrModel, settings.OcrModel);
        FillVisionBox(popupOcrModel, settings.SnipOcrModel ?? settings.OcrModel);
    }

    private void FillVisionBox(ComboBox box, string saved)
    {
        string current = box.Items.Count == 0 ? saved : SelectedVision(box);
        box.BeginUpdate();
        box.Items.Clear();
        box.Items.Add(AutoVisionModel);
        box.Items.AddRange(ModelList.Items.Where(m => m.Vision).Cast<object>().ToArray());
        box.EndUpdate();
        if (current.Length == 0) box.SelectedIndex = 0;
        else if (ModelList.Items.FirstOrDefault(x => x.Id == current) is ModelInfo match && box.Items.Contains(match)) box.SelectedItem = match;
        else box.Text = current;
        box.SelectionLength = 0;
    }

    /// <summary>Auswahl fürs Mini-Fenster: „Wie Hauptfenster“ und die Modelle; ein eingetipptes Modell bleibt erhalten.</summary>
    private void FillChoice(ComboBox box, IEnumerable<ModelInfo> items, string saved)
    {
        string current = box.Items.Count == 0 ? saved : SelectedChoice(box);
        box.BeginUpdate();
        box.Items.Clear();
        box.Items.Add(SameAsMain);
        box.Items.AddRange(items.Cast<object>().ToArray());
        box.EndUpdate();
        if (current.Length == 0) box.SelectedIndex = 0;
        else if (ModelList.Items.FirstOrDefault(x => x.Id == current) is ModelInfo match && box.Items.Contains(match)) box.SelectedItem = match;
        else box.Text = current;
        box.SelectionLength = 0;
    }

    /// <summary>ID der Auswahl fürs Mini-Fenster; leer = wie Hauptfenster.</summary>
    private string SelectedChoice(ComboBox box)
    {
        if (box.SelectedItem is ModelInfo m) return m.Id;
        string text = box.Text.Trim();
        return text.Length == 0 || text == SameAsMain ? "" : ModelId(text);
    }

    /// <summary>ID des gewählten Bildmodells; leer = automatisch.</summary>
    private string SelectedVisionModel() => SelectedVision(ocrModel);

    private string SelectedVision(ComboBox box)
    {
        if (box.SelectedItem is ModelInfo m) return m.Id;
        string text = box.Text.Trim();
        return text.Length == 0 || text == AutoVisionModel ? "" : ModelId(text);
    }

    // ================================================================ Anbieter

    /// <summary>Eintrag der Anbieterliste: „Name – Adresse – 12 Modelle“ (bzw. Fehler, „aus“).</summary>
    private sealed record ProviderItem(Provider Provider, string Text)
    {
        public override string ToString() => Text;
    }

    private void FillProviders()
    {
        string? selected = (providerList.SelectedItem as ProviderItem)?.Provider.Id;
        providerList.BeginUpdate();
        providerList.Items.Clear();
        foreach (Provider p in ProviderStore.Load().Providers)
        {
            ProviderResult? r = ModelList.ProviderResults.FirstOrDefault(x => x.Provider.Id == p.Id);
            string state = Providers.StateText(p, r);
            providerList.Items.Add(new ProviderItem(p, $"{p.Name}  –  {p.Url}  –  {state}"));
        }
        providerList.EndUpdate();
        foreach (ProviderItem item in providerList.Items)
            if (item.Provider.Id == selected) providerList.SelectedItem = item;
        editProvider.Enabled = removeProvider.Enabled = providerList.SelectedItem != null;
    }

    /// <summary>Anbieter anlegen (null) oder bearbeiten; danach gespeichert und die Modellliste neu geladen.</summary>
    private async Task EditProviderAsync(Provider? existing)
    {
        using var dialog = new ProviderDialog(existing?.Copy() ?? new Provider(), icon);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        ProviderStore store = ProviderStore.Load();
        int index = store.Providers.FindIndex(p => p.Id == dialog.Result.Id);
        if (index >= 0) store.Providers[index] = dialog.Result;
        else store.Providers.Add(dialog.Result);
        try { store.Save(); }
        catch (Exception ex) { AppLog.Error(ex); SetStatus(Lang.T("settings.providerNotSaved", ex.Message), Palette.Red); return; }
        SetStatus(Lang.T("settings.providerSaved", dialog.Result.Name), Palette.Green);
        await TestConnectionAsync(Providers.RecentAge);
    }

    private async Task RemoveProviderAsync()
    {
        if (providerList.SelectedItem is not ProviderItem item) return;
        if (MessageBox.Show(this, Lang.T("settings.removeProvider.question", item.Provider.Name), Lang.T("settings.removeProvider"), MessageBoxButtons.YesNo,
                MessageBoxIcon.Question) != DialogResult.Yes) return;
        ProviderStore store = ProviderStore.Load();
        store.Providers.RemoveAll(p => p.Id == item.Provider.Id);
        try { store.Save(); }
        catch (Exception ex) { AppLog.Error(ex); SetStatus(Lang.T("common.notSaved", ex.Message), Palette.Red); return; }
        await TestConnectionAsync(Providers.RecentAge);
    }

    private void SetStatus(string text, Color color)
    {
        status.Text = text;
        status.ForeColor = color;
    }

    private void SetConnection(string text, Color color)
    {
        connection.Text = text;
        connection.ForeColor = color;
    }

    private string ModelId(string text) =>
        ModelList.Items.FirstOrDefault(x => x.ToString() == text)?.Id ?? text.Trim();

    private string SelectedModel() => model.SelectedItem is ModelInfo m ? m.Id : ModelId(model.Text);

    private void UpdateFormatHint()
    {
        PromptFormat f = Translator.FormatFor(SelectedModel(), (PromptFormat)Math.Max(0, format.SelectedIndex));
        formatHint.Text = f == PromptFormat.TranslateGemma
            ? Lang.T("settings.format.gemmaHint")
            : Lang.T("settings.format.chatHint");
    }

    /// <summary>Eigener Port (für einen anderen PC); bleibt erhalten, solange der Port des Managers angezeigt wird.</summary>
    private int ownPort = LocalPorts.DefaultSwap;

    /// <summary>Server ist dieser PC: Port des Managers zeigen (ausgegraut), sonst den eigenen.</summary>
    private void UpdatePortField()
    {
        bool local = LocalPorts.IsLocal(server.Text);
        if (local == !port.Enabled) return;
        if (local)
        {
            ownPort = (int)port.Value;
            port.Value = LocalPorts.Swap;
        }
        else port.Value = ownPort;
        port.Enabled = !local;
    }

    private void ApplyConnection()
    {
        settings.Server = server.Text.Trim().Length > 0 ? server.Text.Trim() : "127.0.0.1";
        settings.SwapPort = port.Enabled ? (int)port.Value : ownPort;   // dieser PC: Port kommt aus dem Manager
        settings.Key = key.Text;
        llm.Configure(() => settings.SwapBase, settings.Key);
    }

    /// <param name="providerMaxAge">Jüngere Abrufe externer Anbieter übernehmen (spart Anfragen); null = neu abrufen.</param>
    private async Task TestConnectionAsync(TimeSpan? providerMaxAge = null)
    {
        ApplyConnection();
        SetConnection(Lang.T("settings.checking"), Palette.Dimmed);
        await ModelList.LoadAsync(llm, settings, providerMaxAge);
    }

    private void Apply()
    {
        ApplyConnection();
        string id = SelectedModel();
        if (id.Length > 0) settings.Model = id;
        settings.Format = (PromptFormat)Math.Max(0, format.SelectedIndex);
        if (primary.SelectedItem is Language p) settings.PrimaryLanguage = p.Code;
        if (secondary.SelectedItem is Language s) settings.SecondaryLanguage = s.Code;
        settings.CtrlCCEnabled = ccEnabled.Checked;
        settings.CtrlCCWindowMs = (int)ccTime.Value;
        settings.HotkeyEnabled = hotkeyEnabled.Checked && hotkey.Value != Keys.None;
        if (hotkey.Value != Keys.None) settings.HotkeyKeys = hotkey.Value;
        settings.ClickEnabled = clickEnabled.Checked;
        settings.ClickModifier = (ModifierKey)Math.Max(0, clickModifier.SelectedIndex);
        settings.ClickButton = (ClickButton)Math.Max(0, clickButton.SelectedIndex);
        settings.Exclusions = exclusions.Text.Trim();
        settings.JoinLines = joinLines.Checked;
        settings.TranslateWhileTyping = translateWhileTyping.Checked;
        settings.SnipHotkeyEnabled = snipEnabled.Checked && snipHotkey.Value != Keys.None;
        if (snipHotkey.Value != Keys.None) settings.SnipHotkeyKeys = snipHotkey.Value;
        settings.SnipOcr = (OcrMethod)Math.Max(0, snipMethod.SelectedIndex);
        settings.ImageOcr = (OcrMethod)Math.Max(0, imageMethod.SelectedIndex);
        settings.ShowRegionFrames = showFrames.Checked;
        settings.DocumentTextFile = documentText.Checked;
        settings.OcrLanguage = (ocrLanguage.SelectedItem as OcrLanguage)?.Code ?? "";
        settings.OcrModel = SelectedVisionModel();
        // Vor dem ersten Laden der Modellliste sind die Felder leer: dann bleibt der gespeicherte Wert
        if (popupModel.Items.Count > 0) settings.PopupModel = SelectedChoice(popupModel);
        if (popupOcrModel.Items.Count > 0) settings.SnipOcrModel = SelectedVision(popupOcrModel);
        settings.SnipOcrLanguage = (snipLanguage.SelectedItem as OcrLanguage)?.Code ?? "";
        settings.Save();
        // Gemeinsames Aussehen: wirkt sofort hier (über Appearance.Changed) und in den anderen Local-AI-Programmen
        Appearance.Save((AppTheme)Math.Max(0, theme.SelectedIndex), (AppShape)Math.Max(0, shape.SelectedIndex), accent.Selected);

        var problems = new List<string>();
        try { if (autostart.Checked != Autostart.IsEnabled) Autostart.Set(autostart.Checked); }
        catch (Exception ex) { AppLog.Error(ex); problems.Add("Autostart: " + ex.Message); }
        try { if (explorerMenu.Checked != ExplorerMenu.IsEnabled) ExplorerMenu.Set(explorerMenu.Checked); }
        catch (Exception ex) { AppLog.Error(ex); problems.Add(Lang.T("settings.problem.contextMenu") + ": " + ex.Message); }
        if (settings.PrimaryLanguage == settings.SecondaryLanguage) problems.Add(Lang.T("settings.problem.sameLanguages"));
        settings.NotifyChanged();   // Tray richtet die Auslöser neu ein und meldet ein belegtes Kürzel
        if (settings.HotkeyEnabled && !Triggers.HotkeyOk) problems.Add(Lang.T("settings.problem.hotkeyTaken", HotkeyBox.Describe(settings.HotkeyKeys)));
        if (settings.SnipHotkeyEnabled && !Triggers.SnipHotkeyOk) problems.Add(Lang.T("settings.problem.hotkeyTaken", HotkeyBox.Describe(settings.SnipHotkeyKeys)));
        else if (settings.HotkeyEnabled && settings.SnipHotkeyEnabled && settings.HotkeyKeys == settings.SnipHotkeyKeys)
            problems.Add(Lang.T("settings.problem.sameHotkeys"));
        if ((settings.ImageOcr != OcrMethod.System && TextRecognizer.VisionModel(settings) == null)
            || (settings.SnipOcr != OcrMethod.System && TextRecognizer.VisionModel(settings.ForPopup()) == null))
            problems.Add(Lang.T("settings.problem.noVision"));
        status.Text = problems.Count == 0 ? Lang.T("common.saved") : Lang.T("common.saved") + " " + string.Join(" ", problems);
        status.ForeColor = problems.Count == 0 ? Palette.Green : Palette.Yellow;

        // Sprache: gilt für alle Local-AI-Programme; Translate übernimmt sie erst nach einem Neustart
        if (Lang.Save(Lang.Choices[Math.Max(0, language.SelectedIndex)].Value)
            && MessageBox.Show(this, Lang.T("settings.language.restart"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            RestartRequested?.Invoke();
    }

    /// <summary>Nutzer will nach dem Sprachwechsel neu starten (übernimmt der Tray).</summary>
    public event Action? RestartRequested;
}

/// <summary>Feld zum Aufnehmen eines Tastenkürzels: hineinklicken, Kürzel drücken. Entf/Rücktaste löscht.</summary>
internal sealed class HotkeyBox : TextBox
{
    private Keys current;

    public HotkeyBox()
    {
        ReadOnly = true;
        Font = Ui.BaseFont;
        BackColor = Palette.Surface;
        ForeColor = Palette.Text;
        BorderStyle = BorderStyle.FixedSingle;
        Cursor = Cursors.Hand;
        ShortcutsEnabled = false;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Keys Value
    {
        get => current;
        set { current = value; Text = value == Keys.None ? "" : Describe(value); }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        Keys mods = keyData & Keys.Modifiers;
        if (key is Keys.Tab && mods == Keys.None) return base.ProcessCmdKey(ref msg, keyData);
        if (key is Keys.Back or Keys.Delete && mods == Keys.None) { Value = Keys.None; return true; }
        if (key is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin)
        {
            Text = Describe(mods) + " + …";
            return true;
        }
        if (mods == Keys.None || mods == Keys.Shift) { Text = Lang.T("settings.hotkey.needModifier"); return true; }
        Value = keyData;
        return true;
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Value = current;   // halbe Eingabe („Strg + …“) verwerfen
    }

    public static string Describe(Keys k)
    {
        var parts = new List<string>();
        if (k.HasFlag(Keys.Control)) parts.Add(Lang.T("key.ctrl"));
        if (k.HasFlag(Keys.Alt)) parts.Add("Alt");
        if (k.HasFlag(Keys.Shift)) parts.Add(Lang.T("key.shift"));
        Keys key = k & Keys.KeyCode;
        if (key != Keys.None && key is not (Keys.ControlKey or Keys.ShiftKey or Keys.Menu)) parts.Add(Native.KeyName(key));
        return string.Join(" + ", parts);
    }
}
