using System.Diagnostics;

namespace Local_AI_Manager;

/// <summary>
/// Tray-Icon mit LED, Menü und Statusfenster (Windows). Der Ablauf selbst (Status, Start, Updates, Strata, Beenden)
/// steckt im Kern (ManagerController); hier nur Oberfläche, Meldungen und Fenster.
/// </summary>
internal sealed class TrayApp : ApplicationContext, IManagerHost
{
    private readonly NotifyIcon tray;
    private readonly ContextMenuStrip menu;
    private readonly ToolStripMenuItem startItem, stopItem, assistantItem;
    private readonly ToolStripMenuItem[] comfyItems;   // nur mit ComfyUI wählbar
    private readonly System.Windows.Forms.Timer tick;
    private readonly ManagerController controller;
    private readonly Icon basis;
    private readonly Dictionary<Led, Icon> ledIcons = new();
    private readonly SynchronizationContext ui;
    private readonly RegisteredWaitHandle waitForShow;

    private StatusWindow? window;
    private AssistantWindow? assistant;   // Fuchs, null = ausgeschaltet
    private Led? currentLed;

    public TrayApp(EventWaitHandle show, string? newKey = null)
    {
        Autostart.Relocate();
        // Gemeinsames Aussehen aller Local-AI-Programme; ohne appearance.json gilt das bisherige Design des Managers
        Appearance.Load(UserSettings.Theme);
        Appearance.Watch();
        ThemeColors.Use();   // vor dem Anlegen von Menü und Fenstern: sie übernehmen die Farben beim Erstellen
        controller = new ManagerController(this);
        basis = Icons.Base();
        foreach (Led l in Enum.GetValues<Led>())
            ledIcons[l] = Icons.WithLed(basis, ThemeColors.TrayLed(l));

        menu = new ContextMenuStrip { Renderer = new MenuRenderer(), ShowImageMargin = true, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text };
        // Das erste Steuerelement richtet den UI-SynchronizationContext ein.
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        ToolStripMenuItem status = Item(Lang.T("tray.openStatusWindow"), (_, _) => ShowWindow());
        status.Font = new Font(menu.Font, FontStyle.Bold);
        menu.Items.Add(status);
        menu.Items.Add(Item(Lang.T("tray.openChat"), (_, _) => OpenChat()));
        menu.Items.Add(Item(Lang.T("tray.openTranslate"), (_, _) => OpenTranslate()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item(Lang.T("tray.models"), (_, _) => ManageLlamaModels()));
        menu.Items.Add(Item(Lang.T("tray.strataModels"), async (_, _) => await controller.ManageStrataAsync()));
        // NPU (FastFlowLM): nur auf Rechnern mit AMD Ryzen AI 300/400 oder wenn FastFlowLM schon installiert ist
        if (Updater.Shown(Tool.Flm))
            menu.Items.Add(Item(Lang.T("tray.npuModelsFastflowlm"), (_, _) => ManageLlamaModels(npu: true)));
        ToolStripMenuItem imagesItem = Item(Lang.T("tray.comfyuiRecipes"), async (_, _) => await ManageImagesAsync());
        menu.Items.Add(imagesItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item(Lang.T("tray.llamaSwapInterfaceBrowser"), (_, _) => OpenSignIn("/ui/")));
        ToolStripMenuItem comfyItem = Item("ComfyUI (Browser)", async (_, _) => await OpenComfyAsync());
        menu.Items.Add(comfyItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item(Lang.T("tray.unloadAllModelsGpu"), async (_, _) => await controller.UnloadAllAsync()));
        startItem = Item(Lang.T("tray.startAiServices"), async (_, _) => await controller.StartSwapAsync());
        stopItem = Item(Lang.T("tray.stopAiServices"), async (_, _) => await controller.ExitAllAsync());
        menu.Items.Add(startItem);
        menu.Items.Add(stopItem);
        ToolStripMenuItem mcpItem = Item(Lang.T("tray.restartImageMcp"), (_, _) => controller.RestartImageMcp());
        menu.Items.Add(mcpItem);
        comfyItems = new[] { imagesItem, comfyItem, mcpItem };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item(Lang.T("tray.copyApiKey"), (_, _) => CopyKey()));
        menu.Items.Add(Item(Lang.T("tray.vsCodeConfig"), (_, _) => OpenVsCode()));
        menu.Items.Add(Item(Lang.T("tray.checkForUpdates"), async (_, _) => await controller.CheckUpdatesAsync()));
        assistantItem = Item(Lang.T("tray.showFox"), (_, _) => ToggleAssistant());
        menu.Items.Add(assistantItem);
        menu.Items.Add(Item(Lang.T("tray.settings"), (_, _) => OpenSettings()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item(Lang.T("tray.quitAiIsStopped"), async (_, _) => await ExitAsync()));
        // KI-Dienste = llama-swap mit allen Modellen und der Bild-MCP (startet und endet mit llama-swap)
        startItem.ToolTipText = Lang.T("tray.startLlamaSwapThe");
        stopItem.ToolTipText = Lang.T("tray.stopLlamaSwapAll");
        menu.ShowItemToolTips = true;
        menu.Opening += (_, _) =>
        {
            UpdateServiceItems(SwapClient.ProcessRunning());
            assistantItem.Checked = AssistantSettings.Enabled;
        };

        tray = new NotifyIcon
        {
            Icon = ledIcons[Led.Red],
            Text = "Local AI Manager",
            ContextMenuStrip = menu,
            Visible = true,
        };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleWindow(); };

        // Zweiter Programmstart -> Statusfenster der laufenden Instanz zeigen
        waitForShow = ThreadPool.RegisterWaitForSingleObject(show,
            (_, _) => ui.Post(_ => ShowWindow(), null), null, Timeout.Infinite, false);

        tick = new System.Windows.Forms.Timer { Interval = 1500 };
        tick.Tick += async (_, _) => await RefreshDisplayAsync();
        tick.Start();

        Microsoft.Win32.SystemEvents.SessionEnding += OnSessionEnding;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        // Aussehen geändert (hier, in Chat oder Translate): Ereignis kommt aus einem anderen Thread
        Appearance.Changed += OnAppearanceChanged;
        AssistantSettings.Changed += ApplyAssistant;
        ApplyAssistant();

        // Eigene ComfyUI-Knoten verknüpfen (auch nach Verschieben/Kopieren des Local_AI-Ordners)
        controller.CheckCustomNodes();

        // Fehlende Teile anbieten, dann llama-swap starten (erst nach dem Aufbau der Nachrichtenschleife)
        ui.Post(async _ => await controller.StartSequenceAsync(newKey), null);
        _ = RefreshDisplayAsync();
    }

    private LlamaManagerWindow? llamaWindow;

    /// <summary>
    /// Modelle verwalten (Reiter llama.cpp, Strata, exllamav3, FastFlowLM: hinzufügen, einstellen, VRAM, entfernen). Das Fenster startet
    /// llama-swap nach jeder Änderung selbst neu; es bleibt offen, ohne das Tray-Menü zu blockieren.
    /// </summary>
    private void ManageLlamaModels(bool npu = false)
    {
        if (!File.Exists(Paths.SwapConfig)) { Hint(Lang.T("manager.configYamlMissing") + Paths.SwapConfig, HintKind.Error); return; }
        if (llamaWindow is { IsDisposed: false })
        {
            if (llamaWindow.WindowState == FormWindowState.Minimized) llamaWindow.WindowState = FormWindowState.Normal;
            llamaWindow.Activate();
            if (npu) _ = llamaWindow.ShowNpuAsync();
            return;
        }
        llamaWindow = new LlamaManagerWindow(basis, controller.Swap, controller.RestartSwapAsync, controller.ManageStrataAsync, controller.UpdateAsync, npu);
        llamaWindow.FormClosed += (_, _) => { llamaWindow = null; _ = RefreshDisplayAsync(); };
        llamaWindow.Show();
    }

    /// <summary>Local AI Chat starten (liegt neben dem Manager; bauen mit Chat\build.bat).</summary>
    private void OpenChat()
    {
        string exe = Path.Combine(Paths.Root, "Local_AI_Chat.exe");
        if (!File.Exists(exe)) { Hint(Lang.T("tray.localAiChatExe"), HintKind.Warning); return; }
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Paths.Root }); }
        catch (Exception ex) { Hint(Lang.T("tray.chatDoesNotStart") + ex.Message, HintKind.Error); }
    }

    /// <summary>
    /// Local AI Translate starten (liegt neben dem Manager; bauen mit Translate\build.bat).
    /// Läuft er schon im Tray, holt der zweite Start nur sein Fenster nach vorn.
    /// </summary>
    private void OpenTranslate()
    {
        string exe = Path.Combine(Paths.Root, "Local_AI_Translate.exe");
        if (!File.Exists(exe)) { Hint(Lang.T("tray.localAiTranslateExe"), HintKind.Warning); return; }
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Paths.Root }); }
        catch (Exception ex) { Hint(Lang.T("tray.translateDoesNotStart") + ex.Message, HintKind.Error); }
    }

    private ImagesWindow? imagesWindow;

    /// <summary>
    /// ComfyUI – Rezepte &amp; Modelle: Rezepte ein-/ausschalten und einstellen, Modelldateien laden/prüfen/löschen, Figuren (LoRAs).
    /// Das Fenster startet den Bild-MCP nach Änderungen selbst neu und blockiert das Tray-Menü nicht.
    /// </summary>
    private async Task ManageImagesAsync()
    {
        if (!await controller.EnsureComfyAsync()) return;
        if (imagesWindow is { IsDisposed: false })
        {
            if (imagesWindow.WindowState == FormWindowState.Minimized) imagesWindow.WindowState = FormWindowState.Normal;
            imagesWindow.Activate();
            return;
        }
        imagesWindow = new ImagesWindow(basis, () => controller.ImageMcp.Restart(), controller.ImageMcp);
        imagesWindow.FormClosed += (_, _) => { imagesWindow = null; _ = RefreshDisplayAsync(); };
        imagesWindow.Show();
    }

    private ToolStripMenuItem Item(string text, EventHandler click)
    {
        var p = new ToolStripMenuItem(text) { ForeColor = ThemeColors.Text };
        p.Click += click;
        return p;
    }

    // ------------------------------------------------------------------ Status

    public async Task RefreshDisplayAsync()
    {
        bool visible = window is { Visible: true };
        AppState? z = await controller.RefreshAsync(visible);
        if (z == null) return;
        int ticks = z.TextLive != null ? 1000 : 1500;    // während einer Antwort schneller aktualisieren
        if (tick.Interval != ticks) tick.Interval = ticks;
        if (currentLed != z.Led)
        {
            tray.Icon = ledIcons[z.Led];
            currentLed = z.Led;
        }
        tray.Text = z.ShortText();
        UpdateServiceItems(z.SwapRunning || z.SwapStarting);
        assistant?.Update(z);
        if (window is { IsDisposed: false })
        {
            if (z.ModelList != null) window.SetModels(z.ModelList);
            if (window.Visible) window.Display(z);
        }
    }

    // ------------------------------------------------------------------ Fenster

    private void ToggleWindow()
    {
        if (window is { Visible: true }) window.Hide();
        else ShowWindow();
    }

    public void ShowStatus() => ShowWindow();

    private void ShowWindow()
    {
        if (window == null || window.IsDisposed)
        {
            window = new StatusWindow(menu, basis);
            window.LoadClicked += id => _ = controller.LoadModelAsync(id);
            window.ChatClicked += OpenChat;
            window.TranslateClicked += OpenTranslate;
            window.ModelsClicked += () => ManageLlamaModels();
            window.ImagesClicked += async () => await ManageImagesAsync();
            window.UnloadClicked += id => _ = controller.UnloadModelAsync(id);
            window.UpdateClicked += w => _ = controller.UpdateAsync(w);
            window.UninstallClicked += w => _ = controller.UninstallAsync(w);
            window.DeleteOldClicked += w => _ = controller.DeleteOldAsync(w);
            window.RollbackClicked += w => _ = controller.RollbackAsync(w);
            window.RestartSwapClicked += () => _ = controller.RestartSwapNowAsync();
            window.ProgramUpdateClicked += key => _ = UpdateProgramsAsync(key);
        }
        if (!window.Visible)
        {
            window.PositionBottomRight();
            window.Show();
        }
        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
        window.Activate();
        controller.WindowOpened();
        _ = RefreshDisplayAsync();
    }

    // ------------------------------------------------------------------ Fuchs

    /// <summary>Fuchs nach der Einstellung zeigen oder entfernen.</summary>
    private void ApplyAssistant()
    {
        if (!AssistantSettings.Enabled)
        {
            assistant?.Dispose();
            assistant = null;
            return;
        }
        if (assistant != null) return;
        try
        {
            assistant = new AssistantWindow(menu, basis, () => window);
            assistant.Clicked += ToggleWindow;
        }
        catch (Exception ex) { ManagerLog.Write("Fuchs startet nicht: " + ex); }   // Beiwerk: der Manager läuft auch ohne ihn
    }

    private void ToggleAssistant()
    {
        try { AssistantSettings.Enabled = !AssistantSettings.Enabled; }
        catch (Exception ex) { Hint(Lang.T("settings.notEverythingSaved") + ex.Message, HintKind.Error); }
    }

    // ------------------------------------------------------------------ Meldungen (IManagerHost)

    public void Hint(string text, HintKind kind)
    {
        if (kind == HintKind.Error) assistant?.ReportError(text);
        tray.ShowBalloonTip(3000, "Local AI Manager", text,
                            kind switch { HintKind.Error => ToolTipIcon.Error, HintKind.Warning => ToolTipIcon.Warning, _ => ToolTipIcon.Info });
    }

    public Task<bool> AskAsync(string title, string text) =>
        Task.FromResult(MessageBox.Show(text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes);

    public Task<bool> ConfirmAsync(string title, string text) =>
        Task.FromResult(MessageBox.Show(text, title, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) == DialogResult.OK);

    public Task<bool[]?> ChooseAsync(string title, string text, IReadOnlyList<(string Label, string? Hint)> options, string okText)
    {
        using var dialog = new ChoiceDialog(title, text, options, okText, basis);
        dialog.ShowDialog();
        return Task.FromResult(dialog.Choice);
    }

    public Task MessageAsync(string title, string text, HintKind kind)
    {
        MessageBox.Show(text, title, MessageBoxButtons.OK,
                        kind switch { HintKind.Error => MessageBoxIcon.Error, HintKind.Warning => MessageBoxIcon.Warning, _ => MessageBoxIcon.Information });
        return Task.CompletedTask;
    }

    public Task ShowNewKeyAsync(string key)
    {
        try { Clipboard.SetText(key); } catch { }
        MessageBox.Show(Lang.T("tray.anApiKeyWas") +
                        Lang.T("tray.llamaSwapKeyN") + key + Lang.T("tray.nNitIsIn") +
                        Lang.T("tray.needTheSameKey"),
                        Lang.T("tray.localAiManagerApi"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        return Task.CompletedTask;
    }

    public Task SetupAsync(IReadOnlyList<Tool> missingList)
    {
        using var dialog = new SetupDialog(controller.Updater, controller.Swap, missingList, basis);
        dialog.ShowDialog();
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ Befehle

    private SettingsWindow? settingsWindow;
    private VsCodeWindow? vsCodeWindow;

    /// <summary>Modell-Einträge für VS Code anzeigen; ein offenes Fenster wird neu erzeugt (aktueller Stand).</summary>
    private void OpenVsCode()
    {
        if (!File.Exists(Paths.SwapConfig)) { Hint(Lang.T("manager.configYamlMissing") + Paths.SwapConfig, HintKind.Error); return; }
        vsCodeWindow?.Close();
        vsCodeWindow = new VsCodeWindow(basis);
        vsCodeWindow.FormClosed += (s, _) => { if (ReferenceEquals(s, vsCodeWindow)) vsCodeWindow = null; };
        vsCodeWindow.Show();
    }

    /// <summary>Einstellungen: Design, Autostart, Desktop-Verknüpfung, Zugangsschlüssel.</summary>
    private void OpenSettings()
    {
        if (settingsWindow is { IsDisposed: false })
        {
            if (settingsWindow.WindowState == FormWindowState.Minimized) settingsWindow.WindowState = FormWindowState.Normal;
            settingsWindow.Activate();
            return;
        }
        settingsWindow = new SettingsWindow(basis, controller.Swap.Key, controller.ChangePortsAsync);
        settingsWindow.FormClosed += (_, _) => settingsWindow = null;
        settingsWindow.RestartRequested += () => _ = RestartAsync();
        settingsWindow.Show();
    }

    /// <summary>„KI-Dienste starten“ nur, wenn llama-swap nicht läuft; „stoppen“ nur, wenn es läuft.</summary>
    private void UpdateServiceItems(bool running)
    {
        startItem.Enabled = !running;
        stopItem.Enabled = running;
        bool comfy = Setup.ComfyPresent();
        foreach (ToolStripMenuItem i in comfyItems)
        {
            i.Enabled = comfy;
            i.ToolTipText = comfy ? null : Lang.T("tray.comfyuiIsNotInstalled");
        }
    }

    // ------------------------------------------------------------------ Design

    /// <summary>
    /// Aussehen nach der gemeinsamen Einstellung: alle offenen Fenster samt Menü umfärben, Titelleisten und Fensterecken
    /// anpassen und neu zeichnen (die Form wirkt beim Zeichnen).
    /// </summary>
    private void ApplyTheme()
    {
        ColorScheme old = ThemeColors.Current;
        bool recolor = ThemeColors.Use();
        var all = new List<Control> { menu };
        foreach (Form f in Application.OpenForms) all.Add(f);
        foreach (Form? f in new Form?[] { window, llamaWindow, imagesWindow, settingsWindow })
            if (f != null) all.Add(f);
        foreach (Control c in all.Distinct())
        {
            if (c.IsDisposed) continue;
            if (recolor) ThemeColors.Recolor(c, old, ThemeColors.Current);
            Skin.Refresh(c);   // Rahmen, Ecken und Bildlaufleisten (auch bei reinem Wechsel der Form)
        }
    }

    private void OnAppearanceChanged() => ui.Post(_ => ApplyTheme(), null);

    /// <summary>Windows wurde zwischen Hell und Dunkel umgestellt („Wie System“) oder die Akzentfarbe geändert („Wie Windows“).</summary>
    private void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color)) return;
        Appearance.SystemAccentChanged();   // bei „Wie Windows“ → OnAppearanceChanged
        if (Appearance.Theme == AppTheme.System) ApplyTheme();
    }

    /// <summary>API-Key von llama-swap (LLAMA_SWAP_KEY) kopieren – für VS Code, den Chat auf dem Notebook usw.</summary>
    private void CopyKey()
    {
        if (controller.Swap.Key.Length == 0) { Hint(Lang.T("tray.noApiKeyIs"), HintKind.Warning); return; }
        try
        {
            Clipboard.SetText(controller.Swap.Key);
            Hint(Lang.T("tray.apiKeyInThe"), HintKind.Info);
        }
        catch (Exception ex) { Hint(Lang.T("tray.copyingFailed") + ex.Message, HintKind.Error); }
    }

    /// <summary>
    /// Seite von llama-swap öffnen und den Key für das Anmeldeformular kurz in die Zwischenablage legen (nicht in den
    /// Verlauf Win+V, nicht in die Cloud); danach wieder leeren, sofern dort noch der Key steht.
    /// </summary>
    private async void OpenSignIn(string path)
    {
        Open(controller.SwapUrl(path));
        string key = controller.Swap.Key;
        if (key.Length == 0) return;
        try
        {
            var data = new DataObject();
            data.SetText(key);
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", false, new MemoryStream(new byte[4]));
            data.SetData("CanIncludeInClipboardHistory", false, new MemoryStream(BitConverter.GetBytes(0)));
            data.SetData("CanUploadToCloudClipboard", false, new MemoryStream(BitConverter.GetBytes(0)));
            Clipboard.SetDataObject(data, true);
            Hint(Lang.T("tray.apiKeyForSignIn"), HintKind.Info);
            await Task.Delay(ManagerController.SignInKeyTime);
            if (Clipboard.ContainsText() && Clipboard.GetText() == key) Clipboard.Clear();
        }
        catch (Exception ex) { Hint(Lang.T("tray.copyingFailed") + ex.Message, HintKind.Error); }
    }

    /// <summary>ComfyUI erst laden (ggf. mit Rückfrage), dann über die Weiterleitung des Managers öffnen (ohne Anmeldung).</summary>
    private async Task OpenComfyAsync()
    {
        if (!await controller.PrepareComfyBrowserAsync()) return;
        if (controller.ComfyBrowserUrl() is string url) Open(url);
        else OpenSignIn("/comfyui/");
    }

    private void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Hint(Lang.T("tray.openingFailed") + ex.Message, HintKind.Error); }
    }

    /// <summary>Programm beenden: vorher alle Modelle entladen und llama-swap stoppen.</summary>
    private async Task ExitAsync()
    {
        tick.Stop();
        tray.Text = Lang.T("tray.localAiManagerShutting");
        tray.Icon = ledIcons[Led.Yellow];
        assistant?.Dispose();
        assistant = null;
        window?.Hide();
        await controller.ShutdownAsync();
        Exit();
    }

    private async Task UpdateProgramsAsync(string key)
    {
        // Pfad vor dem Tausch merken: danach heißt die laufende exe *.old
        string exe = Path.Combine(Paths.Root, "Local_AI_Manager.exe");
        if (await controller.UpdateProgramsAsync(key)) await RestartAsync(exe);
    }

    /// <summary>Neu starten (nach dem Sprachwechsel): wie Beenden, danach eine neue Instanz mit --restart,
    /// die wartet, bis diese beendet ist.</summary>
    private async Task RestartAsync(string? exe = null)
    {
        tick.Stop();
        tray.Text = Lang.T("tray.localAiManagerShutting");
        tray.Icon = ledIcons[Led.Yellow];
        settingsWindow?.Close();
        assistant?.Dispose();
        assistant = null;
        window?.Hide();
        await controller.ShutdownAsync();
        try { Process.Start(new ProcessStartInfo(exe ?? Environment.ProcessPath!, "--restart") { UseShellExecute = false }); }
        catch (Exception ex) { ManagerLog.Write("Neustart fehlgeschlagen: " + ex.Message); }
        Exit();
    }

    /// <summary>Windows faehrt herunter oder meldet ab: schnell alles stoppen.</summary>
    private void OnSessionEnding(object? sender, Microsoft.Win32.SessionEndingEventArgs e) => controller.SessionEnding();

    private void Exit()
    {
        Microsoft.Win32.SystemEvents.SessionEnding -= OnSessionEnding;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        Appearance.Changed -= OnAppearanceChanged;
        AssistantSettings.Changed -= ApplyAssistant;
        assistant?.Dispose();   // vor dem Statusfenster, auf dem er sitzen kann
        tick.Stop();
        waitForShow.Unregister(null);
        controller.Dispose();
        tray.Visible = false;
        tray.Dispose();
        window?.Dispose();
        ExitThread();
    }
}
