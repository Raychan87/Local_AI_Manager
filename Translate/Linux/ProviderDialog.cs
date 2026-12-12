using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Local_AI_Translate;

/// <summary>
/// Externen Anbieter (OpenAI-kompatibel) anlegen oder bearbeiten: Name, Adresse, API-Key, an/aus. „Modelle abrufen“ holt
/// die Modellliste und erkennt Bildfähigkeit und Kontextgröße; in der Tabelle lässt sich je Modell einstellen, ob es in der
/// Modellauswahl erscheint, ob es Bilder versteht und wie groß sein Kontext ist (leer bzw. „Automatisch“ = wie erkannt).
/// </summary>
internal sealed class ProviderDialog : Window
{
    private static readonly string[] VisionChoices = { Lang.T("popup.auto"), Lang.T("common.yes"), Lang.T("common.no") };

    /// <summary>Spalten von Kopfzeile und Tabelle: Zeigen, Modell, Bild, Kontext, Erkannt. Feste Breiten, damit beide fluchten.</summary>
    private const string Columns = "70,*,130,120,330";

    /// <summary>Steuerelemente einer Tabellenzeile.</summary>
    private sealed record Row(ProviderModel Model, CheckBox Show, ComboBox Vision, TextBox Context);

    private readonly Provider provider;
    private readonly TextBox name, url, key;
    private readonly CheckBox showKey, enabled;
    private readonly TextBlock status;
    private readonly Button fetchButton;
    private readonly Grid table;
    private readonly List<Row> rows = new();
    private CancellationTokenSource? fetching;

    /// <summary>True, wenn mit OK geschlossen.</summary>
    public bool Accepted { get; private set; }

    /// <summary>Der bearbeitete Anbieter (nach OK).</summary>
    public Provider Result => provider;

    /// <param name="provider">Kopie des Anbieters (wird verändert) bzw. ein neuer.</param>
    public ProviderDialog(Provider provider, WindowIcon? icon)
    {
        this.provider = provider;
        Title = provider.Name.Length > 0 ? Lang.T("provider.edit") : Lang.T("provider.add");
        if (icon != null) Icon = icon;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Width = 900;
        Height = 640;
        MinWidth = 680;
        MinHeight = 460;

        name = new TextBox { Text = provider.Name, PlaceholderText = Lang.T("provider.name.placeholder"), VerticalContentAlignment = VerticalAlignment.Center };
        url = new TextBox { Text = provider.Url, PlaceholderText = Lang.T("provider.url.placeholder"), VerticalContentAlignment = VerticalAlignment.Center };
        key = new TextBox { Text = provider.Key, PlaceholderText = Lang.T("provider.key.placeholder"), PasswordChar = '•', VerticalContentAlignment = VerticalAlignment.Center };
        showKey = new CheckBox { Content = Lang.T("settings.key.show"), Margin = new Thickness(8, 0, 0, 0) };
        enabled = new CheckBox { Content = Lang.T("provider.enabled"), IsChecked = provider.Enabled };
        fetchButton = new Button { Content = Lang.T("provider.fetch") };
        status = new TextBlock { Classes = { "dimmed" }, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 0, 0) };
        table = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns), RowSpacing = 4, ColumnSpacing = 8 };
        var allButton = new Button { Content = Lang.T("provider.showAll") };
        var noneButton = new Button { Content = Lang.T("provider.showNone") };
        var cancelButton = new Button { Content = Lang.T("common.cancel") };
        var okButton = new Button { Content = "OK", Classes = { "accent" } };

        // Aufbau: Felder, Abrufen + Status, Hinweis, Tabelle (füllt), Knöpfe
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("90,*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto"), RowSpacing = 6 };
        void Field(int r, string label, Control input, Control? extra = null)
        {
            if (label.Length > 0)
            {
                var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetRow(l, r);
                fields.Children.Add(l);
            }
            Grid.SetRow(input, r);
            Grid.SetColumn(input, 1);
            if (extra == null) Grid.SetColumnSpan(input, 2);
            fields.Children.Add(input);
            if (extra == null) return;
            Grid.SetRow(extra, r);
            Grid.SetColumn(extra, 2);
            fields.Children.Add(extra);
        }
        Field(0, Lang.T("provider.name"), name);
        Field(1, Lang.T("provider.url"), url);
        Field(2, Lang.T("settings.apiKey"), key, showKey);
        Field(3, "", enabled);
        var fetchRow = new DockPanel();
        DockPanel.SetDock(fetchButton, Dock.Left);
        fetchRow.Children.Add(fetchButton);
        fetchRow.Children.Add(status);
        Field(4, "", fetchRow);

        var hint = new TextBlock
        {
            Classes = { "hint" }, Margin = new Thickness(0, 10, 0, 6),
            Text = Lang.T("provider.hintLinux"),
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns), ColumnSpacing = 8, Margin = new Thickness(8, 0, 8, 4) };
        string[] titles = { Lang.T("provider.col.show"), Lang.T("main.model"), Lang.T("provider.col.vision"), Lang.T("provider.col.context"), Lang.T("provider.col.detected") };
        for (int i = 0; i < titles.Length; i++)
        {
            var t = new TextBlock { Text = titles[i], Classes = { "dimmed" } };
            Grid.SetColumn(t, i);
            header.Children.Add(t);
        }
        var scroller = new ScrollViewer { Content = table, Padding = new Thickness(8, 4, 8, 4) };
        var tableBorder = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = scroller,
        };
        tableBorder.Bind(Border.BorderBrushProperty, tableBorder.GetResourceObservable("LkBorder"));

        var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var leftButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        leftButtons.Children.Add(allButton);
        leftButtons.Children.Add(noneButton);
        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        rightButtons.Children.Add(cancelButton);
        rightButtons.Children.Add(okButton);
        DockPanel.SetDock(leftButtons, Dock.Left);
        buttons.Children.Add(leftButtons);
        buttons.Children.Add(rightButtons);

        var root = new DockPanel { Margin = new Thickness(16, 12, 16, 16) };
        DockPanel.SetDock(fields, Dock.Top);
        DockPanel.SetDock(hint, Dock.Top);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(fields);
        root.Children.Add(hint);
        root.Children.Add(header);
        root.Children.Add(buttons);
        root.Children.Add(tableBorder);
        Content = root;

        showKey.IsCheckedChanged += (_, _) => key.RevealPassword = showKey.IsChecked == true;
        fetchButton.Click += async (_, _) => await FetchAsync(null);
        allButton.Click += (_, _) => SetAllShown(true);
        noneButton.Click += (_, _) => SetAllShown(false);
        okButton.Click += (_, _) => Accept();
        cancelButton.Click += (_, _) => Close();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Closed += (_, _) => fetching?.Cancel();
        Opened += async (_, _) => { if ((url.Text ?? "").Trim().Length > 0) await FetchAsync(Providers.RecentAge); else name.Focus(); };
    }

    /// <summary>Werte der Felder in den Anbieter übernehmen (vor dem Abruf und beim OK).</summary>
    private void TakeFields()
    {
        provider.Url = (url.Text ?? "").Trim();
        provider.Key = key.Text ?? "";
        provider.Enabled = enabled.IsChecked == true;
        string n = (name.Text ?? "").Trim();
        if (n.Length == 0 && Uri.TryCreate(provider.Url.Contains("://") ? provider.Url : "https://" + provider.Url, UriKind.Absolute, out Uri? uri))
            n = uri.Host;
        provider.Name = n;
    }

    /// <param name="maxAge">Ist der letzte Abruf jünger, wird er gezeigt (beim Öffnen); null = neu abrufen („Modelle abrufen“).</param>
    private async Task FetchAsync(TimeSpan? maxAge)
    {
        if ((url.Text ?? "").Trim().Length == 0) { SetStatus(Lang.T("provider.needUrl"), "yellow"); return; }
        if (!TakeRows()) return;
        TakeFields();
        fetching?.Cancel();
        var cts = fetching = new CancellationTokenSource();
        fetchButton.IsEnabled = false;
        SetStatus(Lang.T("provider.fetching"), "dimmed");
        try
        {
            ProviderResult result = await Providers.DetectAsync(provider, maxAge, cts.Token);
            if (cts.IsCancellationRequested) return;
            url.Text = provider.Url;   // evtl. mit „/v1“ ergänzt
            if (result.Error != null && result.CachedFrom == null) { SetStatus(result.Error, "red"); return; }
            if (result.CachedFrom == null) Providers.Prune(result);   // nicht mehr gemeldete Modelle fallen aus der Liste (gespeichert mit OK)
            FillRows(result.Models.OrderByDescending(m => m.IsNew).ToList());   // neue oben
            if (result.CachedFrom is DateTime at) SetStatus($"{result.Error} Gezeigt: letzter Stand vom {at:dd.MM. HH:mm}.", "yellow");
        }
        catch (OperationCanceledException) { }
        finally { fetchButton.IsEnabled = true; }
    }

    private void FillRows(List<ProviderModel> models)
    {
        table.Children.Clear();
        table.RowDefinitions.Clear();
        rows.Clear();
        foreach (ProviderModel m in models)
        {
            ModelSetting? s = provider.SettingFor(m.Id);
            int r = table.RowDefinitions.Count;
            table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var row = new Row(m,
                new CheckBox { IsChecked = m.Show, VerticalAlignment = VerticalAlignment.Center },
                new ComboBox { ItemsSource = VisionChoices, SelectedIndex = s?.Vision switch { true => 1, false => 2, _ => 0 }, HorizontalAlignment = HorizontalAlignment.Stretch },
                new TextBox { Text = s?.Context?.ToString() ?? "", PlaceholderText = m.DetectedContext is int c ? Providers.ShortContext(c) : "", VerticalContentAlignment = VerticalAlignment.Center });
            row.Show.IsCheckedChanged += (_, _) => UpdateCount();
            row.Vision.SelectionChanged += (_, _) => UpdateCount();
            var label = new TextBlock
            {
                Text = m.Name == m.Id ? m.Id : $"{m.Name}  ({m.Id})", VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            ToolTip.SetTip(label, label.Text);
            var detected = new TextBlock { Text = Detected(m), Classes = { m.IsNew ? "accent" : "dimmed" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(detected, detected.Text);
            Control[] cells = { row.Show, label, row.Vision, row.Context, detected };
            for (int i = 0; i < cells.Length; i++)
            {
                Grid.SetRow(cells[i], r);
                Grid.SetColumn(cells[i], i);
                table.Children.Add(cells[i]);
            }
            rows.Add(row);
        }
        UpdateCount();
    }

    /// <summary>Was die Erkennung gefunden hat, z. B. „Bild: ja (Modellliste) · Kontext: 128k (Ollama)“.</summary>
    private static string Detected(ProviderModel m)
    {
        string added = m.IsNew ? Lang.T("provider.new") + " · " : "";
        string vision = m.DetectedVision switch
        {
            true => Lang.T("provider.vision.yes"),
            false => Lang.T("provider.vision.no"),
            null => Lang.T("provider.vision.unknown"),
        } + (m.VisionSource.Length > 0 ? $" ({m.VisionSource})" : "");
        string context = m.DetectedContext is int c ? Lang.T("provider.context", Providers.ShortContext(c)) + (m.ContextSource.Length > 0 ? $" ({m.ContextSource})" : "")
            : Lang.T("provider.context.unknown");
        return added + vision + " · " + context + (m.LikelyChat ? "" : " · " + Lang.T("provider.notChat"));
    }

    private void SetAllShown(bool show)
    {
        foreach (Row row in rows) row.Show.IsChecked = show;
        UpdateCount();
    }

    private void UpdateCount()
    {
        if (rows.Count == 0) return;
        int shown = rows.Count(r => r.Show.IsChecked == true);
        int vision = rows.Count(r => r.Vision.SelectedIndex switch { 1 => true, 2 => false, _ => r.Model.DetectedVision ?? false });
        SetStatus(Lang.T("provider.summary", rows.Count, shown, vision), "green");
    }

    /// <summary>Einstellungen der Tabelle in den Anbieter übernehmen (nur Abweichungen von der Erkennung werden gespeichert).</summary>
    private bool TakeRows()
    {
        foreach (Row row in rows)
        {
            ProviderModel m = row.Model;
            bool show = row.Show.IsChecked == true;
            var s = new ModelSetting
            {
                Show = show,   // immer gesetzt: damit steht das Modell in der Liste des Nutzers
                Vision = row.Vision.SelectedIndex switch { 1 => true, 2 => false, _ => null },
            };
            string context = (row.Context.Text ?? "").Trim().Replace(".", "").Replace(" ", "");
            if (context.EndsWith('k') || context.EndsWith('K'))
                context = int.TryParse(context[..^1], out int k) ? (k * 1024).ToString() : context;
            if (context.Length > 0)
            {
                if (!int.TryParse(context, out int c) || c < 256)
                {
                    SetStatus(Lang.T("provider.badContext", m.Name), "red");
                    row.Context.Focus();
                    return false;
                }
                s.Context = c;
            }
            if (s.IsEmpty) provider.Models.Remove(m.Id);
            else provider.Models[m.Id] = s;
        }
        return true;
    }

    private void Accept()
    {
        if ((url.Text ?? "").Trim().Length == 0) { SetStatus(Lang.T("provider.needUrl"), "yellow"); return; }
        if (!TakeRows()) return;
        TakeFields();
        Accepted = true;
        Close();
    }

    private void SetStatus(string text, string color)
    {
        status.Text = text;
        foreach (string c in new[] { "dimmed", "yellow", "red", "green" }) status.Classes.Set(c, c == color);
    }
}
