using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>
/// Modellfenster, Teil 7: Basalt (nur NVIDIA Blackwell). Links die Einträge aus config.yaml (Gruppe gpu) und .basalt-Dateien in
/// Data/Models/basalt ohne Eintrag; rechts Name, Bild, Entladen nach und Kontext (wie bei FastFlowLM). „+ Modell laden …“ zeigt
/// den Katalog von Basalt (Familie → .basalt-Datei im Repo auf Hugging Face), lädt die Datei und trägt das Modell ein.
/// </summary>
internal sealed partial class LlamaManagerWindow
{
    /// <summary>.basalt-Datei im Modellordner ohne Eintrag in config.yaml.</summary>
    private sealed class BasaltFileItem : Item { public string File = ""; public long Size; public BasaltFamily? Family; }

    private bool hfBasalt;
    /// <summary>Kontext im Formular; null = Standard von Basalt (8192).</summary>
    private int? basaltContext;

    private bool IsBasaltCurrent => current is BasaltFileItem || current is ModelItem { IsBasalt: true };

    private BasaltFamily? CurrentBasaltFamily => current switch { ModelItem m => m.B, BasaltFileItem f => f.Family, _ => null };

    /// <summary>Angaben aus der .basalt-Datei des angezeigten Modells (Herstellerwerte, Familie für „Denken“); gemerkt je Datei.</summary>
    private BasaltPackInfo CurrentBasaltPack => Basalt.ReadPack(current switch { ModelItem m => m.BasaltFile, BasaltFileItem f => f.File, _ => null });

    /// <summary>Denkstufen stammen aus Basalts Code (Modellfamilie), nicht aus einer Chat-Vorlage.</summary>
    private bool thinkingFromBasalt;

    // ================================================================== Formular

    private void DisplayBasalt(Item p)
    {
        edited = null;
        string file;
        List<string>? block = null;
        BasaltFamily? fam;
        if (p is ModelItem m)
        {
            file = m.BasaltFile ?? "?";
            fam = m.B;
            block = m.Block ?? ConfigFile.Block(m.Model.Id);
            title.Text = ModelBlock.WithoutPrefix(m.Name);
            subtitle.Text = $"{m.Model.Id}  ·  Basalt  ·  {Path.GetFileName(file)}" + (m.Group != null ? Lang.T("models.group", m.Group) : "");
            ShowRunning(m);
            infoId.Text = m.Model.Id;
            save.Content = Lang.T("images.save");
            remove.Content = Lang.T("images.remove");
            measure.IsVisible = true;
        }
        else
        {
            var f = (BasaltFileItem)p;
            file = f.File;
            fam = f.Family;
            title.Text = Path.GetFileNameWithoutExtension(file);
            subtitle.Text = Lang.T("basalt.fileNotAdded", file);
            runningText.Text = "";
            infoId.Text = Lang.T("models.assignedWhenAdding") + ConfigFile.FreeId(Basalt.SuggestId(file), ConfigFile.ModelIds(File.ReadAllLines(Paths.SwapConfig))) + ")";
            save.Content = Lang.T("models.add");
            remove.Content = Lang.T("models.deleteModel");
            measure.IsVisible = false;
            alias.IsVisible = false;
        }

        AddChip(Chip("Blackwell", K.Blue, Lang.T("basalt.chipTip")));
        AddChip(Chip("Text", K.Text));
        AddChip((CurrentBasaltPack.Vision ?? fam?.Vision) == true ? Chip(Lang.T("models.image2"), K.Green, Lang.T("basalt.imageTip")) : Chip(Lang.T("models.noImage"), K.Dimmed));
        if (fam?.Video == true) AddBasaltVideoChip();
        if (fam?.Type is { Length: > 0 } type) AddChip(Chip(type.ToUpperInvariant(), K.Text));
        if (fam?.ExpertsInRam == true) AddChip(Chip(Lang.T("basalt.expertsInRam"), K.Blue, Lang.T("basalt.expertsInRamTip")));
        if (fam?.MaxContext > 0) AddChip(Chip(Lang.T("models.contextK", fam.MaxContext / 1024), K.Dimmed, Lang.T("basalt.maxContextTip")));
        if (Basalt.RepoOf(file) is string repo)
        {
            string url = "https://huggingface.co/" + repo;
            sourceLink.Content = NoKeys("Hugging Face: " + repo);
            sourceLink.Tag = url;
            sourceLink.IsVisible = true;
        }
        bool missing = p is ModelItem { FileMissing: true };
        Warn(missing ? Lang.T("basalt.fileMissing", file) : Lang.T("basalt.note"), missing ? K.Red : K.Dimmed);

        // Formular: Name, Bild, Entladen nach (wie Strata), dazu Kontext
        activeForm = infoArea;
        ShowIdentity(2);
        sName.IsReadOnly = false;
        otherText.IsVisible = false;
        foreach (Control c in strataRows) c.IsVisible = true;
        foreach (Control c in flmRows) c.IsVisible = true;
        Canvas.SetTop(infoSection, 62 + GRowH);
        Canvas.SetTop(infoTable, 92 + GRowH);
        string defaultName = fam?.Name ?? Path.GetFileNameWithoutExtension(file);
        sEdited = block != null
            ? new StrataEdit { Name = ModelBlock.ReadName(block), Ttl = ModelBlock.ReadTtl(block), Vision = ModelBlock.ReadVision(block), Params = ModelBlock.ReadParams(block) }
            : new StrataEdit { Name = ModelBlock.WithPrefix(Basalt.Kind, defaultName), Ttl = 1800, Vision = false };
        sName.Text = ModelBlock.WithoutPrefix(sEdited.Name);
        sTtl.Value = Math.Clamp(sEdited.Ttl / 60, 0, 10000);
        sVision.SelectedIndex = sEdited.Vision ? 1 : 0;
        basaltContext = block != null ? Basalt.ReadContext(block) : null;
        FillContextChoices(Basalt.ContextSteps, fam?.MaxContext ?? 0);
        int ci = basaltContext is int k ? Array.IndexOf(contextSteps, k / 1024) + 1 : 0;
        fContext.SelectedIndex = ci > 0 ? ci : 0;
        if (basaltContext != null && ci <= 0) basaltContext = null;
        fContextHint.Text = Lang.T("basalt.defaultContext", Basalt.DefaultContext / 1024) + (fam?.MaxContext > 0 ? Lang.T("basalt.maxContext", fam.MaxContext / 1024) : "");
        FillParams(sEdited.Params, CurrentBasaltPack.Sampling.Count > 0);
        ShowBasaltInfo(file, fam);

        save.IsVisible = discard.IsVisible = true;
        tune.IsVisible = false;
        changed = p is BasaltFileItem;
        save.IsEnabled = changed;
        discard.IsEnabled = false;
        ApplyTab();
        ShowBasaltEstimate();
        ShowTests();
        LayoutSourceLine();
    }

    /// <summary>
    /// Chip „Video“: grün, wenn Basalt FFmpeg findet; sonst gelb mit Link „FFmpeg laden“ (lädt nach Tools/basalt/bin).
    /// </summary>
    private void AddBasaltVideoChip()
    {
        if (Basalt.FfmpegFolder() is string folder)
        {
            AddChip(Chip(Lang.T("basalt.video"), K.Green, Lang.T("basalt.videoTip", folder)));
            return;
        }
        Border chip = Chip(Lang.T("basalt.videoNoFfmpeg"), K.Yellow, Lang.T("basalt.videoNoFfmpegTip"));
        AddChip(chip);
        if (!Basalt.Present()) return;
        var link = new HyperlinkButton { Content = NoKeys(Lang.T("basalt.loadFfmpeg")), Padding = new Thickness(0, 3, 0, 0), Margin = new Thickness(0, 0, 6, 6) };
        link.Click += async (_, _) => await LoadBasaltFfmpegAsync(chip, link);
        AddChip(link);
    }

    /// <summary>FFmpeg laden; läuft das Modell schon, wird es entladen (Basalt prüft FFmpeg nur beim Start).</summary>
    private async Task LoadBasaltFfmpegAsync(Border chip, HyperlinkButton link)
    {
        link.IsEnabled = false;
        Item? target = current;
        using var updater = new Updater();
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        timer.Tick += (_, _) => { if (updater.ProgressInfo is string p) Status(p, K.Yellow); };
        timer.Start();
        try
        {
            await updater.BasaltFfmpegAsync();
            timer.Stop();
            // Chat erfährt Video über metadata.video; geänderte Einträge → llama-swap neu (lädt die Modelle dabei neu)
            if (Basalt.SyncVideo() > 0) await RestartAsync();
            else if (target is ModelItem m && loaded.Contains(m.Model.Id)) await swap.UnloadAsync(m.Model.Id);
            Status(Lang.T("basalt.ffmpegLoaded"), K.Green);
            if (current != target) return;
            int i = capabilities.Children.IndexOf(chip);
            if (i >= 0) capabilities.Children[i] = Chip(Lang.T("basalt.video"), K.Green, Lang.T("basalt.videoTip", Basalt.FfmpegFolder() ?? Basalt.Bin));
            capabilities.Children.Remove(link);
        }
        catch (Exception ex)
        {
            timer.Stop();
            Status(Lang.T("basalt.ffmpegFailed") + ex.Message, K.Red);
            link.IsEnabled = true;
        }
    }

    private void ShowBasaltInfo(string file, BasaltFamily? f)
    {
        infoTable.Children.Clear();
        infoTable.RowDefinitions.Clear();
        infoSection.Text = Lang.T("basalt.model");
        infoSection.IsVisible = infoTable.IsVisible = true;
        InfoRow(Lang.T("basalt.file"), file);
        string full = Basalt.Full(file);
        if (File.Exists(full)) InfoRow(Lang.T("models.download"), Gb(Basalt.SizeOf(file)));
        if (f == null)
        {
            InfoRow(Lang.T("models.details"), Basalt.Catalog == null ? Lang.T("models.beingReadReadAgain") : Lang.T("basalt.notInCatalog"));
            return;
        }
        InfoRow(Lang.T("models.family"), f.Name);
        if (f.MaxContext > 0) InfoRow(Lang.T("basalt.maxContextRow"), $"{f.MaxContext:N0} ({f.MaxContext / 1024}k)");
        if (f.Input.Count > 0) InfoRow(Lang.T("models.capabilities"), string.Join(", ", f.Input));
        InfoRow(Lang.T("basalt.folder"), Basalt.ModelFolder);
    }

    /// <summary>Speicherbedarf: kein Balken (Basalt plant VRAM und RAM selbst), Schätzung aus der Dateigröße und gemessene Werte.</summary>
    private void ShowBasaltEstimate()
    {
        bar.IsVisible = fit.IsVisible = false;
        Canvas.SetTop(vramText, 44);
        vramText.Height = 200;
        string file = current switch { ModelItem m => m.BasaltFile ?? "", BasaltFileItem f => f.File, _ => "" };
        string text = Lang.T("basalt.memoryText");
        string full = file.Length > 0 ? Basalt.Full(file) : "";
        if (full.Length > 0 && File.Exists(full))
            text += "\n\n" + Basalt.Fit(Basalt.SizeOf(file), CurrentBasaltFamily?.ExpertsInRam ?? CurrentBasaltPack.Experts, gpu).Text;
        if (MeasuredNow() is { Vram: long v } && v > 0) text += Lang.T("basalt.measured", v / 1073741824.0);
        vramText.Text = text;
    }

    /// <summary>Block mit dem Formularstand (für Test-Schlüssel und Test).</summary>
    private List<string>? BasaltBlockNow()
    {
        if (current is not ModelItem { IsBasalt: true } mp || mp.Block == null) return null;
        var b = new List<string>(mp.Block);
        if (sEdited != null)
        {
            Basalt.SetContext(b, basaltContext);
            Basalt.SetVision(b, sEdited.Vision);
        }
        return b;
    }

    // ================================================================== Speichern, entfernen

    private async Task SaveBasaltAsync()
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
                ModelBlock.SetCommon(b, sEdited.Name, sEdited.Ttl, sEdited.Vision, Basalt.VideoFlag(mp.BasaltFile, sEdited.Vision));
                ModelBlock.SetParams(b, sEdited.Params);
                Basalt.SetContext(b, basaltContext);
                Basalt.SetVision(b, sEdited.Vision);
                ConfigFile.ReplaceBlock(id, b, null);
            }
            else
            {
                var f = (BasaltFileItem)current;
                id = Basalt.AddEntry(f.File, sEdited.Name, sEdited.Ttl, sEdited.Vision, basaltContext);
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
            if (restarted) Status(Lang.T("basalt.saved"), K.Green);
            else Status(Lang.T("models.saved") + RestartDeferred, K.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, K.Red); save.IsEnabled = true; }
    }

    private async Task RemoveBasaltAsync()
    {
        if (current is BasaltFileItem f)
        {
            if (!await YesNo(Lang.T("basalt.deleteFile", f.File, Gb(f.Size)), HintKind.Warning)) return;
            try
            {
                Basalt.DeleteFiles(f.File);
                DeleteEmptyFolder(Path.GetDirectoryName(Basalt.Full(f.File)));
                current = null;
                changed = false;
                await LoadListAsync();
                Status(Lang.T("models.0Deleted", f.File), K.Green);
            }
            catch (Exception ex) { Status(ex.Message, K.Red); }
            return;
        }
        if (current is not ModelItem mp) return;
        ConfigFile.Model m = mp.Model;
        List<string>? aliases = await AskAliasesAsync(mp);
        if (aliases == null) return;
        var ids = new List<string> { m.Id };
        ids.AddRange(aliases);
        string? file = mp.BasaltFile;
        // Datei nur löschen, wenn kein verbleibender Eintrag sie nutzt
        bool canDelete = file != null && File.Exists(Basalt.Full(file))
            && !ConfigFile.Models().Any(o => !ids.Contains(o.Id) && o.Kind == Basalt.Kind && ConfigFile.Block(o.Id) is { } ob
                                             && string.Equals(Basalt.FileOf(string.Join("\n", ob)), file, StringComparison.OrdinalIgnoreCase));
        if (!await YesNo(Lang.T("models.reallyRemove01", mp.Name, m.Id), HintKind.Warning)) return;
        bool deleteFile = canDelete && await YesNo(Lang.T("basalt.deleteFile", file, Gb(Basalt.SizeOf(file!))), HintKind.Warning);
        remove.IsEnabled = false;
        try
        {
            foreach (string id in ids.Where(loaded.Contains)) await swap.UnloadAsync(id);
            ConfigFile.Remove(ids);
            foreach (string id in ids) ModelTests.Forget(id);
            current = null;
            changed = false;
            Status(Lang.T("models.removedLlamaSwapRestarts"), K.Yellow);
            bool restarted = await RestartAsync(now: deleteFile);
            if (deleteFile)
            {
                Basalt.DeleteFiles(file!);
                DeleteEmptyFolder(Path.GetDirectoryName(Basalt.Full(file!)));
            }
            await LoadListAsync();
            Status(Lang.T("models.removedId", m.Id) + (aliases.Count > 0 ? Lang.T("models.with0AliasEs", aliases.Count) : "")
                   + (deleteFile ? Lang.T("basalt.fileDeleted", file) : ".") + (restarted ? "" : RestartDeferred),
                   restarted ? K.Green : K.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, K.Red); await LoadListAsync(); }
        finally { remove.IsEnabled = true; }
    }

    /// <summary>Leere Unterordner von Data/Models/basalt entfernen (auch den des Anbieters, nicht den Modellordner selbst).</summary>
    private static void DeleteEmptyFolder(string? dir)
    {
        try
        {
            while (dir != null && !Flm.SamePath(dir, Basalt.ModelFolder) && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { }
    }

    private async Task ReloadBasaltAsync()
    {
        leftB.IsEnabled = false;
        try
        {
            await Basalt.ReadCatalogAsync();
            if (hfBasalt && hf.IsVisible) await HfSearchAsync();
            else await LoadListAsync();
        }
        catch (Exception ex) { Status("Basalt: " + ex.Message, K.Red); }
        finally { if (!closed) leftB.IsEnabled = true; }
    }

    // ================================================================== Seite „Modell laden“ (Hugging Face)

    private void PrepareBasalt()
    {
        if (!hfBasalt)
        {
            hfBasalt = true;
            hfFlm = hfExl = false;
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
        hfHeading.Text = Lang.T("basalt.loadHeading");
        hfDescription.Text = Lang.T("basalt.loadDescription", Basalt.ModelFolder);
        hfSearch.PlaceholderText = Lang.T("basalt.searchHint");
        hfSort.IsVisible = hfFilterLine.IsVisible = hfOnlyVideo.IsVisible = true;
        hfOnlyAudio.IsVisible = false;   // Basalt: kein Ton
        hfSettingsLine.IsVisible = true;
        for (int i = 0; i < hfSettingsLine.Children.Count; i++) hfSettingsLine.Children[i].IsVisible = i >= 4;   // nur der Kontext; Aufteilung und Bild regelt Basalt
        FillBasaltContext(0);
        hfVariantsTitle.Text = Lang.T("basalt.variants");
        hfVariantsHint.Text = Lang.T("basalt.variantsHint");
        CheckHfButton();
    }

    // ---------------- Speicherplan je Datei (Kontextwahl)
    private readonly Dictionary<BasaltPack, BasaltPlan?> basaltPlans = new(ReferenceEqualityComparer.Instance);   // null = kein Plan möglich
    private readonly HashSet<BasaltPack> basaltPlanning = new(ReferenceEqualityComparer.Instance);

    private (Fitness Fit, string Short, string Text) BasaltFit(BasaltPack v) =>
        basaltPlanning.Contains(v) ? (Fitness.Unknown, Lang.T("basalt.planning"), Lang.T("basalt.planning"))
        : BasaltPlanner.Fit(v, gpu, basaltPlans.GetValueOrDefault(v), HfContextValue);

    /// <summary>Kontext unter der Dateiliste: Stufen bis zum Höchstwert der Familie (0 = unbekannt).</summary>
    private void FillBasaltContext(int max)
    {
        string? old = hfContext.SelectedItem as string;
        hfContext.Items.Clear();
        foreach (int k in Basalt.ContextSteps.Prepend(Basalt.DefaultContext / 1024).Where(k => max <= 0 || k * 1024 <= max)) hfContext.Items.Add(k + "k");
        hfContext.SelectedItem = old != null && hfContext.Items.Contains(old) ? old : hfContext.Items.Contains("32k") ? "32k" : hfContext.Items[^1];
    }

    /// <summary>Größte Datei, die beim gewählten Kontext in den VRAM passt, sonst die größte für VRAM + RAM.</summary>
    private BasaltPack? BestBasalt(List<BasaltPack> packs) =>
        packs.LastOrDefault(p => BasaltFit(p).Fit == Fitness.Good) ?? packs.LastOrDefault(p => BasaltFit(p).Fit == Fitness.Tight);

    /// <summary>Speicherplan für die Dateien des Repos holen, die größten zuerst; die Liste zeigt jedes Ergebnis sofort.</summary>
    private async Task PlanBasaltAsync(IEnumerable<BasaltPack> packs, CancellationToken ct)
    {
        List<BasaltPack> todo = packs.Where(p => !basaltPlans.ContainsKey(p) && !basaltPlanning.Contains(p) && BasaltPlanner.Possible(p, gpu)).ToList();
        foreach (BasaltPack p in todo) basaltPlanning.Add(p);
        Redraw(hfVariants);
        await Task.WhenAll(todo.Select(async p =>
        {
            BasaltPlan? plan = null;
            try { plan = await BasaltPlanner.PlanAsync(p, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { ManagerLog.Write($"Basalt-Plan ({p.Repo}/{p.Path}): {ex.Message}"); }
            catch (Exception) { }   // anderes Repo gewählt
            basaltPlanning.Remove(p);
            if (closed || ct.IsCancellationRequested) return;
            basaltPlans[p] = plan;
            Redraw(hfVariants);
            if (ReferenceEquals(Selected(hfVariants), p)) BasaltVariantChanged();
        }));
    }

    /// <summary>Repo anzeigen wie bei llama.cpp: Angaben, Fähigkeiten und die .basalt-Dateien mit Größe und „passt“.</summary>
    private async Task ShowBasaltRepoAsync(HfModel selection)
    {
        if (download != null) return;
        hfCts?.Cancel();
        hfCts = new CancellationTokenSource();
        CancellationToken ct = hfCts.Token;
        hfVariants.Items.Clear();
        ResetScroll(hfVariants);
        ClearHfChips();
        hfTitle.Text = selection.Id;
        hfInfo.Text = "";
        hfLink.Tag = "https://huggingface.co/" + selection.Id;
        hfLink.Content = Lang.T("models.openOnHuggingFace");
        hfLink.IsVisible = true;
        CheckHfButton();
        HfReport(Lang.T("models.loadingDetailsAndFile"), K.Yellow);
        try
        {
            Task<HfModel> infoT = HuggingFace.InfoAsync(selection.Id, ct);
            Task<List<BasaltPack>> packsT = Basalt.PacksAsync(selection.Id, ct);
            HfModel m;
            try { m = await infoT; } catch (Exception ex) when (ex is not OperationCanceledException) { m = selection; }   // Dateien reichen zum Laden
            List<BasaltPack> packs = await packsT;
            if (closed || ct.IsCancellationRequested) return;

            BasaltFamily? fam = packs.Select(p => p.Family).FirstOrDefault(x => x != null) ?? Basalt.FamilyOfRepo(m.Id);
            AddHfChip(Chip("Blackwell", K.Blue, Lang.T("basalt.chipTip")));
            AddHfChip(Chip("Text", K.Text));
            bool image = packs.Any(p => p.Image == true);
            // weder Dateikopf noch Katalog sagen etwas: Angabe des Repos zeigen, nach dem Laden entscheidet die Datei
            if (!image && packs.All(p => p.Image == null)) image = m.Image;
            AddHfChip(image ? Chip(Lang.T("models.image2"), K.Green, Lang.T("basalt.imageTip")) : Chip(Lang.T("models.noImage"), K.Dimmed));
            if (image && fam?.Video == true) AddHfChip(Chip(Lang.T("basalt.video"), K.Green, Lang.T("basalt.videoCatalogTip")));
            if (packs.Any(p => p.ExpertsInRam)) AddHfChip(Chip(Lang.T("basalt.expertsInRam"), K.Text, Lang.T("basalt.expertsInRamTip")));
            if (fam?.MaxContext > 0) AddHfChip(Chip(Lang.T("models.contextK", fam.MaxContext / 1024), K.Dimmed, Lang.T("basalt.maxContextTip")));
            if (fam == null) AddHfChip(Chip(Lang.T("basalt.notInCatalog"), K.Yellow));

            var info = new List<string>();
            if (m.Base != null) info.Add(Lang.T("models.baseModel") + m.Base);
            if (m.License != null) info.Add(Lang.T("images.license2") + m.License);
            if (m.MarkChanged is DateTime d) info.Add(Lang.T("models.updatedOn") + d.ToString("dd.MM.yyyy"));
            if (m.Downloads > 0) info.Add("↓ " + Lang.T("models.downloads30Days", HuggingFace.Number(m.Downloads)));
            if (m.Likes > 0) info.Add($"♥ {HuggingFace.Number(m.Likes)}");
            if (m.Locked) info.Add(Lang.T("models.accessOnlyAfterLogin"));
            hfInfo.Text = string.Join("   ·   ", info);

            foreach (BasaltPack p in packs) { BasaltPack v = p; hfVariants.Items.Add(Row(v, 30, (g, r) => DrawBasaltVariant(g, r, v))); }
            HfReport(packs.Count == 0 ? Lang.T("basalt.noFiles") : Lang.T("basalt.filesFound", packs.Count), packs.Count == 0 ? K.Red : K.Dimmed);
            FillBasaltContext(fam?.MaxContext ?? 0);
            basaltPlans.Clear();
            BasaltPack? top = BestBasalt(packs);
            if (top != null) hfVariants.SelectedIndex = packs.IndexOf(top);
            CheckHfButton();
            // je Datei etwa 10 MB: höchstens 12 von selbst, weitere beim Anklicken
            await PlanBasaltAsync(packs.Where(p => BasaltPlanner.Possible(p, gpu)).TakeLast(12), ct);
            if (closed || ct.IsCancellationRequested || download != null) return;
            if (ReferenceEquals(Selected(hfVariants), top) && BestBasalt(packs) is BasaltPack best) hfVariants.SelectedIndex = packs.IndexOf(best);   // nur, wenn nichts anderes gewählt wurde
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed && !ct.IsCancellationRequested) HfReport(ex.Message, K.Red); }
        CheckHfButton();
    }

    private void DrawBasaltVariant(DrawingContext g, Rect r, BasaltPack v)
    {
        bool have = v.Present;
        Draw.Text(g, v.Label + (have ? Lang.T("models.loadedCheck") : ""), new Rect(10, 0, r.Width - 380, r.Height), have ? K.Green : K.Text, vcenter: true);
        Draw.Text(g, "↓ " + Gb(v.Size), new Rect(r.Width - 370, 0, 90, r.Height), K.Dimmed, right: true, vcenter: true);
        (Fitness fit, string mark, _) = BasaltFit(v);
        Draw.Text(g, mark, new Rect(r.Width - 270, 0, 260, r.Height), PlacementSwitch.ColorOf(fit), right: true, vcenter: true);
    }

    private void BasaltVariantChanged()
    {
        if (download != null || Selected(hfVariants) is not BasaltPack v) return;
        if (hfCts is { IsCancellationRequested: false } running && !basaltPlans.ContainsKey(v) && !basaltPlanning.Contains(v) && BasaltPlanner.Possible(v, gpu))
        {
            _ = PlanBasaltAsync(new[] { v }, running.Token);
        }
        (Fitness fit, _, string text) = BasaltFit(v);
        HfReport($"{v.Label} · {Lang.T("models.download2")}{Gb(v.Size)} · {text}", fit == Fitness.Bad ? K.Red : K.Dimmed);
    }

    /// <summary>Gewählte .basalt-Datei laden (falls nötig) und als Modell eintragen.</summary>
    private async Task BasaltDownloadAsync()
    {
        if (Selected(hfVariants) is not BasaltPack v) return;
        if (!Basalt.Present()) { HfReport(Lang.T("basalt.notInstalled"), K.Red); return; }
        if (Basalt.Used().Contains(v.Target) && !await YesNo(Lang.T("basalt.alreadyAdded", v.FileName))) return;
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
        int context = HfContextValue;   // vor dem Download merken
        try
        {
            await Basalt.LoadAsync(v, progress, download.Token);
            string id = Basalt.AddEntry(v.Target, v.EntryName, 1800, Basalt.ReadPack(v.Target).Vision ?? v.Image ?? false,
                                        context > Basalt.DefaultContext ? context : null);
            download.Dispose();
            download = null;
            HfReport(Lang.T("models.added"), K.Yellow);
            hfProgress.IsVisible = false;
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            Status(Lang.T("basalt.addedStatus", id) + (restarted ? Lang.T("models.adjustTheSettingsHere") : RestartDeferred),
                   restarted ? K.Green : K.Yellow);
        }
        catch (OperationCanceledException) { HfReport(Lang.T("basalt.cancelled"), K.Red); }
        catch (Exception ex) { HfReport(ex.Message, K.Red); }
        finally
        {
            download?.Dispose();
            download = null;
            hfCancel.Content = Lang.T("models.cancel");
            if (!closed) { hfProgress.IsVisible = false; CheckHfButton(); Redraw(hfVariants); }
        }
    }
}
