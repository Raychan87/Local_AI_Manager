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
    private CancellationTokenSource? basaltPacksCts;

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
        AddChip(fam?.Vision == true ? Chip(Lang.T("models.image2"), K.Green, Lang.T("basalt.imageTip")) : Chip(Lang.T("models.noImage"), K.Dimmed));
        if (fam?.Video == true) AddBasaltVideoChip();
        if (fam?.Type is { Length: > 0 } type) AddChip(Chip(type.ToUpperInvariant(), K.Text));
        if (fam?.ExpertsInRam == true) AddChip(Chip(Lang.T("basalt.expertsInRam"), K.Blue, Lang.T("basalt.expertsInRamTip")));
        if (fam?.MaxContext > 0) AddChip(Chip(Lang.T("models.contextK", fam.MaxContext / 1024), K.Dimmed, Lang.T("basalt.maxContextTip")));
        if (fam?.Pack is string url)
        {
            sourceLink.Content = NoKeys("Hugging Face: " + url.Replace("https://huggingface.co/", ""));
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
        if (File.Exists(full)) InfoRow(Lang.T("models.download"), Gb(new FileInfo(full).Length));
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
            text += "\n\n" + Basalt.Fit(new FileInfo(full).Length, CurrentBasaltFamily?.ExpertsInRam == true, gpu).Text;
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
                File.Delete(Basalt.Full(f.File));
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
        bool deleteFile = canDelete && await YesNo(Lang.T("basalt.deleteFile", file, Gb(new FileInfo(Basalt.Full(file!)).Length)), HintKind.Warning);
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
                File.Delete(Basalt.Full(file!));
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

    /// <summary>Leeren Unterordner von Data/Models/basalt entfernen (nicht den Modellordner selbst).</summary>
    private static void DeleteEmptyFolder(string? dir)
    {
        try
        {
            if (dir != null && !Flm.SamePath(dir, Basalt.ModelFolder) && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch { }
    }

    private async Task ReloadBasaltAsync()
    {
        leftB.IsEnabled = false;
        try
        {
            await Basalt.ReadCatalogAsync();
            if (hfBasalt && hf.IsVisible) FillBasaltFamilies((hfSearch.Text ?? "").Trim());
            else await LoadListAsync();
        }
        catch (Exception ex) { Status("Basalt: " + ex.Message, K.Red); }
        finally { if (!closed) leftB.IsEnabled = true; }
    }

    // ================================================================== Seite „Modell laden“ (Katalog)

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
        hfSearch.PlaceholderText = Lang.T("models.filterEGQwen");
        hfSort.IsVisible = hfFilterLine.IsVisible = false;
        hfSettingsLine.IsVisible = false;
        hfVariantsTitle.Text = Lang.T("basalt.variants");
        hfVariantsHint.Text = Lang.T("basalt.variantsHint");
        if (Basalt.Catalog != null && hfResults.Items.Count == 0) FillBasaltFamilies((hfSearch.Text ?? "").Trim());
        CheckHfButton();
    }

    private async Task LoadBasaltCatalogAsync()
    {
        HfReport(Lang.T("basalt.readingCatalog"), K.Yellow);
        try
        {
            await Basalt.ReadCatalogAsync();
            if (!closed && hfBasalt) FillBasaltFamilies((hfSearch.Text ?? "").Trim());
        }
        catch (Exception ex) { HfReport(Lang.T("models.catalogNotReadable") + ex.Message, K.Red); }
    }

    private void FillBasaltFamilies(string filter)
    {
        List<BasaltFamily> all = Basalt.Catalog ?? new();
        var families = all.Where(f => filter.Length == 0 || f.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                      || f.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        string? keep = (Selected(hfResults) as BasaltFamily)?.Id;
        hfResults.Items.Clear();
        ResetScroll(hfResults);
        foreach (BasaltFamily f in families) { BasaltFamily fam = f; hfResults.Items.Add(Row(fam, 44, (g, r) => DrawBasaltFamily(g, r, fam))); }
        int index = families.FindIndex(f => f.Id == keep);
        if (index >= 0) hfResults.SelectedIndex = index;
        else
        {
            hfVariants.Items.Clear();
            ClearHfChips();
            hfTitle.Text = hfInfo.Text = "";
            hfLink.IsVisible = false;
        }
        HfReport(all.Count == 0 ? Lang.T("models.theCatalogIsEmpty")
                 : families.Count == 0 ? Lang.T("images.nothingFound")
                 : Lang.T("basalt.families", families.Count),
                 families.Count == 0 ? K.Red : K.Dimmed);
        CheckHfButton();
    }

    private static void DrawBasaltFamily(DrawingContext g, Rect r, BasaltFamily f)
    {
        Draw.Text(g, f.Name, new Rect(10, 4, r.Width - 20, 20), K.Text, bold: true);
        var parts = new List<string> { f.Type.ToUpperInvariant(), Lang.T("models.contextK", f.MaxContext / 1024) };
        if (f.Vision) parts.Add(Lang.T("models.image"));
        if (f.Video) parts.Add(Lang.T("basalt.video"));
        if (f.ExpertsInRam) parts.Add(Lang.T("basalt.expertsInRam"));
        if (f.Repo == null) parts.Add(Lang.T("basalt.noPack"));
        Draw.Text(g, string.Join("   ·   ", parts.Where(x => x.Length > 0)), new Rect(10, 23, r.Width - 20, 18), K.Dimmed, Draw.Small);
    }

    private async Task ShowBasaltFamilyAsync(BasaltFamily f)
    {
        if (download != null) return;
        hfTitle.Text = f.Name;
        ClearHfChips();
        AddHfChip(Chip("Blackwell", K.Blue));
        if (f.Vision) AddHfChip(Chip(Lang.T("models.image2"), K.Green));
        if (f.Video) AddHfChip(Chip(Lang.T("basalt.video"), K.Green, Lang.T("basalt.videoCatalogTip")));
        if (f.ExpertsInRam) AddHfChip(Chip(Lang.T("basalt.expertsInRam"), K.Text));
        hfInfo.Text = Lang.T("basalt.familyInfo", f.MaxContext / 1024);
        if (f.Pack != null)
        {
            hfLink.Content = NoKeys("Hugging Face: " + f.Pack.Replace("https://huggingface.co/", ""));
            hfLink.Tag = f.Pack;
            hfLink.IsVisible = true;
        }
        else hfLink.IsVisible = false;
        hfVariants.Items.Clear();
        ResetScroll(hfVariants);
        CheckHfButton();
        if (f.Repo == null) { HfReport(Lang.T("basalt.noPackText"), K.Yellow); return; }
        basaltPacksCts?.Cancel();
        basaltPacksCts = new CancellationTokenSource();
        CancellationToken ct = basaltPacksCts.Token;
        HfReport(Lang.T("basalt.readingFiles", f.Repo), K.Yellow);
        try
        {
            List<BasaltPack> packs = await Basalt.PacksAsync(f, ct);
            if (closed || ct.IsCancellationRequested || !ReferenceEquals(Selected(hfResults), f)) return;
            GpuInfo? card = gpu;
            foreach (BasaltPack p in packs) { BasaltPack v = p; hfVariants.Items.Add(Row(v, 30, (g, r) => DrawBasaltVariant(g, r, v, card))); }
            HfReport(packs.Count == 0 ? Lang.T("basalt.noFiles") : Lang.T("basalt.filesFound", packs.Count), packs.Count == 0 ? K.Red : K.Dimmed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed) HfReport(ex.Message, K.Red); }
        CheckHfButton();
    }

    private static void DrawBasaltVariant(DrawingContext g, Rect r, BasaltPack v, GpuInfo? card)
    {
        bool have = File.Exists(Basalt.Full(v.Target));
        Draw.Text(g, v.FileName + (have ? Lang.T("models.loadedCheck") : ""), new Rect(10, 0, r.Width - 380, r.Height), have ? K.Green : K.Text, vcenter: true);
        Draw.Text(g, "↓ " + Gb(v.Size), new Rect(r.Width - 370, 0, 90, r.Height), K.Dimmed, right: true, vcenter: true);
        (Fitness fit, string mark, _) = Basalt.Fit(v.Size, v.Family.ExpertsInRam, card);
        Draw.Text(g, mark, new Rect(r.Width - 270, 0, 260, r.Height), PlacementSwitch.ColorOf(fit), right: true, vcenter: true);
    }

    private void BasaltVariantChanged()
    {
        if (download != null || Selected(hfVariants) is not BasaltPack v) return;
        (Fitness fit, _, string text) = Basalt.Fit(v.Size, v.Family.ExpertsInRam, gpu);
        HfReport($"{v.FileName} · {Lang.T("models.download2")}{Gb(v.Size)} · {text}", fit == Fitness.Bad ? K.Red : K.Dimmed);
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
        try
        {
            await Basalt.LoadAsync(v, progress, download.Token);
            string id = Basalt.AddEntry(v.Target, v.Family.Name, 1800, false, null);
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
