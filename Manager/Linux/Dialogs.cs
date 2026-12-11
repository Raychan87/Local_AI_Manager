using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Local_AI_Manager;

/// <summary>Bausteine für die Fenster (im Code aufgebaut, ohne XAML).</summary>
internal static class Ui
{
    public static IBrush Brush(string key) =>
        Application.Current?.TryGetResource(key, Application.Current.ActualThemeVariant, out object? v) == true && v is IBrush b
            ? b : Brushes.Gray;

    public static TextBlock Text(string text, string? cssClass = null, double? size = null, FontWeight? weight = null)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (cssClass != null) t.Classes.Add(cssClass);
        if (size is double s) t.FontSize = s;
        if (weight is FontWeight w) t.FontWeight = w;
        return t;
    }

    public static Button Button(string text, Action click, bool accent = false)
    {
        var b = new Button { Content = text };
        if (accent) b.Classes.Add("accent");
        b.Click += (_, _) => click();
        return b;
    }

    public static StackPanel Row(params Control[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (Control c in items) p.Children.Add(c);
        return p;
    }

    /// <summary>Fenster in den Vordergrund holen (auch wenn es minimiert oder versteckt ist).</summary>
    public static void ShowAndFocus(this Window w)
    {
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Show();
        w.Activate();
    }

    public static WindowIcon? AppIcon()
    {
        try
        {
            using Stream png = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Local_AI_Manager.Linux/Assets/local-ai-manager.png"));
            return new WindowIcon(png);
        }
        catch { return null; }
    }
}

/// <summary>Meldungsfenster mit Text und Knöpfen (Avalonia hat kein MessageBox). Ergebnis: Index des Knopfs, -1 = geschlossen.</summary>
internal sealed class MessageWindow : Window
{
    private readonly TaskCompletionSource<int> result = new();

    private MessageWindow(string title, string text, HintKind kind, string[] buttons, int defaultButton)
    {
        Title = AppInfo.Versioned(title);
        Icon = Ui.AppIcon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        MaxWidth = 640;

        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        var message = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 600 };
        if (kind == HintKind.Error) message.Foreground = Ui.Brush("LkRed");
        panel.Children.Add(message);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        for (int i = 0; i < buttons.Length; i++)
        {
            int index = i;
            Button b = Ui.Button(buttons[i], () => { result.TrySetResult(index); Close(); }, i == defaultButton);
            b.IsDefault = i == defaultButton;
            row.Children.Add(b);
        }
        panel.Children.Add(row);
        Content = panel;
        Closed += (_, _) => result.TrySetResult(-1);
    }

    /// <summary>Meldung zeigen und auf einen Knopf warten.</summary>
    /// <param name="owner">Fenster, zu dem die Meldung modal ist (mittig darüber); null = eigenständig.</param>
    public static Task<int> ShowAsync(string title, string text, HintKind kind, string[] buttons, int defaultButton = 0, Action<Window>? opened = null,
                                      Window? owner = null)
    {
        var w = new MessageWindow(title, text, kind, buttons, defaultButton);
        w.Opened += (_, _) => opened?.Invoke(w);
        if (owner is { IsVisible: true })
        {
            w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            _ = w.ShowDialog(owner);
        }
        else w.ShowAndFocus();
        return w.result.Task;
    }
}

/// <summary>
/// Rückfrage mit Text, Häkchen (alle zunächst aus) und einem roten Knopf für die Aktion, z. B. „Deinstallieren“.
/// Ergebnis: Zustand der Häkchen, null = abgebrochen.
/// </summary>
internal sealed class ChoiceWindow : Window
{
    private readonly TaskCompletionSource<bool[]?> result = new();

    private ChoiceWindow(string title, string text, IReadOnlyList<(string Label, string? Hint)> options, string okText)
    {
        Title = AppInfo.Versioned(title);
        Icon = Ui.AppIcon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 4, Width = 580 };
        panel.Children.Add(new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        var boxes = new List<CheckBox>();
        foreach (var (label, hint) in options)
        {
            var box = new CheckBox { Content = label, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 0) };
            panel.Children.Add(box);
            boxes.Add(box);
            if (!string.IsNullOrEmpty(hint))
            {
                TextBlock d = Ui.Text(hint, "hint");
                d.Margin = new Thickness(28, 0, 0, 0);
                panel.Children.Add(d);
            }
        }
        Button cancel = Ui.Button("Abbrechen", Close);
        cancel.IsDefault = true;   // Enter bricht ab – die Aktion braucht einen bewussten Klick
        cancel.IsCancel = true;
        Button ok = Ui.Button(okText, () => { result.TrySetResult(boxes.Select(b => b.IsChecked == true).ToArray()); Close(); });
        ok.Background = Ui.Brush("LkRed");
        ok.Foreground = Brushes.White;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        row.Children.Add(cancel);
        row.Children.Add(ok);
        panel.Children.Add(row);
        Content = panel;
        Opened += (_, _) => cancel.Focus();
        Closed += (_, _) => result.TrySetResult(null);
    }

    public static Task<bool[]?> ShowAsync(string title, string text, IReadOnlyList<(string Label, string? Hint)> options, string okText)
    {
        var w = new ChoiceWindow(title, text, options, okText);
        w.ShowAndFocus();
        return w.result.Task;
    }
}

/// <summary>Erster Start: Datenordner wählen (Standard ~/Local_AI). Ergebnis: Pfad oder null (abgebrochen).</summary>
internal sealed class DataFolderWindow : Window
{
    private readonly TaskCompletionSource<string?> result = new();
    private readonly TextBox path = new() { MinWidth = 440 };

    private DataFolderWindow()
    {
        Title = AppInfo.Versioned("Local AI Manager – Datenordner");
        Icon = Ui.AppIcon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        path.Text = LinuxSettings.DefaultDataFolder;

        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12, MaxWidth = 620 };
        panel.Children.Add(Ui.Text("Wo sollen die Daten der lokalen KI liegen?", "section"));
        panel.Children.Add(Ui.Text("Darin liegen Einstellungen (Config), die Programme llama-swap, llama.cpp und ComfyUI (Tools) " +
                                   "sowie Modelle, Bilder und Protokolle (Data). Modelle brauchen viel Platz (oft über 100 GB) – " +
                                   "gern eine große Platte wählen.", "hint"));
        panel.Children.Add(Ui.Row(path, Ui.Button("Auswählen …", () => _ = PickAsync())));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(Ui.Button("Beenden", () => { result.TrySetResult(null); Close(); }));
        Button ok = Ui.Button("Weiter", Accept, accent: true);
        ok.IsDefault = true;
        row.Children.Add(ok);
        panel.Children.Add(row);
        Content = panel;
        Closed += (_, _) => result.TrySetResult(null);
    }

    private async Task PickAsync()
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Datenordner wählen", AllowMultiple = false,
        });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is string p) path.Text = Path.Combine(p, "Local_AI");
    }

    private void Accept()
    {
        string p = (path.Text ?? "").Trim();
        if (p.StartsWith('~')) p = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + p[1..];
        if (p.Length == 0 || !Path.IsPathRooted(p)) return;
        try { Directory.CreateDirectory(p); }
        catch (Exception ex)
        {
            _ = MessageWindow.ShowAsync("Local AI Manager", "Der Ordner lässt sich nicht anlegen:\n" + ex.Message, HintKind.Error, ["OK"]);
            return;
        }
        result.TrySetResult(Path.GetFullPath(p));
        Close();
    }

    public static Task<string?> AskAsync()
    {
        var w = new DataFolderWindow();
        w.ShowAndFocus();
        return w.result.Task;
    }
}

/// <summary>
/// Einrichtung, wenn Teile fehlen: je Teil ein Haken (Pflicht = fest an), dann der Reihe nach installieren.
/// Optionale Teile, die abgewählt bleiben, kann man "nicht mehr anbieten" lassen (Data/manager.json). Wie SetupDialog unter Windows.
/// </summary>
internal sealed class SetupWindow : Window
{
    private readonly Updater updater;
    private readonly SwapClient swap;
    private readonly TaskCompletionSource closed = new();
    private readonly List<(Tool W, CheckBox Box)> parts = new();
    private readonly CheckBox dontAskAgain;
    private readonly TextBlock status = Ui.Text("", "yellow");
    private readonly Button install, later;
    private readonly DispatcherTimer label = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool running;

    private SetupWindow(Updater updater, SwapClient swap, IReadOnlyList<Tool> missingList)
    {
        this.updater = updater;
        this.swap = swap;
        Title = AppInfo.Versioned("Local AI Manager – Einrichtung");
        Icon = Ui.AppIcon();
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 4, Width = 600 };
        panel.Children.Add(Ui.Text("Es fehlen noch Teile. Was soll jetzt installiert werden?", "section"));
        foreach (Tool w in missingList)
        {
            bool required = Updater.Required(w);
            var box = new CheckBox
            {
                Content = updater.GetName(w) + (required ? "  (Pflicht)" : "  (optional)"),
                IsChecked = required || w is Tool.LlamaCpp or Tool.Flm or Tool.SearXng, IsEnabled = !required, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0),
            };
            panel.Children.Add(box);
            TextBlock d = Ui.Text(Updater.Description(w), "hint");
            d.Margin = new Thickness(28, 0, 0, 0);
            panel.Children.Add(d);
            parts.Add((w, box));
        }
        dontAskAgain = new CheckBox
        {
            Content = new TextBlock { Text = "Abgewählte optionale Teile nicht mehr anbieten (geht später im Statusfenster unter „Versionen“)", TextWrapping = TextWrapping.Wrap },
            Margin = new Thickness(0, 14, 0, 0), IsVisible = missingList.Any(w => !Updater.Required(w)),
        };
        panel.Children.Add(dontAskAgain);
        status.Margin = new Thickness(0, 10, 0, 0);
        panel.Children.Add(status);

        install = Ui.Button("Installieren", () => _ = InstallAsync(), accent: true);
        install.IsDefault = true;
        later = Ui.Button("Später", () => { Remember(); Close(); });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        row.Children.Add(later);
        row.Children.Add(install);
        panel.Children.Add(row);
        Content = panel;

        label.Tick += (_, _) => { if (updater.ProgressInfo is string f) status.Text = f; };
        Closing += (_, e) => { if (running) e.Cancel = true; };   // nicht mitten in der Installation schließen
        Closed += (_, _) => closed.TrySetResult();
    }

    public static Task ShowAsync(Updater updater, SwapClient swap, IReadOnlyList<Tool> missingList)
    {
        var w = new SetupWindow(updater, swap, missingList);
        w.ShowAndFocus();
        return w.closed.Task;
    }

    private void Remember()
    {
        if (dontAskAgain.IsChecked != true) return;
        HashSet<string> list = Setup.DontAsk;
        foreach (var (w, box) in parts)
            if (!Updater.Required(w) && box.IsChecked != true) list.Add(w.ToString());
        Setup.DontAsk = list;
    }

    private async Task InstallAsync()
    {
        Remember();
        var selection = parts.Where(t => t.Box.IsChecked == true).Select(t => t.W).ToList();
        if (selection.Count == 0) { Close(); return; }
        install.IsEnabled = later.IsEnabled = dontAskAgain.IsEnabled = false;
        foreach (var t in parts) t.Box.IsEnabled = false;
        running = true;
        label.Start();
        var errors = new List<string>();
        foreach (Tool w in selection)
        {
            status.Classes.Set("red", false);
            status.Classes.Set("green", false);
            status.Classes.Set("yellow", true);
            status.Text = updater.GetName(w) + " wird installiert …";
            string? error = await updater.RefreshAsync(w, swap, startSwap: false);
            if (error != null) errors.Add($"{updater.GetName(w)}: {error}");
        }
        label.Stop();
        running = false;
        status.Classes.Set("yellow", false);
        status.Classes.Set(errors.Count == 0 ? "green" : "red", true);
        status.Text = errors.Count == 0 ? "Fertig. llama-swap wird jetzt gestartet." : "Nicht alles hat geklappt:\n" + string.Join("\n", errors);
        later.Content = "Schließen";
        later.IsEnabled = true;
        later.IsDefault = true;
        later.Focus();
    }
}

/// <summary>
/// Einstellungen in einem Fenster mit Reitern, wie unter Windows:
///   Allgemein        – Design (Wie System / Hell / Dunkel), mit der Anmeldung starten, Datenordner öffnen
///   Zugangsschlüssel – Civitai (CIVITAI_TOKEN) und Hugging Face (HF_TOKEN) setzen (Data/keys.json, Rechte 600),
///                      LLAMA_SWAP_KEY anzeigen/kopieren
///   Ports            – Ports von llama-swap, Bild-MCP und SearXNG (ports.json, gemeinsam mit Chat und Translate)
/// Ein „Speichern“ unten gilt für alle Reiter; „Datenordner öffnen“ wirkt sofort.
/// </summary>
internal sealed class SettingsWindow : Window
{
    private static readonly string[] ThemeNames = { "Wie System", "Hell", "Dunkel" };   // Reihenfolge wie AppTheme

    private readonly Action applyTheme;
    private readonly ComboBox theme = new() { Width = 200, ItemsSource = ThemeNames };
    private readonly CheckBox autostart = new() { Content = "Mit der Anmeldung starten" };
    private readonly List<(string Name, TextBox Field)> fields = new();
    private readonly TextBlock status = Ui.Text("", "dimmed");
    private readonly NumericUpDown swapPort = Fixed.Number(1024, 65535), mcpPort = Fixed.Number(1024, 65535), searchPort = Fixed.Number(1024, 65535);
    private readonly Func<int, int, int, Task<string?>> changePorts;

    /// <param name="applyTheme">Nach dem Speichern: Design übernehmen (alle Fenster färben sich selbst um).</param>
    /// <param name="changePorts">Neue Ports übernehmen (llama-swap und Bild-MCP neu starten); Fehlertext oder null.</param>
    /// <param name="startTab">0 = Allgemein, 1 = Zugangsschlüssel, 2 = Ports.</param>
    public SettingsWindow(string swapKey, Action applyTheme, Func<int, int, int, Task<string?>> changePorts, int startTab = 0)
    {
        this.applyTheme = applyTheme;
        this.changePorts = changePorts;
        Title = AppInfo.Versioned("Local AI Manager – Einstellungen");
        Icon = Ui.AppIcon();
        Width = 720;
        Height = 600;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // ---------------- Reiter „Allgemein“
        var general = Page();
        general.Children.Add(Section("Aussehen", first: true));
        var themeRow = Ui.Row(Ui.Text("Design"), theme);
        themeRow.Children[0].VerticalAlignment = VerticalAlignment.Center;
        general.Children.Add(themeRow);
        general.Children.Add(Ui.Text("„Wie System“ folgt der Hell/Dunkel-Einstellung der Arbeitsumgebung.", "hint"));

        general.Children.Add(Section("Start"));
        general.Children.Add(autostart);
        general.Children.Add(Ui.Text("Der Manager startet bei der Anmeldung (~/.config/autostart) und startet llama-swap und den Bild-MCP.", "hint"));

        general.Children.Add(Section("Datenordner"));
        general.Children.Add(Ui.Row(new TextBox { Text = Paths.Root, IsReadOnly = true, Width = 440 },
                                    Ui.Button("Öffnen", () => { if (!Shell.Open(Paths.Root)) ShowStatus("Öffnen fehlgeschlagen (xdg-open fehlt?)", "red"); })));
        general.Children.Add(Ui.Text("Config, Tools und Data der lokalen KI. Gewählt beim ersten Start.", "hint"));

        // ---------------- Reiter „Zugangsschlüssel“
        var keys = Page();
        Block(keys, "Civitai (CIVITAI_TOKEN)", "CIVITAI_TOKEN",
              "Kostenlos. Nötig für LoRAs, deren Ersteller den Download nur angemeldet erlauben. Auf civitai.com anmelden → Einstellungen → „API Keys“ → „Add API key“.",
              "https://civitai.com/user/account", "API-Key auf civitai.com erzeugen", first: true);
        Block(keys, "Hugging Face (HF_TOKEN)", "HF_TOKEN",
              "Kostenlos. Nötig für Modelle mit Zugangsbeschränkung (Lizenz auf der Modellseite bestätigen). Token mit Leserecht genügt.",
              "https://huggingface.co/settings/tokens", "Token auf huggingface.co erzeugen");
        keys.Children.Add(Section("Local AI (LLAMA_SWAP_KEY)"));
        keys.Children.Add(Ui.Text("Der Schlüssel für VS Code, den Chat auf dem Notebook und andere Programme. Wird hier nur angezeigt.", "hint"));
        var key = new TextBox { Text = swapKey, IsReadOnly = true, PasswordChar = '•', Width = 440 };
        keys.Children.Add(Ui.Row(key, Ui.Button("Kopieren", () => _ = CopyAsync(swapKey)), ShowToggle(key)));

        // ---------------- Reiter „Ports“
        var ports = Page();
        ports.Children.Add(Section("Ports", first: true));
        foreach (var (label, box, standard) in new[] { ("llama-swap", swapPort, LocalPorts.DefaultSwap), ("Bild-MCP", mcpPort, LocalPorts.DefaultMcp), ("SearXNG", searchPort, LocalPorts.DefaultSearch) })
        {
            box.Width = 110;
            TextBlock caption = Ui.Text(label);
            caption.Width = 90;
            caption.VerticalAlignment = VerticalAlignment.Center;
            TextBlock hint = Ui.Text($"Standard {standard}", "dimmed");
            hint.VerticalAlignment = VerticalAlignment.Center;
            ports.Children.Add(Ui.Row(caption, box, hint));
        }
        ports.Children.Add(Ui.Text("Nur ändern, wenn ein anderes Programm den Port belegt. Beim Speichern starten die Dienste " +
            "auf den neuen Ports neu; bei llama-swap und Bild-MCP werden geladene Modelle entladen, SearXNG startet allein neu.", "hint"));
        ports.Children.Add(Ui.Text("Chat und Translate auf diesem PC übernehmen die Ports von selbst. Von Hand anpassen: VS Code " +
            "(Menü → „VS-Code-Konfiguration …“), Chat und Translate auf dem Notebook, Firewall (ufw).", "hint"));
        swapPort.Value = LocalPorts.Swap;
        mcpPort.Value = LocalPorts.Mcp;
        searchPort.Value = LocalPorts.Search;

        var tabs = new TabControl { Margin = new Thickness(12, 8, 12, 0) };
        tabs.Items.Add(new TabItem { Header = "Allgemein", Content = Scroll(general) });
        tabs.Items.Add(new TabItem { Header = "Zugangsschlüssel", Content = Scroll(keys) });
        tabs.Items.Add(new TabItem { Header = "Ports", Content = Scroll(ports) });
        tabs.SelectedIndex = startTab;

        // ---------------- Knopfleiste unten
        status.VerticalAlignment = VerticalAlignment.Center;
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8, Margin = new Thickness(20, 10, 20, 14) };
        bar.Children.Add(status);
        Button close = Ui.Button("Schließen", Close);
        Grid.SetColumn(close, 1);
        bar.Children.Add(close);
        Button save = Ui.Button("Speichern", Save, accent: true);
        Grid.SetColumn(save, 2);
        bar.Children.Add(save);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(tabs);
        Content = root;

        theme.SelectedIndex = (int)UserSettings.Theme;
        autostart.IsChecked = Autostart.Active;
        KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) Close(); };
    }

    private static StackPanel Page() => new() { Spacing = 6, Margin = new Thickness(8, 4, 8, 16) };

    private static ScrollViewer Scroll(Control content) => new() { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

    private static TextBlock Section(string title, bool first = false)
    {
        TextBlock t = Ui.Text(title, "section");
        t.Margin = new Thickness(0, first ? 4 : 14, 0, 0);
        return t;
    }

    private static CheckBox ShowToggle(TextBox box)
    {
        var show = new CheckBox { Content = "anzeigen", VerticalAlignment = VerticalAlignment.Center };
        show.IsCheckedChanged += (_, _) => box.PasswordChar = show.IsChecked == true ? '\0' : '•';
        return show;
    }

    private void Block(StackPanel panel, string title, string variable, string hint, string page, string pageText, bool first = false)
    {
        var field = new TextBox { Text = AccessKeys.Read(variable) ?? "", PasswordChar = '•', Width = 440, PlaceholderText = "nicht gesetzt" };
        panel.Children.Add(Section(title, first));
        panel.Children.Add(Ui.Text(hint, "hint"));
        panel.Children.Add(Ui.Row(field, Ui.Button("Kopieren", () => _ = CopyAsync(field.Text ?? "")), ShowToggle(field)));
        var link = new HyperlinkButton { Content = pageText, Padding = new Thickness(0) };
        link.Click += (_, _) => Shell.Open(page);
        panel.Children.Add(link);
        fields.Add((variable, field));
    }

    private async Task CopyAsync(string text)
    {
        if (text.Trim().Length == 0 || Clipboard == null) return;
        try { await Clipboard.SetTextAsync(text.Trim()); } catch { }
    }

    private async void Save()
    {
        var problems = new List<string>();
        try
        {
            UserSettings.Theme = (AppTheme)Math.Max(0, theme.SelectedIndex);
            applyTheme();
        }
        catch (Exception ex) { problems.Add("Design: " + ex.Message); }
        try
        {
            bool on = autostart.IsChecked == true;
            if (on != Autostart.Active) Autostart.Set(on);
        }
        catch (Exception ex) { problems.Add("Autostart: " + ex.Message); }
        try
        {
            foreach (var (name, field) in fields) AccessKeys.Set(name, field.Text);
        }
        catch (Exception ex) { problems.Add("Zugangsschlüssel: " + ex.Message); }
        bool portsChanged = Fixed.Val(swapPort) != LocalPorts.Swap || Fixed.Val(mcpPort) != LocalPorts.Mcp || Fixed.Val(searchPort) != LocalPorts.Search;
        if (portsChanged)
        {
            ShowStatus("Ports werden geändert – die Dienste starten neu …", "dimmed");
            if (await changePorts(Fixed.Val(swapPort), Fixed.Val(mcpPort), Fixed.Val(searchPort)) is string e) problems.Add("Ports: " + e);
            swapPort.Value = LocalPorts.Swap;   // bei einem Fehler die gültigen Werte zeigen
            mcpPort.Value = LocalPorts.Mcp;
            searchPort.Value = LocalPorts.Search;
        }

        if (problems.Count == 0)
            ShowStatus(portsChanged ? $"Gespeichert. Ports: llama-swap {LocalPorts.Swap}, Bild-MCP {LocalPorts.Mcp}, SearXNG {LocalPorts.Search}."
                                    : "Gespeichert. Neue Schlüssel (Data/keys.json, nur für dich lesbar) gelten sofort für den Manager.", "green");
        else
            ShowStatus("Nicht alles gespeichert – " + string.Join(" · ", problems), "red");
    }

    private void ShowStatus(string text, string cssClass)
    {
        foreach (string c in new[] { "dimmed", "green", "red" }) status.Classes.Set(c, c == cssClass);
        status.Text = text;
    }
}
