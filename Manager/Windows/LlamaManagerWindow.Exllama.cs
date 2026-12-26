namespace Local_AI_Manager;

/// <summary>
/// Modellfenster, Teil 2: Reiter (llama.cpp | Strata | exllamav3), Hinweis bei fehlender Engine und alles zu exllamav3 –
/// Einstellungen eines EXL3-Modells, Speicher-Schätzung, Suche und Download von Hugging Face, Ordner übernehmen und löschen.
/// </summary>
internal sealed partial class LlamaManagerWindow
{
    /// <summary>Ordner in Data\Models\exl3, den noch kein Modell nutzt.</summary>
    private sealed class ExlFolderItem : Item { public string Folder = ""; public Exl3Config? Config; public long Weights; }

    private readonly ToolTip leftTips;
    private Panel exlArea = null!;
    private TextBox xName = null!, xId = null!, xMore = null!;
    private ComboBox xContext = null!, xCache = null!, xVision = null!;
    private Label xContextHint = null!, xVisionHint = null!, xMoeLabel = null!, xMoeHint = null!;
    private PlacementSwitch xPlacement = null!;
    private ComboBox xMoeKind = null!;
    private NumberBox xMoeCount = null!;
    /// <summary>Stelle des Hinweises hinter dem Anzahl-Feld (Pixel bei 96 dpi).</summary>
    private int xMoeHintRight;
    private NumberBox xTtl = null!;
    private ExlSettings? xEdited;

    // Hugging Face im Reiter exllamav3
    private bool hfExl;
    private FlowLayoutPanel hfSettingsLine = null!;
    private Label hfVariantsHint = null!, hfDescription = null!;
    private Exl3Config? hfExlConfig;

    private static long RamBytes() => (long)(SystemInfo.Ram().Total * 1073741824);
    private static long RamFreeBytes() { var (u, t) = SystemInfo.Ram(); return (long)((t - u) * 1073741824); }

    private bool IsExlCurrent => current is ExlFolderItem || current is ModelItem { IsExl: true };

    /// <summary>Schlüssel einer VRAM-Messung: der cmd-Inhalt (misst neu, sobald sich die Einstellungen ändern).</summary>
    private static string ExlKey(ExlSettings x) => string.Join(" ", x.CmdLines());

    /// <summary>config.json, Größe der Gewichte und Herkunft des gewählten EXL3-Eintrags.</summary>
    private (Exl3Config? Config, long Weights, string? Origin) CurrentExl => current switch
    {
        ModelItem m => (m.XConfig, m.XWeights, m.Origin),
        ExlFolderItem x => (x.Config, x.Weights, null),
        _ => (null, 0, null),
    };

    // ================================================================== Reiter

    private static bool EngineMissing(Engine e) => e switch
    {
        Engine.Llama => !Setup.LlamaCppPresent(),
        Engine.Strata => !Setup.StrataPresent(),
        Engine.Flm => !Flm.Present(),
        Engine.Basalt => !Basalt.Present(),
        _ => !Setup.TabbyPresent(),
    };

    private static Tool ToolOf(Engine e) => e switch { Engine.Llama => Tool.LlamaCpp, Engine.Strata => Tool.Strata, Engine.Flm => Tool.Flm, Engine.Basalt => Tool.Basalt, _ => Tool.ExLlama };

    /// <summary>Aktiven Reiter hervorheben und die beiden Knöpfe unter der Liste passend beschriften.</summary>
    private void SwitchTabLook()
    {
        foreach (Button t in tabs)
        {
            bool on = t.Tag is Engine e && e == engine;
            t.BackColor = on ? ThemeColors.AccentDark : ThemeColors.Surface;
            t.FlatAppearance.BorderColor = on ? ThemeColors.Accent : ThemeColors.Border;
        }
        (leftA.Text, leftB.Text) = engine switch
        {
            Engine.Llama => ("+ Hugging Face …", Lang.T("models.ggufFile")),
            Engine.Strata => ("+ Strata-Launcher …", Lang.T("models.readAgain")),
            Engine.Flm => (Lang.T("models.loadModel"), Lang.T("models.readAgain")),
            Engine.Basalt => (Lang.T("models.loadModel"), Lang.T("models.readAgain")),
            _ => ("+ Hugging Face …", Lang.T("models.exl3Folder")),
        };
        leftTips.SetToolTip(leftA, engine switch
        {
            Engine.Llama => Lang.T("models.searchViewAndDownload"),
            Engine.Strata => Lang.T("models.openTheStrataLauncher"),
            Engine.Flm => Lang.T("models.viewAndLoadFastflowlm"),
            Engine.Basalt => Lang.T("basalt.leftATip"),
            _ => Lang.T("models.searchViewAndDownload2"),
        });
        leftTips.SetToolTip(leftB, engine switch
        {
            Engine.Llama => Lang.T("models.chooseAGgufFile"),
            Engine.Strata => Lang.T("models.readTheStrataPresets"),
            Engine.Flm => Lang.T("models.readTheFastflowlmModels"),
            Engine.Basalt => Lang.T("basalt.leftBTip"),
            _ => Lang.T("models.chooseAFolderWith"),
        });
    }

    private async Task SwitchEngineAsync(Engine e)
    {
        if (e == engine) return;
        if (download != null) { HfReport(Lang.T("models.waitForTheDownload"), ThemeColors.Yellow); return; }
        if (changed && detail.Visible && current is ModelItem &&
            MessageBox.Show(this, Lang.T("images.theChangesAreNot"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        changed = false;
        hfCts?.Cancel();
        engine = e;
        SwitchTabLook();
        current = null;
        lastSelection = -1;
        switchingSelection = true;
        list.Items.Clear();
        switchingSelection = false;
        await LoadListAsync();
    }

    private async Task LeftAAsync()
    {
        if (engine == Engine.Strata) await OpenStrataAsync();
        else ShowHf();
    }

    private async Task LeftBAsync()
    {
        switch (engine)
        {
            case Engine.Llama: await ChooseFileAsync(); break;
            case Engine.Strata:
                await Strata.ReadAsync();
                await LoadListAsync();
                break;
            case Engine.Flm: await ReloadFlmAsync(); break;
            case Engine.Basalt: await ReloadBasaltAsync(); break;
            default: await ChooseExlFolderAsync(); break;
        }
    }

    /// <summary>Strata-Launcher (über den Manager: Grafikkarte frei machen, danach neue Presets übernehmen).</summary>
    private async Task OpenStrataAsync()
    {
        leftA.Enabled = missingButton.Enabled = false;
        clock.Stop();
        try { await manageStrata(); }
        finally
        {
            if (!IsDisposed) { leftA.Enabled = missingButton.Enabled = true; clock.Start(); }
        }
        MarkChanged = true;
        if (!IsDisposed && engine == Engine.Strata) await LoadListAsync();
    }

    /// <summary>Nichts gewählt: fehlt die Engine, deren Installation anbieten; sonst Hugging Face bzw. der Strata-Launcher.</summary>
    private void ShowEmpty()
    {
        if (EngineMissing(engine)) { ShowMissing(); return; }
        if (engine == Engine.Strata)
        {
            ShowNote(Lang.T("models.noStrataModelsYet"),
                Lang.T("models.strataModelsAreSet") +
                Lang.T("models.andSaveItAs"),
                Lang.T("models.strataLauncher2"));
            return;
        }
        ShowHf();
    }

    private void ShowMissing()
    {
        string text = engine switch
        {
            Engine.Llama => Lang.T("models.llamaCppRunsGguf") +
                            Updater.LlamaBuildText,
            Engine.Strata => Lang.T("models.strataRunsFastCode") +
                             Lang.T("models.theStrataLauncherThen"),
            Engine.Flm => (Updater.Available(Tool.Flm) ? "" : Lang.T("models.noSuitableNpuDetected") + Hardware.Summary() + Lang.T("models.fastflowlmNeedsAmdRyzen")) +
                          Lang.T("models.fastflowlmRunsSmallLanguage") +
                          Lang.T("models.graphicsCardTheManager") +
                          Lang.T("models.modelsAreThenLoaded"),
            Engine.Basalt => (Updater.Available(Tool.Basalt) ? "" : Lang.T("basalt.noBlackwell", Hardware.Summary())) + Lang.T("basalt.missingText"),
            _ => Lang.T("models.exllamav3RunsExl3Models") +
                 Lang.T("models.noOffloadingToThe") +
                 Lang.T("models.pythonEnvironmentPytorchWith"),
        };
        if (list.Items.Count > 0) text += Lang.T("models.nNaddedModelsAre");
        if (engine == Engine.Exl) text += Lang.T("models.nNexl3ModelsCan");
        ShowNote(Lang.T("models.0IsNotInstalled", Updater.ToolName(ToolOf(engine))), text, Lang.T("models.install"));
    }

    private void ShowNote(string heading, string text, string? button)
    {
        changed = false;
        detail.Visible = hf.Visible = false;
        missingTitle.Text = heading;
        missingText.Text = text;
        missingButton.Text = button ?? "";
        missingButton.Visible = button != null;
        missingPanel.Visible = true;
    }

    private async Task InstallEngineAsync()
    {
        if (!EngineMissing(engine))
        {
            if (engine == Engine.Strata) await OpenStrataAsync();
            return;
        }
        Engine tab = engine;
        missingButton.Enabled = false;
        clock.Stop();
        try { await install(ToolOf(tab)); }
        finally
        {
            if (!IsDisposed) { missingButton.Enabled = true; clock.Start(); }
        }
        MarkChanged = true;
        if (!IsDisposed && engine == tab) await LoadListAsync();
    }

    // ================================================================== Einstellungen (exllamav3)

    private void BuildExlForm(Panel f, ToolTip tips)
    {
        int y0 = 14, y1 = 78, y2 = y1 + GRowH, y3 = y2 + GRowH, y4 = y3 + GRowH;
        // Zeile 0: Betriebsart – nur VRAM oder (bei MoE-Modellen) Experten teils im RAM
        Caption(f, Lang.T("models.runsOn"), 14, y0 + 9, Lang.T("models.whereTheModelRuns"));
        xPlacement = At(f, new PlacementSwitch { Titles = new[] { Lang.T("models.vramOnly"), "RAM + VRAM" } }, GField, y0, GInner - GField + 14, 50);
        tips.SetToolTip(xPlacement, Lang.T("models.vramOnlyEverythingOn") +
                                    Lang.T("models.isInRamAnd") +
                                    Lang.T("models.oneClickSetsThe"));
        xPlacement.Chosen += ExlModeChosen;

        // Zeile 1: MoE im RAM – Art und Anzahl
        string moeTip = Lang.T("models.whichExpertsAreIn") +
                              Lang.T("models.expertsPerLayerIn") +
                              Lang.T("models.stayDynamicallyInVram") +
                              Lang.T("models.wholeLayersAllExperts");
        xMoeLabel = Caption(f, Lang.T("models.moeInRam"), 14, y1, moeTip);
        xMoeKind = At(f, Dropdown(0, Lang.T("models.expertsPerLayer"), Lang.T("models.wholeLayers")), GField, y1);
        FitWidth(xMoeKind, 200);
        tips.SetToolTip(xMoeKind, moeTip);
        int countX = GField + (int)Math.Round(xMoeKind.Width * 96.0 / DeviceDpi) + 8;
        xMoeCount = At(f, Number(0, 999), countX, y1, 64, 32);
        tips.SetToolTip(xMoeCount, Lang.T("models.numberOfOffloadedExperts"));
        xMoeHint = Hint(f, "", GField, y1, GInner + 14 - GField);
        xMoeHintRight = countX + 72;

        // Zeile 2: Kontext | KV-Cache
        string ctxTip = Lang.T("models.howMuchTextThe");
        string cacheTip = Lang.T("models.tabbyapiSKvCache");
        Caption(f, Lang.T("models.context"), 14, y2, ctxTip);
        xContext = At(f, new ThemedComboBox { DropDownStyle = ComboBoxStyle.DropDown, BackColor = ThemeColors.Surface, ForeColor = ThemeColors.Text }, GField, y2, 84);
        tips.SetToolTip(xContext, ctxTip);
        xContextHint = Hint(f, "", GField + 90, y2, GCol2Label - GField - 98);
        Caption(f, "KV-Cache", GCol2Label, y2, cacheTip);
        xCache = At(f, Dropdown(0, "FP16", "8 Bit", "6 Bit", "4 Bit"), GCol2Field, y2);
        FitWidth(xCache, 130);
        tips.SetToolTip(xCache, cacheTip);

        // Zeile 3: Bild | Entladen nach
        string visTip = Lang.T("models.understandImagesVisionTrue");
        string ttlTip = Lang.T("models.afterThisManyMinutes");
        Caption(f, Lang.T("models.imageUnderstanding"), 14, y3, visTip);
        xVision = At(f, Dropdown(0, Lang.T("status.off"), Lang.T("models.on2")), GField, y3);
        FitWidth(xVision, 80);
        tips.SetToolTip(xVision, visTip);
        xVisionHint = Hint(f, "", GField + 88, y3, GCol2Label - GField - 96);
        Caption(f, Lang.T("models.unloadAfter"), GCol2Label, y3, ttlTip);
        xTtl = At(f, Number(0, 10000), GCol2Field, y3, 64, 32);
        tips.SetToolTip(xTtl, ttlTip);
        Hint(f, "Min.", GCol2Field + 72, y3, GInner + 14 - GCol2Field - 72);

        // Zeile 4: Startparameter
        string moreTip = Lang.T("models.moreSwitchesForTabbyapi");
        Caption(f, Lang.T("models.startParameters"), 14, y4, moreTip);
        xMore = At(f, Input(Lang.T("models.emptyDefault"), 0), GField, y4, GInner + 14 - GField, 64);
        xMore.Multiline = true;
        xMore.WordWrap = true;
        xMore.Height = S(64);
        tips.SetToolTip(xMore, moreTip);

        foreach (Control c in new Control[] { xName, xMore, xContext }) c.TextChanged += (_, _) => ExlFormChanged();
        foreach (ComboBox c in new[] { xCache, xVision }) c.SelectedIndexChanged += (_, _) => ExlFormChanged();
        xTtl.ValueChanged += (_, _) => ExlFormChanged();
        xMoeCount.ValueChanged += (_, _) => ExlFormChanged();
        // Andere Art gewählt: kleinste passende Anzahl dafür einstellen
        xMoeKind.SelectedIndexChanged += (_, _) => { if (!filling && xPlacement.Selected == 1) ExlModeChosen(1); };
    }

    /// <summary>Betriebsart gewählt: nur VRAM = nichts auslagern; RAM + VRAM = kleinste passende Auslagerung der gewählten Art.</summary>
    private void ExlModeChosen(int mode)
    {
        if (xEdited == null) return;
        var (cfg, weights, _) = CurrentExl;
        if (mode == 1 && cfg?.IsMoe != true) { Status(Lang.T("models.withExllamav3RamVram"), ThemeColors.Dimmed); return; }
        ExlSettings ideal = mode == 0 ? xEdited.Copy() : ExlCheck(xEdited, weights, cfg)[1].Ideal;
        filling = true;
        try
        {
            xPlacement.Selected = mode;
            xEdited.MoeLayers = mode == 1 ? ideal.MoeLayers : 0;
            xEdited.MoeExperts = mode == 1 ? ideal.MoeExperts : 0;
            ShowExlMoe(xEdited, cfg);
        }
        finally { filling = false; }
        ExlFormChanged();
    }

    /// <summary>Eignung je Betriebsart; Art der Auslagerung aus der Auswahl „MoE im RAM“.</summary>
    private ExlModeCheck[] ExlCheck(ExlSettings x, long weights, Exl3Config? cfg) =>
        ExLlama.Check(x, weights, cfg, Budget, LlamaModels.RamBudget(SystemInfo.Ram().Total), xMoeKind.SelectedIndex == 1);

    /// <summary>Zeile „MoE im RAM“ nach Betriebsart: Art + Anzahl bei RAM + VRAM, sonst nur ein Hinweis.</summary>
    private void ShowExlMoe(ExlSettings x, Exl3Config? cfg)
    {
        bool moe = cfg?.IsMoe == true, hybrid = moe && x.Hybrid;
        xPlacement.Selected = hybrid ? 1 : 0;
        if (x.MoeLayers > 0) xMoeKind.SelectedIndex = 1;
        else if (x.MoeExperts > 0 || xMoeKind.SelectedIndex < 0) xMoeKind.SelectedIndex = 0;
        bool layers = xMoeKind.SelectedIndex == 1;
        xMoeKind.Visible = xMoeCount.Visible = hybrid;
        if (hybrid)
        {
            xMoeCount.Maximum = Math.Max(1, layers ? cfg!.MoeLayers : cfg!.Experts);
            xMoeCount.Value = Math.Clamp(layers ? x.MoeLayers : x.MoeExperts, 1, (int)xMoeCount.Maximum);
        }
        xMoeHint.Text = hybrid ? (layers ? Lang.T("models.of0Layers", cfg!.MoeLayers) : Lang.T("models.of0PerLayer", cfg!.Experts))
            : moe ? Lang.T("models.noneEverythingInVram")
            : Lang.T("models.notApplicableNotA");
        xMoeHint.ForeColor = hybrid ? ThemeColors.Dimmed : ThemeColors.Text;
        int left = hybrid ? xMoeHintRight : GField;
        xMoeHint.SetBounds(S(left), xMoeHint.Top, S(GInner + 14 - left), xMoeHint.Height);
    }

    /// <summary>EXL3-Modell bzw. -Ordner anzeigen (Teil von Display, läuft mit filling = true).</summary>
    private void DisplayExl(Item p)
    {
        edited = null;
        tune.Visible = false;
        activeForm = exlArea;
        ShowIdentity(1);
        bar.Visible = true;
        vramText.Top = S(190);
        save.Visible = discard.Visible = true;
        Exl3Config? cfg;
        long weights;
        string? origin = null;
        if (p is ModelItem mp)
        {
            xEdited = mp.X!.Copy();
            cfg = mp.XConfig;
            weights = mp.XWeights;
            origin = mp.Origin;
            title.Text = ModelBlock.WithoutPrefix(mp.Name);
            xId.Text = mp.Model.Id;
            subtitle.Text = $"{mp.Model.Id}  ·  Data\\Models\\exl3\\{mp.X.Folder}" + (weights > 0 ? $"  ·  {Gb(weights)}" : "");
            ShowRunning(mp);
            save.Text = Lang.T("images.save");
            measure.Visible = true;
            remove.Text = Lang.T("images.remove");
            changed = false;
        }
        else
        {
            var x = (ExlFolderItem)p;
            cfg = x.Config;
            weights = x.Weights;
            xEdited = ExLlama.Defaults(x.Folder, cfg, 32768);
            FitExl(xEdited, weights, cfg, allowRam: true);
            title.Text = ModelBlock.WithoutPrefix(xEdited.Name);
            xId.Text = Lang.T("models.assignedWhenAdding") + ConfigFile.FreeId(x.Folder, ConfigFile.ModelIds(File.ReadAllLines(Paths.SwapConfig))) + ")";
            subtitle.Text = Lang.T("models.dataModelsExl30", x.Folder, Gb(weights));
            runningText.Text = "";
            save.Text = Lang.T("models.add");
            measure.Visible = false;
            remove.Text = Lang.T("models.deleteFolder");
            changed = true;
        }
        ShowExlCapabilities(cfg, xEdited, origin);
        FillExlForm(xEdited, cfg);
        string folderPath = Path.Combine(Paths.Exl3Models, xEdited.Folder);
        FillParams(xEdited.Params, origin != null || File.Exists(Path.Combine(folderPath, "generation_config.json")));
        save.Enabled = changed;
        discard.Enabled = false;
        if (origin != null) _ = LoadHfRowAsync(origin, p);
        ApplyTab();
        ShowExlEstimate();
        ShowTests();
        CheckExlWarnings();
        LayoutSourceLine();
        ClearMarker(right);
    }

    private void FillExlForm(ExlSettings x, Exl3Config? cfg)
    {
        xName.Text = ModelBlock.WithoutPrefix(x.Name);
        xContext.Items.Clear();
        int max = cfg?.ContextTrained > 0 ? cfg.ContextTrained : int.MaxValue;
        foreach (int k in ContextSteps.Where(k => k * 1024 <= max)) xContext.Items.Add(k + "k");
        xContext.Text = x.Context % 1024 == 0 ? x.Context / 1024 + "k" : x.Context.ToString();
        xContextHint.Text = cfg?.ContextTrained > 0 ? Lang.T("models.upTo") + ContextShort(cfg.ContextTrained) : "";
        // Eigene Kombination (z. B. 8,4) als fünfter Eintrag – bleibt, solange er gewählt ist
        while (xCache.Items.Count > 4) xCache.Items.RemoveAt(4);
        int ci = Array.IndexOf(ExLlama.CacheModes, x.CacheMode);
        if (ci < 0)
        {
            (int k, int v) = ExLlama.CacheBits(x.CacheMode);
            xCache.Items.Add(Lang.T("models.cacheBitsOwn", k, v));
            xCache.SelectedIndex = 4;
        }
        else xCache.SelectedIndex = ci;
        xVision.SelectedIndex = x.Vision ? 1 : 0;
        ShowExlMoe(x, cfg);
        xVisionHint.Text = cfg == null ? "" : cfg.Vision ? Lang.T("models.theModelUnderstandsImages") : Lang.T("models.theModelDoesNot");
        xTtl.Value = Math.Clamp(x.Ttl / 60, 0, 10000);
        xMore.Text = string.Join(" ", x.More);
    }

    private void ExlFormChanged()
    {
        if (filling || xEdited == null) return;
        ExlSettings x = xEdited;
        x.Name = ModelBlock.WithPrefix("exllamav3", xName.Text);
        if (ReadContext(xContext.Text) is int k) x.Context = k;
        if (xCache.SelectedIndex is >= 0 and < 4) x.CacheMode = ExLlama.CacheModes[xCache.SelectedIndex];
        x.Vision = xVision.SelectedIndex == 1;
        x.Ttl = (int)xTtl.Value * 60;
        x.More = LlamaSettings.Words(xMore.Text);
        bool hybrid = xPlacement.Selected == 1;
        bool layers = xMoeKind.SelectedIndex == 1;
        x.MoeLayers = hybrid && layers ? (int)xMoeCount.Value : 0;
        x.MoeExperts = hybrid && !layers ? (int)xMoeCount.Value : 0;
        if (hybrid) xMoeHint.Text = layers ? Lang.T("models.of0Layers", (int)xMoeCount.Maximum) : Lang.T("models.of0PerLayer", (int)xMoeCount.Maximum);
        changed = true;
        save.Enabled = true;
        discard.Enabled = current is ModelItem;
        alias.Enabled = false;   // Alias kopiert den gespeicherten Stand
        var (cfg, _, origin) = CurrentExl;
        ShowExlCapabilities(cfg, x, origin);
        ShowExlEstimate();
        ShowTests();
        CheckExlWarnings();
    }

    private void ShowExlCapabilities(Exl3Config? cfg, ExlSettings x, string? origin)
    {
        capabilities.Controls.Clear();
        capabilities.Controls.Add(Chip("Text", ThemeColors.Text));
        if (x.Vision && cfg?.Vision != false) capabilities.Controls.Add(Chip(Lang.T("models.image2"), ThemeColors.Green, Lang.T("models.imageUnderstandingIsOn")));
        else if (cfg?.Vision == true) capabilities.Controls.Add(Chip(Lang.T("models.imageOff"), ThemeColors.Yellow, Lang.T("models.theModelUnderstandsImages2")));
        else capabilities.Controls.Add(Chip(Lang.T("models.noImage"), ThemeColors.Dimmed));
        capabilities.Controls.Add(cfg?.IsMoe == true
            ? Chip("EXL3", ThemeColors.Blue, Lang.T("models.exllamav3ViaTabbyapiMoe"))
            : Chip(Lang.T("models.exl3GpuOnly"), ThemeColors.Blue, Lang.T("models.exllamav3ViaTabbyapiRuns")));
        if (cfg?.IsMoe == true)
            capabilities.Controls.Add(Chip(Lang.T("models.moeExperts", cfg.ExpertsActive, cfg.Experts), ThemeColors.Yellow,
                                           Lang.T("models.mixtureOfExpertsMany")));
        if (cfg != null)
        {
            if (cfg.Bpw is double b) capabilities.Controls.Add(Chip($"{b:0.##} bpw", ThemeColors.Text, Lang.T("models.bitsPerWeightQuantization")));
            if (cfg.Architecture != null) capabilities.Controls.Add(Chip(cfg.Architecture, ThemeColors.Dimmed, Lang.T("models.architecture")));
            if (cfg.Layers > 0) capabilities.Controls.Add(Chip(Lang.T("models.layersCount", cfg.Layers), ThemeColors.Dimmed));
            if (cfg.AttentionLayers > 0 && cfg.AttentionLayers < cfg.Layers)
                capabilities.Controls.Add(Chip(Lang.T("models.0WithKvCache", cfg.AttentionLayers), ThemeColors.Dimmed, Lang.T("models.hybridModelOnlyThese")));
            if (cfg.ContextTrained > 0) capabilities.Controls.Add(Chip(Lang.T("models.maxContext", cfg.ContextTrained / 1024), ThemeColors.Dimmed, Lang.T("models.trainedContextLength")));
        }
        if (ExLlama.NgramBytes(x.FolderPath) is long ng and > 0)
            capabilities.Controls.Add(Chip(Lang.T("models.ngramDisk", Gb(ng)), ThemeColors.Dimmed,
                                           Lang.T("models.nGramTableExllamav3") +
                                           Lang.T("models.withTheStartParameter")));
        if (origin != null)
        {
            sourceLink.Text = "Hugging Face: " + origin;
            sourceLink.Tag = "https://huggingface.co/" + origin;
            sourceLink.Visible = true;
        }
    }

    private void ShowExlEstimate()
    {
        if (xEdited == null) return;
        ExlSettings x = xEdited;
        var (cfg, weights, _) = CurrentExl;
        long total = gpu is { VramTotalMb: > 0 } g ? (long)g.VramTotalMb << 20 : 0;
        var (measVram, measRam) = MeasuredNow();
        if (weights <= 0)
        {
            bar.Set(null, total, measVram, RamBytes(), RamFreeBytes(), measRam);
            vramText.Text = Lang.T("models.folderMissingOrWithout");
            fit.Visible = false;
            return;
        }
        Estimate s = ExLlama.Calculate(weights, cfg, x);
        bar.Set(s, total, measVram, RamBytes(), RamFreeBytes(), measRam);
        xPlacement.SetChecks(ExlCheck(x, weights, cfg));
        var t = new List<string>();
        (string rating, _) = Rating(s.Gpu);
        t.Add(Lang.T("models.graphicsCard0", Gb(s.Gpu)) + (rating.Length > 0 ? $" – {rating}" : ""));
        if (s.Ram > 64L << 20)
        {
            (double ramUsed, double ramTotal) = SystemInfo.Ram();
            t.Add(Lang.T("models.ram0Free1", Gb(s.Ram), ramTotal - ramUsed) + (s.Ram > LlamaModels.RamBudget(ramTotal) ? Lang.T("models.tooLittleRam2") : ""));
        }
        long budget = Budget;
        if (budget > 0 && cfg != null)
        {
            int maxK = ExLlama.MaxContext(weights, cfg, x.CacheMode, budget, x.MoeLayers, x.MoeExperts);
            t.Add(maxK == 0
                ? (cfg.IsMoe && !x.Hybrid ? Lang.T("models.doesNotFitInto2") : Lang.T("models.doesNotFitInto3"))
                : Lang.T("models.contextFitsUpTo", maxK / 1024) + (cfg.ContextTrained > 0 && maxK >= cfg.ContextTrained ? Lang.T("models.maximumOfTheModel") : ""));
        }
        if (cfg == null) t.Add(Lang.T("models.configJsonIsNot"));
        vramText.Text = string.Join("\n", t);
        fit.Visible = budget > 0 && cfg != null && s.Gpu > budget;
    }

    private void CheckExlWarnings()
    {
        if (xEdited == null) return;
        var (cfg, _, _) = CurrentExl;
        var w = new List<string>();
        Color color = ThemeColors.Yellow;
        if (current is ModelItem { FileMissing: true, X: ExlSettings mx })
        {
            w.Add(Lang.T("models.theModelFolderIs", mx.Folder));
            color = ThemeColors.Red;
        }
        if (!Setup.TabbyPresent())
            w.Add(Lang.T("models.exllamav3IsNotInstalled"));
        if (xEdited.Vision && cfg != null && !cfg.Vision)
            w.Add(Lang.T("models.imageUnderstandingIsOn2"));
        Warn(w.Count > 0 ? string.Join("\n", w) : null, color);
    }

    private void FitExl(ExlSettings e, long weights, Exl3Config? cfg, bool allowRam = false) =>
        ExLlama.Fit(e, weights, cfg, Budget, allowRam, LlamaModels.RamBudget(SystemInfo.Ram().Total));

    private void FitExl()
    {
        if (xEdited == null) return;
        var (cfg, weights, _) = CurrentExl;
        FitExl(xEdited, weights, cfg, allowRam: true);
        filling = true;
        try { FillExlForm(xEdited, cfg); } finally { filling = false; }
        ExlFormChanged();
        bool fits = Budget > 0 && ExLlama.Calculate(weights, cfg, xEdited).Gpu <= Budget;
        if (!fits) Status(Lang.T("models.doesNotFitEven"), ThemeColors.Red);
    }

    // ================================================================== Speichern, Entfernen, Ordner übernehmen

    private async Task SaveExlAsync()
    {
        if (xEdited == null || current == null) return;
        ExlSettings x = xEdited;
        if (ModelBlock.WithoutPrefix(x.Name).Length == 0) { Status(Lang.T("models.pleaseEnterAName"), ThemeColors.Red); return; }
        if (!ParamsValid()) return;
        if (ReadContext(xContext.Text) == null) { Status(Lang.T("models.pleaseEnterTheContext"), ThemeColors.Red); return; }
        save.Enabled = false;
        try
        {
            string id;
            ExLlama.EnsureMacro();
            if (current is ModelItem mp)
            {
                id = mp.Model.Id;
                ConfigFile.ReplaceBlock(id, x.ApplyBlock(mp.Block!), null);
            }
            else id = ExLlama.AddEntry(x, null);
            changed = false;
            Status(Lang.T("models.savedLlamaSwapRestarts"), ThemeColors.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            if (restarted) Status(Lang.T("models.savedLlamaSwapHas"), ThemeColors.Green);
            else Status(Lang.T("models.saved") + RestartDeferred, ThemeColors.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); save.Enabled = true; }
    }

    private async Task RemoveExlAsync()
    {
        if (current is ExlFolderItem f)
        {
            string path = Path.Combine(Paths.Exl3Models, f.Folder);
            if (MessageBox.Show(this, Lang.T("models.moveFolderDataModels", f.Folder, Gb(f.Weights + ExLlama.NgramBytes(path))), Text,
                                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            try { await Task.Run(() => ToRecycleBin(path)); }
            catch (Exception ex) { Status(ex.Message, ThemeColors.Red); return; }
            current = null;
            changed = false;
            await LoadListAsync();
            return;
        }
        if (current is not ModelItem { X: ExlSettings x } mp) return;
        ConfigFile.Model m = mp.Model;
        List<string>? aliases = AskAliases(mp);
        if (aliases == null) return;
        var ids = new List<string> { m.Id };
        ids.AddRange(aliases);
        // Den Ordner nur anbieten, wenn kein anderes Modell ihn nutzt
        bool shared = ConfigFile.Models().Where(o => !ids.Contains(o.Id) && o.Kind == "exllamav3")
            .Any(o => ConfigFile.Block(o.Id) is List<string> b && string.Equals(ExLlama.Folder(string.Join("\n", b)), x.Folder, StringComparison.OrdinalIgnoreCase));
        bool offer = Directory.Exists(x.FolderPath) && !shared;
        DialogResult response = offer
            ? MessageBox.Show(this,
                Lang.T("models.remove01From2", mp.Name, m.Id, x.Folder) +
                (mp.XWeights > 0 ? $" ({Gb(mp.XWeights)})" : "") + Lang.T("models.nNyesEntryAnd"),
                Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning)
            : MessageBox.Show(this, Lang.T("models.reallyRemove01", mp.Name, m.Id), Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK
                ? DialogResult.No : DialogResult.Cancel;
        if (response == DialogResult.Cancel) return;
        remove.Enabled = false;
        try
        {
            foreach (string id in ids.Where(loaded.Contains)) await swap.UnloadAsync(id);
            ConfigFile.Remove(ids);
            foreach (string id in ids) ModelTests.Forget(id);
            current = null;
            changed = false;
            Status(Lang.T("models.removedLlamaSwapRestarts"), ThemeColors.Yellow);
            // Ordner löschen: sofort neu starten (TabbyAPI ist danach beendet, der Ordner nicht mehr gesperrt)
            bool restarted = await RestartAsync(now: response == DialogResult.Yes);
            if (response == DialogResult.Yes) await Task.Run(() => ToRecycleBin(x.FolderPath));
            await LoadListAsync();
            Status(Lang.T("models.removedId", m.Id) + (response == DialogResult.Yes ? Lang.T("models.folderInTheRecycle") : ".") + (restarted ? "" : RestartDeferred), restarted ? ThemeColors.Green : ThemeColors.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); }
        finally { remove.Enabled = true; }
    }

    /// <summary>Ordner mit einem EXL3-Modell wählen und nach Data\Models\exl3 verschieben.</summary>
    private async Task ChooseExlFolderAsync()
    {
        using var d = new FolderBrowserDialog
        {
            Description = Lang.T("models.chooseAFolderWith2"),
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(Paths.Downloads) ? Paths.Downloads : Paths.Root,
        };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        string source = d.SelectedPath.TrimEnd('\\');
        string name = Path.GetFileName(source);
        string config = Path.Combine(source, "config.json");
        if (!File.Exists(config) || Directory.GetFiles(source, "*.safetensors", SearchOption.AllDirectories).Length == 0)
        {
            MessageBox.Show(this, Lang.T("models.theFolderContainsNo"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (!File.ReadAllText(config).Contains("exl3", StringComparison.OrdinalIgnoreCase)
            && MessageBox.Show(this, Lang.T("models.configJsonSaysNothing"), Text,
                               MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        if (!string.Equals(Path.GetDirectoryName(source), Paths.Exl3Models, StringComparison.OrdinalIgnoreCase))
        {
            string target = Path.Combine(Paths.Exl3Models, name);
            if (Directory.Exists(target)) { MessageBox.Show(this, Lang.T("models.dataModelsExl3Already", name), Text); return; }
            if (MessageBox.Show(this, Lang.T("models.move0ToData2", name), Text,
                                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            Directory.CreateDirectory(Paths.Exl3Models);
            Status(Lang.T("models.movingToDataModels2"), ThemeColors.Yellow);
            try { await Task.Run(() => Microsoft.VisualBasic.FileIO.FileSystem.MoveDirectory(source, target)); }
            catch (Exception ex) { Status(ex.Message, ThemeColors.Red); return; }
        }
        await LoadListAsync(selectedFile: name);
    }

    // ================================================================== Hugging Face (EXL3)

    /// <summary>Suche umstellen: GGUF (llama.cpp) oder EXL3 (exllamav3). Beim Wechsel wird die alte Suche geleert.</summary>
    private void PrepareHf(bool exl)
    {
        if (hfExl != exl || hfFlm || hfBasalt)
        {
            hfExl = exl;
            hfFlm = hfBasalt = false;
            hfCts?.Cancel();
            hfResults.Items.Clear();
            hfVariants.Items.Clear();
            hfChips.Controls.Clear();
            hfTitle.Text = hfInfo.Text = "";
            hfLink.Visible = false;
            hfModel = null;
            hfHeader = null;
            hfExlConfig = null;
            HfReport("", ThemeColors.Dimmed);
            FillHfContext(0);
        }
        hfHeading.Text = Lang.T("models.addFromHuggingFace");
        hfVariantsTitle.Text = Lang.T("models.variantQuantization");
        hfSort.Visible = hfSettingsLine.Visible = hfFilterLine.Visible = true;
        hfOnlyVideo.Visible = hfOnlyAudio.Visible = !exl;   // EXL3: keine Videos, kein Ton
        hfDescription.Text = exl
            ? Lang.T("models.onlyReposWithExl3")
            : Lang.T("models.onlyReposWithGguf");
        hfSearch.PlaceholderText = exl
            ? Lang.T("models.searchTermEG2")
            : Lang.T("models.searchTermEG3");
        hfVariantsHint.Text = exl
            ? Lang.T("models.moreBpwMoreExact")
            : Lang.T("models.smallerLessMemoryA");
        // „Läuft auf“: bei GGUF nur VRAM, RAM + VRAM oder nur CPU, bei EXL3 nur VRAM bzw. RAM + VRAM (nur MoE-Modelle)
        string[] places = exl ? new[] { Lang.T("models.vramOnly"), "RAM + VRAM" } : HfGgufPlaces;
        if (!hfPlacement.Items.Cast<object>().Select(o => o.ToString()).SequenceEqual(places))
        {
            hfPlacement.Items.Clear();
            hfPlacement.Items.AddRange(places);
            hfPlacement.SelectedIndex = 0;
        }
        ShowHfSettings();
        CheckHfButton();
    }

    /// <summary>Zeile unter den Varianten: Bildverständnis nur bei GGUF, „Läuft auf“ bei GGUF und bei EXL3-MoE-Modellen.</summary>
    private void ShowHfSettings()
    {
        bool place = !hfExl || hfExlConfig?.IsMoe == true;
        for (int i = 0; i < 4 && i < hfSettingsLine.Controls.Count; i++) hfSettingsLine.Controls[i].Visible = i < 2 ? !hfExl : place;
        if (hfExl && !place) hfPlacement.SelectedIndex = 0;
    }

    private bool HfExlMoe => hfExl && hfExlConfig?.IsMoe == true;

    private async Task ShowHfExlRepoAsync(HfModel selection)
    {
        hfCts?.Cancel();
        hfCts = new CancellationTokenSource();
        CancellationToken ct = hfCts.Token;
        hfModel = null;
        hfExlConfig = null;
        hfVariants.Items.Clear();
        hfChips.Controls.Clear();
        hfTitle.Text = selection.Id;
        hfInfo.Text = "";
        hfLink.Tag = "https://huggingface.co/" + selection.Id;
        hfLink.Text = Lang.T("models.openOnHuggingFace");
        hfLink.Visible = true;
        CheckHfButton();
        HfReport(Lang.T("models.loadingDetailsAndVariants"), ThemeColors.Yellow);
        try
        {
            Task<HfModel> infoT = HuggingFace.InfoAsync(selection.Id, ct);
            Task<List<Exl3Variant>> variantsT = ExLlama.VariantsAsync(selection.Id, ct);
            HfModel m;
            try { m = await infoT; } catch (Exception ex) when (ex is not OperationCanceledException) { m = selection; HfReport(ex.Message, ThemeColors.Red); }
            List<Exl3Variant> variants = await variantsT;
            if (ct.IsCancellationRequested) return;
            hfModel = m;
            hfCache[m.Id] = m;
            ShowHfExlChips(m, null);
            var info = new List<string>();
            if (m.Base != null) info.Add(Lang.T("models.baseModel") + m.Base);
            if (m.License != null) info.Add(Lang.T("images.license2") + m.License);
            if (m.MarkChanged is DateTime d) info.Add(Lang.T("models.updatedOn") + d.ToString("dd.MM.yyyy"));
            if (m.Downloads > 0) info.Add("↓ " + Lang.T("models.downloads30Days", HuggingFace.Number(m.Downloads)));
            if (m.Likes > 0) info.Add($"♥ {HuggingFace.Number(m.Likes)}");
            if (m.Locked) info.Add(Lang.T("models.accessOnlyAfterLogin"));
            hfInfo.Text = string.Join("   ·   ", info);

            foreach (Exl3Variant v in variants) hfVariants.Items.Add(v);
            if (variants.Count == 0) { HfReport(Lang.T("models.noExl3VariantsIn"), ThemeColors.Red); return; }
            Exl3Variant sample = variants.FirstOrDefault(v => v.Bpw is >= 3.9 and <= 4.3) ?? variants[variants.Count / 2];
            hfVariants.SelectedItem = sample;

            HfReport(Lang.T("models.readingConfigJsonFor"), ThemeColors.Yellow);
            hfExlConfig = await ExLlama.ConfigAsync(m.Id, sample, ct);
            if (ct.IsCancellationRequested) return;
            ShowHfExlChips(m, hfExlConfig);
            FillHfContext(hfExlConfig?.ContextTrained ?? 0);
            ShowHfSettings();
            hfVariants.Invalidate();
            // Vorauswahl: größte Variante, die bei gewähltem Kontext ganz in die Grafikkarte passt; sonst (MoE) die größte für RAM + VRAM
            if (Budget > 0 && hfExlConfig != null)
            {
                Exl3Variant? top = variants.Where(v => HfExlEstimate(v)?.Gpu <= Budget * 0.92).OrderByDescending(v => v.Weights).FirstOrDefault();
                if (top != null) { hfVariants.SelectedItem = top; hfPlacement.SelectedIndex = 0; }
                else if (HfExlMoe && variants.Where(v => HfExlHybrid(v)?.Fit == Fitness.Good).OrderByDescending(v => v.Weights).FirstOrDefault() is Exl3Variant h)
                {
                    hfVariants.SelectedItem = h;
                    hfPlacement.SelectedIndex = 1;
                }
            }
            HfReport(hfExlConfig == null ? Lang.T("models.chooseAVariantConfig")
                : HfExlMoe ? Lang.T("models.chooseAVariantRight2")
                : Lang.T("models.chooseAVariantOn"), ThemeColors.Dimmed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HfReport(ex.Message, ThemeColors.Red); }
        CheckHfButton();
    }

    /// <summary>Kontext-Auswahl unter der Variantenliste: Stufen bis zum trainierten Kontext (0 = unbekannt).</summary>
    private void FillHfContext(int trained)
    {
        string? old = hfContext.SelectedItem as string;
        hfContext.Items.Clear();
        foreach (int k in ContextSteps.Where(k => k <= 256 && (trained <= 0 || k * 1024 <= trained))) hfContext.Items.Add(k + "k");
        if (hfContext.Items.Count == 0) hfContext.Items.Add("4k");
        hfContext.SelectedItem = old != null && hfContext.Items.Contains(old) ? old : hfContext.Items.Contains("32k") ? "32k" : hfContext.Items[^1];
    }

    private void ShowHfExlChips(HfModel m, Exl3Config? cfg)
    {
        hfChips.Controls.Clear();
        hfChips.Controls.Add(Chip("Text", ThemeColors.Text));
        hfChips.Controls.Add(cfg?.Vision == true || (cfg == null && m.Image) ? Chip(Lang.T("models.image2"), ThemeColors.Green, Lang.T("models.hasAnImageEncoder")) : Chip(Lang.T("models.noImage"), ThemeColors.Dimmed));
        if (m.Tools) hfChips.Controls.Add(Chip(Lang.T("models.tools"), ThemeColors.Blue));
        if (m.Thinking) hfChips.Controls.Add(Chip(Lang.T("models.thinking"), ThemeColors.Blue));
        if (cfg?.Architecture != null) hfChips.Controls.Add(Chip(cfg.Architecture, ThemeColors.Dimmed));
        if (cfg?.IsMoe == true) hfChips.Controls.Add(Chip(Lang.T("models.moeExperts", cfg.ExpertsActive, cfg.Experts), ThemeColors.Yellow,
                                                           Lang.T("models.mixtureOfExpertsExperts")));
        if (cfg?.Layers > 0) hfChips.Controls.Add(Chip(Lang.T("models.layersCount", cfg.Layers), ThemeColors.Dimmed));
        if (hfVariants.Items.OfType<Exl3Variant>().Select(v => v.Ngram).FirstOrDefault(n => n > 0) is long ng and > 0)
            hfChips.Controls.Add(Chip(Lang.T("models.ngramDisk", Gb(ng)), ThemeColors.Dimmed,
                                      Lang.T("models.nGramTableDownloaded") +
                                      Lang.T("models.theSizeOnThe")));
        if (cfg?.ContextTrained > 0) hfChips.Controls.Add(Chip(Lang.T("models.maxContext", cfg.ContextTrained / 1024), ThemeColors.Dimmed));
    }

    private Estimate? HfExlEstimate(Exl3Variant v)
    {
        if (hfExlConfig == null) return null;
        int ctx = Math.Min(HfContextValue, hfExlConfig.ContextTrained > 0 ? hfExlConfig.ContextTrained : int.MaxValue);
        return ExLlama.Calculate(v.Weights, hfExlConfig, ctx, "8,8");
    }

    /// <summary>RAM + VRAM für eine Variante: kleinste passende Auslagerung (Experten je Schicht); null ohne MoE oder config.json.</summary>
    private ExlModeCheck? HfExlHybrid(Exl3Variant v)
    {
        if (!HfExlMoe || hfExlConfig == null) return null;
        int ctx = Math.Min(HfContextValue, hfExlConfig.ContextTrained > 0 ? hfExlConfig.ContextTrained : int.MaxValue);
        var e = new ExlSettings { Context = ctx, CacheMode = "8,8" };
        Exl3Config cfg = hfExlConfig with { Bpw = v.Bpw ?? hfExlConfig.Bpw };   // config.json stammt von einer Beispiel-Variante
        return ExLlama.Check(e, v.Weights, cfg, Budget, LlamaModels.RamBudget(SystemInfo.Ram().Total), false)[1];
    }

    private void DrawHfExlVariant(DrawItemEventArgs e, Exl3Variant v)
    {
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Skin.FillItem(g, r, this, selected, ThemeColors.Surface);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
        bool exists = hfModel != null && File.Exists(Path.Combine(Paths.Exl3Models, ExLlama.FolderName(hfModel.Id, v), "config.json"));
        // MoE: zwei Spalten – nur VRAM und RAM + VRAM
        bool moe = HfExlMoe;
        int cols = moe ? S(460) : S(210);
        TextRenderer.DrawText(g, v.Label + (exists ? Lang.T("models.alreadyLoaded") : ""), Font, new Rectangle(r.X + S(10), r.Y, r.Width - cols - S(150), r.Height), ThemeColors.Text, tf);
        TextRenderer.DrawText(g, Gb(v.Size), Font, new Rectangle(r.Right - cols - S(140), r.Y, S(130), r.Height), ThemeColors.Dimmed, tf | TextFormatFlags.Right);
        string text;
        Color color;
        if (HfExlEstimate(v) is Estimate s)
        {
            (string rating, Color f) = Rating(s.Gpu);
            text = (moe ? "VRAM " : "") + $"≈ {Gb(s.Gpu)}" + (rating.Length > 0 ? $"  {(rating == Lang.T("fit.good") ? "✓" : rating == Lang.T("fit.tight") ? "~" : "✗")} {rating}" : "");
            color = f;
        }
        else { text = hfModel == null ? "…" : ""; color = ThemeColors.Dimmed; }
        TextRenderer.DrawText(g, text, Font, new Rectangle(r.Right - cols, r.Y, S(200), r.Height), color, tf | TextFormatFlags.Right);
        if (moe && HfExlHybrid(v) is ExlModeCheck h)
        {
            string ht = h.Fit switch
            {
                Fitness.NotNeeded => Lang.T("models.ramVramNotNeeded"),
                Fitness.Good => $"{Gb(h.Use.Gpu)} + {Gb(h.Use.Ram)} RAM  ✓",
                _ => $"RAM + VRAM  ✗ {h.Text}",
            };
            TextRenderer.DrawText(g, ht, Font, new Rectangle(r.Right - S(250), r.Y, S(240), r.Height), PlacementSwitch.ColorOf(h.Fit), tf | TextFormatFlags.Right);
        }
    }

    /// <summary>Gewählte EXL3-Variante: Aufteilung der Schätzung in der Statuszeile.</summary>
    private void HfExlVariantChanged()
    {
        if (!hfExl || download != null || hfVariants.SelectedItem is not Exl3Variant v || HfExlEstimate(v) is not Estimate s) return;
        if (HfExlMoe && hfPlacement.SelectedIndex == 1 && HfExlHybrid(v) is { } h)
        {
            string count = h.Ideal.MoeExperts > 0 ? Lang.T("models.0Of1Experts", h.Ideal.MoeExperts, hfExlConfig!.Experts) : "";
            HfReport($"{v.Label}, RAM + VRAM: VRAM ≈ {Gb(h.Use.Gpu)} + RAM ≈ {Gb(h.Use.Ram)}" + (count.Length > 0 ? $" ({count})" : $" – {h.Text}"),
                     h.Fit == Fitness.Bad ? ThemeColors.Red : ThemeColors.Dimmed);
            return;
        }
        HfReport(Lang.T("models.vramBreakdown", v.Label, Gb(s.Weights), Gb(s.Context), Gb(s.Buffer), Gb(s.Gpu)), ThemeColors.Dimmed);
    }

    private async Task HfExlDownloadAsync()
    {
        if (hfModel == null || hfVariants.SelectedItem is not Exl3Variant v) return;
        string repo = hfModel.Id;
        string folder = ExLlama.FolderName(repo, v);
        if (ExLlama.Used().Contains(folder)
            && MessageBox.Show(this, Lang.T("models.0IsAlreadyAdded2", folder),
                               Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        int ctx = Math.Min(HfContextValue, hfExlConfig?.ContextTrained > 0 ? hfExlConfig.ContextTrained : int.MaxValue);

        download = new CancellationTokenSource();
        hfLoad.Enabled = false;
        hfCancel.Text = Lang.T("models.cancelDownload");
        hfProgress.Visible = true;
        hfProgress.Maximum = 1000;
        hfProgress.Value = 0;
        var progress = new Progress<(string Text, double Share)>(x =>
        {
            HfReport(x.Text, ThemeColors.Yellow);
            if (x.Share >= 0) hfProgress.Value = Math.Clamp((int)(x.Share * 1000), 0, 1000);
        });
        try
        {
            await ExLlama.LoadAsync(repo, v, folder, progress, download.Token);
            string path = Path.Combine(Paths.Exl3Models, folder);
            Exl3Config? cfg = ExLlama.ReadConfig(path) ?? hfExlConfig;
            ExlSettings e = ExLlama.Defaults(folder, cfg, ctx);
            int before = e.Context;
            // „RAM + VRAM“ gewählt (MoE): kleinste passende Auslagerung statt kleinerem Kontext
            FitExl(e, ExLlama.WeightBytes(path), cfg, allowRam: cfg?.IsMoe == true && hfPlacement.SelectedIndex == 1);
            string id = ExLlama.AddEntry(e, repo);
            download.Dispose();
            download = null;
            HfReport(Lang.T("models.added"), ThemeColors.Yellow);
            hfProgress.Visible = false;
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            Status(Lang.T("models.0IsAdded", id) + (e.Hybrid ? Lang.T("models.expertsPartlyInRam") : e.Context < before || e.CacheMode != "8,8" ? Lang.T("models.contextAndKvCache") : ".") +
                   (!Setup.TabbyPresent() ? Lang.T("models.exllamav3IsNotInstalled2") : restarted ? Lang.T("models.adjustTheSettingsHere") : RestartDeferred),
                   restarted ? ThemeColors.Green : ThemeColors.Yellow);
        }
        catch (OperationCanceledException) { HfReport(Lang.T("models.cancelledPartlyDownloadedFiles2", folder), ThemeColors.Red); }
        catch (Exception ex) { HfReport(ex.Message, ThemeColors.Red); }
        finally
        {
            download?.Dispose();
            download = null;
            hfCancel.Text = Lang.T("models.cancel");
            if (!IsDisposed) { hfProgress.Visible = false; CheckHfButton(); }
        }
    }
}
