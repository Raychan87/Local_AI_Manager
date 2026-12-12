using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Local_AI_Manager;

/// <summary>
/// Local AI Manager unter Linux: Tray-Symbol mit LED und Menü, Statusfenster, Einrichtung. Der Ablauf selbst steckt im
/// Kern (ManagerController), wie unter Windows. Ohne Tray-Symbol hat das Statusfenster einen Menüknopf; Schließen
/// minimiert es dann nur (die KI läuft weiter, beendet wird über „Beenden“ im Menü).
/// </summary>
internal partial class App : Application, IManagerHost
{
    private IClassicDesktopStyleApplicationLifetime? desktop;
    private ManagerController? controller;
    private TrayIcon? tray;
    private readonly List<(NativeMenuItem Item, Func<bool> Enabled)> trayItemsWithState = new();
    private readonly Dictionary<Led, WindowIcon> ledIcons = new();
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private StatusWindow? window;
    private SettingsWindow? settingsWindow;
    private VsCodeWindow? vsCodeWindow;
    private LlamaManagerWindow? modelsWindow;
    private ImagesWindow? imagesWindow;
    private Led? currentLed;
    private bool hasTray;
    private bool exiting;
    private bool swapActive;   // llama-swap läuft oder startet gerade (für „KI-Dienste starten/stoppen“)
    private readonly List<PosixSignalRegistration> signals = new();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d)
        {
            desktop = d;
            d.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            ApplyTheme();   // vor dem ersten Fenster
            Dispatcher.UIThread.Post(async () => await StartAsync());
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Datenordner festlegen (beim ersten Start fragen), Ordner und Vorlagen anlegen, dann Tray und Ablauf starten.</summary>
    private async Task StartAsync()
    {
        string? folder = LinuxSettings.DataFolder;
        if (folder == null)
        {
            folder = await DataFolderWindow.AskAsync();
            if (folder == null) { desktop?.Shutdown(); return; }
            LinuxSettings.DataFolder = folder;
        }
        Paths.Root = folder;
        Directory.CreateDirectory(folder);

        // Erste Einrichtung: Ordner, Vorlagen, config.yaml aus der Vorlage, API-Key (vor dem Controller, der den Key liest)
        Setup.CreateFolders();
        LinuxSettings.CopyTemplates();
        Templates.Restore();   // fehlende Vorlagen aus dem Programm (z. B. ohne Paket aus bin/ gestartet)
        Setup.RefreshPath();
        AccessKeys.Load();
        Setup.CreateConfig();
        try { ConfigFile.AdjustPrefixes(); } catch { }   // „[Strata] …“, „[llama.cpp] …“, „[exllamav3] …“ vor den Namen
        string? newKey = Setup.EnsureKey();

        controller = new ManagerController(this);
        hasTray = TraySupport.IsAvailable();
        if (hasTray) CreateTray();

        // Abmelden/Herunterfahren (SIGTERM) und Strg+C: schnell alles stoppen
        foreach (PosixSignal s in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
            signals.Add(PosixSignalRegistration.Create(s, _ => controller?.SessionEnding()));

        tick.Tick += async (_, _) => await RefreshDisplayAsync();
        tick.Start();

        controller.CheckCustomNodes();
        if (!hasTray) ShowWindow();   // ohne Tray ist das Statusfenster das Hauptfenster
        _ = RefreshDisplayAsync();
        await controller.StartSequenceAsync(newKey);
    }

    /// <summary>Zweiter Programmstart (z. B. Startmenü): Statusfenster zeigen. Aus einem Fremd-Thread.</summary>
    internal void ShowFromOutside() => Dispatcher.UIThread.Post(() => { if (controller != null) ShowWindow(); });

    // ------------------------------------------------------------------ Tray und Menü

    /// <summary>
    /// Alle Befehle des Menüs (Tray, Rechtsklick und Menüknopf im Statusfenster), wie unter Windows. Enabled = nur
    /// manchmal wählbar (KI-Dienste starten/stoppen, ComfyUI-Einträge nur mit ComfyUI).
    /// </summary>
    private List<(string? Text, Action? Action, Func<bool>? Enabled)> Commands()
    {
        ManagerController c = controller!;
        List<(string? Text, Action? Action, Func<bool>? Enabled)> list = new()
        {
            (Lang.T("tray.openStatusWindow"), ShowWindow, null),
            (Lang.T("tray.openChat"), OpenChat, null),
            (Lang.T("tray.openTranslate"), OpenTranslate, null),
            (null, null, null),
            (Lang.T("tray.models"), OpenModels, null),
            (Lang.T("tray.strataModels"), () => _ = c.ManageStrataAsync(), null),
            (Lang.T("tray.comfyuiRecipes2"), () => _ = OpenImagesAsync(), Setup.ComfyPresent),   // nur mit ComfyUI wählbar
            (null, null, null),
            (Lang.T("tray.llamaSwapInterfaceBrowser"), () => _ = OpenSignInAsync("/ui/"), null),
            ("ComfyUI (Browser)", () => _ = OpenComfyAsync(), Setup.ComfyPresent),   // nur mit ComfyUI wählbar
            (null, null, null),
            (Lang.T("tray.unloadAllModelsGpu"), () => _ = c.UnloadAllAsync(), null),
            (Lang.T("tray.startAiServices"), () => _ = c.StartSwapAsync(), () => !swapActive),
            (Lang.T("tray.stopAiServices"), () => _ = c.ExitAllAsync(), () => swapActive),
            (Lang.T("tray.restartImageMcp"), c.RestartImageMcp, Setup.ComfyPresent),
            (null, null, null),
            (Lang.T("tray.copyApiKey"), () => _ = CopyKeyAsync(), null),
            (Lang.T("tray.vsCodeConfig"), OpenVsCode, null),
            (Lang.T("tray.checkForUpdates"), () => _ = c.CheckUpdatesAsync(), null),
            (Lang.T("tray.settings"), () => OpenSettings(), null),
            (null, null, null),
            (Lang.T("tray.quitAiIsStopped"), () => _ = ExitAsync(), null),
        };
        // NPU (FastFlowLM): nur mit AMD Ryzen AI 300/400 oder wenn schon installiert
        if (Updater.Shown(Tool.Flm))
            list.Insert(list.FindIndex(x => x.Text == Lang.T("tray.strataModels")) + 1, (Lang.T("tray.npuModelsFastflowlm"), () => OpenModels(npu: true), null));
        return list;
    }

    private void CreateTray()
    {
        using (Stream png = AssetLoader.Open(new Uri("avares://Local_AI_Manager.Linux/Assets/local-ai-manager.png")))
        {
            var basis = new Bitmap(png);
            foreach (Led l in Enum.GetValues<Led>()) ledIcons[l] = WithLed(basis, StatusView.TrayLed(l));
        }

        var menu = new NativeMenu();
        foreach (var (text, action, enabled) in Commands())
        {
            if (text == null) { menu.Add(new NativeMenuItemSeparator()); continue; }
            var item = new NativeMenuItem(text);
            item.Click += (_, _) => action!();
            if (enabled != null) trayItemsWithState.Add((item, enabled));
            menu.Add(item);
        }
        UpdateMenuState();

        tray = new TrayIcon { Icon = ledIcons[Led.Red], ToolTipText = "Local AI Manager", Menu = menu, IsVisible = true };
        tray.Clicked += (_, _) => ToggleWindow();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
    }

    /// <summary>Kontextmenü für das Statusfenster (Rechtsklick, ohne Tray auch hinter dem Menüknopf).</summary>
    private ContextMenu WindowMenu()
    {
        var menu = new ContextMenu();
        var withState = new List<(MenuItem Item, Func<bool> Enabled)>();
        foreach (var (text, action, enabled) in Commands())
        {
            if (text == null) { menu.Items.Add(new Separator()); continue; }
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => action!();
            if (enabled != null) withState.Add((item, enabled));
            menu.Items.Add(item);
        }
        menu.Opening += (_, _) => { foreach (var (item, enabled) in withState) item.IsEnabled = enabled(); };
        return menu;
    }

    /// <summary>Tray-Menü: „KI-Dienste starten/stoppen“ nach dem Zustand von llama-swap wählbar machen.</summary>
    private void UpdateMenuState()
    {
        foreach (var (item, enabled) in trayItemsWithState)
        {
            bool on = enabled();
            if (item.IsEnabled != on) item.IsEnabled = on;
        }
    }

    /// <summary>Programm-Icon mit LED unten rechts (wie unter Windows).</summary>
    private static WindowIcon WithLed(Bitmap basis, IBrush led)
    {
        const int n = 64;
        var target = new RenderTargetBitmap(new PixelSize(n, n), new Vector(96, 96));
        using (DrawingContext g = target.CreateDrawingContext())
        {
            g.DrawImage(basis, new Rect(0, 0, n, n));
            var center = new Point(n - 17, n - 17);
            g.DrawEllipse(new SolidColorBrush(Color.FromRgb(16, 14, 20)), null, center, 16, 16);
            g.DrawEllipse(led, null, center, 11, 11);
        }
        return new WindowIcon(target);
    }

    // ------------------------------------------------------------------ Status

    public async Task RefreshDisplayAsync()
    {
        if (controller == null || exiting) return;
        bool visible = window is { IsVisible: true };
        AppState? z = await controller.RefreshAsync(visible);
        if (z == null) return;
        TimeSpan interval = TimeSpan.FromMilliseconds(z.TextLive != null ? 1000 : 1500);   // während einer Antwort schneller
        if (tick.Interval != interval) tick.Interval = interval;
        swapActive = z.SwapRunning || z.SwapStarting;
        UpdateMenuState();
        if (tray != null)
        {
            if (currentLed != z.Led)
            {
                tray.Icon = ledIcons[z.Led];
                currentLed = z.Led;
            }
            tray.ToolTipText = z.ShortText();
        }
        if (window != null)
        {
            if (z.ModelList != null) window.SetModels(z.ModelList);
            if (window.IsVisible) window.Display(z);
            window.Title = hasTray ? AppInfo.Title : z.ShortText();
        }
    }

    private void ToggleWindow()
    {
        if (window is { IsVisible: true, WindowState: not WindowState.Minimized }) window.Hide();
        else ShowWindow();
    }

    public void ShowStatus() => ShowWindow();

    private void ShowWindow()
    {
        if (controller == null) return;
        if (window == null)
        {
            ManagerController c = controller;
            window = new StatusWindow(WindowMenu, menuButton: !hasTray);
            window.LoadClicked += id => _ = c.LoadModelAsync(id);
            window.UnloadClicked += id => _ = c.UnloadModelAsync(id);
            window.UpdateClicked += w => _ = c.UpdateAsync(w);
            window.UninstallClicked += w => _ = c.UninstallAsync(w);
            window.DeleteOldClicked += w => _ = c.DeleteOldAsync(w);
            window.RollbackClicked += w => _ = c.RollbackAsync(w);
            window.RestartSwapClicked += () => _ = c.RestartSwapNowAsync();
            window.ChatClicked += OpenChat;
            window.ModelsClicked += OpenModels;
            window.ImagesClicked += () => _ = OpenImagesAsync();
            window.TranslateClicked += OpenTranslate;
            window.Closing += (_, e) =>
            {
                if (exiting || e.CloseReason != WindowCloseReason.WindowClosing) return;
                e.Cancel = true;
                // mit Tray: verstecken (wie unter Windows); ohne Tray: nur minimieren, die KI läuft weiter
                if (hasTray) window.Hide();
                else window.WindowState = WindowState.Minimized;
            };
        }
        window.ShowAndFocus();
        controller.WindowOpened();
        _ = RefreshDisplayAsync();
    }

    // ------------------------------------------------------------------ Meldungen (IManagerHost)

    public void Hint(string text, HintKind kind)
    {
        if (Shell.Notify("Local AI Manager", text, kind)) return;
        // ohne notify-send: Fehler und Warnungen als Fenster, Hinweise nur im Tooltip bzw. Fenstertitel
        if (kind != HintKind.Info) _ = MessageWindow.ShowAsync("Local AI Manager", text, kind, ["OK"]);
        else if (tray != null) tray.ToolTipText = text;
    }

    public async Task<bool> AskAsync(string title, string text) =>
        await MessageWindow.ShowAsync(title, text, HintKind.Info, [Lang.T("tray.no"), Lang.T("tray.yes")], 1) == 1;

    public async Task<bool> ConfirmAsync(string title, string text) =>
        await MessageWindow.ShowAsync(title, text, HintKind.Info, [Lang.T("models.cancel"), "OK"], 1) == 1;

    public Task<bool[]?> ChooseAsync(string title, string text, IReadOnlyList<(string Label, string? Hint)> options, string okText) =>
        ChoiceWindow.ShowAsync(title, text, options, okText);

    public Task MessageAsync(string title, string text, HintKind kind) =>
        MessageWindow.ShowAsync(title, text, kind, ["OK"]);

    public Task ShowNewKeyAsync(string key) =>
        MessageWindow.ShowAsync(Lang.T("tray.localAiManagerApi"),
            Lang.T("tray.anApiKeyWas2") + key +
            Lang.T("tray.nNitIsIn2") +
            Lang.T("tray.otherComputersEG"),
            HintKind.Info, ["OK"], 0, async w => { try { if (w.Clipboard != null) await w.Clipboard.SetTextAsync(key); } catch { } });

    public Task SetupAsync(IReadOnlyList<Tool> missingList) =>
        SetupWindow.ShowAsync(controller!.Updater, controller.Swap, missingList);

    // ------------------------------------------------------------------ Befehle

    /// <summary>Local AI Chat bzw. Translate starten (eigene Pakete local-ai-chat / local-ai-translate).</summary>
    private void OpenChat() => StartProgram("local-ai-chat", "Chat");

    private void OpenTranslate() => StartProgram("local-ai-translate", "Translate");

    private void StartProgram(string command, string name)
    {
        string? exe = Setup.FindInPath(command);
        if (exe == null) { Hint(Lang.T("tray.0IsNotInstalled", name, command), HintKind.Warning); return; }
        if (!Shell.Start(exe)) Hint(Lang.T("tray.0DoesNotStart", name), HintKind.Error);
    }

    /// <summary>Modelle verwalten (llama.cpp, Strata, exllamav3, FastFlowLM); ein offenes Fenster wird nur nach vorn geholt.</summary>
    private void OpenModels() => OpenModels(false);

    private void OpenModels(bool npu)
    {
        if (controller == null) return;
        if (modelsWindow != null) { modelsWindow.ShowAndFocus(); if (npu) _ = modelsWindow.ShowNpuAsync(); return; }
        ManagerController c = controller;
        var w = new LlamaManagerWindow(c.Swap, c.RestartSwapAsync, c.ManageStrataAsync, c.UpdateAsync, npu);
        w.Closed += (_, _) => { if (modelsWindow == w) modelsWindow = null; _ = RefreshDisplayAsync(); };
        modelsWindow = w;
        w.ShowAndFocus();
    }

    /// <summary>
    /// ComfyUI – Rezepte, Modelle, Figuren und Extras des Bild-MCP. Fehlt ComfyUI, wird die Installation angeboten; ein offenes
    /// Fenster wird nur nach vorn geholt. Das Fenster startet den Bild-MCP nach Änderungen selbst neu.
    /// </summary>
    private async Task OpenImagesAsync()
    {
        if (controller == null) return;
        if (imagesWindow != null) { imagesWindow.ShowAndFocus(); return; }
        ManagerController c = controller;
        if (!await c.EnsureComfyAsync() || imagesWindow != null) return;
        var w = new ImagesWindow(c.RestartImageMcp, () => OpenSettings(startTab: 1), c.ImageMcp);
        w.Closed += (_, _) => { if (imagesWindow == w) imagesWindow = null; _ = RefreshDisplayAsync(); };
        imagesWindow = w;
        w.ShowAndFocus();
    }

    /// <summary>Modell-Einträge für VS Code anzeigen; ein offenes Fenster wird neu erzeugt (aktueller Stand).</summary>
    private void OpenVsCode()
    {
        if (!File.Exists(Paths.SwapConfig)) { Hint(Lang.T("manager.configYamlMissing") + Paths.SwapConfig, HintKind.Error); return; }
        vsCodeWindow?.Close();
        var window = new VsCodeWindow();
        window.Closed += (_, _) => { if (vsCodeWindow == window) vsCodeWindow = null; };
        vsCodeWindow = window;
        window.ShowAndFocus();
    }

    /// <summary>Einstellungen: Design, Autostart, Datenordner, Zugangsschlüssel.</summary>
    /// <param name="startTab">0 = Allgemein, 1 = Zugangsschlüssel (z. B. aus dem Civitai-Fenster).</param>
    private void OpenSettings(int startTab = 0)
    {
        if (settingsWindow != null) { settingsWindow.ShowAndFocus(); return; }
        settingsWindow = new SettingsWindow(controller!.Swap.Key, ApplyTheme, controller.ChangePortsAsync, startTab);
        settingsWindow.Closed += (_, _) => settingsWindow = null;
        settingsWindow.RestartRequested += () => _ = RestartAsync();
        settingsWindow.ShowAndFocus();
    }

    /// <summary>Design aus den Einstellungen übernehmen; „Wie System“ folgt dem Desktop (Hell/Dunkel). Alle Fenster färben sich selbst um.</summary>
    private void ApplyTheme() => RequestedThemeVariant = UserSettings.Theme switch
    {
        AppTheme.Light => ThemeVariant.Light,
        AppTheme.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    /// <summary>API-Key von llama-swap (LLAMA_SWAP_KEY) kopieren – für VS Code, den Chat auf dem Notebook usw.</summary>
    private async Task CopyKeyAsync()
    {
        string key = controller!.Swap.Key;
        if (key.Length == 0) { Hint(Lang.T("tray.noApiKeyIs"), HintKind.Warning); return; }
        // Die Zwischenablage gehört unter Linux zu einem Fenster: das Statusfenster nehmen bzw. öffnen
        ShowWindow();
        try
        {
            if (window?.Clipboard == null) throw new Exception(Lang.T("tray.noClipboard"));
            await window.Clipboard.SetTextAsync(key);
            Hint(Lang.T("tray.apiKeyInThe"), HintKind.Info);
        }
        catch (Exception ex) { Hint(Lang.T("tray.copyingFailed") + ex.Message, HintKind.Error); }
    }

    /// <summary>
    /// Seite von llama-swap öffnen und den Key für das Anmeldeformular kurz in die Zwischenablage legen; danach wieder
    /// leeren, sofern dort noch der Key steht (unter Linux ungetestet).
    /// </summary>
    /// <summary>ComfyUI erst laden (ggf. mit Rückfrage), dann über die Weiterleitung des Managers öffnen (ohne Anmeldung).</summary>
    private async Task OpenComfyAsync()
    {
        if (!await controller!.PrepareComfyBrowserAsync()) return;
        if (controller.ComfyBrowserUrl() is string url) Open(url);
        else await OpenSignInAsync("/comfyui/");
    }

    private async Task OpenSignInAsync(string path)
    {
        Open(controller!.SwapUrl(path));
        string key = controller.Swap.Key;
        if (key.Length == 0) return;
        // Die Zwischenablage gehört unter Linux zu einem Fenster: das Statusfenster nehmen bzw. öffnen
        ShowWindow();
        try
        {
            if (window?.Clipboard is not { } clipboard) throw new Exception(Lang.T("tray.noClipboard"));
            await clipboard.SetTextAsync(key);
            Hint(Lang.T("tray.apiKeyForSignIn"), HintKind.Info);
            await Task.Delay(ManagerController.SignInKeyTime);
            if (await clipboard.TryGetTextAsync() == key) await clipboard.ClearAsync();
        }
        catch (Exception ex) { Hint(Lang.T("tray.copyingFailed") + ex.Message, HintKind.Error); }
    }

    private void Open(string target)
    {
        if (!Shell.Open(target)) Hint(Lang.T("tray.openingFailedXdgOpen"), HintKind.Error);
    }

    /// <summary>Neu starten (nach dem Sprachwechsel): wie Beenden, danach eine neue Instanz mit --restart,
    /// die wartet, bis diese beendet ist.</summary>
    private Task RestartAsync() => ExitAsync(restart: true);

    /// <summary>Programm beenden: vorher alle Modelle entladen und llama-swap stoppen.</summary>
    private async Task ExitAsync(bool restart = false)
    {
        if (exiting) return;
        exiting = true;
        tick.Stop();
        if (tray != null)
        {
            tray.ToolTipText = Lang.T("tray.localAiManagerShutting");
            if (ledIcons.TryGetValue(Led.Yellow, out WindowIcon? icon)) tray.Icon = icon;
        }
        window?.Hide();
        if (controller != null) await controller.ShutdownAsync();
        foreach (PosixSignalRegistration s in signals) s.Dispose();
        controller?.Dispose();
        if (tray != null) { tray.IsVisible = false; tray.Dispose(); }
        settingsWindow?.Close();
        modelsWindow?.Close();
        imagesWindow?.Close();
        window?.Close();
        if (restart)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--restart") { UseShellExecute = false }); }
            catch (Exception ex) { ManagerLog.Write("Neustart fehlgeschlagen: " + ex.Message); }
        }
        desktop?.Shutdown();
    }
}
