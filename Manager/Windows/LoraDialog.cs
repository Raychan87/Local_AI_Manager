namespace Local_AI_Manager;

/// <summary>
/// LoRA auf Hugging Face suchen: zeigt nur echte LoRA-Dateien und ob sie zum Modell passen. Ergebnis in Chosen und
/// AsOwnEntry (eigener Eintrag statt Änderung am Modell); geladen wird danach im Modelle-Fenster.
/// </summary>
internal sealed class LoraDialog : WindowBase
{
    public LoraFile? Chosen { get; private set; }
    public bool AsOwnEntry { get; private set; }

    private readonly GgufInfo? model;
    private readonly string? origin;
    private readonly bool canAddEntry;
    private readonly TextBox search;
    private readonly ListBox results;
    private readonly Label status;
    private readonly Button own, here;
    private readonly LinkLabel link;
    private List<string>? baseModels;
    private CancellationTokenSource? cts;

    public LoraDialog(GgufInfo? model, string? origin, string modelName, bool canAddEntry, Icon icon) : base(Lang.T("lora.title"), icon)
    {
        (this.model, this.origin, this.canAddEntry) = (model, origin, canAddEntry);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(S(800), S(600));

        At(this, new Label { Text = Lang.T("lora.explain", modelName), ForeColor = ThemeColors.Dimmed, UseMnemonic = false }, 16, 14, 768, 44);
        search = At(this, Input(Lang.T("lora.searchHint"), 0), 16, 66, 650);
        Button go = At(this, MakeButton(Lang.T("lora.search"), ThemeColors.AccentDark), 674, 66);
        go.AutoSize = false;
        go.Padding = Padding.Empty;
        go.Size = new Size(S(110), S(32));
        results = At(this, new ListBox
        {
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = S(44), BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text,
            BorderStyle = BorderStyle.None, IntegralHeight = false,
        }, 16, 110, 768, 384);
        status = At(this, new Label { ForeColor = ThemeColors.Dimmed, AutoEllipsis = true, UseMnemonic = false }, 16, 502, 560, 22);
        link = At(this, new LinkLabel { Text = Lang.T("models.openOnHuggingFace"), AutoSize = true, LinkColor = ThemeColors.Accent, Visible = false }, 600, 502);

        here = MakeButton(Lang.T("lora.useHere"), ThemeColors.Surface);
        own = MakeButton(Lang.T("lora.ownEntry"), ThemeColors.AccentDark);
        Button cancel = MakeButton(Lang.T("models.cancel"), ThemeColors.Surface);
        var tips = Skin.Tip(new ToolTip());
        tips.SetToolTip(own, Lang.T("lora.ownEntryTip"));
        tips.SetToolTip(here, Lang.T("lora.useHereTip"));
        FlowLayoutPanel buttons = TextLine(own, here, cancel);
        At(this, buttons, 16, 544);

        go.Click += async (_, _) => await SearchAsync();
        search.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SearchAsync(); } };
        results.DrawItem += DrawResult;
        results.SelectedIndexChanged += (_, _) => Check();
        link.LinkClicked += (_, _) => { if (results.SelectedItem is LoraFile f) Open("https://huggingface.co/" + f.Repo); };
        own.Click += (_, _) => Finish(true);
        here.Click += (_, _) => Finish(false);
        cancel.Click += (_, _) => Close();
        CancelButton = cancel;
        FormClosed += (_, _) => cts?.Cancel();
        Shown += async (_, _) => await SearchAsync();
        Check();
    }

    private void Finish(bool asOwnEntry)
    {
        if (results.SelectedItem is not LoraFile f) return;
        (Chosen, AsOwnEntry) = (f, asOwnEntry);
        DialogResult = DialogResult.OK;
        Close();
    }

    private void Check()
    {
        bool ok = results.SelectedItem is LoraFile f && Lora.Fits(f.Header, model) != false;
        here.Enabled = ok;
        own.Enabled = ok && canAddEntry;
        link.Visible = results.SelectedItem != null;
    }

    private void Report(string text, Color color)
    {
        status.Text = text;
        status.ForeColor = color;
    }

    private async Task SearchAsync()
    {
        cts?.Cancel();
        cts = new CancellationTokenSource();
        CancellationToken ct = cts.Token;
        results.Items.Clear();
        Check();
        Report(Lang.T("models.searching"), ThemeColors.Yellow);
        try
        {
            baseModels ??= await Lora.BaseModelsAsync(origin, ct);
            var progress = new Progress<(int Done, int All)>(x =>
            {
                if (!IsDisposed && !ct.IsCancellationRequested && x.Done < x.All) Report(Lang.T("lora.checking", x.Done, x.All), ThemeColors.Yellow);
            });
            List<LoraFile> files = await Lora.SearchAsync(search.Text, baseModels, model, progress, ct);
            if (IsDisposed || ct.IsCancellationRequested) return;
            cts.Cancel();   // späte Fortschrittsmeldungen nicht mehr anzeigen
            results.Items.AddRange(files.ToArray());
            int fits = files.Count(f => Lora.Fits(f.Header, model) == true);
            Report(files.Count == 0 ? Lang.T("lora.nothing") : Lang.T("lora.found", files.Count, fits), files.Count == 0 ? ThemeColors.Red : ThemeColors.Dimmed);
            if (fits > 0) results.SelectedIndex = 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!IsDisposed && !ct.IsCancellationRequested) Report(Lang.T("images.searchFailed") + ex.Message, ThemeColors.Red); }
    }

    private void DrawResult(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || results.Items[e.Index] is not LoraFile f) return;
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        Skin.FillItem(g, r, this, (e.State & DrawItemState.Selected) != 0, ThemeColors.Surface);
        using var bold = new Font(Font, FontStyle.Bold);
        using var small = new Font(Font.FontFamily, Font.Size * 0.88f);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        (string mark, Color color) = Lora.Fits(f.Header, model) switch
        {
            true => ("✓ " + Lang.T("fit.good"), ThemeColors.Green),
            false => (Lang.T("lora.doesNotFit"), ThemeColors.Red),
            _ => (Lang.T("lora.unknownFit"), ThemeColors.Yellow),
        };
        TextRenderer.DrawText(g, f.Label, bold, new Rectangle(r.X + S(10), r.Y + S(4), r.Width - S(190), S(20)), ThemeColors.Text, tf);
        TextRenderer.DrawText(g, mark, small, new Rectangle(r.Right - S(175), r.Y + S(5), S(165), S(20)), color, tf | TextFormatFlags.Right);
        TextRenderer.DrawText(g, Line(f), small, new Rectangle(r.X + S(10), r.Y + S(23), r.Width - S(20), S(18)), ThemeColors.Dimmed, tf);
    }

    private static string Line(LoraFile f) => $"{f.Repo}  ·  {f.Size / 1048576.0:0.#} MB"
        + (f.Downloads > 0 ? "  ·  ↓ " + HuggingFace.Number(f.Downloads) : "") + (f.Present ? "  ·  " + Lang.T("models.loadedCheck").Trim() : "");
}
