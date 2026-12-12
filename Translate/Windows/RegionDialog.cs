namespace Local_AI_Translate;

/// <summary>Was im Bearbeiten-Feld gewählt wurde.</summary>
internal enum RegionDialogResult { Cancel, Apply, Delete }

/// <summary>
/// Bearbeiten-Feld für eine Textstelle (Doppelklick im Bearbeitungsmodus): erkannten Text korrigieren und neu übersetzen
/// lassen, die Übersetzung selbst ändern, Schriftgröße fest oder automatisch, Original stehen lassen, die Position der
/// Übersetzung zurücksetzen oder den Bereich löschen. Wurde nur das Original geändert, übersetzt „Übernehmen“ es neu.
/// </summary>
internal sealed class RegionDialog : Form
{
    private readonly Func<string, CancellationToken, Task<string>> translate;
    private readonly TextFrame original, translation;
    private readonly CheckBox autoSize, keepOriginal;
    private readonly NumberBox size;
    private readonly Label sizeUnit, status, originalTitle, translationTitle;
    private readonly Button retranslateButton, deleteButton, resetButton, cancelButton, applyButton;
    private readonly string startOriginal;
    private readonly double unitsPerPixel;
    private string lastTranslation;
    private CancellationTokenSource? running;

    public RegionDialogResult Choice { get; private set; } = RegionDialogResult.Cancel;
    public string OriginalText => original.Box.Text.Replace("\r\n", "\n").Trim();
    public string TranslationText => translation.Box.Text.Replace("\r\n", "\n").Trim();
    public bool KeepOriginal => keepOriginal.Checked;
    public bool ResetPlacement { get; private set; }
    /// <summary>Feste Schriftgröße in Bildpunkten; null = automatisch.</summary>
    public double? FontSize => autoSize.Checked ? null : (double)size.Value / unitsPerPixel;

    /// <param name="unitsPerPixel">Angezeigte Einheit je Bildpunkt (PDF: Punkt, Bild: 1 = Pixel).</param>
    /// <param name="unit">Name der Einheit („pt“ oder „px“).</param>
    /// <param name="translate">Text übersetzen (für „Neu übersetzen“).</param>
    public RegionDialog(TextRegion region, double unitsPerPixel, string unit, Icon? icon, Func<string, CancellationToken, Task<string>> translate)
    {
        this.translate = translate;
        this.unitsPerPixel = unitsPerPixel;
        Text = Lang.T("region.title");
        if (icon != null) Icon = icon;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.Sizable;
        BackColor = Palette.Background;
        ForeColor = Palette.Text;
        Font = Ui.BaseFont;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        MinimumSize = new Size(S(460), S(440));
        Size = new Size(S(560), S(520));
        HandleCreated += (_, _) => Dwm.TitleBar(Handle);
        Load += (_, _) => Skin.Apply(this);   // Form (Rund/Eckig) für alle Bedienelemente

        originalTitle = Ui.RowLabel(Lang.T("region.original"), Palette.Dimmed);
        original = new TextFrame(false);
        original.Box.Text = Lines(region.Text);
        retranslateButton = Ui.NewButton(Lang.T("region.retranslate"));
        status = Ui.RowLabel("", Palette.Dimmed);
        translationTitle = Ui.RowLabel(Lang.T("region.translation"), Palette.Dimmed);
        translation = new TextFrame(false);
        translation.Box.Text = Lines(region.Translation ?? "");
        autoSize = Ui.NewCheckBox(Lang.T("region.autoSize"));
        autoSize.Checked = region.FontSize == null;
        double shown = (region.FontSize ?? (region.DrawnSize > 0 ? region.DrawnSize : region.LineHeight)) * unitsPerPixel;
        size = Ui.NewNumber(2, 400, 12);
        size.DecimalPlaces = 1;
        size.Increment = 0.5m;
        size.Value = Math.Clamp((decimal)Math.Round(shown * 2) / 2, size.Minimum, size.Maximum);
        size.Enabled = !autoSize.Checked;
        sizeUnit = Ui.RowLabel(unit, Palette.Dimmed);
        keepOriginal = Ui.NewCheckBox(Lang.T("region.keepOriginal"));
        keepOriginal.Checked = region.KeepOriginal;
        deleteButton = Ui.NewButton(Lang.T("region.delete"));
        resetButton = Ui.NewButton(Lang.T("region.reset"));
        resetButton.Enabled = region.Placement != null;
        cancelButton = Ui.NewButton(Lang.T("common.cancel"));
        applyButton = Ui.NewButton(Lang.T("common.apply"), primary: true);
        startOriginal = OriginalText;
        lastTranslation = TranslationText;

        Controls.AddRange(new Control[]
        {
            originalTitle, original, retranslateButton, status, translationTitle, translation, autoSize, size, sizeUnit, keepOriginal,
            deleteButton, resetButton, cancelButton, applyButton,
        });
        autoSize.CheckedChanged += (_, _) => size.Enabled = !autoSize.Checked;
        keepOriginal.CheckedChanged += (_, _) => translation.Enabled = retranslateButton.Enabled = !keepOriginal.Checked;
        translation.Enabled = retranslateButton.Enabled = !keepOriginal.Checked;
        retranslateButton.Click += async (_, _) => await RetranslateAsync();
        deleteButton.Click += (_, _) => { Choice = RegionDialogResult.Delete; Close(); };
        resetButton.Click += (_, _) => { ResetPlacement = true; resetButton.Enabled = false; status.Text = Lang.T("region.resetOnApply"); };
        cancelButton.Click += (_, _) => Close();
        applyButton.Click += async (_, _) => await ApplyAsync();
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Close(); } };
        FormClosed += (_, _) => running?.Cancel();
        // Breit genug für die Knopfleiste unten (links zwei, rechts zwei Knöpfe – sie dürfen sich nicht überdecken)
        int buttons = new[] { deleteButton, resetButton, cancelButton, applyButton }.Sum(Ui.ButtonWidth);
        int needed = buttons + 2 * S(14) + 2 * S(8) + S(24) + (Width - ClientSize.Width);
        MinimumSize = new Size(Math.Max(MinimumSize.Width, needed), MinimumSize.Height);
        if (Width < needed + S(40)) Width = needed + S(40);
        Arrange();
    }

    private int S(int px) => Ui.S(this, px);

    private static string Lines(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        Arrange();
    }

    private void Arrange()
    {
        if (applyButton == null) return;
        int r = S(14), g = S(8), h = Ui.RowHeight(this), w = ClientSize.Width, height = ClientSize.Height;
        int inner = w - 2 * r;
        int yBottom = height - r - h;
        int x = r;
        foreach (Button b in new[] { deleteButton, resetButton })
        {
            b.SetBounds(x, yBottom, Ui.ButtonWidth(b), h);
            x = b.Right + g;
        }
        int xr = w - r;
        foreach (Button b in new[] { applyButton, cancelButton })
        {
            int bw = Ui.ButtonWidth(b);
            b.SetBounds(xr - bw, yBottom, bw, h);
            xr = b.Left - g;
        }
        int yKeep = yBottom - S(12) - h;
        keepOriginal.SetBounds(r, yKeep + (h - keepOriginal.PreferredSize.Height) / 2, inner, keepOriginal.PreferredSize.Height);
        int ySize = yKeep - g - h;
        autoSize.SetBounds(r, ySize + (h - autoSize.PreferredSize.Height) / 2, autoSize.PreferredSize.Width, autoSize.PreferredSize.Height);
        size.SetBounds(autoSize.Right + S(16), ySize + (h - size.PreferredHeight) / 2, S(90), size.PreferredHeight);
        sizeUnit.SetBounds(size.Right + g, ySize, S(40), h);

        int top = r, labelH = S(24);
        int free = ySize - g - top - 3 * labelH - h - 2 * g;
        int originalH = Math.Max(S(50), free * 2 / 5), translationH = Math.Max(S(60), free - originalH);
        originalTitle.SetBounds(r, top, inner, labelH);
        original.SetBounds(r, originalTitle.Bottom, inner, originalH);
        retranslateButton.SetBounds(r, original.Bottom + g, Ui.ButtonWidth(retranslateButton), h);
        status.SetBounds(retranslateButton.Right + g, retranslateButton.Top, Math.Max(0, w - r - retranslateButton.Right - g), h);
        translationTitle.SetBounds(r, retranslateButton.Bottom + g, inner, labelH);
        translation.SetBounds(r, translationTitle.Bottom, inner, translationH);
    }

    private async Task<bool> RetranslateAsync()
    {
        string text = OriginalText;
        if (text.Length == 0) { status.ForeColor = Palette.Yellow; status.Text = Lang.T("region.noText"); return false; }
        running?.Cancel();
        var cts = running = new CancellationTokenSource();
        SetBusy(true);
        status.ForeColor = Palette.Dimmed;
        status.Text = Lang.T("main.translating");
        try
        {
            string result = await translate(text, cts.Token);
            if (cts.IsCancellationRequested || IsDisposed) return false;
            if (result.Length == 0) { status.ForeColor = Palette.Yellow; status.Text = Lang.T("region.noResult"); return false; }
            translation.Box.Text = Lines(result);
            lastTranslation = TranslationText;
            status.Text = Lang.T("region.retranslated");
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            if (IsDisposed) return false;
            status.ForeColor = Palette.Red;
            status.Text = Lang.T("common.error") + ": " + Errors.Describe(ex);
            return false;
        }
        finally
        {
            if (!IsDisposed) SetBusy(false);
        }
    }

    private async Task ApplyAsync()
    {
        // Original korrigiert, Übersetzung aber nicht angefasst: erst neu übersetzen
        if (!keepOriginal.Checked && OriginalText != startOriginal && TranslationText == lastTranslation)
            if (!await RetranslateAsync()) return;
        if (IsDisposed) return;
        Choice = RegionDialogResult.Apply;
        Close();
    }

    private void SetBusy(bool busy)
    {
        retranslateButton.Enabled = !busy && !keepOriginal.Checked;
        applyButton.Enabled = deleteButton.Enabled = !busy;
    }
}
