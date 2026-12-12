namespace Local_AI_Manager;

/// <summary>
/// LoRAs auf Civitai suchen (ohne Konto) und als Extra oder Figur anlegen. Gesucht wird nur in den Modell-Familien, für
/// die es eingerichtete Rezepte gibt; je Familie wird eine Version gewählt (die neueste vorausgewählt).
/// </summary>
internal sealed class CivitaiDialog : WindowBase
{
    private readonly List<string> families;
    private readonly string modelsFolder;
    private readonly TextBox search, name;
    private readonly ComboBox kind, family, sorting, createAs;
    private readonly CheckBox nsfw;
    private readonly ListBox results;
    private readonly CheckList versions;
    private readonly Label title, info, status, triggerText;
    private readonly TextBox description;
    private readonly PictureBox image;
    private readonly LinkLabel page;
    private readonly Button searchButton, more, load, close;
    private readonly ProgressLine bar;
    private string? nextCursor;
    private CivitaiModel? model;
    private CancellationTokenSource? searchCts, loadCts;
    private bool settingCheck;

    /// <summary>Pfad der angelegten extra.json/character.json (null = nichts angelegt).</summary>
    public string? CreatedPath { get; private set; }

    public CivitaiDialog(Icon icon, List<string> families, string modelsFolder, string startKind, string? startSearch = null)
        : base(Lang.T("images.localAiManagerLora"), icon)
    {
        this.families = families;
        this.modelsFolder = modelsFolder;
        StartPosition = FormStartPosition.CenterParent;
        Rectangle work = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min(S(1240), work.Width), Math.Min(S(840), work.Height));
        MinimumSize = new Size(Math.Min(S(1000), work.Width), Math.Min(S(640), work.Height));
        Padding = new Padding(S(14));
        var tips = Skin.Tip(new ToolTip());

        // ---------------- Suchzeile
        search = Input(Lang.T("images.searchTermOrCivitai"), S(360));
        kind = Dropdown(S(170), Civitai.Categories.Select(k => k.Label).ToArray());
        int startIndex = Array.FindIndex(Civitai.Categories, k => k.Kind == startKind);
        kind.SelectedIndex = Math.Max(0, startIndex);
        family = Dropdown(S(170), new[] { Lang.T("images.allMyFamilies") }.Concat(families).ToArray());
        tips.SetToolTip(family, Lang.T("images.onlyLorasForModel") + string.Join(", ", families));
        sorting = Dropdown(S(160), Lang.T("images.mostDownloads"), Lang.T("images.highestRated"), Lang.T("images.newest"));
        nsfw = new CheckBox { Text = Lang.T("images.showNsfw"), AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(S(10), S(4), 0, 0) };
        searchButton = MakeButton(Lang.T("images.search"), ThemeColors.AccentDark);
        var key = MakeButton("API-Key …", ThemeColors.Surface);
        tips.SetToolTip(key, Lang.T("images.setCivitaiApiKey"));
        key.Click += (_, _) => { using var z = new SettingsWindow(Icon!, AccessKeys.Read("LLAMA_SWAP_KEY") ?? "", startTab: 1); z.ShowDialog(this); };
        var textLine = TextLine(search, kind, family, sorting, searchButton, nsfw, key);
        textLine.Dock = DockStyle.Top;
        textLine.Margin = new Padding(0);

        // ---------------- links: Ergebnisse
        results = new ListBox
        {
            Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = S(50), BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text,
            BorderStyle = BorderStyle.None, IntegralHeight = false,
        };
        more = MakeButton(Lang.T("images.loadMore"), ThemeColors.Surface);
        more.Dock = DockStyle.Bottom;
        more.AutoSize = false;
        more.Height = S(34);
        more.Enabled = false;
        var left = new Panel { Dock = DockStyle.Left, Width = S(440), Padding = new Padding(0, S(10), S(14), 0) };
        left.Controls.Add(results);
        left.Controls.Add(more);

        // ---------------- rechts: Details
        title = new Label { AutoSize = true, Font = new Font("Segoe UI Semibold", 13f), Margin = new Padding(0) };
        info = Dimmed("");
        page = new LinkLabel { AutoSize = true, LinkColor = ThemeColors.Accent, ActiveLinkColor = ThemeColors.Text, Text = "", Margin = new Padding(0, S(4), 0, 0) };
        image = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = ThemeColors.Surface };
        description = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
            BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Dimmed,
        };
        versions = new CheckList { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None };
        triggerText = Dimmed("");
        var header = Column();
        header.Controls.AddRange(new Control[] { title, info, page });
        var middle = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, S(8), 0, 0) };
        middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        var rightColumn = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Margin = new Padding(S(12), 0, 0, 0) };
        rightColumn.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightColumn.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        rightColumn.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightColumn.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightColumn.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        rightColumn.Controls.Add(Section(Lang.T("images.versionsOnePerFamily")), 0, 0);
        rightColumn.Controls.Add(versions, 0, 1);
        rightColumn.Controls.Add(triggerText, 0, 2);
        rightColumn.Controls.Add(Section(Lang.T("images.description")), 0, 3);
        rightColumn.Controls.Add(description, 0, 4);
        middle.Controls.Add(image, 0, 0);
        middle.Controls.Add(rightColumn, 1, 0);

        createAs = Dropdown(S(200));
        createAs.Items.Add(Lang.T("images.characterCharacter2"));
        foreach (var k in Civitai.Categories.Where(k => k.Kind.Length > 0 && k.Kind != "character")) createAs.Items.Add(Lang.T("images.extra") + k.Label);
        createAs.Items.Add(Lang.T("images.extraOther"));
        name = Input(Lang.T("images.shortNameParameterIn"), S(220));
        load = MakeButton(Lang.T("images.downloadCreate"), ThemeColors.AccentDark);
        close = MakeButton(Lang.T("images.close"), ThemeColors.Surface);
        load.Enabled = false;
        bar = new ProgressLine { Dock = DockStyle.Top, Height = S(8), Maximum = 1000, Visible = false, Style = ProgressBarStyle.Continuous };
        status = new Label { AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, S(6), 0, 0) };
        var bottom = Column();
        var createLine = TextLine(new Label { Text = Lang.T("images.createAs"), AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(0, S(5), S(8), 0) }, createAs,
                  new Label { Text = Lang.T("models.name"), AutoSize = true, ForeColor = ThemeColors.Dimmed, Margin = new Padding(S(12), S(5), S(8), 0) }, name);
        bottom.Controls.AddRange(new Control[] { createLine, TextLine(load, close), status });
        triggerText.MaximumSize = new Size(S(560), 0);
        status.MaximumSize = new Size(S(700), 0);
        var detail = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(0, S(10), 0, 0) };
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.Controls.Add(header, 0, 0);
        detail.Controls.Add(middle, 0, 1);
        detail.Controls.Add(bar, 0, 2);
        detail.Controls.Add(bottom, 0, 3);

        Controls.Add(detail);
        Controls.Add(left);
        Controls.Add(textLine);
        // Mindestbreite aus dem Inhalt (endgültige Schrift erst beim Laden): Suchzeile ganz, links die Liste und rechts die
        // Zeile „Anlegen als … Name …“ bzw. die Abschnittstitel – sonst wird rechts abgeschnitten
        Load += (_, _) =>
        {
            int frame = Width - ClientSize.Width + Padding.Horizontal;
            using Label probe = Section(Lang.T("images.versionsOnePerFamily"));   // rechte Spalte hat 55 % der Breite
            int right = Math.Max(createLine.PreferredSize.Width, 2 * (probe.PreferredSize.Width + S(12)));
            int need = Math.Max(textLine.PreferredSize.Width, left.Width + right) + frame;
            MinimumSize = new Size(Math.Min(work.Width, Math.Max(MinimumSize.Width, need)), MinimumSize.Height);
            if (Width < MinimumSize.Width) Width = MinimumSize.Width;
        };

        // ---------------- Ereignisse
        searchButton.Click += async (_, _) => await SearchAsync(false);
        search.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SearchAsync(false); } };
        more.Click += async (_, _) => await SearchAsync(true);
        foreach (ComboBox c in new[] { kind, family, sorting }) c.SelectedIndexChanged += async (_, _) => { if (IsHandleCreated) await SearchAsync(false); };
        nsfw.CheckedChanged += async (_, _) => await SearchAsync(false);
        results.DrawItem += DrawResult;
        results.SelectedIndexChanged += async (_, _) => { if (results.SelectedItem is CivitaiModel m) await ShowAsync(m.Id, null); };
        versions.ItemCheck += VersionTicked;
        versions.SelectedIndexChanged += (_, _) => ShowTrigger();
        page.LinkClicked += (_, _) => { if (page.Tag is string u) Open(u); };
        load.Click += async (_, _) => await LoadAsync();
        close.Click += (_, _) => Close();
        Shown += async (_, _) =>
        {
            if (startSearch != null) search.Text = startSearch;
            await SearchAsync(false);
        };
    }

    // ------------------------------------------------------------------ Suche

    private async Task SearchAsync(bool additional)
    {
        string t = search.Text.Trim();
        if (!additional && Civitai.FromUrl(t) is { } adr)
        {
            await ShowAsync(adr.Model, adr.Version);
            return;
        }
        searchCts?.Cancel();
        searchCts = new CancellationTokenSource();
        CancellationToken ct = searchCts.Token;
        if (!additional) { results.Items.Clear(); nextCursor = null; }
        Report(Lang.T("images.searchingOnCivitai"), ThemeColors.Yellow);
        try
        {
            var fam = family.SelectedIndex <= 0 ? families : new List<string> { (string)family.SelectedItem! };
            string sort = sorting.SelectedIndex switch { 1 => "Highest Rated", 2 => "Newest", _ => "Most Downloaded" };
            var (list, next) = await Civitai.SearchAsync(t, Civitai.Categories[kind.SelectedIndex].Tag, fam, sort, nsfw.Checked, additional ? nextCursor : null, ct);
            if (ct.IsCancellationRequested) return;
            nextCursor = next;
            foreach (CivitaiModel m in list.Where(m => m.Versions.Any(v => v.Family != null && families.Contains(v.Family))))
                results.Items.Add(m);
            more.Enabled = nextCursor != null;
            Report(results.Items.Count == 0 ? Lang.T("images.nothingFound") : Lang.T("images.0LorasPickOne", results.Items.Count), ThemeColors.Dimmed);
            if (!additional && results.Items.Count > 0) results.SelectedIndex = 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Report(Lang.T("images.searchFailed") + ex.Message, ThemeColors.Red); }
    }

    private void DrawResult(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || results.Items[e.Index] is not CivitaiModel m) return;
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        Skin.FillItem(g, r, this, (e.State & DrawItemState.Selected) != 0, ThemeColors.Surface);
        using var bold = new Font(Font, FontStyle.Bold);
        using var small = new Font(Font.FontFamily, Font.Size * 0.88f);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        TextRenderer.DrawText(g, m.Name, bold, new Rectangle(r.X + S(10), r.Y + S(6), r.Width - S(20), S(22)), ThemeColors.Text, tf);
        var fams = m.Versions.Select(v => v.Family).OfType<string>().Where(families.Contains).Distinct();
        string z2 = $"{string.Join(", ", fams)}  ·  ↓ {HuggingFace.Number(m.Downloads)}  ·  👍 {HuggingFace.Number(m.Thumb)}" + (m.Nsfw ? "  ·  NSFW" : "");
        TextRenderer.DrawText(g, z2, small, new Rectangle(r.X + S(10), r.Y + S(27), r.Width - S(20), S(20)), ThemeColors.Dimmed, tf);
    }

    // ------------------------------------------------------------------ Details

    private async Task ShowAsync(long id, long? version)
    {
        searchCts?.Cancel();
        searchCts = new CancellationTokenSource();
        CancellationToken ct = searchCts.Token;
        Report(Lang.T("images.readingModel"), ThemeColors.Yellow);
        try
        {
            CivitaiModel m = await Civitai.ModelAsync(id, ct);
            if (ct.IsCancellationRequested) return;
            model = m;
            title.Text = m.Name;
            info.Text = Lang.T("images.0By12", m.NodeType, m.Creator, HuggingFace.Number(m.Downloads), HuggingFace.Number(m.Thumb)) + (m.Tags.Count > 0 ? "  ·  " + string.Join(", ", m.Tags.Take(8)) : "");
            page.Text = Lang.T("images.openOnCivitai") + m.Page;
            page.Tag = version is long v0 ? $"{m.Page}?modelVersionId={v0}" : m.Page;
            description.Text = m.Description.Replace("\n", "\r\n");

            settingCheck = true;
            versions.Items.Clear();
            var selected = new HashSet<string>();
            foreach (CivitaiVersion v in m.Versions)
            {
                bool fits = v.Family != null && families.Contains(v.Family) && v.FileName != null;
                int i = versions.Items.Add(new VersionEntry(v, fits));
                // Vorauswahl: die gewünschte Version, sonst die neueste je Familie
                bool check = fits && (version is long vid ? v.Id == vid : selected.Add(v.Family!));
                if (version is long && check) selected.Add(v.Family!);
                versions.SetItemChecked(i, check);
            }
            if (version is long && selected.Count == 0)   // gewünschte Version passt nicht zu den eigenen Familien
                Report(Lang.T("images.thisVersionBelongsTo"), ThemeColors.Red);
            settingCheck = false;
            if (versions.Items.Count > 0) versions.SelectedIndex = Enumerable.Range(0, versions.Items.Count).FirstOrDefault(versions.GetItemChecked);

            string suggestedKind = Civitai.KindFromTags(m.Tags);
            createAs.SelectedIndex = suggestedKind == "character" ? 0
                : Math.Max(0, createAs.Items.IndexOf(Lang.T("images.extra") + (Civitai.Categories.FirstOrDefault(k => k.Kind == suggestedKind).Label ?? Lang.T("images.other"))));
            name.Text = Civitai.ShortName(m.Name);
            CheckButton();
            if (version is null || selected.Count > 0) Report(Lang.T("images.versionsForYourFamilies"), ThemeColors.Dimmed);
            await ImageAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Report(ex.Message, ThemeColors.Red); }
    }

    private async Task ImageAsync(CancellationToken ct)
    {
        image.Image?.Dispose();
        image.Image = null;
        var v = versions.SelectedItem as VersionEntry ?? versions.Items.OfType<VersionEntry>().FirstOrDefault();
        string? url = v?.V.Images.Where(b => nsfw.Checked || b.NsfwLevel <= 1).Select(b => b.Url).FirstOrDefault();
        if (url == null) return;
        Image? b = null;
        if (await Civitai.PreviewAsync(url, ct) is byte[] data)
        {
            try
            {
                using var ms = new MemoryStream(data);
                using var loaded = Image.FromStream(ms);
                b = new Bitmap(loaded);
            }
            catch { }
        }
        if (!ct.IsCancellationRequested && !IsDisposed) image.Image = b; else b?.Dispose();
    }

    private sealed class VersionEntry
    {
        public CivitaiVersion V { get; }
        public bool Fits { get; }
        public VersionEntry(CivitaiVersion v, bool fits) { V = v; Fits = fits; }
        public override string ToString() =>
            $"{V.Family ?? V.BaseModel}  –  {V.Name}" + (V.FileName is CivitaiFile d ? $"  ({d.Size / 1048576.0:0} MB)" : "") +
            (Fits ? "" : Lang.T("images.fitsNoneOfYour")) + (V.Date is DateTime t ? $"  ·  {t:dd.MM.yyyy}" : "");
    }

    /// <summary>Je Familie nur eine Version; nicht passende Versionen lassen sich nicht anhaken.</summary>
    private void VersionTicked(object? sender, ItemCheckEventArgs e)
    {
        if (settingCheck || versions.Items[e.Index] is not VersionEntry v) return;
        if (e.NewValue == CheckState.Checked && !v.Fits) { e.NewValue = CheckState.Unchecked; return; }
        if (e.NewValue == CheckState.Checked)
        {
            settingCheck = true;
            for (int i = 0; i < versions.Items.Count; i++)
                if (i != e.Index && versions.Items[i] is VersionEntry o && o.V.Family == v.V.Family) versions.SetItemChecked(i, false);
            settingCheck = false;
        }
        BeginInvoke(CheckButton);
    }

    private void ShowTrigger()
    {
        if (versions.SelectedItem is VersionEntry v)
        {
            triggerText.Text = v.V.Trigger.Count > 0 ? Lang.T("images.trigger") + string.Join(", ", v.V.Trigger) : Lang.T("images.noTriggerWordsGiven");
            if (searchCts != null) _ = ImageAsync(searchCts.Token);
        }
    }

    private void CheckButton() => load.Enabled = model != null && loadCts == null && versions.CheckedItems.Count > 0;

    // ------------------------------------------------------------------ Laden

    private async Task LoadAsync()
    {
        if (model == null) return;
        var selected = versions.CheckedItems.OfType<VersionEntry>().Select(v => v.V).ToList();
        string n = Civitai.ShortName(name.Text);
        if (selected.Count == 0 || n.Length == 0) return;
        string? kindName = createAs.SelectedIndex == 0 ? "character"
            : Civitai.Categories.FirstOrDefault(k => Lang.T("images.extra") + k.Label == (string?)createAs.SelectedItem).Kind is { Length: > 0 } a ? a : "other";
        loadCts = new CancellationTokenSource();
        load.Enabled = false;
        close.Text = Lang.T("models.cancel");
        bar.Visible = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var progress = new Progress<(string Text, long Read, long Total)>(x =>
        {
            if (x.Total > 0) bar.Value = (int)Math.Clamp(1000 * x.Read / x.Total, 0, 1000);
            Report($"{x.Text}: {x.Read / 1e6:0} / {x.Total / 1e6:0} MB", ThemeColors.Yellow);
        });
        close.Click -= Cancel;
        close.Click += Cancel;
        try
        {
            CreatedPath = await ImageCatalog.CreateFromCivitaiAsync(model, selected, kindName, n, modelsFolder, progress, loadCts.Token);
            Report(Lang.T("civitai.created", n, string.Join(", ", selected.Select(v => v.Family))), ThemeColors.Green);
        }
        catch (OperationCanceledException) { Report(Lang.T("images.cancelled"), ThemeColors.Red); }
        catch (Exception ex)
        {
            Report(ex.Message + (ex.Message.Contains(Lang.T("images.login")) ? Lang.T("images.aboveApiKeyEnter") : ""), ThemeColors.Red);
        }
        finally
        {
            close.Click -= Cancel;
            loadCts.Dispose();
            loadCts = null;
            bar.Visible = false;
            close.Text = Lang.T("images.close");
            CheckButton();
        }
    }

    private void Cancel(object? sender, EventArgs e) => loadCts?.Cancel();

    private void Report(string text, Color color)
    {
        status.Text = text;
        status.ForeColor = color;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (loadCts != null) { loadCts.Cancel(); e.Cancel = true; return; }
        searchCts?.Cancel();
        base.OnFormClosing(e);
    }
}
