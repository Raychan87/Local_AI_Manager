using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Local_AI_Translate;

/// <summary>
/// Programm unter Linux: hält Hauptfenster, Einstellungen, die Hintergrund-Übersetzung von Dokumenten mit ihrem
/// Statusfenster und das Tray-Symbol. Kann der Desktop ein Tray-Symbol zeigen, versteckt Schließen das Hauptfenster
/// (beendet wird über das Tray-Menü); sonst beendet Schließen das Programm.
/// </summary>
public partial class App : Application
{
    private readonly Settings settings = Settings.Load();
    private readonly LlmClient llm = new();
    private TextRecognizer recognizer = null!;
    private IClassicDesktopStyleApplicationLifetime? desktop;
    private MainWindow? window;
    private SettingsWindow? settingsWindow;
    private BackgroundDocuments background = null!;
    private BackgroundWindow? backgroundWindow;
    private TrayIcon? tray;
    private NativeMenuItem? showBackground, cancelBackground;
    private WindowIcon? icon;
    private bool exiting;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d)
        {
            desktop = d;
            d.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            ApplyTheme();
            llm.Configure(() => settings.SwapBase, settings.Key);
            FileManagerMenu.UpdatePath();
            bool hasTray = TraySupport.IsAvailable();
            using (Stream png = AssetLoader.Open(new Uri("avares://Local_AI_Translate.Linux/Assets/local-ai-translate.png")))
                icon = new WindowIcon(png);

            recognizer = new TextRecognizer(new TesseractOcr(), new LinuxImageTools(), llm);
            window = new MainWindow(settings, llm, recognizer, OpenSettings);
            window.Closing += (_, e) =>
            {
                window.SaveSize();
                if (exiting || e.CloseReason != WindowCloseReason.WindowClosing) return;
                if (hasTray)
                {
                    e.Cancel = true;
                    window.Hide();
                }
                else Exit();
            };

            background = new BackgroundDocuments(settings, llm, new TesseractOcr(), new LinuxImageTools());
            background.Progress += text => Dispatcher.UIThread.Post(() =>
            {
                if (tray != null) tray.ToolTipText = text.Length == 0 ? "Local AI Translate" : "Local AI Translate – " + text;
                UpdateMenu();
            });
            background.Changed += () => Dispatcher.UIThread.Post(UpdateMenu);
            background.Finished += (message, output) => Notifications.Show("Local AI Translate", message.Replace(" " + Lang.T("bg.clickToOpen"), ""), output);
            if (hasTray) CreateTray();

            settings.Changed += () =>
            {
                llm.Configure(() => settings.SwapBase, settings.Key);
                ApplyTheme();
            };
            _ = ModelList.LoadAsync(llm, settings);

            // --tray: nur das Tray-Symbol (Autostart); ohne Tray wäre das Programm unsichtbar, dann doch das Fenster zeigen.
            // --translate: Dateien im Hintergrund übersetzen, das Statusfenster zeigt den Fortschritt
            bool trayOnly = hasTray && (Program.StartFiles.Count > 0 || (d.Args ?? []).Contains("--tray", StringComparer.OrdinalIgnoreCase));
            if (!trayOnly) window.ShowAndFocus();
            if (Program.StartFiles.Count > 0) TranslateInBackground(Program.StartFiles);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Zweiter Programmstart (z. B. Startmenü): Fenster nach vorn holen. Aus einem Fremd-Thread.</summary>
    internal void ShowFromOutside() => Dispatcher.UIThread.Post(() => window?.ShowAndFocus());

    /// <summary>PDFs und Textdokumente im Hintergrund übersetzen (Dateimanager, weiterer Programmstart, Tray). Aus jedem Thread.</summary>
    /// <remarks>Statt einer Startmeldung erscheint das Statusfenster (es zeigt Datei, Fortschritt und Restzeit).</remarks>
    internal void TranslateInBackground(IReadOnlyList<string> files) => Dispatcher.UIThread.Post(() =>
    {
        List<string> documents = files.Where(f => File.Exists(f)
            && (Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase) || TextDocument.IsSupported(f))).ToList();
        if (documents.Count == 0)
        {
            Notifications.Show("Local AI Translate", Lang.T("app.noFile"));
            return;
        }
        foreach (string file in documents) background.Add(file);
        ShowBackground();
    });

    private void ApplyTheme() => RequestedThemeVariant = settings.Theme switch
    {
        AppTheme.Light => ThemeVariant.Light,
        AppTheme.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    private void CreateTray()
    {
        var menu = new NativeMenu();
        menu.Add(MenuItem(Lang.T("common.open"), () => window?.ShowAndFocus()));
        menu.Add(MenuItem(Lang.T("tray.translateClipboard"), () => _ = TranslateClipboardAsync()));
        menu.Add(MenuItem(Lang.T("tray.translateDocument"), () => _ = ChooseDocumentsAsync()));
        showBackground = MenuItem(Lang.T("tray.showBackground"), ShowBackground);
        cancelBackground = MenuItem(Lang.T("tray.cancelBackground"), () => background.Cancel());
        menu.Add(showBackground);
        menu.Add(cancelBackground);
        menu.Add(MenuItem(Lang.T("tray.settings"), OpenSettings));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(MenuItem(Lang.T("common.exit"), Exit));
        UpdateMenu();

        tray = new TrayIcon { Icon = icon, ToolTipText = "Local AI Translate", Menu = menu, IsVisible = true };
        tray.Clicked += (_, _) => window?.ShowAndFocus();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
    }

    /// <summary>Einträge der Hintergrund-Übersetzung nur zeigen, wenn es etwas zu sehen bzw. abzubrechen gibt.</summary>
    private void UpdateMenu()
    {
        if (showBackground != null) showBackground.IsVisible = background.Running || background.Results.Count > 0;
        if (cancelBackground != null) cancelBackground.IsVisible = background.Running;
    }

    private static NativeMenuItem MenuItem(string text, Action action)
    {
        var item = new NativeMenuItem(text);
        item.Click += (_, _) => action();
        return item;
    }

    private void ShowBackground()
    {
        backgroundWindow ??= new BackgroundWindow(background, icon);
        backgroundWindow.ShowAndFocus();
    }

    /// <summary>Tray → „Dokument übersetzen …“: PDFs und Textdokumente wählen und im Hintergrund übersetzen.</summary>
    private async Task ChooseDocumentsAsync()
    {
        if (window == null) return;
        try
        {
            IReadOnlyList<IStorageFile> files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Lang.T("tray.chooseTitle"),
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType(Lang.T("tray.filter.all")) { Patterns = ["*.pdf", "*.PDF", .. DocumentPatterns] },
                    new FilePickerFileType("PDF") { Patterns = ["*.pdf", "*.PDF"], MimeTypes = ["application/pdf"] },
                    new FilePickerFileType(Lang.T("main.filter.text")) { Patterns = DocumentPatterns },
                ],
            });
            List<string> paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            if (paths.Count > 0) TranslateInBackground(paths);
        }
        catch { }
    }

    /// <summary>Dateimuster der Textdokumente für Dateiauswahl-Dialoge (klein und groß geschrieben).</summary>
    internal static string[] DocumentPatterns =>
        TextDocument.Extensions.SelectMany(e => new[] { "*" + e, "*" + e.ToUpperInvariant() }).ToArray();

    private void OpenSettings()
    {
        if (settingsWindow != null)
        {
            if (settingsWindow.WindowState == WindowState.Minimized) settingsWindow.WindowState = WindowState.Normal;
            settingsWindow.Activate();
            return;
        }
        settingsWindow = new SettingsWindow(settings, llm, recognizer.System);
        settingsWindow.Closed += (_, _) => settingsWindow = null;
        settingsWindow.RestartRequested += Restart;
        settingsWindow.Show();
    }

    private async Task TranslateClipboardAsync()
    {
        if (window == null) return;
        window.ShowAndFocus();
        string text = "";
        try { if (window.Clipboard != null) text = await window.Clipboard.TryGetTextAsync() ?? ""; } catch { }
        if (text.Trim().Length > 0) window.TranslateText(text);
        else if (await window.ClipboardImageAsync() is byte[] png) window.TranslateImage(png);
    }

    /// <summary>Neu starten (nach dem Sprachwechsel): neue Instanz mit --restart wartet, bis diese beendet ist.</summary>
    private void Restart()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--restart") { UseShellExecute = false }); }
        catch (Exception ex) { AppLog.Error(ex); return; }
        Exit();
    }

    private void Exit()
    {
        if (exiting) return;
        exiting = true;
        background.Cancel();
        if (tray != null) tray.IsVisible = false;
        settingsWindow?.Close();
        if (backgroundWindow != null)
        {
            backgroundWindow.AllowClose = true;
            backgroundWindow.Close();
        }
        window?.Close();
        tray?.Dispose();
        llm.Dispose();
        desktop?.Shutdown();
    }
}
