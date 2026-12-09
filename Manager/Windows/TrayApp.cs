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
    private readonly ToolStripMenuItem startItem, stopItem;
    private readonly ToolStripMenuItem[] comfyItems;   // nur mit ComfyUI wählbar
    private readonly System.Windows.Forms.Timer tick;
    private readonly ManagerController controller;
    private readonly Icon basis;
    private readonly Dictionary<Led, Icon> ledIcons = new();
    private readonly SynchronizationContext ui;
    private readonly RegisteredWaitHandle waitForShow;

    private StatusWindow? window;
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

        ToolStripMenuItem status = Item("Statusfenster öffnen", (_, _) => ShowWindow());
        status.Font = new Font(menu.Font, FontStyle.Bold);
        menu.Items.Add(status);
        menu.Items.Add(Item("Chat öffnen", (_, _) => OpenChat()));
        menu.Items.Add(Item("Translate öffnen", (_, _) => OpenTranslate()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("Modelle …", (_, _) => ManageLlamaModels()));
        menu.Items.Add(Item("Strata-Modelle …", async (_, _) => await controller.ManageStrataAsync()));
        // NPU (FastFlowLM): nur auf Rechnern mit AMD Ryzen AI 300/400 oder wenn FastFlowLM schon installiert ist
        if (Updater.Shown(Tool.Flm))
            menu.Items.Add(Item("NPU-Modelle (FastFlowLM) …", (_, _) => ManageLlamaModels(npu: true)));
        ToolStripMenuItem imagesItem = Item("ComfyUI - Rezepte …", async (_, _) => await ManageImagesAsync());
        menu.Items.Add(imagesItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("llama-swap-Oberfläche (Browser)", (_, _) => Open(controller.WithKey("/ui/"))));
        ToolStripMenuItem comfyItem = Item("ComfyUI (Browser)", (_, _) => Open(controller.WithKey("/comfyui/")));
        menu.Items.Add(comfyItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("Alle Modelle entladen (GPU frei)", async (_, _) => await controller.UnloadAllAsync()));
        startItem = Item("KI-Dienste starten", async (_, _) => await controller.StartSwapAsync());
        stopItem = Item("KI-Dienste stoppen", async (_, _) => await controller.ExitAllAsync());
        menu.Items.Add(startItem);
        menu.Items.Add(stopItem);
        ToolStripMenuItem mcpItem = Item("Bild-MCP neu starten", (_, _) => controller.RestartImageMcp());
        menu.Items.Add(mcpItem);
        comfyItems = new[] { imagesItem, comfyItem, mcpItem };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("API-Key kopieren", (_, _) => CopyKey()));
        menu.Items.Add(Item("VS-Code-Konfiguration …", (_, _) => OpenVsCode()));
        menu.Items.Add(Item("Nach Updates suchen", async (_, _) => await controller.CheckUpdatesAsync()));
        menu.Items.Add(Item("Einstellungen …", (_, _) => OpenSettings()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("Beenden (KI wird gestoppt)", async (_, _) => await ExitAsync()));
        // KI-Dienste = llama-swap mit allen Modellen und der Bild-MCP (startet und endet mit llama-swap)
        startItem.ToolTipText = "llama-swap starten; der Bild-MCP startet mit.";
        stopItem.ToolTipText = "llama-swap, alle Modelle und den Bild-MCP beenden. Der Manager bleibt im Tray.";
        menu.ShowItemToolTips = true;
        menu.Opening += (_, _) => UpdateServiceItems(SwapClient.ProcessRunning());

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
        if (!File.Exists(Paths.SwapConfig)) { Hint("config.yaml fehlt: " + Paths.SwapConfig, HintKind.Error); return; }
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
        if (!File.Exists(exe)) { Hint("Local_AI_Chat.exe fehlt – bauen mit Chat\\build.bat oder aus dem Release.", HintKind.Warning); return; }
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Paths.Root }); }
        catch (Exception ex) { Hint("Chat startet nicht: " + ex.Message, HintKind.Error); }
    }

    /// <summary>
    /// Local AI Translate starten (liegt neben dem Manager; bauen mit Translate\build.bat).
    /// Läuft er schon im Tray, holt der zweite Start nur sein Fenster nach vorn.
    /// </summary>
    private void OpenTranslate()
    {
        string exe = Path.Combine(Paths.Root, "Local_AI_Translate.exe");
        if (!File.Exists(exe)) { Hint("Local_AI_Translate.exe fehlt – bauen mit Translate\\build.bat oder aus dem Release.", HintKind.Warning); return; }
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Paths.Root }); }
        catch (Exception ex) { Hint("Translate startet nicht: " + ex.Message, HintKind.Error); }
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

    // ------------------------------------------------------------------ Meldungen (IManagerHost)

    public void Hint(string text, HintKind kind) =>
        tray.ShowBalloonTip(3000, "Local AI Manager", text,
                            kind switch { HintKind.Error => ToolTipIcon.Error, HintKind.Warning => ToolTipIcon.Warning, _ => ToolTipIcon.Info });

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
        MessageBox.Show("Für den Zugriff auf die lokale KI wurde ein API-Key erzeugt und als Benutzer-Umgebungsvariable " +
                        "LLAMA_SWAP_KEY gesetzt:\n\n" + key + "\n\nEr ist in der Zwischenablage. Andere Rechner (z. B. das Notebook) " +
                        "brauchen denselben Key. Laufende Programme wie VS Code sehen ihn erst nach einem Neustart.",
                        "Local AI Manager – API-Key", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
        if (!File.Exists(Paths.SwapConfig)) { Hint("config.yaml fehlt: " + Paths.SwapConfig, HintKind.Error); return; }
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
            i.ToolTipText = comfy ? null : "ComfyUI ist nicht installiert – im Statusfenster unter „Versionen“ installieren.";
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
        if (controller.Swap.Key.Length == 0) { Hint("Es ist kein API-Key gesetzt.", HintKind.Warning); return; }
        try
        {
            Clipboard.SetText(controller.Swap.Key);
            Hint("API-Key in der Zwischenablage.", HintKind.Info);
        }
        catch (Exception ex) { Hint("Kopieren ging nicht: " + ex.Message, HintKind.Error); }
    }

    private void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Hint("Öffnen fehlgeschlagen: " + ex.Message, HintKind.Error); }
    }

    /// <summary>Programm beenden: vorher alle Modelle entladen und llama-swap stoppen.</summary>
    private async Task ExitAsync()
    {
        tick.Stop();
        tray.Text = "Local AI Manager – wird beendet …";
        tray.Icon = ledIcons[Led.Yellow];
        window?.Hide();
        await controller.ShutdownAsync();
        Exit();
    }

    /// <summary>Windows faehrt herunter oder meldet ab: schnell alles stoppen.</summary>
    private void OnSessionEnding(object? sender, Microsoft.Win32.SessionEndingEventArgs e) => controller.SessionEnding();

    private void Exit()
    {
        Microsoft.Win32.SystemEvents.SessionEnding -= OnSessionEnding;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        Appearance.Changed -= OnAppearanceChanged;
        tick.Stop();
        waitForShow.Unregister(null);
        controller.Dispose();
        tray.Visible = false;
        tray.Dispose();
        window?.Dispose();
        ExitThread();
    }
}
