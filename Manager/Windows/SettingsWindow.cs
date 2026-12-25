namespace Local_AI_Manager;

/// <summary>
/// Einstellungen des Managers in einem Fenster mit Reitern (Knopfleiste wie im Fenster „ComfyUI“):
///   Allgemein        – Sprache (gemeinsam, gilt nach einem Neustart), Aussehen (Design, Form, Akzentfarbe; gemeinsam für alle Local-AI-Programme), mit Windows starten,
///                      Verknüpfung auf dem Desktop
///   Zugangsschlüssel – Civitai (CIVITAI_TOKEN) und Hugging Face (HF_TOKEN) setzen, LLAMA_SWAP_KEY anzeigen/kopieren
///   Ports            – Ports von llama-swap, Bild-MCP und SearXNG (ports.json, gemeinsam mit Chat und Translate)
///   Fuchs            – anzeigen, was er im Standby tut, wie oft und wann er schläft
/// Ein „Speichern“ unten gilt für alle Reiter; die Desktop-Verknüpfung wirkt sofort.
/// </summary>
internal sealed class SettingsWindow : WindowBase
{
    private static readonly string[] TabNames = { Lang.T("settings.general"), Lang.T("settings.accessKeys"), "Ports", Lang.T("settings.fox") };
    private static readonly string[] ThemeNames = { Lang.T("settings.likeSystem"), Lang.T("settings.light"), Lang.T("settings.dark") };   // Reihenfolge wie AppTheme
    private static readonly string[] ShapeNames = { Lang.T("settings.round"), Lang.T("settings.square") };   // Reihenfolge wie AppShape

    private readonly List<Button> tabs = new();
    private readonly List<Panel> pages = new();
    private readonly ComboBox theme, shape, language;
    private readonly AccentPicker accent;
    private readonly CheckBox autostart, assistant, foxOnlyStatus;
    private readonly ComboBox foxPose, foxPace, foxSleep;
    private readonly List<(string Game, CheckBox Box)> foxGames = new();
    private readonly List<(string Name, TextBox Field)> keyFields = new();
    private readonly NumberBox swapPort, mcpPort, searchPort;
    private readonly Func<int, int, int, Task<string?>>? changePorts;
    private readonly Label status;
    private int activeTab;

    /// <param name="changePorts">Neue Ports übernehmen (llama-swap und Bild-MCP neu starten); Fehlertext oder null.
    /// null (z. B. aus dem Civitai-Fenster): Ports nur anzeigen.</param>
    /// <param name="startTab">Reiter beim Öffnen: 0 = Allgemein, 1 = Zugangsschlüssel, 2 = Ports, 3 = Fuchs.</param>
    public SettingsWindow(Icon icon, string swapKey, Func<int, int, int, Task<string?>>? changePorts = null, int startTab = 0)
        : base(Lang.T("settings.localAiManagerSettings"), icon)
    {
        this.changePorts = changePorts;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(S(720), S(580));
        int width = S(640);   // Breite für Hinweise

        // ---------------- Reiter „Allgemein“
        var general = NewPage();
        theme = Dropdown(S(200), ThemeNames);
        shape = Dropdown(S(200), ShapeNames);
        accent = new AccentPicker();
        language = Dropdown(S(300), Lang.Choices.Select(c => c.Text).ToArray());   // Reihenfolge wie Lang.Choices
        // Beschriftungen gleich breit, damit die Felder untereinander bündig stehen
        int captionWidth = new[] { "Design", Lang.T("settings.shape"), Lang.T("settings.accentColor"), Lang.T("settings.language") }.Max(t => TextRenderer.MeasureText(t, Font).Width) + S(12);
        Label Caption(string text) => new() { Text = text, AutoSize = false, Width = captionWidth, Height = S(32), TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        general.Controls.Add(Section(Lang.T("settings.language")));
        general.Controls.Add(TextLine(Caption(Lang.T("settings.language")), language));
        general.Controls.Add(HintLabel(Lang.T("settings.language.hint"), width));

        general.Controls.Add(Section(Lang.T("settings.appearance")));
        general.Controls.Add(TextLine(Caption("Design"), theme));
        general.Controls.Add(TextLine(Caption(Lang.T("settings.shape")), shape));
        var accentCaption = Caption(Lang.T("settings.accentColor"));
        general.Controls.Add(TextLine(accentCaption, accent));
        // zweizeilig: Beschriftung auf Höhe der ersten Reihe; Felder (ohne den 3-px-Auswahlrahmen) bündig mit den Auswahlfeldern darüber
        accentCaption.Anchor = accent.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        accentCaption.Margin = new Padding(0, S(3), 0, 0);
        accent.Margin = new Padding(S(8) - S(3), 0, 0, 0);
        general.Controls.Add(HintLabel(Lang.T("settings.appliesToAllLocal") +
            Lang.T("settings.likeSystemFollowsThe"), width));

        autostart = new CheckBox { Text = Lang.T("settings.startWithWindows"), AutoSize = true, Margin = new Padding(0, S(6), 0, 0) };
        general.Controls.Add(Section("Start"));
        general.Controls.Add(autostart);
        general.Controls.Add(HintLabel(Lang.T("settings.theManagerStartsIn"), width));

        var shortcut = MakeButton(Lang.T("settings.createShortcutOnThe"), ThemeColors.Surface);
        shortcut.Margin = new Padding(0, S(6), 0, 0);
        shortcut.Click += (_, _) => CreateShortcut();
        general.Controls.Add(Section("Desktop"));
        general.Controls.Add(shortcut);
        general.Controls.Add(HintLabel(Lang.T("settings.putsLocalAiManager"), width));

        // ---------------- Reiter „Zugangsschlüssel“
        var keys = NewPage();
        KeyBlock(keys, "Civitai (CIVITAI_TOKEN)", "CIVITAI_TOKEN",
                 Lang.T("settings.freeNeededForLoras"),
                 "https://civitai.com/user/account", Lang.T("settings.createApiKeyOn"), width);
        KeyBlock(keys, "Hugging Face (HF_TOKEN)", "HF_TOKEN",
                 Lang.T("settings.freeNeededForModels"),
                 "https://huggingface.co/settings/tokens", Lang.T("settings.createTokenOnHuggingface"), width);

        // llama-swap-Key nur anzeigen/kopieren (wird beim ersten Start erzeugt)
        var key = Input("", S(440));
        key.Text = swapKey;
        key.ReadOnly = true;
        key.UseSystemPasswordChar = true;
        var keyShow = new CheckBox { Text = Lang.T("settings.show"), AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(S(8), 0, 0, 0) };
        keyShow.CheckedChanged += (_, _) => key.UseSystemPasswordChar = !keyShow.Checked;
        var keyCopy = FieldButton(Lang.T("images.copy"), key);
        keyCopy.Click += (_, _) => { if (swapKey.Length > 0) Clipboard.SetText(swapKey); };
        keys.Controls.Add(Section("Local AI (LLAMA_SWAP_KEY)"));
        keys.Controls.Add(HintLabel(Lang.T("settings.theKeyForVs"), width));
        keys.Controls.Add(TextLine(key, keyCopy, keyShow));

        // ---------------- Reiter „Ports“
        var ports = NewPage();
        swapPort = PortBox();
        mcpPort = PortBox();
        searchPort = PortBox();
        swapPort.ReadOnly = mcpPort.ReadOnly = searchPort.ReadOnly = changePorts == null;
        int portCaption = new[] { "llama-swap", Lang.T("images.imageMcp"), "SearXNG" }.Max(t => TextRenderer.MeasureText(t, Font).Width) + S(12);
        Label PortCaption(string text) => new() { Text = text, AutoSize = false, Width = portCaption, Height = S(32), TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        ports.Controls.Add(Section("Ports"));
        ports.Controls.Add(TextLine(PortCaption("llama-swap"), swapPort, PortDefault(Lang.T("settings.default0", LocalPorts.DefaultSwap))));
        ports.Controls.Add(TextLine(PortCaption(Lang.T("images.imageMcp")), mcpPort, PortDefault(Lang.T("settings.default0", LocalPorts.DefaultMcp))));
        ports.Controls.Add(TextLine(PortCaption("SearXNG"), searchPort, PortDefault(Lang.T("settings.default0", LocalPorts.DefaultSearch))));
        ports.Controls.Add(HintLabel(Lang.T("settings.onlyChangeIfAnother") +
            Lang.T("settings.onTheNewPorts"), width));
        ports.Controls.Add(HintLabel(Lang.T("settings.chatAndTranslateOn") +
            Lang.T("settings.menuVsCodeConfiguration"), width));

        // ---------------- Reiter „Fuchs“
        var fox = NewPage();
        assistant = new CheckBox { Text = Lang.T("settings.showFox"), AutoSize = true, Margin = new Padding(0, S(6), 0, 0) };
        fox.Controls.Add(Section(Lang.T("settings.fox")));
        fox.Controls.Add(assistant);
        foxOnlyStatus = new CheckBox { Text = Lang.T("settings.fox.onlyStatus"), AutoSize = true, Margin = new Padding(0, S(6), 0, 0) };
        fox.Controls.Add(foxOnlyStatus);
        fox.Controls.Add(HintLabel(Lang.T("settings.fox.hint"), width));

        foxPose = Dropdown(S(300), AssistantIdle.PoseChoices.Select(p => Lang.T("settings.fox.pose." + p)).ToArray());   // Reihenfolge wie PoseChoices
        foxPace = Dropdown(S(300), Enum.GetValues<AssistantPace>().Select(p => Lang.T("settings.fox.pace." + p.ToString().ToLowerInvariant())).ToArray());   // Reihenfolge wie AssistantPace
        foxSleep = Dropdown(S(300), AssistantIdle.SleepChoices.Select(m => m == 0 ? Lang.T("settings.fox.sleep.never") : Lang.T("settings.fox.sleep.after", m)).ToArray());
        int foxCaption = new[] { Lang.T("settings.fox.pose"), Lang.T("settings.fox.pace"), Lang.T("settings.fox.sleep") }.Max(t => TextRenderer.MeasureText(t, Font).Width) + S(12);
        Label FoxCaption(string text) => new() { Text = text, AutoSize = false, Width = foxCaption, Height = S(32), TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        fox.Controls.Add(Section(Lang.T("settings.fox.idle")));
        fox.Controls.Add(TextLine(FoxCaption(Lang.T("settings.fox.pose")), foxPose));
        fox.Controls.Add(HintLabel(Lang.T("settings.fox.idle.hint"), width));
        foreach (string game in AssistantIdle.AllGames)
        {
            var box = new CheckBox { Text = Lang.T("settings.fox.game." + game), AutoSize = true, Margin = new Padding(0, S(6), 0, 0) };
            foxGames.Add((game, box));
            fox.Controls.Add(box);
        }

        fox.Controls.Add(Section(Lang.T("settings.fox.times")));
        fox.Controls.Add(TextLine(FoxCaption(Lang.T("settings.fox.pace")), foxPace));
        fox.Controls.Add(TextLine(FoxCaption(Lang.T("settings.fox.sleep")), foxSleep));
        fox.Controls.Add(HintLabel(Lang.T("settings.fox.sleep.hint"), width));

        // ---------------- Reiterleiste oben
        var tabBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = S(50), ColumnCount = TabNames.Length, RowCount = 1, Padding = new Padding(S(20), S(12), S(20), 0),
        };
        for (int i = 0; i < TabNames.Length; i++)
        {
            tabBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / TabNames.Length));
            var b = MakeButton(TabNames[i], ThemeColors.Surface);
            b.AutoSize = false;
            b.Dock = DockStyle.Fill;
            b.Padding = Padding.Empty;
            b.Margin = new Padding(i == 0 ? 0 : S(3), 0, i == TabNames.Length - 1 ? 0 : S(3), 0);
            int index = i;
            b.Click += (_, _) => ShowTab(index);
            tabs.Add(b);
            tabBar.Controls.Add(b, i, 0);
        }

        // ---------------- Knopfleiste unten
        var save = MakeButton(Lang.T("images.save"), ThemeColors.AccentDark);
        var closeButton = MakeButton(Lang.T("images.close"), ThemeColors.Surface);
        save.Click += (_, _) => Save();
        closeButton.Click += (_, _) => Close();
        CancelButton = closeButton;
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(0, S(12), S(12), 0),
        };
        buttons.Controls.AddRange(new Control[] { save, closeButton });
        status = new Label { Dock = DockStyle.Fill, ForeColor = ThemeColors.Dimmed, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(S(20), 0, S(8), 0) };
        var bar = new Panel { Dock = DockStyle.Bottom, Height = S(60), BackColor = ThemeColors.Surface };
        bar.Controls.Add(status);
        bar.Controls.Add(buttons);
        bar.Paint += (_, e) => { using var p = new Pen(ThemeColors.Border); e.Graphics.DrawLine(p, 0, 0, bar.Width, 0); };

        var content = new Panel { Dock = DockStyle.Fill };
        foreach (Panel page in pages) content.Controls.Add(page);
        Controls.Add(content);
        Controls.Add(tabBar);
        Controls.Add(bar);

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Tab && e.Control)   // Strg+Tab / Strg+Umschalt+Tab: nächster / voriger Reiter
            {
                ShowTab((activeTab + (e.Shift ? pages.Count - 1 : 1)) % pages.Count);
                e.Handled = true;
            }
        };

        // Fenster so hoch wie die längste Seite: keine Bildlaufleiste (die Seiten wachsen nicht mit Nutzereinträgen)
        Load += (_, _) =>
        {
            int page = pages.Max(p => p.Controls[0].GetPreferredSize(Size.Empty).Height);
            ClientSize = new Size(ClientSize.Width, Math.Min(tabBar.Height + page + bar.Height, Screen.FromControl(this).WorkingArea.Height - S(60)));
        };

        Fill();
        ShowTab(Math.Clamp(startTab, 0, pages.Count - 1));
        Shown += (_, _) => ActiveControl = null;   // kein vorausgewähltes (blau markiertes) Feld
    }

    /// <summary>Neue Seite (für den nächsten Reiter): Spalte mit Bildlauf im Inhaltsbereich.</summary>
    private FlowLayoutPanel NewPage()
    {
        var column = Column();
        column.Padding = new Padding(S(20), S(2), S(20), S(16));
        var page = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Visible = false };
        page.Controls.Add(column);
        pages.Add(page);
        return column;
    }

    private void ShowTab(int index)
    {
        activeTab = index;
        for (int i = 0; i < pages.Count; i++)
        {
            bool active = i == index;
            pages[i].Visible = active;
            tabs[i].BackColor = active ? ThemeColors.AccentDark : ThemeColors.Surface;
            tabs[i].FlatAppearance.BorderColor = active ? ThemeColors.Accent : ThemeColors.Border;
            tabs[i].FlatAppearance.MouseOverBackColor = active ? ThemeColors.AccentHover : ThemeColors.Border;
        }
    }

    private NumberBox PortBox() => new()
    {
        Minimum = 1024, Maximum = 65535, Width = S(100), Margin = new Padding(S(8), S(4), 0, 0),
    };

    private Label PortDefault(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(S(10), S(8), 0, 0),
    };

    private Label HintLabel(string text, int width) => new()
    {
        Text = text, AutoSize = true, MaximumSize = new Size(width, 0), ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, S(2), 0, S(4)),
    };

    private void KeyBlock(FlowLayoutPanel page, string title, string variable, string hint, string url, string urlText, int width)
    {
        var field = Input(Lang.T("settings.notSet"), S(440));
        field.UseSystemPasswordChar = true;
        var show = new CheckBox { Text = Lang.T("settings.show"), AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(S(8), 0, 0, 0) };
        show.CheckedChanged += (_, _) => field.UseSystemPasswordChar = !show.Checked;
        var copy = FieldButton(Lang.T("images.copy"), field);
        copy.Click += (_, _) => { if (field.Text.Trim().Length > 0) Clipboard.SetText(field.Text.Trim()); };
        var link = new LinkLabel { Text = urlText, AutoSize = true, LinkColor = ThemeColors.Accent, ActiveLinkColor = ThemeColors.Text, Margin = new Padding(0, S(4), 0, 0) };
        link.LinkClicked += (_, _) => Open(url);
        page.Controls.Add(Section(title));
        page.Controls.Add(HintLabel(hint, width));
        page.Controls.Add(TextLine(field, copy, show));
        page.Controls.Add(link);
        keyFields.Add((variable, field));
    }

    /// <summary>Gespeicherte Werte in die Felder.</summary>
    private void Fill()
    {
        theme.SelectedIndex = (int)Appearance.Theme;
        shape.SelectedIndex = (int)Appearance.Shape;
        accent.Selected = Appearance.Accent;
        language.SelectedIndex = Math.Max(0, Lang.Choices.ToList().FindIndex(c => c.Value == Lang.Setting));
        autostart.Checked = Autostart.Active;
        assistant.Checked = AssistantSettings.Enabled;
        AssistantIdle idle = AssistantSettings.Idle;
        foreach (var (game, box) in foxGames) box.Checked = idle.Games.Contains(game);
        foxOnlyStatus.Checked = AssistantSettings.OnlyWithStatus;
        foxPose.SelectedIndex = Array.IndexOf(AssistantIdle.PoseChoices, idle.Pose);
        foxPace.SelectedIndex = (int)idle.Pace;
        int sleep = Array.IndexOf(AssistantIdle.SleepChoices, idle.SleepMinutes);
        foxSleep.SelectedIndex = sleep >= 0 ? sleep : Array.IndexOf(AssistantIdle.SleepChoices, AssistantIdle.Default.SleepMinutes);
        foreach (var (name, field) in keyFields) field.Text = AccessKeys.Read(name) ?? "";
        swapPort.Value = LocalPorts.Swap;
        mcpPort.Value = LocalPorts.Mcp;
        searchPort.Value = LocalPorts.Search;
    }

    private async void Save()
    {
        var problems = new List<string>();
        try
        {
            // gemeinsam für alle Local-AI-Programme; der Tray färbt über Appearance.Changed um
            Appearance.Save((AppTheme)Math.Max(0, theme.SelectedIndex), (AppShape)Math.Max(0, shape.SelectedIndex), accent.Selected);
        }
        catch (Exception ex) { problems.Add(Lang.T("settings.design") + ex.Message); }
        try
        {
            if (autostart.Checked != Autostart.Active) Autostart.Set(autostart.Checked);
        }
        catch (Exception ex) { problems.Add(Lang.T("settings.autostart") + ex.Message); }
        try
        {
            AssistantSettings.Idle = new AssistantIdle(foxGames.Where(g => g.Box.Checked).Select(g => g.Game).ToArray(),
                (AssistantPace)Math.Max(0, foxPace.SelectedIndex), AssistantIdle.SleepChoices[Math.Max(0, foxSleep.SelectedIndex)],
                AssistantIdle.PoseChoices[Math.Max(0, foxPose.SelectedIndex)]);
            AssistantSettings.OnlyWithStatus = foxOnlyStatus.Checked;
            AssistantSettings.Enabled = assistant.Checked;
        }
        catch (Exception ex) { problems.Add(Lang.T("settings.fox") + ": " + ex.Message); }
        try
        {
            foreach (var (name, field) in keyFields) AccessKeys.Set(name, field.Text);
        }
        catch (Exception ex) { problems.Add(Lang.T("settings.accessKeys2") + ex.Message); }
        bool portsChanged = changePorts != null && ((int)swapPort.Value != LocalPorts.Swap || (int)mcpPort.Value != LocalPorts.Mcp
                                                    || (int)searchPort.Value != LocalPorts.Search);
        if (portsChanged)
        {
            ShowStatus(Lang.T("settings.changingPortsTheServices"), ThemeColors.Dimmed);
            if (await changePorts!((int)swapPort.Value, (int)mcpPort.Value, (int)searchPort.Value) is string e) problems.Add(Lang.T("settings.ports") + e);
            if (IsDisposed) return;
            swapPort.Value = LocalPorts.Swap;   // bei einem Fehler die gültigen Werte zeigen
            mcpPort.Value = LocalPorts.Mcp;
            searchPort.Value = LocalPorts.Search;
        }

        if (problems.Count == 0)
            ShowStatus(portsChanged ? Lang.T("settings.savedPortsLlamaSwap", LocalPorts.Swap, LocalPorts.Mcp, LocalPorts.Search)
                                    : Lang.T("settings.savedNewKeysApply"), ThemeColors.Green);
        else
            ShowStatus(Lang.T("settings.notEverythingSaved") + string.Join(" · ", problems), ThemeColors.Red);

        // Sprache zuletzt: gilt erst nach einem Neustart, der die Modelle beendet
        bool languageChanged = false;
        try { languageChanged = Lang.Save(Lang.Choices[Math.Max(0, language.SelectedIndex)].Value); }
        catch (Exception ex) { ShowStatus(Lang.T("settings.notEverythingSaved") + Lang.T("settings.language") + ": " + ex.Message, ThemeColors.Red); }
        if (languageChanged && MessageBox.Show(this, Lang.T("settings.language.restart"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            RestartRequested?.Invoke();
    }

    /// <summary>Neustart gewünscht (nach dem Sprachwechsel).</summary>
    public event Action? RestartRequested;

    private void CreateShortcut()
    {
        try
        {
            Autostart.DesktopShortcut();
            ShowStatus(Lang.T("settings.shortcutLocalAiManager"), ThemeColors.Green);
        }
        catch (Exception ex) { ShowStatus(Lang.T("settings.shortcutNotCreated") + ex.Message, ThemeColors.Red); }
    }

    private void ShowStatus(string text, Color color)
    {
        status.ForeColor = color;
        status.Text = text;
    }
}
