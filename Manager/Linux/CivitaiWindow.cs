using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>
/// LoRAs auf Civitai suchen (ohne Konto) und als Extra oder Figur anlegen. Gesucht wird nur in den Modell-Familien, für
/// die es eingerichtete Rezepte gibt; je Familie wird eine Version gewählt (die neueste vorausgewählt).
/// Nachbau von Manager/Windows/CivitaiDialog.cs. Ergebnis: Pfad der angelegten extra.json/character.json (null = nichts angelegt).
/// </summary>
internal sealed class CivitaiWindow : Window
{
    private readonly List<string> families;
    private readonly string modelsFolder;
    private readonly TextBox search, name, description;
    private readonly ComboBox kind, family, sorting, createAs;
    private readonly CheckBox nsfw;
    private readonly ListBox results, versions;
    private readonly TextBlock title, info, status, triggerText;
    private readonly Image image;
    private readonly HyperlinkButton page;
    private readonly Button more, load, close;
    private readonly ProgressBar bar;
    private string? nextCursor;
    private CivitaiModel? model;
    private CancellationTokenSource? searchCts, loadCts;
    private bool ready, closed;
    private readonly TaskCompletionSource<string?> result = new();

    /// <summary>Pfad der angelegten extra.json/character.json (null = nichts angelegt).</summary>
    private string? createdPath;

    private sealed class VersionEntry
    {
        public CivitaiVersion V { get; }
        public bool Fits { get; }
        public CheckBox Box { get; }
        public VersionEntry(CivitaiVersion v, bool fits)
        {
            V = v;
            Fits = fits;
            Box = new CheckBox { Content = NoKeys(ToString()), IsEnabled = fits };
        }
        public override string ToString() =>
            $"{V.Family ?? V.BaseModel}  –  {V.Name}" + (V.FileName is CivitaiFile d ? $"  ({d.Size / 1048576.0:0} MB)" : "") +
            (Fits ? "" : Lang.T("images.fitsNoneOfYour")) + (V.Date is DateTime t ? $"  ·  {t:dd.MM.yyyy}" : "");
    }

    private CivitaiWindow(List<string> families, string modelsFolder, string startKind, Action openKeys, string? startSearch)
    {
        this.families = families;
        this.modelsFolder = modelsFolder;
        Title = AppInfo.Versioned(Lang.T("images.localAiManagerLora"));
        Icon = Ui.AppIcon();
        Width = 1240;
        Height = 840;
        MinWidth = 1000;
        MinHeight = 640;
        FontSize = Draw.FontSize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        // ---------------- Suchzeile
        search = Input(Lang.T("images.searchTermOrCivitai"), 360);
        kind = Dropdown(170, Civitai.Categories.Select(k => k.Label).ToArray());
        kind.SelectedIndex = Math.Max(0, Array.FindIndex(Civitai.Categories, k => k.Kind == startKind));
        family = Dropdown(170, new[] { Lang.T("images.allMyFamilies") }.Concat(families).ToArray());
        Tip(family, Lang.T("images.onlyLorasForModel") + string.Join(", ", families));
        sorting = Dropdown(160, Lang.T("images.mostDownloads"), Lang.T("images.highestRated"), Lang.T("images.newest"));
        nsfw = new CheckBox { Content = Lang.T("images.showNsfw"), VerticalAlignment = VerticalAlignment.Center };
        Button searchButton = MakeButton(Lang.T("images.search"), K.AccentDark);
        Button key = MakeButton("API-Key …");
        Tip(key, Lang.T("images.setCivitaiApiKey"));
        key.Click += (_, _) => openKeys();
        var searchLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (Control c in new Control[] { search, kind, family, sorting, searchButton, nsfw, key }) searchLine.Children.Add(c);
        foreach (Button b in new[] { searchButton, key }) b.Height = 32;

        // ---------------- links: Ergebnisse
        results = List();
        more = MakeButton(Lang.T("images.loadMore"));
        more.HorizontalAlignment = HorizontalAlignment.Stretch;
        more.HorizontalContentAlignment = HorizontalAlignment.Center;
        more.Height = 34;
        more.Margin = new Thickness(0, 8, 0, 0);
        more.IsEnabled = false;
        var left = new DockPanel { Width = 440 - 14, Margin = new Thickness(0, 10, 14, 0) };
        DockPanel.SetDock(more, Dock.Bottom);
        left.Children.Add(more);
        left.Children.Add(results);

        // ---------------- rechts: Details
        title = Label("", K.Text, 17, bold: true);
        info = Label("", K.Dimmed);
        page = new HyperlinkButton { Padding = new Thickness(0), Margin = new Thickness(0, 4, 0, 0) };
        image = new Image { Stretch = Stretch.Uniform };
        var imageBack = new Border { Child = image, CornerRadius = new CornerRadius(4), ClipToBounds = true }.Bg(K.Surface);
        description = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top,
        }.Fg(K.Dimmed);
        versions = List();
        triggerText = Label("", K.Dimmed);
        triggerText.Margin = new Thickness(0, 4, 0, 0);
        var header = new StackPanel();
        header.Children.Add(title);
        header.Children.Add(info);
        header.Children.Add(page);
        var rightColumn = new Grid { RowDefinitions = new RowDefinitions("Auto,45*,Auto,Auto,55*"), Margin = new Thickness(12, 0, 0, 0) };
        Control[] rows = { Section(Lang.T("images.versionsOnePerFamily")), versions, triggerText, Section(Lang.T("images.description")), description };
        for (int i = 0; i < rows.Length; i++)
        {
            Grid.SetRow(rows[i], i);
            rightColumn.Children.Add(rows[i]);
        }
        var middle = new Grid { ColumnDefinitions = new ColumnDefinitions("45*,55*"), Margin = new Thickness(0, 8, 0, 0) };
        middle.Children.Add(imageBack);
        Grid.SetColumn(rightColumn, 1);
        middle.Children.Add(rightColumn);

        createAs = Dropdown(200);
        createAs.Items.Add(Lang.T("images.characterCharacter2"));
        foreach (var k in Civitai.Categories.Where(k => k.Kind.Length > 0 && k.Kind != "character")) createAs.Items.Add(Lang.T("images.extra") + k.Label);
        createAs.Items.Add(Lang.T("images.extraOther"));
        name = Input(Lang.T("images.shortNameParameterIn"), 220);
        load = MakeButton(Lang.T("images.downloadCreate2"), K.AccentDark);
        close = MakeButton(Lang.T("images.close"));
        load.IsEnabled = false;
        bar = new ProgressBar { Minimum = 0, Maximum = 1000, Height = 8, MinHeight = 8, IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
        status = Label("", K.Dimmed);
        status.Margin = new Thickness(0, 6, 0, 0);
        TextBlock Small(string t, double leftMargin)
        {
            TextBlock l = Label(t, K.Dimmed);
            l.VerticalAlignment = VerticalAlignment.Center;
            l.Margin = new Thickness(leftMargin, 0, 0, 0);
            return l;
        }
        var createLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        foreach (Control c in new Control[] { Small(Lang.T("images.createAs"), 0), createAs, Small(Lang.T("models.name"), 12), name }) createLine.Children.Add(c);
        var buttonLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        buttonLine.Children.Add(load);
        buttonLine.Children.Add(close);
        var bottom = new StackPanel();
        bottom.Children.Add(createLine);
        bottom.Children.Add(buttonLine);
        bottom.Children.Add(status);

        var detail = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        Control[] parts = { header, middle, bar, bottom };
        for (int i = 0; i < parts.Length; i++)
        {
            Grid.SetRow(parts[i], i);
            detail.Children.Add(parts[i]);
        }

        var root = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(searchLine, Dock.Top);
        DockPanel.SetDock(left, Dock.Left);
        root.Children.Add(searchLine);
        root.Children.Add(left);
        root.Children.Add(detail);
        Content = root;

        // ---------------- Ereignisse
        searchButton.Click += async (_, _) => await SearchAsync(false);
        search.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await SearchAsync(false); } };
        more.Click += async (_, _) => await SearchAsync(true);
        foreach (ComboBox c in new[] { kind, family, sorting }) c.SelectionChanged += async (_, _) => { if (ready) await SearchAsync(false); };
        nsfw.IsCheckedChanged += async (_, _) => { if (ready) await SearchAsync(false); };
        results.SelectionChanged += async (_, _) => { if (Selected(results) is CivitaiModel m) await ShowAsync(m.Id, null); };
        versions.SelectionChanged += (_, _) => ShowTrigger();
        page.Click += (_, _) => { if (page.Tag is string u) Open(u); };
        load.Click += async (_, _) => await LoadAsync();
        close.Click += (_, _) => { if (loadCts != null) loadCts.Cancel(); else Close(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape && loadCts == null) Close(); };
        Opened += async (_, _) =>
        {
            if (startSearch != null) search.Text = startSearch;
            ready = true;
            search.Focus();
            await SearchAsync(false);
        };
        Closed += (_, _) => result.TrySetResult(createdPath);
    }

    public static Task<string?> ShowAsync(Window owner, List<string> families, string modelsFolder, string startKind, Action openKeys, string? startSearch = null)
    {
        var w = new CivitaiWindow(families, modelsFolder, startKind, openKeys, startSearch);
        _ = w.ShowDialog(owner);
        return w.result.Task;
    }

    private static TextBlock Section(string text)
    {
        TextBlock t = SectionLabel(text);
        t.Margin = new Thickness(0, 6, 0, 4);
        return t;
    }

    // ------------------------------------------------------------------ Suche

    private async Task SearchAsync(bool additional)
    {
        string t = (search.Text ?? "").Trim();
        if (!additional && Civitai.FromUrl(t) is { } adr)
        {
            await ShowAsync(adr.Model, adr.Version);
            return;
        }
        searchCts?.Cancel();
        searchCts = new CancellationTokenSource();
        CancellationToken ct = searchCts.Token;
        if (!additional) { results.Items.Clear(); ResetScroll(results); nextCursor = null; }
        Report(Lang.T("images.searchingOnCivitai"), K.Yellow);
        try
        {
            var fam = family.SelectedIndex <= 0 ? families : new List<string> { (string)family.SelectedItem! };
            string sort = sorting.SelectedIndex switch { 1 => "Highest Rated", 2 => "Newest", _ => "Most Downloaded" };
            var (found, next) = await Civitai.SearchAsync(t, Civitai.Categories[Math.Max(0, kind.SelectedIndex)].Tag, fam, sort, nsfw.IsChecked == true,
                                                          additional ? nextCursor : null, ct);
            if (ct.IsCancellationRequested || closed) return;
            nextCursor = next;
            foreach (CivitaiModel m in found.Where(m => m.Versions.Any(v => v.Family != null && families.Contains(v.Family))))
            {
                CivitaiModel entry = m;
                results.Items.Add(Row(entry, 50, (g, r) => DrawResult(g, r, entry)));
            }
            more.IsEnabled = nextCursor != null;
            Report(results.Items.Count == 0 ? Lang.T("images.nothingFound") : Lang.T("images.0LorasPickOne", results.Items.Count), K.Dimmed);
            if (!additional && results.Items.Count > 0) results.SelectedIndex = 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Report(Lang.T("images.searchFailed") + ex.Message, K.Red); }
    }

    private void DrawResult(DrawingContext g, Rect r, CivitaiModel m)
    {
        Draw.Text(g, m.Name, new Rect(10, 6, r.Width - 20, 22), K.Text, bold: true);
        var fams = m.Versions.Select(v => v.Family).OfType<string>().Where(families.Contains).Distinct();
        string z2 = $"{string.Join(", ", fams)}  ·  ↓ {HuggingFace.Number(m.Downloads)}  ·  👍 {HuggingFace.Number(m.Thumb)}" + (m.Nsfw ? "  ·  NSFW" : "");
        Draw.Text(g, z2, new Rect(10, 27, r.Width - 20, 20), K.Dimmed, Draw.Small);
    }

    // ------------------------------------------------------------------ Details

    private async Task ShowAsync(long id, long? version)
    {
        searchCts?.Cancel();
        searchCts = new CancellationTokenSource();
        CancellationToken ct = searchCts.Token;
        Report(Lang.T("images.readingModel"), K.Yellow);
        try
        {
            CivitaiModel m = await Civitai.ModelAsync(id, ct);
            if (ct.IsCancellationRequested || closed) return;
            model = m;
            title.Text = m.Name;
            info.Text = Lang.T("images.0By12", m.NodeType, m.Creator, HuggingFace.Number(m.Downloads), HuggingFace.Number(m.Thumb)) +
                        (m.Tags.Count > 0 ? "  ·  " + string.Join(", ", m.Tags.Take(8)) : "");
            page.Content = NoKeys(Lang.T("images.openOnCivitai") + m.Page);
            page.Tag = version is long v0 ? $"{m.Page}?modelVersionId={v0}" : m.Page;
            description.Text = m.Description;

            versions.Items.Clear();
            var selected = new HashSet<string>();
            foreach (CivitaiVersion v in m.Versions)
            {
                bool fits = v.Family != null && families.Contains(v.Family) && v.FileName != null;
                var entry = new VersionEntry(v, fits);
                // Vorauswahl: die gewünschte Version, sonst die neueste je Familie
                bool check = fits && (version is long vid ? v.Id == vid : selected.Add(v.Family!));
                if (version is long && check) selected.Add(v.Family!);
                entry.Box.IsChecked = check;
                entry.Box.IsCheckedChanged += (_, _) => VersionTicked(entry);
                versions.Items.Add(new ListBoxItem { Tag = entry, Content = entry.Box, Padding = new Thickness(8, 4) });
            }
            if (version is long && selected.Count == 0)   // gewünschte Version passt nicht zu den eigenen Familien
                Report(Lang.T("images.thisVersionBelongsTo"), K.Red);
            if (versions.Items.Count > 0)
                versions.SelectedIndex = Math.Max(0, Entries().ToList().FindIndex(e => e.Box.IsChecked == true));

            string suggestedKind = Civitai.KindFromTags(m.Tags);
            createAs.SelectedIndex = suggestedKind == "character" ? 0
                : Math.Max(0, createAs.Items.IndexOf(Lang.T("images.extra") + (Civitai.Categories.FirstOrDefault(k => k.Kind == suggestedKind).Label ?? Lang.T("images.other"))));
            name.Text = Civitai.ShortName(m.Name);
            CheckButton();
            if (version is null || selected.Count > 0) Report(Lang.T("images.versionsForYourFamilies"), K.Dimmed);
            await ImageAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Report(ex.Message, K.Red); }
    }

    private IEnumerable<VersionEntry> Entries() => Tags(versions).OfType<VersionEntry>();

    private async Task ImageAsync(CancellationToken ct)
    {
        (image.Source as IDisposable)?.Dispose();
        image.Source = null;
        var v = Selected(versions) as VersionEntry ?? Entries().FirstOrDefault();
        string? url = v?.V.Images.Where(b => nsfw.IsChecked == true || b.NsfwLevel <= 1).Select(b => b.Url).FirstOrDefault();
        if (url == null) return;
        Bitmap? b = null;
        if (await Civitai.PreviewAsync(url, ct) is byte[] bytes)
            try { b = new Bitmap(new MemoryStream(bytes)); } catch { }
        if (!ct.IsCancellationRequested && !closed) image.Source = b; else b?.Dispose();
    }

    /// <summary>Je Familie nur eine Version (nicht passende sind gar nicht anhakbar).</summary>
    private void VersionTicked(VersionEntry v)
    {
        if (v.Box.IsChecked == true)
            foreach (VersionEntry o in Entries())
                if (o != v && o.V.Family == v.V.Family && o.Box.IsChecked == true) o.Box.IsChecked = false;
        CheckButton();
    }

    private void ShowTrigger()
    {
        if (Selected(versions) is not VersionEntry v) return;
        triggerText.Text = v.V.Trigger.Count > 0 ? Lang.T("images.trigger") + string.Join(", ", v.V.Trigger) : Lang.T("images.noTriggerWordsGiven");
        if (searchCts != null) _ = ImageAsync(searchCts.Token);
    }

    private void CheckButton() => load.IsEnabled = model != null && loadCts == null && Entries().Any(e => e.Box.IsChecked == true);

    // ------------------------------------------------------------------ Laden

    private async Task LoadAsync()
    {
        if (model == null) return;
        var selected = Entries().Where(e => e.Box.IsChecked == true).Select(e => e.V).ToList();
        string n = Civitai.ShortName(name.Text ?? "");
        if (selected.Count == 0 || n.Length == 0) return;
        string kindName = createAs.SelectedIndex == 0 ? "character"
            : Civitai.Categories.FirstOrDefault(k => Lang.T("images.extra") + k.Label == (string?)createAs.SelectedItem).Kind is { Length: > 0 } a ? a : "other";
        loadCts = new CancellationTokenSource();
        load.IsEnabled = false;
        close.Content = Lang.T("models.cancel");
        bar.IsVisible = true;
        var progress = new Progress<(string Text, long Read, long Total)>(x =>
        {
            if (x.Total > 0) bar.Value = Math.Clamp(1000.0 * x.Read / x.Total, 0, 1000);
            Report($"{x.Text}: {x.Read / 1e6:0} / {x.Total / 1e6:0} MB", K.Yellow);
        });
        try
        {
            createdPath = await ImageCatalog.CreateFromCivitaiAsync(model, selected, kindName, n, modelsFolder, progress, loadCts.Token);
            Report(Lang.T("civitai.created", n, string.Join(", ", selected.Select(v => v.Family))), K.Green);
        }
        catch (OperationCanceledException) { Report(Lang.T("images.cancelled"), K.Red); }
        catch (Exception ex)
        {
            Report(ex.Message + (ex.Message.Contains(Lang.T("images.login")) ? Lang.T("images.aboveApiKeyEnter") : ""), K.Red);
        }
        finally
        {
            loadCts.Dispose();
            loadCts = null;
            if (!closed)
            {
                bar.IsVisible = false;
                close.Content = Lang.T("images.close");
                CheckButton();
            }
        }
    }

    private void Report(string text, string color)
    {
        status.Text = text;
        status.Fg(color);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (loadCts != null) { loadCts.Cancel(); e.Cancel = true; return; }   // erst abbrechen, dann schließen
        searchCts?.Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        (image.Source as IDisposable)?.Dispose();
        base.OnClosed(e);
    }
}
