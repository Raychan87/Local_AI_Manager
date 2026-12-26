using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>
/// Modellfenster, Teil 5: festes Raster für die Detailseite und die Bausteine. Das Fenster hat eine feste Größe; jede Karte (Modell,
/// Einstellungen bzw. Anfrage-Parameter, Speicherbedarf, Test) hat ihren festen Platz. Beim Wechsel des Modells oder des Reiters
/// ändern sich nur Inhalte und Sichtbarkeit – nichts verschiebt sich. Wie LlamaManagerWindow.Layout.cs unter Windows.
/// </summary>
internal sealed partial class LlamaManagerWindow
{
    // ---------------- Raster (Pixel, relativ zur Detailfläche 968 × 820)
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
    private TextBlock otherText = null!;
    private StackPanel detailButtons = null!;
    /// <summary>Breite der Chips in der Zeile „Fähigkeiten“ (überzählige werden ausgeblendet).</summary>
    private double chipsUsed;
    /// <summary>Formular des angezeigten Modells im Reiter „Einstellungen“ (llama.cpp, exllamav3 oder Strata/andere).</summary>
    private Control? activeForm;

    private async Task CopyAsync(string text)
    {
        if (text.Length == 0 || Clipboard == null) return;
        try { await Clipboard.SetTextAsync(text); } catch { }
    }

    // ---------------- Meldungen (Avalonia hat kein MessageBox: eigenes Fenster, modal zu diesem)

    private Task<int> Dialog(string text, HintKind kind, int defaultButton, params string[] buttons) =>
        MessageWindow.ShowAsync(Lang.T("models.localAiManagerModels"), text, kind, buttons, defaultButton, owner: this);

    private async Task<bool> YesNo(string text, HintKind kind = HintKind.Info) => await Dialog(text, kind, 1, Lang.T("tray.no"), Lang.T("tray.yes")) == 1;

    private async Task<bool> OkCancel(string text, HintKind kind = HintKind.Info) => await Dialog(text, kind, 1, Lang.T("models.cancel"), "OK") == 1;

    /// <summary>Ja / Nein / Abbrechen: true = Ja, false = Nein, null = abgebrochen.</summary>
    private async Task<bool?> YesNoCancel(string text, HintKind kind = HintKind.Warning) =>
        await Dialog(text, kind, 2, Lang.T("models.cancel"), Lang.T("tray.no"), Lang.T("tray.yes")) switch { 2 => true, 1 => false, _ => null };

    // ================================================================== Aufbau der Detailseite

    private void BuildDetail()
    {
        var d = new Canvas { Width = GW, Height = 820, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        detail = d;

        // ---------------- Kopf: Titel, Datei, Fähigkeiten, Hugging Face, Warnung – je eine feste Zeile
        title = At(d, Label("", K.Text, 20, bold: true, trim: true), 0, 0, GW, 30);
        subtitle = At(d, Label("", K.Dimmed, trim: true), 0, 33, GW - 190, 20);
        runningText = At(d, Label("", K.Green, trim: true), GW - 180, 33, 180, 20);
        runningText.TextAlignment = TextAlignment.Right;
        capabilities = At(d, new StackPanel { Orientation = Orientation.Horizontal, ClipToBounds = true }, 0, 57, GW, 30);
        sourceLink = new HyperlinkButton { Padding = new Thickness(0), IsVisible = false, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top };
        hfRow = Label("", K.Dimmed, trim: true);
        hfRow.IsVisible = false;
        var sourceLine = new DockPanel();
        DockPanel.SetDock(sourceLink, Dock.Left);
        sourceLine.Children.Add(sourceLink);
        sourceLine.Children.Add(hfRow);
        At(d, sourceLine, 0, 91, GW, 20);
        warning = At(d, Label("", K.Yellow, trim: true), 0, 113, GW, 20);

        // ---------------- Karte „Modell“: Name und ID (je Engine eigene Felder an derselben Stelle)
        var model = At(d, new Card(), 0, GCardTop, GLW, 92);
        string nameTip = Lang.T("models.displayNameInThe");
        string idTip = Lang.T("models.vsCodeTheChat");
        Caption(model.Inner, Lang.T("models.name"), 14, 12, nameTip);
        Caption(model.Inner, Lang.T("models.idForTheApi"), 14, 50, idTip);
        TextBox NameBox()
        {
            TextBox t = At(model, Input(Lang.T("images.displayName")), GField, 12, GInner - GField + 14, 32);
            Tip(t, nameTip);
            return t;
        }
        (TextBox Box, Button Copy) IdBox()
        {
            TextBox t = At(model, Input(""), GField, 50, GInner - GField + 14 - 104, 32);
            t.IsReadOnly = true;
            t.Fg(K.Dimmed);
            Tip(t, idTip);
            Button b = At(model, MakeButton(Lang.T("images.copy")), GLW - 14 - 96, 50, 96, 32);
            b.Click += (_, _) => { string s = t.Text ?? ""; if (s.Length > 0 && !s.StartsWith('(')) _ = CopyAsync(s); };
            Tip(b, Lang.T("models.copyIdToThe"));
            return (t, b);
        }
        name = NameBox();
        (idField, idCopy) = IdBox();
        xName = NameBox();
        (xId, xIdCopy) = IdBox();
        sName = NameBox();
        (infoId, sIdCopy) = IdBox();

        // ---------------- Reiter
        tabSettings = At(d, MakeButton(Lang.T("images.settings")), 0, GTabsY, 180, 34);
        tabParams = At(d, MakeButton(Lang.T("models.requestParameters")), 188, GTabsY, 180, 34);
        Tip(tabSettings, Lang.T("models.howTheModelStarts"));
        Tip(tabParams, Lang.T("models.whatGoesWithEvery"));
        tabSettings.Click += (_, _) => SetParamTab(false);
        tabParams.Click += (_, _) => SetParamTab(true);

        // ---------------- Formular-Karte: je Engine ein Formular, dazu die Anfrage-Parameter – alle an derselben Stelle
        formCard = At(d, new Card(), 0, GFormTop, GLW, GCardBottom - GFormTop);
        Canvas FormPanel() => At(formCard, new Canvas { IsVisible = false }, 0, 0, GLW - 2, GCardBottom - GFormTop - 2);
        settingsArea = FormPanel();
        BuildLlamaForm(settingsArea);
        exlArea = FormPanel();
        BuildExlForm(exlArea);
        infoArea = FormPanel();
        BuildStrataForm(infoArea);
        BuildFlmRows(infoArea);
        paramArea = FormPanel();
        BuildParamArea(paramArea);

        // ---------------- Speicherbedarf
        memCard = At(d, new Card(), GRX, GCardTop, GRW, 300);
        CardTitle(memCard, Lang.T("models.memoryNeed"));
        gpuText = At(memCard, Label("", K.Dimmed, trim: true), 150, 14, GRW - 164, 20);
        gpuText.TextAlignment = TextAlignment.Right;
        bar = At(memCard, new MemoryBar(), 14, 44, GRW - 28, 140);
        Tip(bar, Lang.T("models.estimatedNeedFromThe") +
                 Lang.T("models.yellowTriangleMeasuredWith2"));
        vramText = At(memCard, Label(), 14, 190, GRW - 28, 60);
        Tip(vramText, Lang.T("models.estimateFromTheModel2"));
        fit = At(memCard, MakeButton(Lang.T("models.fitSettings")), 14, 300 - 14 - 32 - 2, 0, 32);
        Tip(fit, Lang.T("models.chooseModeLayersAnd"));

        // ---------------- Test
        var testCard = At(d, new Card(), GRX, GCardTop + 312, GRW, GCardBottom - GCardTop - 312);
        BuildTestArea(testCard);

        // ---------------- Knöpfe und Meldung (eine Zeile, Meldung rechts daneben, höchstens zwei Zeilen)
        save = MakeButton(Lang.T("images.save"), K.AccentDark);
        discard = MakeButton(Lang.T("images.discard"));
        measure = MakeButton(Lang.T("models.test"));
        Tip(measure, Lang.T("models.startsTheModelWith") +
                     Lang.T("models.at0KPrompt", ModelTest.PromptTarget / 1024, ModelTest.GenTokens, LongRunLabel) +
                     Lang.T("models.allModelsAreUnloaded2"));
        alias = MakeButton(Lang.T("models.createAlias2"));
        Tip(alias, Lang.T("models.copyOfThisModel"));
        tune = MakeButton(Lang.T("models.optimize2"));
        Tip(tune, Lang.T("models.strataSearchesTheFastest"));
        tune.IsVisible = false;
        remove = MakeButton(Lang.T("images.remove"), K.Red);
        Tip(save, Lang.T("models.saveCtrlSLlama"));
        Tip(discard, Lang.T("models.discardChangesAndShow"));
        detailButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (Button b in new[] { save, discard, measure, alias, tune, remove })
        {
            b.MinWidth = 96;
            b.Height = 38;
            b.Padding = new Thickness(16, 0);
            detailButtons.Children.Add(b);
        }
        detailStatus = Label("", K.Dimmed);
        detailStatus.MaxLines = 2;
        detailStatus.TextTrimming = TextTrimming.CharacterEllipsis;
        detailStatus.VerticalAlignment = VerticalAlignment.Center;
        detailStatus.Margin = new Thickness(14, 0, 0, 0);
        detailStatus.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) Tip(detailStatus, detailStatus.Text); };
        var buttonLine = new DockPanel();
        DockPanel.SetDock(detailButtons, Dock.Left);
        buttonLine.Children.Add(detailButtons);
        buttonLine.Children.Add(detailStatus);
        At(d, buttonLine, 0, GButtonsY, GW, 38);
    }

    /// <summary>Chips in der festen Zeile „Fähigkeiten“: neu beginnen.</summary>
    private void ClearChips()
    {
        capabilities.Children.Clear();
        chipsUsed = 0;
    }

    /// <summary>Chip anhängen; passt er nicht mehr in die feste Zeile, bleibt er ausgeblendet (statt abgeschnitten am Rand zu stehen).</summary>
    private void AddChip(Control chip)
    {
        capabilities.Children.Add(chip);
        chip.Measure(Size.Infinity);
        double w = chip.DesiredSize.Width;
        if (chipsUsed + w > GW) chip.IsVisible = false;
        else chipsUsed += w;
    }

    /// <summary>Link zu Hugging Face und Angaben von dort in einer Zeile – ordnet das DockPanel selbst an.</summary>
    private static void LayoutSourceLine() { }

    /// <summary>Name- und ID-Felder der Engine zeigen (0 = llama.cpp, 1 = exllamav3, 2 = Strata und andere).</summary>
    private void ShowIdentity(int kind)
    {
        foreach (Control c in new Control[] { name, idField, idCopy }) c.IsVisible = kind == 0;
        foreach (Control c in new Control[] { xName, xId, xIdCopy }) c.IsVisible = kind == 1;
        foreach (Control c in new Control[] { sName, infoId, sIdCopy }) c.IsVisible = kind == 2;
    }

    // ================================================================== Formular llama.cpp

    private void BuildLlamaForm(Canvas f)
    {
        // Zeile 0: Betriebsart (höher)
        Caption(f, Lang.T("models.runsOn"), 14, 23, Lang.T("models.whereTheModelRuns"));
        placement = At(f, new PlacementSwitch(), GField, 14, GInner - GField + 14, 50);
        Tip(placement, Lang.T("models.vramOnlyEverythingOn2") +
                       Lang.T("models.cpuOnlyFullyOn"));
        int y1 = 78;

        // Zeile 1: GPU-Schichten | MoE im RAM
        string layersTip = Lang.T("models.howManyLayersOf");
        string moeTip = Lang.T("models.moeModelsExpertWeights");
        Caption(f, Lang.T("models.gpuLayers"), 14, y1, layersTip);
        layers = At(f, Number(0, 999), GField, y1, 64, 32);
        Tip(layers, layersTip);
        layersHint = Hint(f, "", GField, y1, GCol2Label - GField - 8);
        moeLabel = Caption(f, Lang.T("models.moeInRam"), GCol2Label, y1, moeTip);
        cpuMoe = At(f, Number(0, 999), GCol2Field, y1, 64, 32);
        Tip(cpuMoe, moeTip);
        moeHint = Hint(f, Lang.T("models.layers"), GCol2Field, y1, GInner + 14 - GCol2Field);

        // Zeile 2: Kontext | KV-Cache
        int y2 = y1 + GRowH;
        string ctxTip = Lang.T("models.howMuchTextThe3");
        string cacheTip = Lang.T("models.storageFormatOfThe");
        Caption(f, Lang.T("models.context"), 14, y2, ctxTip);
        context = At(f, EditableDropdown(84), GField, y2);
        Tip(context, ctxTip);
        contextHint = Hint(f, "", GField + 90, y2, GCol2Label - GField - 98);
        Caption(f, "KV-Cache", GCol2Label, y2, cacheTip);
        cacheType = At(f, Dropdown(0, "f16", "q8_0", "q4_0"), GCol2Field, y2);
        FitWidth(cacheType, 130);
        Tip(cacheType, cacheTip);

        // Zeile 3: Flash Attention | CPU-Threads
        int y3 = y2 + GRowH;
        string flashTip = Lang.T("models.flashAttentionFasterMore");
        string threadsTip = Lang.T("models.processorThreadsForComputing");
        Caption(f, "Flash Attention", 14, y3, flashTip);
        flash = At(f, Dropdown(0, Lang.T("models.on2"), Lang.T("status.off"), "auto"), GField, y3);
        FitWidth(flash, 100);
        Tip(flash, flashTip);
        Caption(f, "CPU-Threads", GCol2Label, y3, threadsTip);
        threads = At(f, Number(0, 256), GCol2Field, y3, 64, 32);
        Tip(threads, threadsTip);
        Hint(f, "0 = auto", GCol2Field + 72, y3, GInner + 14 - GCol2Field - 72);

        // Zeile 4: Bildverständnis
        int y4 = y3 + GRowH;
        string mmTip = Lang.T("models.mmprojFileImageEncoder");
        Caption(f, Lang.T("models.imageUnderstanding"), 14, y4, mmTip);
        mmproj = At(f, Dropdown(260), GField, y4);
        Tip(mmproj, mmTip);
        mmprojLoad = At(f, MakeButton(Lang.T("models.loadFromHf")), GField + 268, y4, 0, 32);
        mmprojLoad.IsVisible = false;
        Tip(mmprojLoad, Lang.T("models.loadTheMatchingMmproj"));

        // Zeile 5: LoRA (Datei, Stärke, Suche)
        int yLora = y4 + GRowH;
        string loraTip = Lang.T("lora.tip");
        Caption(f, "LoRA", 14, yLora, loraTip);
        lora = At(f, Dropdown(220), GField, yLora);
        lora.ItemTemplate = new FuncDataTemplate<string>((file, _) => new TextBlock { Text = Lora.ItemText(file ?? ""), TextTrimming = TextTrimming.CharacterEllipsis });
        Tip(lora, loraTip);
        loraStrength = At(f, Number(-500, 500), GField + 228, yLora, 56, 32);
        Tip(loraStrength, Lang.T("lora.strengthTip"));
        loraPercent = Hint(f, "%", GField + 288, yLora, 20);
        loraFind = At(f, MakeButton(Lang.T("lora.find")), GField + 314, yLora, 0, 32);
        Tip(loraFind, Lang.T("lora.findTip"));

        // Zeile 6: Entladen nach
        int y5 = yLora + GRowH;
        string ttlTip = Lang.T("models.afterThisManyMinutes2");
        Caption(f, Lang.T("models.unloadAfter"), 14, y5, ttlTip);
        ttl = At(f, Number(0, 10000), GField, y5, 64, 32);
        Tip(ttl, ttlTip);
        Hint(f, Lang.T("models.minWithoutRequest0"), GField + 72, y5, 220);

        // Zeile 7: Startparameter (mehrzeilig, bricht um) + „+“
        int y6 = y5 + GRowH;
        string moreTip = Lang.T("models.moreStartParametersFor") +
                               Lang.T("models.allOptionsToolsLlama2");
        Caption(f, Lang.T("models.startParameters"), 14, y6, moreTip);
        additional = At(f, Input(Lang.T("models.emptyDefault")), GField, y6, GInner + 14 - GField - 40, 64);
        additional.AcceptsReturn = false;
        additional.TextWrapping = TextWrapping.Wrap;
        additional.VerticalContentAlignment = VerticalAlignment.Top;
        Tip(additional, moreTip);
        var startPlus = At(f, MakeButton("+"), GInner + 14 - 32, y6, 32, 32);
        startPlus.Padding = new Thickness(0);
        Tip(startPlus, Lang.T("models.selectAndDeselectCommon"));
        startPlus.Click += (_, _) => ShowStartMenu(startPlus);
        placement.Chosen += ModeChosen;
    }

    // ================================================================== Reiter

    private void SetParamTab(bool on)
    {
        if (on == paramTab) return;
        paramTab = on;
        ApplyTab();
    }

    /// <summary>Sichtbarkeit nach Reiter: Formular der Engine oder Anfrage-Parameter; ohne Parameter (andere Modelle) nur das Formular.</summary>
    private void ApplyTab()
    {
        bool param = paramTab && paramsAvailable;
        tabSettings.IsVisible = tabParams.IsVisible = paramsAvailable;
        tabSettings.Classes.Set("accent", !param);
        tabParams.Classes.Set("accent", param);
        foreach (Control c in new Control[] { settingsArea, exlArea, infoArea }) c.IsVisible = !param && c == activeForm;
        paramArea.IsVisible = param;
    }
}
