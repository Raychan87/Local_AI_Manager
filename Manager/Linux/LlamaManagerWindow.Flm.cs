using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>
/// Modellfenster, Teil 6: FastFlowLM (NPU von AMD Ryzen AI, Backend oga-hipep auf der Radeon-GPU). Links die Einträge aus
/// config.yaml (Gruppe npu bzw. gpu) und geladene,
/// noch nicht eingetragene Modelle; rechts Name, Bild, Entladen nach, Kontext und die Angaben aus dem Katalog. „+ Modell laden …“
/// zeigt den Katalog von FastFlowLM (Familie → Größe), lädt per „flm pull“ und trägt das Modell ein. Läuft wie alle Modelle über
/// llama-swap und dessen API.
/// </summary>
internal sealed partial class LlamaManagerWindow
{
    /// <summary>In FastFlowLM geladenes Modell ohne Eintrag in config.yaml.</summary>
    private sealed class FlmTagItem : Item { public string Tag = ""; public FlmModel? Info; }

    /// <summary>Eine Modellfamilie im Katalog (Liste oben auf der Seite „Modell laden“).</summary>
    private sealed class FlmFamily { public string Name = ""; public List<FlmModel> Models = new(); }

    /// <summary>Tag des gewählten FastFlowLM-Modells (Eintrag oder geladenes Modell), sonst null.</summary>
    private string? CurrentFlmTag => current switch { ModelItem m => m.FlmTag, FlmTagItem t => t.Tag, _ => null };
    private static readonly int[] FlmContextSteps = { 2, 4, 8, 16, 32, 64, 128, 256 };
    /// <summary>Stufen der Kontext-Auswahl (in k), je nach Engine: FastFlowLM bzw. Basalt.</summary>
    private int[] contextSteps = FlmContextSteps;

    private bool hfFlm;
    private TextBlock hfHeading = null!, hfVariantsTitle = null!;
    private ComboBox fContext = null!;
    private TextBlock fContextHint = null!;
    /// <summary>Kontext im Formular; null = Standard des Modells.</summary>
    private int? flmContext;
    private readonly List<Control> flmRows = new();

    /// <summary>Tray „NPU-Modelle …“ bei offenem Fenster: zum Reiter FastFlowLM wechseln.</summary>
    public Task ShowNpuAsync() => tabs.Any(t => t.Tag is Engine.Flm) ? SwitchEngineAsync(Engine.Flm) : Task.CompletedTask;

    private bool IsFlmCurrent => current is FlmTagItem || current is ModelItem { IsFlm: true };

    // ================================================================== Formular

    /// <summary>Zusätzliche Zeile im Strata-Formular: Kontext (--ctx-len). Nur bei FastFlowLM sichtbar.</summary>
    private void BuildFlmRows(Canvas f)
    {
        string ctxTip = Lang.T("models.howMuchTextThe2") +
                              Lang.T("models.moreContextNeedsMore");
        flmRows.Add(Caption(f, Lang.T("models.context"), 14, 14 + GRowH, ctxTip));
        fContext = At(f, Dropdown(0, ContextItems(FlmContextSteps)), GField, 14 + GRowH);
        FitWidth(fContext, 140);
        Tip(fContext, ctxTip);
        flmRows.Add(fContext);
        fContextHint = Hint(f, "", GCol2Label, 14 + GRowH, GInner + 14 - GCol2Label);
        flmRows.Add(fContextHint);
        foreach (Control c in flmRows) c.IsVisible = false;
        fContext.SelectionChanged += (_, _) =>
        {
            if (filling || sEdited == null) return;
            int? value = fContext.SelectedIndex <= 0 ? null : contextSteps[fContext.SelectedIndex - 1] * 1024;
            if (IsBasaltCurrent) basaltContext = value; else flmContext = value;
            StrataFormChanged();
            ShowTests();
        };
    }

    private static string[] ContextItems(int[] steps) =>
        new[] { Lang.T("models.default") }.Concat(steps.Select(k => k >= 1024 ? k / 1024 + "M" : k + "k")).ToArray();

    /// <summary>Kontext-Auswahl neu füllen (Stufen in k; max &gt; 0 = nur Stufen bis zu diesem Kontext in Token).</summary>
    private void FillContextChoices(int[] steps, int max)
    {
        contextSteps = max > 0 ? steps.Where(k => k * 1024 <= max).ToArray() : steps;
        fContext.Items.Clear();
        foreach (string item in ContextItems(contextSteps)) fContext.Items.Add(item);
        fContext.SelectedIndex = 0;
    }

    /// <summary>Vor jeder Anzeige: FastFlowLM-Zeilen aus, Strata-Angaben an ihren Platz.</summary>
    private void ResetFlmRows()
    {
        foreach (Control c in flmRows) c.IsVisible = false;
        Canvas.SetTop(infoSection, 62);
        Canvas.SetTop(infoTable, 92);
        infoSection.Text = Lang.T("models.strataPreset");
        vramText.Height = 60;
        flmContext = null;
        basaltContext = null;
    }

    private void DisplayFlm(Item p)
    {
        edited = null;
        string tag;
        FlmModel? info;
        List<string>? block = null;
        if (p is ModelItem m)
        {
            tag = m.FlmTag ?? "?";
            info = m.F;
            block = m.Block ?? ConfigFile.Block(m.Model.Id);
            title.Text = ModelBlock.WithoutPrefix(m.Name);
            subtitle.Text = $"{m.Model.Id}  ·  FastFlowLM  ·  {tag}" + (m.Group != null ? Lang.T("models.group", m.Group) : "");
            ShowRunning(m);
            infoId.Text = m.Model.Id;
            save.Content = Lang.T("images.save");
            remove.Content = Lang.T("images.remove");
            measure.IsVisible = true;
        }
        else
        {
            var t = (FlmTagItem)p;
            tag = t.Tag;
            info = t.Info;
            title.Text = tag;
            subtitle.Text = Lang.T("models.0LoadedInFastflowlm", tag);
            runningText.Text = "";
            infoId.Text = Lang.T("models.assignedWhenAdding") + ConfigFile.FreeId(Flm.SuggestId(tag), ConfigFile.ModelIds(File.ReadAllLines(Paths.SwapConfig))) + ")";
            save.Content = Lang.T("models.add");
            remove.Content = Lang.T("models.deleteModel");
            measure.IsVisible = false;
            alias.IsVisible = false;
        }

        // Fähigkeiten aus dem Katalog
        AddChip(Flm.IsGpu(tag)
            ? Chip("GPU", K.Blue, Lang.T("models.runsOnTheRadeon"))
            : Chip("NPU", K.Blue, Lang.T("models.runsOnTheNpu")));
        AddChip(Chip("Text", K.Text));
        AddChip(info?.Vision == true ? Chip(Lang.T("models.image2"), K.Green, Lang.T("models.anImageModelAccording")) : Chip(Lang.T("models.noImage"), K.Dimmed));
        if (info?.Tools == true) AddChip(Chip(Lang.T("models.tools"), K.Blue, Lang.T("models.supportsToolCalls")));
        if (info?.Think == true) AddChip(Chip(Lang.T("models.thinking"), K.Blue, Lang.T("models.hasAThinkingReasoning")));
        if (info?.Parameters is string ps) AddChip(Chip(ps + Lang.T("models.parametersSuffix"), K.Text));
        if (info?.Quant is string q) AddChip(Chip(q, K.Text, Lang.T("models.quantization")));
        if (info?.Context > 0) AddChip(Chip(Lang.T("models.contextK", info.Context / 1024), K.Dimmed, Lang.T("models.defaultContextOfThe")));
        if (info?.Url is string url)
        {
            sourceLink.Content = NoKeys("Hugging Face: " + url.Replace("https://huggingface.co/", ""));
            sourceLink.Tag = url;
            sourceLink.IsVisible = true;
        }
        bool missing = p is ModelItem { FileMissing: true };
        Warn(missing
            ? Lang.T("models.theModel0Is", tag)
            : (Flm.IsGpu(tag)
                ? Lang.T("models.runsOnTheGpu")
                : Lang.T("models.runsOnTheNpu2"))
              + Lang.T("models.removingAlsoDeletesThe2"),
            missing ? K.Red : K.Dimmed);

        // Formular: Name, Bild, Entladen nach (wie Strata), dazu Kontext
        activeForm = infoArea;
        ShowIdentity(2);
        sName.IsReadOnly = false;
        otherText.IsVisible = false;
        foreach (Control c in strataRows) c.IsVisible = true;
        foreach (Control c in flmRows) c.IsVisible = true;
        Canvas.SetTop(infoSection, 62 + GRowH);
        Canvas.SetTop(infoTable, 92 + GRowH);
        sEdited = block != null
            ? new StrataEdit { Name = ModelBlock.ReadName(block), Ttl = ModelBlock.ReadTtl(block), Vision = ModelBlock.ReadVision(block), Params = ModelBlock.ReadParams(block) }
            : new StrataEdit { Name = ModelBlock.WithPrefix(Flm.PrefixKind(tag), tag), Ttl = 900, Vision = info?.Vision == true };
        sName.Text = ModelBlock.WithoutPrefix(sEdited.Name);
        sTtl.Value = Math.Clamp(sEdited.Ttl / 60, 0, 10000);
        sVision.SelectedIndex = sEdited.Vision ? 1 : 0;
        flmContext = block != null ? Flm.ReadContext(block) : null;
        FillContextChoices(FlmContextSteps, 0);
        int ci = flmContext is int k ? Array.IndexOf(FlmContextSteps, k / 1024) + 1 : 0;
        fContext.SelectedIndex = ci > 0 ? ci : 0;
        if (flmContext != null && ci <= 0) { fContext.SelectedIndex = 0; flmContext = null; }
        fContextHint.Text = info?.Context > 0 ? Lang.T("models.default0K", info.Context / 1024) : "";
        FillParams(sEdited.Params, Flm.FolderOf(tag) != null || Flm.RepoOf(tag) != null);
        ShowFlmInfo(tag, info);

        save.IsVisible = discard.IsVisible = true;
        tune.IsVisible = false;
        changed = p is FlmTagItem;
        save.IsEnabled = changed;
        discard.IsEnabled = false;
        ApplyTab();
        ShowFlmEstimate();
        ShowTests();
        LayoutSourceLine();
    }

    private void ShowFlmInfo(string tag, FlmModel? f)
    {
        infoTable.Children.Clear();
        infoTable.RowDefinitions.Clear();
        infoSection.Text = Lang.T("models.fastflowlmModel");
        infoSection.IsVisible = infoTable.IsVisible = true;
        InfoRow(Lang.T("images.model"), tag);
        if (f == null)
        {
            InfoRow(Lang.T("models.details"), Flm.Catalog == null ? Lang.T("models.beingReadReadAgain") : Lang.T("models.notInTheFastflowlm"));
            return;
        }
        if (f.Name != null) InfoRow(Lang.T("models.repo"), f.Name);
        InfoRow(Lang.T("models.family"), f.Family);
        if (f.Parameters != null) InfoRow(Lang.T("models.parameters"), f.Parameters);
        if (f.Quant != null) InfoRow(Lang.T("models.quantization"), f.Quant);
        if (f.Context > 0) InfoRow(Lang.T("models.contextDefault"), $"{f.Context:N0} ({f.Context / 1024}k)");
        if (f.Bytes > 0) InfoRow(Lang.T("models.download"), Gb(f.Bytes));
        if (f.Footprint > 0) InfoRow(Lang.T("models.ram"), $"≈ {f.Footprint:0.0} GB");
        if (f.Labels.Count > 0) InfoRow(Lang.T("models.capabilities"), string.Join(", ", f.Labels.Select(LabelText)));
        if (f.Base != null) InfoRow(Lang.T("models.needs"), f.Base);
        InfoRow(Lang.T("models.loaded"), f.Installed ? Lang.T("models.yes") + Flm.ModelFolder + ")" : Lang.T("models.no"));
    }

    private static string LabelText(string l) => l.ToLowerInvariant() switch
    {
        "vision" => Lang.T("models.image"),
        "reasoning" => Lang.T("models.thinking"),
        "tool-calling" => Lang.T("models.tools"),
        "translation" => Lang.T("models.translate"),
        "single-turn" => Lang.T("models.onlyOneQuestionPer"),
        "audio" or "asr" => Lang.T("models.language"),
        "embedding" or "embeddings" => Lang.T("models.embeddings"),
        "speculative" or "mtp" => Lang.T("models.fasterSpeculative"),
        _ => l,
    };

    /// <summary>
    /// Passt das Modell in diesen PC? Die NPU nutzt den Arbeitsspeicher: Bedarf laut FastFlowLM gegen den jetzt freien bzw.
    /// den gesamten RAM (4 GB bleiben für das System). Ergebnis: kurzer Text, Farbe, Erklärung.
    /// </summary>
    private static (string Short, string Color, string Text) FlmFit(FlmModel v)
    {
        if (v.Footprint <= 0) return ("", K.Dimmed, Lang.T("models.needUnknown"));
        (double used, double total) = SystemInfo.Ram();
        double free = total - used, usable = total - 4;
        if (v.Footprint <= free - 2) return ("✓ " + Lang.T("fit.good"), K.Green, Lang.T("models.fitsNeeds00", v.Footprint, free, total));
        if (v.Footprint <= free) return ("~ " + Lang.T("fit.tight"), K.Yellow, Lang.T("models.tightNeeds00", v.Footprint, free));
        if (v.Footprint <= usable) return (Lang.T("models.ramUsed"), K.Yellow, Lang.T("models.fitsIntoThePc", total, free));
        return (Lang.T("models.tooLarge2"), K.Red, Lang.T("models.tooLargeNeeds0", v.Footprint, total));
    }

    /// <summary>Speicherbedarf: kein Balken (die NPU nutzt den Arbeitsspeicher), Angabe aus dem Katalog und gemessener RAM.</summary>
    private void ShowFlmEstimate()
    {
        bar.IsVisible = fit.IsVisible = false;
        Canvas.SetTop(vramText, 44);
        vramText.Height = 200;
        FlmModel? f = current switch { ModelItem m => m.F, FlmTagItem t => t.Info, _ => null };
        string text = Flm.IsGpu(CurrentFlmTag)
            ? Lang.T("models.runsOnTheGpu2")
            : Lang.T("models.runsOnTheNpu3");
        if (f?.Footprint > 0) text += Lang.T("models.nNneedAccordingTo", f.Footprint);
        if (MeasuredNow() is { Ram: long ram } && ram > 0) text += Lang.T("models.nmeasuredTest00", ram / 1073741824.0);
        (double used, double total) = SystemInfo.Ram();
        text += Lang.T("models.nNramNow0", used, total);
        vramText.Text = text;
    }

    /// <summary>Block mit dem Kontext aus dem Formular (für Test-Schlüssel und Test).</summary>
    private List<string>? FlmBlockNow()
    {
        if (current is not ModelItem { IsFlm: true } mp || mp.Block == null) return null;
        var b = new List<string>(mp.Block);
        if (sEdited != null) Flm.SetContext(b, flmContext);
        return b;
    }

    // ================================================================== Speichern, entfernen

    private async Task SaveFlmAsync()
    {
        if (sEdited == null || current == null) return;
        if (ModelBlock.WithoutPrefix(sEdited.Name).Length == 0) { Status(Lang.T("models.pleaseEnterAName"), K.Red); return; }
        if (!ParamsValid()) return;
        save.IsEnabled = false;
        try
        {
            string id;
            if (current is ModelItem mp)
            {
                id = mp.Model.Id;
                List<string> b = ConfigFile.Block(id) ?? throw new Exception(Lang.T("core.model0IsNot", id));
                ModelBlock.SetCommon(b, sEdited.Name, sEdited.Ttl, sEdited.Vision);
                ModelBlock.SetParams(b, sEdited.Params);
                Flm.SetContext(b, flmContext);
                ConfigFile.ReplaceBlock(id, b, null);
            }
            else
            {
                var t = (FlmTagItem)current;
                id = Flm.AddEntry(t.Tag, sEdited.Name, sEdited.Ttl, sEdited.Vision, flmContext);
                if (sEdited.Params.Count > 0 && ConfigFile.Block(id) is List<string> nb)
                {
                    ModelBlock.SetParams(nb, sEdited.Params);
                    ConfigFile.ReplaceBlock(id, nb, null);
                }
            }
            changed = false;
            Status(Lang.T("models.savedLlamaSwapRestarts"), K.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            if (restarted) Status(Lang.T("models.savedLlamaSwapHas2") + Flm.Device(CurrentFlmTag) + ".", K.Green);
            else Status(Lang.T("models.saved") + RestartDeferred, K.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, K.Red); save.IsEnabled = true; }
    }

    private async Task RemoveFlmAsync()
    {
        if (current is FlmTagItem t)
        {
            if (!await YesNo(Lang.T("models.theModel0", t.Tag) + (t.Info?.Bytes > 0 ? $" ({Gb(t.Info.Bytes)})" : "") + Lang.T("models.deleteInFastflowlmFlm"), HintKind.Warning)) return;
            remove.IsEnabled = false;
            try
            {
                Status(Lang.T("models.deleting0", t.Tag), K.Yellow);
                await Flm.RemoveModelAsync(t.Tag);
                current = null;
                changed = false;
                await LoadListAsync();
                Status(Lang.T("models.0Deleted", t.Tag), K.Green);
            }
            catch (Exception ex) { Status(ex.Message, K.Red); }
            finally { remove.IsEnabled = true; }
            return;
        }
        if (current is not ModelItem mp) return;
        ConfigFile.Model m = mp.Model;
        List<string>? aliases = await AskAliasesAsync(mp);
        if (aliases == null) return;
        var ids = new List<string> { m.Id };
        ids.AddRange(aliases);
        string? tag = mp.FlmTag;
        // Modell in FastFlowLM nur löschen, wenn es geladen ist und kein verbleibender Eintrag es nutzt.
        // Sonst trüge der Manager es beim nächsten Start wieder ein.
        bool deleteModel = tag != null && Flm.Installed?.Contains(tag, StringComparer.OrdinalIgnoreCase) == true
            && !ConfigFile.Models().Any(o => !ids.Contains(o.Id) && o.Kind == "FastFlowLM" && ConfigFile.Block(o.Id) is { } ob
                                             && string.Equals(Flm.TagOf(string.Join("\n", ob)), tag, StringComparison.OrdinalIgnoreCase));
        if (!await YesNo(Lang.T("models.reallyRemove01", mp.Name, m.Id) +
                (deleteModel ? Lang.T("models.nNtheModel0", tag) + (mp.F?.Bytes > 0 ? Lang.T("models.freeSize", Gb(mp.F.Bytes)) : "") +
                               Lang.T("models.otherwiseTheManagerWould") : ""), HintKind.Warning)) return;
        remove.IsEnabled = false;
        try
        {
            foreach (string id in ids.Where(loaded.Contains)) await swap.UnloadAsync(id);
            ConfigFile.Remove(ids);
            foreach (string id in ids) ModelTests.Forget(id);
            current = null;
            changed = false;
            Status(Lang.T("models.removedLlamaSwapRestarts"), K.Yellow);
            // Modell löschen: sofort neu starten (beendet auch „flm serve“)
            bool restarted = await RestartAsync(now: deleteModel);
            if (deleteModel)
            {
                Status(Lang.T("models.deleting0InFastflowlm", tag), K.Yellow);
                await Flm.RemoveModelAsync(tag!);
            }
            await LoadListAsync();
            Status(Lang.T("models.removedId", m.Id) + (aliases.Count > 0 ? Lang.T("models.with0AliasEs", aliases.Count) : "") + (deleteModel ? Lang.T("models.model0Deleted", tag) : ".") + (restarted ? "" : RestartDeferred),
                   restarted ? K.Green : K.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, K.Red); await LoadListAsync(); }
        finally { remove.IsEnabled = true; }
    }

    private async Task ReloadFlmAsync()
    {
        leftB.IsEnabled = false;
        try
        {
            Flm.Forget();
            if (Flm.Present()) await Flm.ReadCatalogAsync();
            if (hfFlm && hf.IsVisible) FillFlmFamilies((hfSearch.Text ?? "").Trim());
            else await LoadListAsync();
        }
        catch (Exception ex) { Status("FastFlowLM: " + ex.Message, K.Red); }
        finally { if (!closed) leftB.IsEnabled = true; }
    }

    // ================================================================== Seite „Modell laden“ (Katalog)

    /// <summary>Seite „Von Hugging Face“ als Katalog von FastFlowLM: oben die Familien, darunter die Größen.</summary>
    private void PrepareFlm()
    {
        if (!hfFlm)
        {
            hfFlm = true;
            hfExl = hfBasalt = false;
            hfCts?.Cancel();
            hfResults.Items.Clear();
            ResetScroll(hfResults);
            hfVariants.Items.Clear();
            ClearHfChips();
            hfTitle.Text = hfInfo.Text = "";
            hfLink.IsVisible = false;
            hfModel = null;
            hfHeader = null;
            hfExlConfig = null;
            HfReport("", K.Dimmed);
            hfSearch.Text = "";
        }
        hfHeading.Text = Lang.T("models.loadFastflowlmModels");
        hfDescription.Text = Lang.T("models.modelsFromTheFastflowlm") +
                             Lang.T("models.theyComeFromHugging") + Flm.ModelFolder + ").";
        hfSearch.PlaceholderText = Lang.T("models.filterEGQwen");
        hfSort.IsVisible = hfFilterLine.IsVisible = false;
        hfSettingsLine.IsVisible = false;
        hfVariantsTitle.Text = Lang.T("models.size");
        hfVariantsHint.Text = Lang.T("models.largerSmarterButSlower");
        if (Flm.Catalog != null && hfResults.Items.Count == 0) FillFlmFamilies((hfSearch.Text ?? "").Trim());
        CheckHfButton();
    }

    private async Task LoadFlmCatalogAsync()
    {
        if (!Flm.Present()) { HfReport(Lang.T("models.fastflowlmIsNotInstalled"), K.Red); return; }
        HfReport(Lang.T("models.readingTheFastflowlmCatalog"), K.Yellow);
        try
        {
            await Flm.ReadCatalogAsync();
            if (!closed && hfFlm) FillFlmFamilies((hfSearch.Text ?? "").Trim());
        }
        catch (Exception ex) { HfReport(Lang.T("models.catalogNotReadable") + ex.Message, K.Red); }
    }

    /// <summary>Familien des Katalogs, gefiltert nach Name, Tag oder Fähigkeit.</summary>
    private void FillFlmFamilies(string filter)
    {
        List<FlmModel> all = Flm.Catalog ?? new();
        bool Match(FlmModel m) => filter.Length == 0
            || m.Tag.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (m.Name?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
            || m.Labels.Any(l => l.Contains(filter, StringComparison.OrdinalIgnoreCase) || LabelText(l).Contains(filter, StringComparison.OrdinalIgnoreCase));
        string? keep = (Selected(hfResults) as FlmFamily)?.Name;
        var families = all.Where(Match).GroupBy(m => m.Family, StringComparer.OrdinalIgnoreCase)
                          .Select(g => new FlmFamily { Name = g.Key, Models = g.ToList() }).ToList();
        hfResults.Items.Clear();
        ResetScroll(hfResults);
        foreach (FlmFamily f in families) { FlmFamily fam = f; hfResults.Items.Add(Row(fam, 44, (g, r) => DrawFlmFamily(g, r, fam))); }
        int index = families.FindIndex(f => f.Name == keep);
        if (index >= 0) hfResults.SelectedIndex = index;
        else
        {
            hfVariants.Items.Clear();
            ClearHfChips();
            hfTitle.Text = hfInfo.Text = "";
            hfLink.IsVisible = false;
        }
        int loadedCount = all.Count(m => m.Installed);
        HfReport(all.Count == 0 ? Lang.T("models.theCatalogIsEmpty")
                 : families.Count == 0 ? Lang.T("images.nothingFound")
                 : Lang.T("models.0Families1Models", families.Count, all.Count(Match), loadedCount),
                 families.Count == 0 ? K.Red : K.Dimmed);
        CheckHfButton();
    }

    private static void DrawFlmFamily(DrawingContext g, Rect r, FlmFamily f)
    {
        int have = f.Models.Count(m => m.Installed);
        Draw.Text(g, f.Name, new Rect(10, 4, r.Width - 150, 20), K.Text, bold: true);
        if (have > 0) Draw.Text(g, Lang.T("models.haveLoaded", have), new Rect(r.Width - 140, 5, 130, 20), K.Green, Draw.Small, right: true);
        var parts = new List<string> { (f.Models.Count > 0 && f.Models[0].Gpu ? "GPU" : "NPU") + ":  " + string.Join(" · ", f.Models.Select(m => m.Size)) };
        var labels = f.Models.SelectMany(m => m.Labels).Distinct(StringComparer.OrdinalIgnoreCase).Select(LabelText).ToList();
        if (labels.Count > 0) parts.Add(string.Join(", ", labels));
        Draw.Text(g, string.Join("   ·   ", parts), new Rect(10, 23, r.Width - 20, 18), K.Dimmed, Draw.Small);
    }

    private void ShowFlmFamily(FlmFamily f)
    {
        if (download != null) return;
        hfTitle.Text = f.Name;
        ClearHfChips();
        AddHfChip(Chip(f.Models.Count > 0 && f.Models[0].Gpu ? "GPU" : "NPU", K.Blue));
        foreach (string l in f.Models.SelectMany(m => m.Labels).Distinct(StringComparer.OrdinalIgnoreCase))
            AddHfChip(Chip(LabelText(l), K.Text));
        hfInfo.Text = f.Models.Count > 0 && f.Models[0].Gpu
            ? Lang.T("models.0SizeSRuns", f.Models.Count, SystemInfo.Ram().Total)
            : Lang.T("models.0SizeSRuns2", f.Models.Count, SystemInfo.Ram().Total);
        hfLink.IsVisible = false;
        hfVariants.Items.Clear();
        ResetScroll(hfVariants);
        foreach (FlmModel m in f.Models) { FlmModel v = m; hfVariants.Items.Add(Row(v, 30, (g, r) => DrawFlmVariant(g, r, v))); }
        CheckHfButton();
    }

    private static void DrawFlmVariant(DrawingContext g, Rect r, FlmModel v)
    {
        string left = v.Tag + (v.Context > 0 ? "  ·  " + Lang.T("models.contextK", v.Context / 1024) : "") + (v.Installed ? Lang.T("models.loadedCheck") : "");
        Draw.Text(g, left, new Rect(10, 0, r.Width - 380, r.Height), v.Installed ? K.Green : K.Text, vcenter: true);
        if (v.Bytes > 0) Draw.Text(g, "↓ " + Gb(v.Bytes), new Rect(r.Width - 370, 0, 90, r.Height), K.Dimmed, right: true, vcenter: true);
        if (v.Footprint > 0)
        {
            (string mark, string c, _) = FlmFit(v);
            Draw.Text(g, $"RAM ≈ {v.Footprint:0.0} GB  {mark}", new Rect(r.Width - 270, 0, 260, r.Height), c, right: true, vcenter: true);
        }
    }

    private void FlmVariantChanged()
    {
        if (download != null || Selected(hfVariants) is not FlmModel v) return;
        if (v.Url != null)
        {
            hfLink.Content = NoKeys("Hugging Face: " + v.Url.Replace("https://huggingface.co/", ""));
            hfLink.Tag = v.Url;
            hfLink.IsVisible = true;
        }
        var parts = new List<string> { v.Tag };
        if (v.Parameters != null) parts.Add(v.Parameters + Lang.T("models.parametersSuffix"));
        if (v.Bytes > 0) parts.Add(Lang.T("models.download2") + Gb(v.Bytes));
        if (v.Footprint > 0) parts.Add(FlmFit(v).Text);
        if (v.Base != null) parts.Add(Lang.T("models.needs") + " " + v.Base);
        HfReport(string.Join(" · ", parts) + (v.Installed ? Lang.T("models.alreadyLoadedDownloadAdd") : ""), K.Dimmed);
    }

    /// <summary>Gewähltes Modell mit „flm pull“ laden (falls nötig) und als Modell in config.yaml eintragen.</summary>
    private async Task FlmDownloadAsync()
    {
        if (Selected(hfVariants) is not FlmModel v) return;
        if (!Flm.Present()) { HfReport(Lang.T("models.fastflowlmIsNotInstalled"), K.Red); return; }
        bool entered = ConfigFile.Models().Any(o => o.Kind == "FastFlowLM" && ConfigFile.Block(o.Id) is { } ob
                                                    && string.Equals(Flm.TagOf(string.Join("\n", ob)), v.Tag, StringComparison.OrdinalIgnoreCase));
        if (entered && v.Installed
            && !await YesNo(Lang.T("models.0IsAlreadyLoaded", v.Tag)))
            return;

        download = new CancellationTokenSource();
        hfLoad.IsEnabled = false;
        hfCancel.Content = Lang.T("models.cancelDownload");
        hfProgress.IsVisible = true;
        hfProgress.Value = 0;
        var progress = new Progress<(string Text, double Share)>(x =>
        {
            if (closed) return;
            HfReport(x.Text, K.Yellow);
            if (x.Share >= 0) hfProgress.Value = Math.Clamp((int)(x.Share * 1000), 0, 1000);
        });
        try
        {
            if (!v.Installed) await Flm.PullAsync(v.Tag, progress, download.Token);
            string id = entered && v.Installed || !entered
                ? Flm.AddEntry(v.Tag, v.Tag, 900, v.Vision, null)
                : ConfigFile.Models().First(o => o.Kind == "FastFlowLM" && ConfigFile.Block(o.Id) is { } ob
                                                 && string.Equals(Flm.TagOf(string.Join("\n", ob)), v.Tag, StringComparison.OrdinalIgnoreCase)).Id;
            download.Dispose();
            download = null;
            HfReport(Lang.T("models.added"), K.Yellow);
            hfProgress.IsVisible = false;
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            Status(Lang.T("models.0IsAddedAnd", id, Flm.Device(v.Tag)) + (restarted ? Lang.T("models.adjustTheSettingsHere") : RestartDeferred),
                   restarted ? K.Green : K.Yellow);
        }
        catch (OperationCanceledException) { HfReport(Lang.T("models.cancelledFastflowlmContinuesThe"), K.Red); }
        catch (Exception ex) { HfReport(ex.Message, K.Red); }
        finally
        {
            download?.Dispose();
            download = null;
            hfCancel.Content = Lang.T("models.cancel");
            if (!closed) { hfProgress.IsVisible = false; CheckHfButton(); Redraw(hfVariants); Redraw(hfResults); }
        }
    }
}
