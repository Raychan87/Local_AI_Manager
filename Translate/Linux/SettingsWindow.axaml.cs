using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Local_AI_Translate;

/// <summary>Einstellungen unter Linux (nicht modal). Speichern übernimmt alles und meldet Probleme in der Leiste unten.</summary>
public partial class SettingsWindow : Window
{
    private static readonly string[] FormatNames = { Lang.T("settings.format.auto"), "TranslateGemma", Lang.T("settings.format.chat") };
    private static readonly string[] ThemeNames = { Lang.T("settings.theme.system"), Lang.T("settings.theme.light"), Lang.T("settings.theme.dark") };

    /// <summary>Erster Eintrag der Bildmodell-Auswahl: kein festes Modell.</summary>
    private static readonly string AutoVisionModel = Lang.T("settings.visionModel.auto");

    private readonly Settings settings = null!;
    private readonly LlmClient llm = null!;
    private readonly ISystemOcr systemOcr = null!;

    /// <summary>Nur für den Avalonia-Designer.</summary>
    public SettingsWindow() => InitializeComponent();

    internal SettingsWindow(Settings settings, LlmClient llm, ISystemOcr systemOcr)
    {
        InitializeComponent();
        Title = AppInfo.Versioned(Lang.T("settings.windowTitle"));
        this.settings = settings;
        this.llm = llm;
        this.systemOcr = systemOcr;

        formatBox.ItemsSource = FormatNames;
        primaryBox.ItemsSource = Languages.Targets;
        secondaryBox.ItemsSource = Languages.Targets;
        themeBox.ItemsSource = ThemeNames;
        languageBox.ItemsSource = Lang.Choices.Select(c => c.Text).ToArray();   // Reihenfolge wie Lang.Choices
        ocrMethodBox.ItemsSource = new[]   // Reihenfolge wie OcrMethod
        {
            Lang.T("settings.ocr.system", systemOcr.Name), Lang.T("settings.ocr.hybrid", systemOcr.Name), Lang.T("settings.ocr.visionLayout"),
        };
        ocrLanguageBox.ItemsSource = new[] { new OcrLanguage("", "Automatisch (beste installierte Sprache)") }.Concat(systemOcr.Languages).ToArray();
        ocrLanguageHint.Text = systemOcr.LanguageHint;

        showKeyBox.IsCheckedChanged += (_, _) => keyBox.RevealPassword = showKeyBox.IsChecked == true;
        serverBox.TextChanged += (_, _) => UpdatePortField();
        testButton.Click += async (_, _) => await TestConnectionAsync();
        reloadButton.Click += async (_, _) => await TestConnectionAsync();
        modelBox.SelectionChanged += (_, _) => UpdateFormatHint();
        modelBox.PropertyChanged += (_, e) => { if (e.Property == ComboBox.TextProperty) UpdateFormatHint(); };
        formatBox.SelectionChanged += (_, _) => UpdateFormatHint();
        saveButton.Click += (_, _) => Apply();
        closeButton.Click += (_, _) => Close();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        addProviderButton.Click += async (_, _) => await EditProviderAsync(null);
        editProviderButton.Click += async (_, _) => { if (providerList.SelectedItem is ProviderItem item) await EditProviderAsync(item.Provider); };
        providerList.DoubleTapped += async (_, _) => { if (providerList.SelectedItem is ProviderItem item) await EditProviderAsync(item.Provider); };
        removeProviderButton.Click += async (_, _) => await RemoveProviderAsync();
        providerList.SelectionChanged += (_, _) =>
        {
            editProviderButton.IsEnabled = removeProviderButton.IsEnabled = providerList.SelectedItem != null;
            removeProviderButton.Content = Lang.T("common.remove");   // Rückfrage zurücksetzen
        };
        ModelList.Changed += OnModelListChanged;
        Closed += (_, _) => ModelList.Changed -= OnModelListChanged;

        Fill();
        Opened += (_, _) => FitToContent();
        Opened += async (_, _) => await TestConnectionAsync(Providers.RecentAge);
    }

    /// <summary>Fensterhöhe an den höchsten Reiter anpassen, damit keiner eine Bildlaufleiste braucht (höchstens Bildschirmhöhe).</summary>
    private void FitToContent()
    {
        if (tabs.SelectedContent is not ScrollViewer current || current.Viewport.Width <= 0) return;
        double width = current.Viewport.Width, tallest = 0;
        foreach (TabItem tab in tabs.Items.OfType<TabItem>())
        {
            if (tab.Content is not ScrollViewer { Content: Control page }) continue;
            page.Measure(new Size(width, double.PositiveInfinity));
            tallest = Math.Max(tallest, page.DesiredSize.Height);
        }
        double needed = Math.Ceiling(Bounds.Height - current.Viewport.Height + tallest);
        Screen? screen = Screens.ScreenFromWindow(this);
        double height = screen == null ? needed : Math.Min(needed, screen.WorkingArea.Height / screen.Scaling - 40);
        if (height <= Height) return;
        Height = height;
        if (screen != null)   // wieder mittig
            Position = new PixelPoint(Position.X, screen.WorkingArea.Y + Math.Max(0, (screen.WorkingArea.Height - (int)(height * screen.Scaling)) / 2));
    }

    // ================================================================ Werte

    private void Fill()
    {
        ownPort = Math.Clamp(settings.SwapPort, 1, 65535);
        portBox.Value = ownPort;
        serverBox.Text = settings.Server;
        UpdatePortField();
        keyBox.Text = settings.EncryptedKey != null ? settings.Key : "";
        OnModelListChanged();
        formatBox.SelectedIndex = (int)settings.Format;
        primaryBox.SelectedItem = Languages.Target(settings.PrimaryLanguage);
        secondaryBox.SelectedItem = Languages.Target(settings.SecondaryLanguage);
        typingBox.IsChecked = settings.TranslateWhileTyping;
        themeBox.SelectedIndex = (int)settings.Theme;
        languageBox.SelectedIndex = Math.Max(0, Lang.Choices.ToList().FindIndex(c => c.Value == Lang.Setting));
        ocrMethodBox.SelectedIndex = (int)settings.ImageOcr;
        framesBox.IsChecked = settings.ShowRegionFrames;
        documentTextBox.IsChecked = settings.DocumentTextFile;
        fileManagerBox.IsChecked = FileManagerMenu.IsEnabled;
        ocrLanguageBox.SelectedItem = ocrLanguageBox.Items.OfType<OcrLanguage>().FirstOrDefault(l => l.Code == settings.OcrLanguage)
                                      ?? ocrLanguageBox.Items[0];
        UpdateFormatHint();
    }

    private void OnModelListChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(OnModelListChanged); return; }
        string current = modelBox.SelectedItem is ModelInfo m ? m.Id : (modelBox.Text is { Length: > 0 } t ? ModelId(t) : settings.Model);
        modelBox.ItemsSource = ModelList.Items.ToArray();
        if (ModelList.Items.FirstOrDefault(x => x.Id == current) is ModelInfo match) modelBox.SelectedItem = match;
        else { modelBox.SelectedItem = null; modelBox.Text = current; }
        FillVisionModels();
        FillProviders();
        if (ModelList.Error != null) SetLabel(connectionLabel, "Keine Verbindung: " + ModelList.Error, "red");
        else if (ModelList.Items.Count > 0) SetLabel(connectionLabel, $"Verbunden – {ModelList.Items.Count} Modelle.", "green");
    }

    /// <summary>Bildmodell-Auswahl: „Automatisch“ und die bildfähigen Modelle; ein eingetipptes Modell bleibt erhalten.</summary>
    private void FillVisionModels()
    {
        string current = ocrModelBox.ItemsSource == null ? settings.OcrModel : SelectedVisionModel();
        ocrModelBox.ItemsSource = new object[] { AutoVisionModel }.Concat(ModelList.Items.Where(m => m.Vision)).ToArray();
        if (current.Length == 0) ocrModelBox.SelectedIndex = 0;
        else if (ocrModelBox.Items.OfType<ModelInfo>().FirstOrDefault(x => x.Id == current) is ModelInfo match) ocrModelBox.SelectedItem = match;
        else { ocrModelBox.SelectedItem = null; ocrModelBox.Text = current; }
    }

    /// <summary>ID des gewählten Bildmodells; leer = automatisch.</summary>
    private string SelectedVisionModel()
    {
        if (ocrModelBox.SelectedItem is ModelInfo m) return m.Id;
        string text = (ocrModelBox.Text ?? "").Trim();
        return text.Length == 0 || text == AutoVisionModel ? "" : ModelId(text);
    }

    private static string ModelId(string text) =>
        ModelList.Items.FirstOrDefault(x => x.ToString() == text)?.Id ?? text.Trim();

    private string SelectedModel() => modelBox.SelectedItem is ModelInfo m ? m.Id : ModelId(modelBox.Text ?? "");

    private void UpdateFormatHint()
    {
        if (settings == null) return;
        PromptFormat f = Translator.FormatFor(SelectedModel(), (PromptFormat)Math.Max(0, formatBox.SelectedIndex));
        formatHint.Text = f == PromptFormat.TranslateGemma
            ? Lang.T("settings.format.gemmaHint")
            : Lang.T("settings.format.chatHint");
    }

    /// <summary>Eigener Port (für einen anderen PC); bleibt erhalten, solange der Port des Managers angezeigt wird.</summary>
    private int ownPort = LocalPorts.DefaultSwap;

    /// <summary>Server ist dieser PC: Port des Managers zeigen (ausgegraut), sonst den eigenen.</summary>
    private void UpdatePortField()
    {
        bool local = LocalPorts.IsLocal(serverBox.Text);
        if (local == !portBox.IsEnabled) return;
        if (local)
        {
            ownPort = (int)(portBox.Value ?? LocalPorts.DefaultSwap);
            portBox.Value = LocalPorts.Swap;
        }
        else portBox.Value = ownPort;
        portBox.IsEnabled = !local;
        ToolTip.SetTip(portBox, local ? Lang.T("settings.port.localTip") : null);
    }

    private void ApplyConnection()
    {
        string server = (serverBox.Text ?? "").Trim();
        settings.Server = server.Length > 0 ? server : "127.0.0.1";
        settings.SwapPort = portBox.IsEnabled ? (int)(portBox.Value ?? LocalPorts.DefaultSwap) : ownPort;   // dieser PC: Port kommt aus dem Manager
        settings.Key = keyBox.Text ?? "";
        llm.Configure(() => settings.SwapBase, settings.Key);
    }

    /// <param name="providerMaxAge">Jüngere Abrufe externer Anbieter übernehmen (spart Anfragen); null = neu abrufen.</param>
    private async Task TestConnectionAsync(TimeSpan? providerMaxAge = null)
    {
        ApplyConnection();
        SetLabel(connectionLabel, Lang.T("settings.checking"), "dimmed");
        await ModelList.LoadAsync(llm, settings, providerMaxAge);
    }

    private void Apply()
    {
        ApplyConnection();
        string id = SelectedModel();
        if (id.Length > 0) settings.Model = id;
        settings.Format = (PromptFormat)Math.Max(0, formatBox.SelectedIndex);
        if (primaryBox.SelectedItem is Language p) settings.PrimaryLanguage = p.Code;
        if (secondaryBox.SelectedItem is Language s) settings.SecondaryLanguage = s.Code;
        settings.TranslateWhileTyping = typingBox.IsChecked == true;
        settings.Theme = (AppTheme)Math.Max(0, themeBox.SelectedIndex);
        settings.ImageOcr = (OcrMethod)Math.Max(0, ocrMethodBox.SelectedIndex);
        settings.ShowRegionFrames = framesBox.IsChecked == true;
        settings.DocumentTextFile = documentTextBox.IsChecked == true;
        settings.OcrLanguage = (ocrLanguageBox.SelectedItem as OcrLanguage)?.Code ?? "";
        settings.OcrModel = SelectedVisionModel();
        settings.Save();
        settings.NotifyChanged();   // App übernimmt Verbindung und Design, Hauptfenster das Modell

        var problems = new List<string>();
        try { if ((fileManagerBox.IsChecked == true) != FileManagerMenu.IsEnabled) FileManagerMenu.Set(fileManagerBox.IsChecked == true); }
        catch (Exception ex) { AppLog.Error(ex); problems.Add(Lang.T("settings.problem.fileManager") + ": " + ex.Message); }
        if (settings.PrimaryLanguage == settings.SecondaryLanguage) problems.Add(Lang.T("settings.problem.sameLanguages"));
        if (settings.ImageOcr != OcrMethod.System && TextRecognizer.VisionModel(settings) == null) problems.Add(Lang.T("settings.problem.noVision"));
        SetLabel(statusLabel, problems.Count == 0 ? Lang.T("common.saved") : Lang.T("common.saved") + " " + string.Join(" ", problems), problems.Count == 0 ? "green" : "yellow");

        // Sprache: gilt für alle Local-AI-Programme; Translate übernimmt sie erst nach einem Neustart
        if (Lang.Save(Lang.Choices[Math.Max(0, languageBox.SelectedIndex)].Value))
            _ = AskRestartAsync();
    }

    /// <summary>Nutzer will nach dem Sprachwechsel neu starten (übernimmt die App).</summary>
    public event Action? RestartRequested;

    /// <summary>Rückfrage „Jetzt neu starten?“ als kleines Fenster.</summary>
    private async Task AskRestartAsync()
    {
        bool yes = false;
        var dialog = new Window
        {
            Title = Title, Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Icon = Icon,
        };
        var yesButton = new Button { Content = Lang.T("common.yes"), Classes = { "accent" } };
        var noButton = new Button { Content = Lang.T("common.no") };
        yesButton.Click += (_, _) => { yes = true; dialog.Close(); };
        noButton.Click += (_, _) => dialog.Close();
        var buttons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(noButton);
        buttons.Children.Add(yesButton);
        var panel = new StackPanel { Margin = new Thickness(18, 16) };
        panel.Children.Add(new TextBlock { Text = Lang.T("settings.language.restart"), TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        panel.Children.Add(buttons);
        dialog.Content = panel;
        await dialog.ShowDialog(this);
        if (yes) RestartRequested?.Invoke();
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
        var items = new List<ProviderItem>();
        foreach (Provider p in ProviderStore.Load().Providers)
        {
            ProviderResult? r = ModelList.ProviderResults.FirstOrDefault(x => x.Provider.Id == p.Id);
            string state = Providers.StateText(p, r);
            items.Add(new ProviderItem(p, $"{p.Name}  –  {p.Url}  –  {state}"));
        }
        providerList.ItemsSource = items;
        providerList.SelectedItem = items.FirstOrDefault(i => i.Provider.Id == selected);
        editProviderButton.IsEnabled = removeProviderButton.IsEnabled = providerList.SelectedItem != null;
    }

    /// <summary>Anbieter anlegen (null) oder bearbeiten; danach gespeichert und die Modellliste neu geladen.</summary>
    private async Task EditProviderAsync(Provider? existing)
    {
        var dialog = new ProviderDialog(existing?.Copy() ?? new Provider(), Icon);
        await dialog.ShowDialog(this);
        if (!dialog.Accepted) return;
        ProviderStore store = ProviderStore.Load();
        int index = store.Providers.FindIndex(p => p.Id == dialog.Result.Id);
        if (index >= 0) store.Providers[index] = dialog.Result;
        else store.Providers.Add(dialog.Result);
        try { store.Save(); }
        catch (Exception ex) { AppLog.Error(ex); SetLabel(statusLabel, Lang.T("settings.providerNotSaved", ex.Message), "red"); return; }
        SetLabel(statusLabel, Lang.T("settings.providerSaved", dialog.Result.Name), "green");
        await TestConnectionAsync(Providers.RecentAge);
    }

    /// <summary>Entfernen mit Rückfrage: der erste Klick fragt („Wirklich entfernen?“), der zweite entfernt.</summary>
    private async Task RemoveProviderAsync()
    {
        if (providerList.SelectedItem is not ProviderItem item) return;
        if (removeProviderButton.Content as string != Lang.T("common.reallyRemove"))
        {
            removeProviderButton.Content = Lang.T("common.reallyRemove");
            return;
        }
        removeProviderButton.Content = Lang.T("common.remove");
        ProviderStore store = ProviderStore.Load();
        store.Providers.RemoveAll(p => p.Id == item.Provider.Id);
        try { store.Save(); }
        catch (Exception ex) { AppLog.Error(ex); SetLabel(statusLabel, Lang.T("common.notSaved", ex.Message), "red"); return; }
        SetLabel(statusLabel, $"Anbieter „{item.Provider.Name}“ entfernt.", "green");
        await TestConnectionAsync(Providers.RecentAge);
    }

    private static void SetLabel(TextBlock label, string text, string color)
    {
        label.Text = text;
        foreach (string c in new[] { "dimmed", "green", "yellow", "red" }) label.Classes.Set(c, c == color);
    }
}
