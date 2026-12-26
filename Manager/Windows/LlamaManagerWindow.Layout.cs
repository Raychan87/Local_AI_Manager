using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Local_AI_Manager;

/// <summary>
/// Modellfenster, Teil 5: festes Raster für die Detailseite. Das Fenster hat eine feste Größe; jede Karte (Modell, Einstellungen bzw.
/// Anfrage-Parameter, Speicherbedarf, Test) hat ihren festen Platz. Beim Wechsel des Modells oder des Reiters ändern sich nur
/// Inhalte und Sichtbarkeit – nichts verschiebt sich. Während des Umbaus wird nicht gezeichnet (kein Flackern).
/// </summary>
internal sealed partial class LlamaManagerWindow
{
    // ---------------- Raster (Pixel bei 96 dpi, relativ zur Detailfläche 968 × 820)
    private const int GW = 968;                    // Breite der Detailfläche
    private const int GLW = 580;                   // linke Spalte: Modell, Reiter, Formular
    private const int GRX = 596, GRW = 372;        // rechte Spalte: Speicherbedarf, Test
    private const int GCardTop = 138, GTabsY = 240, GFormTop = 284, GCardBottom = 770, GButtonsY = 782;
    private const int GField = 134;                // Feldspalte in den Karten (Beschriftung davor)
    private const int GCol2Label = 310, GCol2Field = 420;   // zweite Feldspalte im Formular
    private const int GInner = 552;                // Innenbreite der linken Karten (580 − 2 × 14)
    private const int GRowH = 40;                  // Zeilenabstand im Formular

    private Card formCard = null!, memCard = null!;
    private Button idCopy = null!, xIdCopy = null!, sIdCopy = null!;
    private Button tabSettings = null!, tabParams = null!;
    private Label otherText = null!;
    /// <summary>Formular des angezeigten Modells im Reiter „Einstellungen“ (llama.cpp, exllamav3 oder Strata/andere).</summary>
    private Control? activeForm;

    // ================================================================== Helfer

    /// <summary>Beschriftung links vom Feld (senkrecht mittig zu einem 32 px hohen Feld in Zeile y).</summary>
    private Label Caption(Control parent, string text, int x, int y, string? tip = null)
    {
        var l = new Label { Text = text, AutoSize = true, ForeColor = ThemeColors.Dimmed, UseMnemonic = false };
        At(parent, l, x, y + 7);
        if (tip != null) paramTips.SetToolTip(l, tip);
        return l;
    }

    /// <summary>Kurzer Hinweis hinter einem Feld, feste Breite, zu lange Texte enden mit „…“.</summary>
    private Label Hint(Control parent, string text, int x, int y, int w)
    {
        var l = new Label { Text = text, AutoSize = false, AutoEllipsis = true, ForeColor = ThemeColors.Dimmed, UseMnemonic = false };
        l.TextChanged += (_, _) => paramTips.SetToolTip(l, l.Text);
        return At(parent, l, x, y + 7, w, 20);
    }

    private Label CardTitle(Control parent, string text)
    {
        var l = new Label { Text = text, AutoSize = true, Font = new Font("Segoe UI Semibold", 11.5f), ForeColor = ThemeColors.Accent };
        return At(parent, l, 14, 10);
    }

    /// <summary>Auswahlfeld so breit wie sein längster Eintrag (höchstens max Pixel bei 96 dpi).</summary>
    private void FitWidth(ComboBox c, int max)
    {
        int w = 0;
        foreach (object o in c.Items) w = Math.Max(w, TextRenderer.MeasureText(o.ToString() ?? "", c.Font).Width);
        c.Width = Math.Min(S(max), Math.Max(S(70), w + S(48)));
    }

    // ---------------- Zeichnen anhalten, solange umgebaut wird
    private int frozen;

    private void Freeze()
    {
        if (frozen++ == 0) Redraw(right, false);
    }

    private void Thaw()
    {
        if (--frozen == 0) Redraw(right, true);
    }

    // ================================================================== Aufbau der Detailseite

    private void BuildDetail(ToolTip tips)
    {
        var d = new Panel { Dock = DockStyle.Fill };
        detail = d;

        // ---------------- Kopf: Titel, Datei, Fähigkeiten, Hugging Face, Warnung – je eine feste Zeile
        title = At(d, new Label { AutoSize = false, AutoEllipsis = true, Font = new Font("Segoe UI Semibold", 15f), UseMnemonic = false }, 0, 0, GW, 30);
        subtitle = At(d, new Label { AutoSize = false, AutoEllipsis = true, ForeColor = ThemeColors.Dimmed, UseMnemonic = false }, 0, 33, GW - 190, 20);
        runningText = At(d, new Label { AutoSize = false, TextAlign = ContentAlignment.TopRight, ForeColor = ThemeColors.Green }, GW - 180, 33, 180, 20);
        capabilities = At(d, new FlowLayoutPanel { WrapContents = false, AutoSize = false }, 0, 57, GW, 30);
        capabilities.ControlAdded += (_, e) => HideOverflowChip(e.Control!);
        capabilities.ControlRemoved += (_, e) => overflowChips.Remove(e.Control!);
        sourceLink = At(d, new LinkLabel { AutoSize = true, LinkColor = ThemeColors.Accent, ActiveLinkColor = ThemeColors.Text, Visible = false }, 0, 91);
        hfRow = At(d, new Label { AutoSize = false, AutoEllipsis = true, ForeColor = ThemeColors.Dimmed, UseMnemonic = false, Visible = false }, 0, 91, GW, 20);
        warning = At(d, new Label { AutoSize = false, AutoEllipsis = true, UseMnemonic = false }, 0, 113, GW, 20);

        // ---------------- Karte „Modell“: Name und ID (je Engine eigene Felder an derselben Stelle)
        var model = At(d, new Card(), 0, GCardTop, GLW, 92);
        string nameTip = Lang.T("models.displayNameInThe");
        string idTip = Lang.T("models.vsCodeTheChat");
        Caption(model, Lang.T("models.name"), 14, 12, nameTip);
        Caption(model, Lang.T("models.idForTheApi"), 14, 50, idTip);
        TextBox NameBox()
        {
            TextBox t = At(model, Input(Lang.T("images.displayName"), 0), GField, 12, GInner - GField + 14, 32);
            tips.SetToolTip(t, nameTip);
            return t;
        }
        (TextBox Box, Button Copy) IdBox()
        {
            TextBox t = At(model, Input("", 0), GField, 50, GInner - GField + 14 - 104, 32);
            t.ReadOnly = true;
            t.ForeColor = ThemeColors.Dimmed;
            tips.SetToolTip(t, idTip);
            Button b = At(model, FieldButton(Lang.T("images.copy"), t), GLW - 14 - 96, 50, 96, 32);
            b.Click += (_, _) => { if (t.Text.Length > 0 && !t.Text.StartsWith('(')) Clipboard.SetText(t.Text); };
            tips.SetToolTip(b, Lang.T("models.copyIdToThe"));
            return (t, b);
        }
        name = NameBox();
        (idField, idCopy) = IdBox();
        xName = NameBox();
        (xId, xIdCopy) = IdBox();
        sName = NameBox();
        (infoId, sIdCopy) = IdBox();

        // ---------------- Reiter
        tabSettings = At(d, MakeButton(Lang.T("images.settings"), ThemeColors.Surface), 0, GTabsY, 180, 34);
        tabParams = At(d, MakeButton(Lang.T("models.requestParameters"), ThemeColors.Surface), 188, GTabsY, 180, 34);
        foreach (Button b in new[] { tabSettings, tabParams }) { b.AutoSize = false; b.Padding = Padding.Empty; }
        tips.SetToolTip(tabSettings, Lang.T("models.howTheModelStarts"));
        tips.SetToolTip(tabParams, Lang.T("models.whatGoesWithEvery"));
        tabSettings.Click += (_, _) => SetParamTab(false);
        tabParams.Click += (_, _) => SetParamTab(true);

        // ---------------- Formular-Karte: je Engine ein Formular, dazu die Anfrage-Parameter – alle an derselben Stelle
        formCard = At(d, new Card(), 0, GFormTop, GLW, GCardBottom - GFormTop);
        Panel FormPanel() => At(formCard, new Panel { Visible = false }, 1, 1, GLW - 2, GCardBottom - GFormTop - 2);
        settingsArea = FormPanel();
        BuildLlamaForm(settingsArea, tips);
        exlArea = FormPanel();
        BuildExlForm(exlArea, tips);
        infoArea = FormPanel();
        BuildStrataForm(infoArea, tips);
        BuildFlmRows(infoArea, tips);
        paramArea = FormPanel();
        BuildParamArea(paramArea, tips);

        // ---------------- Speicherbedarf
        memCard = At(d, new Card(), GRX, GCardTop, GRW, 300);
        vramArea = memCard;
        CardTitle(memCard, Lang.T("models.memoryNeed"));
        gpuText = At(memCard, new Label { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.TopRight, ForeColor = ThemeColors.Dimmed }, 150, 14, GRW - 164, 20);
        bar = At(memCard, new MemoryBar(), 14, 44, GRW - 28, 140);
        tips.SetToolTip(bar, Lang.T("models.estimatedNeedFromThe") +
                             Lang.T("models.yellowTriangleMeasuredWith"));
        vramText = At(memCard, new Label { AutoSize = false, UseMnemonic = false }, 14, 190, GRW - 28, 60);
        tips.SetToolTip(vramText, Lang.T("models.estimateFromTheModel"));
        fit = At(memCard, MakeButton(Lang.T("models.fitSettings"), ThemeColors.Surface), 14, 300 - 14 - 32);
        FieldHeight(fit);
        tips.SetToolTip(fit, Lang.T("models.chooseModeLayersAnd"));

        // ---------------- Test
        var testCard = At(d, new Card(), GRX, GCardTop + 312, GRW, GCardBottom - GCardTop - 312);
        testArea = testCard;
        BuildTestArea(testCard);

        // ---------------- Knöpfe und Meldung (eine Zeile, Meldung rechts daneben, höchstens zwei Zeilen)
        save = MakeButton(Lang.T("images.save"), ThemeColors.AccentDark);
        discard = MakeButton(Lang.T("images.discard"), ThemeColors.Surface);
        measure = MakeButton(Lang.T("models.test"), ThemeColors.Surface);
        tips.SetToolTip(measure, Lang.T("models.startsTheModelWith") +
                                 Lang.T("models.at0KPrompt", ModelTest.PromptTarget / 1024, ModelTest.GenTokens, LongRunLabel) +
                                 Lang.T("models.allModelsAreUnloaded2"));
        alias = MakeButton(Lang.T("models.createAlias2"), ThemeColors.Surface);
        tips.SetToolTip(alias, Lang.T("models.copyOfThisModel"));
        tune = MakeButton(Lang.T("models.optimize2"), ThemeColors.Surface);
        tips.SetToolTip(tune, Lang.T("models.strataSearchesTheFastest"));
        tune.Visible = false;
        remove = MakeButton(Lang.T("images.remove"), ThemeColors.Red);
        tips.SetToolTip(save, Lang.T("models.saveCtrlSLlama"));
        tips.SetToolTip(discard, Lang.T("models.discardChangesAndShow"));
        foreach (Button b in DetailButtons)
        {
            At(d, b, 0, GButtonsY);
            b.AutoSize = false;
            b.Padding = Padding.Empty;
            b.VisibleChanged += (_, _) => LayoutButtons();
            b.TextChanged += (_, _) => LayoutButtons();
        }
        detailStatus = At(d, new Label { AutoSize = false, AutoEllipsis = true, ForeColor = ThemeColors.Dimmed, UseMnemonic = false }, 0, GButtonsY, 200, 38);
        detailStatus.TextChanged += (_, _) => tips.SetToolTip(detailStatus, detailStatus.Text);
        LayoutButtons();
    }

    private Button[] DetailButtons => new[] { save, discard, measure, alias, tune, remove };

    /// <summary>Knöpfe nebeneinander (Breite aus dem Text), Meldung im Rest der Zeile.</summary>
    private void LayoutButtons()
    {
        if (detailStatus == null) return;
        int x = 0;
        foreach (Button b in DetailButtons)
        {
            if (!b.Visible) continue;   // wirksame Sichtbarkeit; beim Einblenden der Seite wird neu angeordnet
            int w = Math.Max(S(96), TextRenderer.MeasureText(b.Text.Replace("&&", "&"), b.Font).Width + S(32));
            b.SetBounds(x, S(GButtonsY), w, S(38));
            x += w + S(8);
        }
        detailStatus.SetBounds(x + S(6), S(GButtonsY), Math.Max(S(80), S(GW) - x - S(6)), S(38));
        detailStatus.TextAlign = ContentAlignment.MiddleLeft;
    }

    /// <summary>Chips, die nicht mehr in die feste Zeile passen, ausblenden (statt abgeschnitten am Rand zu stehen).</summary>
    private void HideOverflowChip(Control chip)
    {
        int used = 0;
        foreach (Control c in capabilities.Controls)
            if (c != chip && !overflowChips.Contains(c)) used += c.PreferredSize.Width + c.Margin.Horizontal;
        if (used + chip.PreferredSize.Width + chip.Margin.Horizontal <= capabilities.Width) return;
        chip.Visible = false;
        overflowChips.Add(chip);
    }

    private readonly HashSet<Control> overflowChips = new();

    /// <summary>Link zu Hugging Face und Angaben von dort in einer Zeile; die Angaben enden bei Platzmangel mit „…“.</summary>
    private void LayoutSourceLine()
    {
        int x = sourceLink.Visible ? sourceLink.Right + S(14) : 0;
        hfRow.SetBounds(x, S(91), Math.Max(0, S(GW) - x), S(20));
    }

    /// <summary>Name- und ID-Felder der Engine zeigen (0 = llama.cpp, 1 = exllamav3, 2 = Strata und andere).</summary>
    private void ShowIdentity(int kind)
    {
        foreach (Control c in new Control[] { name, idField, idCopy }) c.Visible = kind == 0;
        foreach (Control c in new Control[] { xName, xId, xIdCopy }) c.Visible = kind == 1;
        foreach (Control c in new Control[] { sName, infoId, sIdCopy }) c.Visible = kind == 2;
    }

    // ================================================================== Formular llama.cpp

    private void BuildLlamaForm(Panel f, ToolTip tips)
    {
        // Zeile 0: Betriebsart (höher)
        Caption(f, Lang.T("models.runsOn"), 14, 23, Lang.T("models.whereTheModelRuns"));
        placement = At(f, new PlacementSwitch(), GField, 14, GInner - GField + 14, 50);
        tips.SetToolTip(placement, Lang.T("models.vramOnlyEverythingOn2") +
                                   Lang.T("models.cpuOnlyFullyOn"));
        int y1 = 78;

        // Zeile 1: GPU-Schichten | MoE im RAM
        string layersTip = Lang.T("models.howManyLayersOf");
        string moeTip = Lang.T("models.moeModelsExpertWeights");
        Caption(f, Lang.T("models.gpuLayers"), 14, y1, layersTip);
        layers = At(f, Number(0, 999), GField, y1, 64, 32);
        tips.SetToolTip(layers, layersTip);
        layersHint = Hint(f, "", GField, y1, GCol2Label - GField - 8);
        moeLabel = Caption(f, Lang.T("models.moeInRam"), GCol2Label, y1, moeTip);
        cpuMoe = At(f, Number(0, 999), GCol2Field, y1, 64, 32);
        tips.SetToolTip(cpuMoe, moeTip);
        moeHint = Hint(f, Lang.T("models.layers"), GCol2Field, y1, GInner + 14 - GCol2Field);

        // Zeile 2: Kontext | KV-Cache
        int y2 = y1 + GRowH;
        string ctxTip = Lang.T("models.howMuchTextThe3");
        string cacheTip = Lang.T("models.storageFormatOfThe");
        Caption(f, Lang.T("models.context"), 14, y2, ctxTip);
        context = At(f, new ThemedComboBox { DropDownStyle = ComboBoxStyle.DropDown, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text }, GField, y2, 84);
        tips.SetToolTip(context, ctxTip);
        contextHint = Hint(f, "", GField + 90, y2, GCol2Label - GField - 98);
        Caption(f, "KV-Cache", GCol2Label, y2, cacheTip);
        cacheType = At(f, Dropdown(0, "f16", "q8_0", "q4_0"), GCol2Field, y2);
        FitWidth(cacheType, 130);
        tips.SetToolTip(cacheType, cacheTip);

        // Zeile 3: Flash Attention | CPU-Threads
        int y3 = y2 + GRowH;
        string flashTip = Lang.T("models.flashAttentionFasterMore");
        string threadsTip = Lang.T("models.processorThreadsForComputing");
        Caption(f, "Flash Attention", 14, y3, flashTip);
        flash = At(f, Dropdown(0, Lang.T("models.on2"), Lang.T("status.off"), "auto"), GField, y3);
        FitWidth(flash, 100);
        tips.SetToolTip(flash, flashTip);
        Caption(f, "CPU-Threads", GCol2Label, y3, threadsTip);
        threads = At(f, Number(0, 256), GCol2Field, y3, 64, 32);
        tips.SetToolTip(threads, threadsTip);
        Hint(f, "0 = auto", GCol2Field + 72, y3, GInner + 14 - GCol2Field - 72);

        // Zeile 4: Bildverständnis
        int y4 = y3 + GRowH;
        string mmTip = Lang.T("models.mmprojFileImageEncoder");
        Caption(f, Lang.T("models.imageUnderstanding"), 14, y4, mmTip);
        mmproj = At(f, Dropdown(0), GField, y4, 260);
        mmproj.DropDownWidth = S(560);
        tips.SetToolTip(mmproj, mmTip);
        mmprojLoad = At(f, MakeButton(Lang.T("models.loadFromHf"), ThemeColors.Surface), GField + 268, y4);
        FieldHeight(mmprojLoad);
        mmprojLoad.Visible = false;
        tips.SetToolTip(mmprojLoad, Lang.T("models.loadTheMatchingMmproj"));

        // Zeile 5: LoRA (Datei, Stärke, Suche)
        int yLora = y4 + GRowH;
        string loraTip = Lang.T("lora.tip");
        Caption(f, "LoRA", 14, yLora, loraTip);
        lora = At(f, Dropdown(0), GField, yLora, 220);
        lora.DropDownWidth = S(560);
        lora.FormattingEnabled = true;
        lora.Format += (_, e) => { if (e.ListItem is string file) e.Value = Lora.ItemText(file); };
        tips.SetToolTip(lora, loraTip);
        loraStrength = At(f, Number(-500, 500), GField + 228, yLora, 56, 32);
        tips.SetToolTip(loraStrength, Lang.T("lora.strengthTip"));
        loraPercent = Hint(f, "%", GField + 288, yLora, 20);
        loraFind = At(f, MakeButton(Lang.T("lora.find"), ThemeColors.Surface), GField + 314, yLora);
        FieldHeight(loraFind);
        tips.SetToolTip(loraFind, Lang.T("lora.findTip"));

        // Zeile 6: Entladen nach
        int y5 = yLora + GRowH;
        string ttlTip = Lang.T("models.afterThisManyMinutes2");
        Caption(f, Lang.T("models.unloadAfter"), 14, y5, ttlTip);
        ttl = At(f, Number(0, 10000), GField, y5, 64, 32);
        tips.SetToolTip(ttl, ttlTip);
        Hint(f, Lang.T("models.minWithoutRequest0"), GField + 72, y5, 220);

        // Zeile 7: Startparameter (mehrzeilig, bricht um) + „+“
        int y6 = y5 + GRowH;
        string moreTip = Lang.T("models.moreStartParametersFor") +
                               Lang.T("models.allOptionsToolsLlama");
        Caption(f, Lang.T("models.startParameters"), 14, y6, moreTip);
        additional = At(f, Input(Lang.T("models.emptyDefault"), 0), GField, y6, GInner + 14 - GField - 40, 64);
        additional.Multiline = true;
        additional.WordWrap = true;
        additional.Height = S(64);
        tips.SetToolTip(additional, moreTip);
        var startPlus = At(f, MakeButton("+", ThemeColors.Surface), GInner + 14 - 32, y6, 32, 32);
        startPlus.AutoSize = false;
        startPlus.Padding = Padding.Empty;
        tips.SetToolTip(startPlus, Lang.T("models.selectAndDeselectCommon"));
        startPlus.Click += (_, _) => ShowStartMenu(startPlus);
        placement.Chosen += ModeChosen;
    }

    // ================================================================== Reiter

    private void SetParamTab(bool on)
    {
        if (on == paramTab) return;
        Freeze();
        try { paramTab = on; ApplyTab(); }
        finally { Thaw(); }
    }

    /// <summary>Sichtbarkeit nach Reiter: Formular der Engine oder Anfrage-Parameter; ohne Parameter (andere Modelle) nur das Formular.</summary>
    private void ApplyTab()
    {
        bool param = paramTab && paramsAvailable;
        tabSettings.Visible = tabParams.Visible = paramsAvailable;
        tabSettings.BackColor = param ? ThemeColors.Surface : ThemeColors.AccentDark;
        tabSettings.FlatAppearance.BorderColor = param ? ThemeColors.Border : ThemeColors.Accent;
        tabParams.BackColor = param ? ThemeColors.AccentDark : ThemeColors.Surface;
        tabParams.FlatAppearance.BorderColor = param ? ThemeColors.Accent : ThemeColors.Border;
        foreach (Control c in new Control[] { settingsArea, exlArea, infoArea }) c.Visible = !param && c == activeForm;
        paramArea.Visible = param;
    }
}
