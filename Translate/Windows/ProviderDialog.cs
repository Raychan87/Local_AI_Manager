namespace Local_AI_Translate;

/// <summary>
/// Externen Anbieter (OpenAI-kompatibel) anlegen oder bearbeiten: Name, Adresse, API-Key, an/aus. „Modelle abrufen“ holt
/// die Modellliste und erkennt Bildfähigkeit und Kontextgröße; in der Tabelle lässt sich je Modell einstellen, ob es in der
/// Modellauswahl erscheint, ob es Bilder versteht und wie groß sein Kontext ist (leer bzw. „Automatisch“ = wie erkannt).
/// </summary>
internal sealed class ProviderDialog : Form
{
    private static readonly string[] VisionChoices = { Lang.T("provider.auto"), Lang.T("common.yes"), Lang.T("common.no") };

    private readonly Provider provider;
    private readonly TextBox name, url, key;
    private readonly CheckBox showKey, enabled;
    private readonly Label nameLabel, urlLabel, keyLabel, status, hint;
    private readonly Button fetchButton, allButton, noneButton, okButton, cancelButton;
    private readonly DataGridView grid;
    private List<ProviderModel> models = new();
    private CancellationTokenSource? fetching;

    /// <summary>Der bearbeitete Anbieter (nach OK).</summary>
    public Provider Result => provider;

    /// <param name="provider">Kopie des Anbieters (wird verändert) bzw. ein neuer.</param>
    public ProviderDialog(Provider provider, Icon? icon)
    {
        this.provider = provider;
        Text = provider.Name.Length > 0 ? Lang.T("provider.edit") : Lang.T("provider.add");
        if (icon != null) Icon = icon;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        BackColor = Palette.Background;
        ForeColor = Palette.Text;
        Font = Ui.BaseFont;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        MinimumSize = new Size(S(640), S(480));
        Size = new Size(S(860), S(640));
        HandleCreated += (_, _) => Dwm.TitleBar(Handle);
        Load += (_, _) => Skin.Apply(this);   // Form (Rund/Eckig) für alle Bedienelemente

        nameLabel = Ui.RowLabel(Lang.T("provider.name"));
        urlLabel = Ui.RowLabel(Lang.T("provider.url"));
        keyLabel = Ui.RowLabel(Lang.T("settings.apiKey"));
        name = Ui.NewInput(Lang.T("provider.name.placeholder"));
        url = Ui.NewInput(Lang.T("provider.url.placeholder"));
        key = Ui.NewInput(Lang.T("provider.key.placeholder"));
        key.UseSystemPasswordChar = true;
        showKey = Ui.NewCheckBox(Lang.T("settings.key.show"));
        enabled = Ui.NewCheckBox(Lang.T("provider.enabled"));
        fetchButton = Ui.NewButton(Lang.T("provider.fetch"));
        allButton = Ui.NewButton(Lang.T("provider.showAll"));
        noneButton = Ui.NewButton(Lang.T("provider.showNone"));
        okButton = Ui.NewButton("OK", primary: true);
        cancelButton = Ui.NewButton(Lang.T("common.cancel"));
        status = Ui.RowLabel("", Palette.Dimmed);
        status.AutoEllipsis = true;
        hint = Ui.RowLabel(Lang.T("provider.hint"), Palette.Dimmed);
        hint.AutoEllipsis = false;   // bricht um (Höhe in OnLayout)
        hint.TextAlign = ContentAlignment.TopLeft;
        grid = NewGrid();

        Controls.AddRange(new Control[] { nameLabel, urlLabel, keyLabel, name, url, key, showKey, enabled, fetchButton, status, hint,
                                          grid, allButton, noneButton, okButton, cancelButton });
        name.Text = provider.Name;
        url.Text = provider.Url;
        key.Text = provider.Key;
        enabled.Checked = provider.Enabled;

        showKey.CheckedChanged += (_, _) => key.UseSystemPasswordChar = !showKey.Checked;
        fetchButton.Click += async (_, _) => await FetchAsync(null);
        allButton.Click += (_, _) => SetAllShown(true);
        noneButton.Click += (_, _) => SetAllShown(false);
        okButton.Click += (_, _) => Accept();
        cancelButton.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };
        FormClosed += (_, _) => fetching?.Cancel();
        Shown += async (_, _) => { if (url.Text.Trim().Length > 0) await FetchAsync(Providers.RecentAge); else name.Focus(); };
    }

    private int S(int px) => Ui.S(this, px);

    private DataGridView NewGrid()
    {
        var g = new DataGridView
        {
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false, RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.CellSelect, MultiSelect = false, BorderStyle = BorderStyle.FixedSingle,
            BackgroundColor = Palette.Surface, GridColor = Palette.Border, EnableHeadersVisualStyles = false,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize, EditMode = DataGridViewEditMode.EditOnEnter,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None, Font = Ui.BaseFont,
        };
        g.DefaultCellStyle.BackColor = Palette.Surface;
        g.DefaultCellStyle.ForeColor = Palette.Text;
        g.DefaultCellStyle.SelectionBackColor = Palette.AccentDark;
        g.DefaultCellStyle.SelectionForeColor = Palette.Text;
        g.ColumnHeadersDefaultCellStyle.BackColor = Palette.Background;
        g.ColumnHeadersDefaultCellStyle.ForeColor = Palette.Dimmed;
        g.ColumnHeadersDefaultCellStyle.SelectionBackColor = Palette.Background;
        g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        g.RowTemplate.Height = S(28);
        g.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = Lang.T("provider.col.show"), Width = S(64) });
        g.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Lang.T("main.model"), ReadOnly = true, Width = S(300) });
        var vision = new DataGridViewComboBoxColumn { HeaderText = Lang.T("provider.col.vision"), Width = S(120), FlatStyle = FlatStyle.Flat, DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox };
        vision.Items.AddRange(VisionChoices);
        g.Columns.Add(vision);
        g.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Lang.T("provider.col.context"), Width = S(120) });
        g.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = Lang.T("provider.col.detected"), ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        g.CellValueChanged += (_, _) => UpdateCount();
        g.CurrentCellDirtyStateChanged += (_, _) => { if (g.IsCurrentCellDirty && g.CurrentCell is DataGridViewCheckBoxCell) g.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        g.DataError += (_, e) => e.ThrowException = false;
        return g;   // Rahmen und Bildlaufleisten: Skin
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (grid == null) return;
        int r = S(16), g = S(8), h = Ui.RowHeight(this), w = ClientSize.Width, lw = S(90);
        int y = r;
        void Row(Label label, Control input, Control? extra)
        {
            label.SetBounds(r, y, lw, h);
            int right = extra != null ? w - r - extra.Width - g : w - r;
            if (extra != null) extra.SetBounds(w - r - extra.Width, y + (h - extra.Height) / 2, extra.Width, extra.Height);
            input.SetBounds(r + lw, y + (h - input.Height) / 2, right - r - lw, input.Height);
            y += h + g;
        }
        showKey.Width = showKey.PreferredSize.Width;
        showKey.Height = showKey.PreferredSize.Height;
        Row(nameLabel, name, null);
        Row(urlLabel, url, null);
        Row(keyLabel, key, showKey);
        enabled.SetBounds(r + lw, y + (h - enabled.PreferredSize.Height) / 2, enabled.PreferredSize.Width, enabled.PreferredSize.Height);
        y += h + g;
        int fw = Ui.ButtonWidth(fetchButton);
        fetchButton.SetBounds(r + lw, y, fw, h);
        status.SetBounds(fetchButton.Right + g, y, Math.Max(0, w - r - fetchButton.Right - g), h);
        y += h + g;
        int hintHeight = TextRenderer.MeasureText(hint.Text, hint.Font, new Size(w - 2 * r, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        hint.SetBounds(r, y, w - 2 * r, hintHeight);
        y += hintHeight + g;

        int yBottom = ClientSize.Height - r - h;
        grid.SetBounds(r, y, w - 2 * r, Math.Max(S(80), yBottom - g - y));
        int x = r;
        foreach (Button b in new[] { allButton, noneButton })
        {
            b.SetBounds(x, yBottom, Ui.ButtonWidth(b), h);
            x = b.Right + g;
        }
        int xr = w - r;
        foreach (Button b in new[] { cancelButton, okButton })
        {
            int bw = Ui.ButtonWidth(b);
            b.SetBounds(xr - bw, yBottom, bw, h);
            xr = b.Left - g;
        }
    }

    /// <summary>Werte der Felder in den Anbieter übernehmen (vor dem Abruf und beim OK).</summary>
    private void TakeFields()
    {
        provider.Url = url.Text.Trim();
        provider.Key = key.Text;
        provider.Enabled = enabled.Checked;
        string n = name.Text.Trim();
        if (n.Length == 0 && Uri.TryCreate(provider.Url.Contains("://") ? provider.Url : "https://" + provider.Url, UriKind.Absolute, out Uri? uri))
            n = uri.Host;
        provider.Name = n;
    }

    /// <param name="maxAge">Ist der letzte Abruf jünger, wird er gezeigt (beim Öffnen); null = neu abrufen („Modelle abrufen“).</param>
    private async Task FetchAsync(TimeSpan? maxAge)
    {
        if (url.Text.Trim().Length == 0) { SetStatus(Lang.T("provider.needUrl"), Palette.Yellow); return; }
        TakeRows();
        TakeFields();
        fetching?.Cancel();
        var cts = fetching = new CancellationTokenSource();
        fetchButton.Enabled = false;
        SetStatus(Lang.T("provider.fetching"), Palette.Dimmed);
        try
        {
            ProviderResult result = await Providers.DetectAsync(provider, maxAge, cts.Token);
            if (cts.IsCancellationRequested || IsDisposed) return;
            url.Text = provider.Url;   // evtl. mit „/v1“ ergänzt
            if (result.Error != null && result.CachedFrom == null) { SetStatus(result.Error, Palette.Red); return; }
            if (result.CachedFrom == null) Providers.Prune(result);   // nicht mehr gemeldete Modelle fallen aus der Liste (gespeichert mit OK)
            models = result.Models.OrderByDescending(m => m.IsNew).ToList();   // neue oben
            FillRows();
            if (result.CachedFrom is DateTime at) SetStatus($"{result.Error} " + Lang.T("provider.cached", at.ToString("g")), Palette.Yellow);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!IsDisposed) fetchButton.Enabled = true;
        }
    }

    private void FillRows()
    {
        grid.Rows.Clear();
        foreach (ProviderModel m in models)
        {
            ModelSetting? s = provider.SettingFor(m.Id);
            string vision = s?.Vision switch { true => VisionChoices[1], false => VisionChoices[2], _ => VisionChoices[0] };
            int i = grid.Rows.Add(m.Show, m.Name == m.Id ? m.Id : $"{m.Name}  ({m.Id})", vision, s?.Context?.ToString() ?? "", Detected(m));
            grid.Rows[i].Tag = m;
            if (m.IsNew) grid.Rows[i].Cells[4].Style.ForeColor = Palette.Accent;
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
        grid.EndEdit();
        foreach (DataGridViewRow row in grid.Rows) row.Cells[0].Value = show;
        UpdateCount();
    }

    private void UpdateCount()
    {
        if (models.Count == 0) return;
        int shown = grid.Rows.Cast<DataGridViewRow>().Count(r => r.Cells[0].Value is true);
        int vision = grid.Rows.Cast<DataGridViewRow>().Count(r => r.Tag is ProviderModel m && VisionOf(r, m));
        SetStatus(Lang.T("provider.summary", models.Count, shown, vision), Palette.Green);
    }

    private static bool VisionOf(DataGridViewRow r, ProviderModel m) => (r.Cells[2].Value as string) switch
    {
        var v when v == VisionChoices[1] => true,
        var v when v == VisionChoices[2] => false,
        _ => m.DetectedVision ?? false,
    };

    /// <summary>Einstellungen der Tabelle in den Anbieter übernehmen (nur Abweichungen von der Erkennung werden gespeichert).</summary>
    private bool TakeRows()
    {
        grid.EndEdit();
        foreach (DataGridViewRow row in grid.Rows)
        {
            if (row.Tag is not ProviderModel m) continue;
            var s = new ModelSetting
            {
                Show = row.Cells[0].Value is true,   // immer gesetzt: damit steht das Modell in der Liste des Nutzers
                Vision = (row.Cells[2].Value as string) switch { var v when v == VisionChoices[1] => true, var v when v == VisionChoices[2] => false, _ => null },
            };
            string context = (row.Cells[3].Value as string ?? "").Trim().Replace(".", "").Replace(" ", "");
            if (context.EndsWith('k') || context.EndsWith('K'))
                context = int.TryParse(context[..^1], out int k) ? (k * 1024).ToString() : context;
            if (context.Length > 0)
            {
                if (!int.TryParse(context, out int c) || c < 256)
                {
                    SetStatus(Lang.T("provider.badContext", m.Name), Palette.Red);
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
        if (url.Text.Trim().Length == 0) { SetStatus(Lang.T("provider.needUrl"), Palette.Yellow); return; }
        if (!TakeRows()) return;
        TakeFields();
        DialogResult = DialogResult.OK;
        Close();
    }

    private void SetStatus(string text, Color color)
    {
        status.Text = text;
        status.ForeColor = color;
    }
}
