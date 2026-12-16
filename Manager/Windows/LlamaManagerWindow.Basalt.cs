namespace Local_AI_Manager;

/// <summary>
/// Modellfenster, Teil 7: Basalt (nur NVIDIA Blackwell). Links die Einträge aus config.yaml (Gruppe gpu) und .basalt-Dateien in
/// Data\Models\basalt ohne Eintrag; rechts Name, Bild, Entladen nach und Kontext (wie bei FastFlowLM). „+ Modell laden …“ zeigt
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
            save.Text = Lang.T("images.save");
            remove.Text = Lang.T("images.remove");
            measure.Visible = true;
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
            save.Text = Lang.T("models.add");
            remove.Text = Lang.T("models.deleteModel");
            measure.Visible = false;
            alias.Visible = false;
        }

        capabilities.Controls.Add(Chip("Blackwell", ThemeColors.Blue, Lang.T("basalt.chipTip")));
        capabilities.Controls.Add(Chip("Text", ThemeColors.Text));
        capabilities.Controls.Add(fam?.Vision == true ? Chip(Lang.T("models.image2"), ThemeColors.Green, Lang.T("basalt.imageTip")) : Chip(Lang.T("models.noImage"), ThemeColors.Dimmed));
        if (fam?.Video == true) AddBasaltVideoChip();
        if (fam?.Type is { Length: > 0 } type) capabilities.Controls.Add(Chip(type.ToUpperInvariant(), ThemeColors.Text));
        if (fam?.ExpertsInRam == true) capabilities.Controls.Add(Chip(Lang.T("basalt.expertsInRam"), ThemeColors.Blue, Lang.T("basalt.expertsInRamTip")));
        if (fam?.MaxContext > 0) capabilities.Controls.Add(Chip(Lang.T("models.contextK", fam.MaxContext / 1024), ThemeColors.Dimmed, Lang.T("basalt.maxContextTip")));
        if (fam?.Pack is string url)
        {
            sourceLink.Text = "Hugging Face: " + url.Replace("https://huggingface.co/", "");
            sourceLink.Tag = url;
            sourceLink.Visible = true;
        }
        bool missing = p is ModelItem { FileMissing: true };
        Warn(missing ? Lang.T("basalt.fileMissing", file) : Lang.T("basalt.note"), missing ? ThemeColors.Red : ThemeColors.Dimmed);

        // Formular: Name, Bild, Entladen nach (wie Strata), dazu Kontext
        activeForm = infoArea;
        ShowIdentity(2);
        sName.ReadOnly = false;
        otherText.Visible = false;
        foreach (Control c in strataRows) c.Visible = true;
        foreach (Control c in flmRows) c.Visible = true;
        infoSection.Top = S(62 + GRowH);
        infoTable.Top = S(92 + GRowH);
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

        save.Visible = discard.Visible = true;
        tune.Visible = false;
        changed = p is BasaltFileItem;
        save.Enabled = changed;
        discard.Enabled = false;
        ApplyTab();
        ShowBasaltEstimate();
        ShowTests();
        LayoutSourceLine();
    }

    /// <summary>
    /// Chip „Video“: grün, wenn Basalt FFmpeg findet; sonst gelb mit Link „FFmpeg laden“ (lädt nach Tools\basalt\bin).
    /// </summary>
    private void AddBasaltVideoChip()
    {
        if (Basalt.FfmpegFolder() is string folder)
        {
            capabilities.Controls.Add(Chip(Lang.T("basalt.video"), ThemeColors.Green, Lang.T("basalt.videoTip", folder)));
            return;
        }
        Label chip = Chip(Lang.T("basalt.videoNoFfmpeg"), ThemeColors.Yellow, Lang.T("basalt.videoNoFfmpegTip"));
        capabilities.Controls.Add(chip);
        if (!Basalt.Present()) return;
        var link = new LinkLabel
        {
            Text = Lang.T("basalt.loadFfmpeg"), AutoSize = true, LinkColor = ThemeColors.Accent, ActiveLinkColor = ThemeColors.Text,
            Margin = new Padding(0, S(3), S(6), S(6)),
        };
        link.LinkClicked += async (_, _) => await LoadBasaltFfmpegAsync(chip, link);
        capabilities.Controls.Add(link);
    }

    /// <summary>FFmpeg laden; läuft das Modell schon, wird es entladen (Basalt prüft FFmpeg nur beim Start).</summary>
    private async Task LoadBasaltFfmpegAsync(Label chip, LinkLabel link)
    {
        link.Enabled = false;
        Item? target = current;
        using var updater = new Updater();
        using var timer = new System.Windows.Forms.Timer { Interval = 300 };
        timer.Tick += (_, _) => { if (!IsDisposed && updater.ProgressInfo is string p) Status(p, ThemeColors.Yellow); };
        timer.Start();
        try
        {
            await updater.BasaltFfmpegAsync();
            timer.Stop();
            // Chat erfährt Video über metadata.video; geänderte Einträge → llama-swap neu (lädt die Modelle dabei neu)
            if (Basalt.SyncVideo() > 0) await RestartAsync();
            else if (target is ModelItem m && loaded.Contains(m.Model.Id)) await swap.UnloadAsync(m.Model.Id);
            if (IsDisposed) return;
            Status(Lang.T("basalt.ffmpegLoaded"), ThemeColors.Green);
            if (current != target || chip.IsDisposed) return;
            chip.Text = Lang.T("basalt.video");
            chip.ForeColor = ThemeColors.Green;
            Skin.Tip(new ToolTip()).SetToolTip(chip, Lang.T("basalt.videoTip", Basalt.FfmpegFolder() ?? Basalt.Bin));
            capabilities.Controls.Remove(link);
            link.Dispose();
        }
        catch (Exception ex)
        {
            timer.Stop();
            if (IsDisposed) return;
            Status(Lang.T("basalt.ffmpegFailed") + ex.Message, ThemeColors.Red);
            if (!link.IsDisposed) link.Enabled = true;
        }
    }

    private void ShowBasaltInfo(string file, BasaltFamily? f)
    {
        infoTable.Controls.Clear();
        infoTable.RowCount = 0;
        infoSection.Text = Lang.T("basalt.model");
        infoSection.Visible = infoTable.Visible = true;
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
        bar.Visible = fit.Visible = false;
        vramText.Top = S(44);
        vramText.Height = S(200);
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
        if (ModelBlock.WithoutPrefix(sEdited.Name).Length == 0) { Status(Lang.T("models.pleaseEnterAName"), ThemeColors.Red); return; }
        if (!ParamsValid()) return;
        save.Enabled = false;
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
            Status(Lang.T("models.savedLlamaSwapRestarts"), ThemeColors.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            if (restarted) Status(Lang.T("basalt.saved"), ThemeColors.Green);
            else Status(Lang.T("models.saved") + RestartDeferred, ThemeColors.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); save.Enabled = true; }
    }

    private async Task RemoveBasaltAsync()
    {
        if (current is BasaltFileItem f)
        {
            if (MessageBox.Show(this, Lang.T("basalt.deleteFile", f.File, Gb(f.Size)), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            try
            {
                File.Delete(Basalt.Full(f.File));
                DeleteEmptyFolder(Path.GetDirectoryName(Basalt.Full(f.File)));
                current = null;
                changed = false;
                await LoadListAsync();
                Status(Lang.T("models.0Deleted", f.File), ThemeColors.Green);
            }
            catch (Exception ex) { Status(ex.Message, ThemeColors.Red); }
            return;
        }
        if (current is not ModelItem mp) return;
        ConfigFile.Model m = mp.Model;
        List<string>? aliases = AskAliases(mp);
        if (aliases == null) return;
        var ids = new List<string> { m.Id };
        ids.AddRange(aliases);
        string? file = mp.BasaltFile;
        // Datei nur löschen, wenn kein verbleibender Eintrag sie nutzt
        bool canDelete = file != null && File.Exists(Basalt.Full(file))
            && !ConfigFile.Models().Any(o => !ids.Contains(o.Id) && o.Kind == Basalt.Kind && ConfigFile.Block(o.Id) is { } ob
                                             && string.Equals(Basalt.FileOf(string.Join("\n", ob)), file, StringComparison.OrdinalIgnoreCase));
        DialogResult answer = MessageBox.Show(this, Lang.T("models.reallyRemove01", mp.Name, m.Id) +
                (canDelete ? Lang.T("basalt.alsoDeleteFile", file, Gb(new FileInfo(Basalt.Full(file!)).Length)) : ""),
                Text, canDelete ? MessageBoxButtons.YesNoCancel : MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (answer is DialogResult.Cancel or DialogResult.None) return;
        bool deleteFile = canDelete && answer == DialogResult.Yes;
        remove.Enabled = false;
        try
        {
            foreach (string id in ids.Where(loaded.Contains)) await swap.UnloadAsync(id);
            ConfigFile.Remove(ids);
            foreach (string id in ids) ModelTests.Forget(id);
            current = null;
            changed = false;
            Status(Lang.T("models.removedLlamaSwapRestarts"), ThemeColors.Yellow);
            bool restarted = await RestartAsync(now: deleteFile);
            if (deleteFile)
            {
                File.Delete(Basalt.Full(file!));
                DeleteEmptyFolder(Path.GetDirectoryName(Basalt.Full(file!)));
            }
            await LoadListAsync();
            Status(Lang.T("models.removedId", m.Id) + (aliases.Count > 0 ? Lang.T("models.with0AliasEs", aliases.Count) : "")
                   + (deleteFile ? Lang.T("basalt.fileDeleted", file) : ".") + (restarted ? "" : RestartDeferred),
                   restarted ? ThemeColors.Green : ThemeColors.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); await LoadListAsync(); }
        finally { remove.Enabled = true; }
    }

    /// <summary>Leeren Unterordner von Data\Models\basalt entfernen (nicht den Modellordner selbst).</summary>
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
        leftB.Enabled = false;
        try
        {
            await Basalt.ReadCatalogAsync();
            if (hfBasalt && hf.Visible) FillBasaltFamilies(hfSearch.Text.Trim());
            else await LoadListAsync();
        }
        catch (Exception ex) { Status("Basalt: " + ex.Message, ThemeColors.Red); }
        finally { if (!IsDisposed) leftB.Enabled = true; }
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
            hfVariants.Items.Clear();
            hfChips.Controls.Clear();
            hfTitle.Text = hfInfo.Text = "";
            hfLink.Visible = false;
            hfModel = null;
            hfHeader = null;
            hfExlConfig = null;
            HfReport("", ThemeColors.Dimmed);
            hfSearch.Text = "";
        }
        hfHeading.Text = Lang.T("basalt.loadHeading");
        hfDescription.Text = Lang.T("basalt.loadDescription", Basalt.ModelFolder);
        hfSearch.PlaceholderText = Lang.T("models.filterEGQwen");
        hfSort.Visible = hfFilterLine.Visible = false;
        hfSettingsLine.Visible = false;
        hfVariantsTitle.Text = Lang.T("basalt.variants");
        hfVariantsHint.Text = Lang.T("basalt.variantsHint");
        if (Basalt.Catalog != null && hfResults.Items.Count == 0) FillBasaltFamilies(hfSearch.Text.Trim());
        CheckHfButton();
    }

    private async Task LoadBasaltCatalogAsync()
    {
        HfReport(Lang.T("basalt.readingCatalog"), ThemeColors.Yellow);
        try
        {
            await Basalt.ReadCatalogAsync();
            if (!IsDisposed && hfBasalt) FillBasaltFamilies(hfSearch.Text.Trim());
        }
        catch (Exception ex) { HfReport(Lang.T("models.catalogNotReadable") + ex.Message, ThemeColors.Red); }
    }

    private void FillBasaltFamilies(string filter)
    {
        List<BasaltFamily> all = Basalt.Catalog ?? new();
        var families = all.Where(f => filter.Length == 0 || f.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                      || f.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        string? keep = (hfResults.SelectedItem as BasaltFamily)?.Id;
        hfResults.BeginUpdate();
        hfResults.Items.Clear();
        foreach (BasaltFamily f in families) hfResults.Items.Add(f);
        hfResults.EndUpdate();
        int index = families.FindIndex(f => f.Id == keep);
        if (index >= 0) hfResults.SelectedIndex = index;
        else
        {
            hfVariants.Items.Clear();
            hfChips.Controls.Clear();
            hfTitle.Text = hfInfo.Text = "";
            hfLink.Visible = false;
        }
        HfReport(all.Count == 0 ? Lang.T("models.theCatalogIsEmpty")
                 : families.Count == 0 ? Lang.T("images.nothingFound")
                 : Lang.T("basalt.families", families.Count),
                 families.Count == 0 ? ThemeColors.Red : ThemeColors.Dimmed);
        CheckHfButton();
    }

    private void DrawBasaltFamily(DrawItemEventArgs e, BasaltFamily f)
    {
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Skin.FillItem(g, r, this, selected, ThemeColors.Surface);
        using var bold = new Font(Font, FontStyle.Bold);
        using var small = new Font(Font.FontFamily, Font.Size * 0.88f);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        TextRenderer.DrawText(g, f.Name, bold, new Rectangle(r.X + S(10), r.Y + S(4), r.Width - S(20), S(20)), ThemeColors.Text, tf);
        var parts = new List<string> { f.Type.ToUpperInvariant(), Lang.T("models.contextK", f.MaxContext / 1024) };
        if (f.Vision) parts.Add(Lang.T("models.image"));
        if (f.Video) parts.Add(Lang.T("basalt.video"));
        if (f.ExpertsInRam) parts.Add(Lang.T("basalt.expertsInRam"));
        if (f.Repo == null) parts.Add(Lang.T("basalt.noPack"));
        TextRenderer.DrawText(g, string.Join("   ·   ", parts.Where(x => x.Length > 0)), small, new Rectangle(r.X + S(10), r.Y + S(23), r.Width - S(20), S(18)), ThemeColors.Dimmed, tf);
    }

    private async Task ShowBasaltFamilyAsync(BasaltFamily f)
    {
        if (download != null) return;
        hfTitle.Text = f.Name;
        hfChips.Controls.Clear();
        hfChips.Controls.Add(Chip("Blackwell", ThemeColors.Blue));
        if (f.Vision) hfChips.Controls.Add(Chip(Lang.T("models.image2"), ThemeColors.Green));
        if (f.Video) hfChips.Controls.Add(Chip(Lang.T("basalt.video"), ThemeColors.Green, Lang.T("basalt.videoCatalogTip")));
        if (f.ExpertsInRam) hfChips.Controls.Add(Chip(Lang.T("basalt.expertsInRam"), ThemeColors.Text));
        hfInfo.Text = Lang.T("basalt.familyInfo", f.MaxContext / 1024);
        if (f.Pack != null)
        {
            hfLink.Text = "Hugging Face: " + f.Pack.Replace("https://huggingface.co/", "");
            hfLink.Tag = f.Pack;
            hfLink.Visible = true;
        }
        else hfLink.Visible = false;
        hfVariants.Items.Clear();
        CheckHfButton();
        if (f.Repo == null) { HfReport(Lang.T("basalt.noPackText"), ThemeColors.Yellow); return; }
        basaltPacksCts?.Cancel();
        basaltPacksCts = new CancellationTokenSource();
        CancellationToken ct = basaltPacksCts.Token;
        HfReport(Lang.T("basalt.readingFiles", f.Repo), ThemeColors.Yellow);
        try
        {
            List<BasaltPack> packs = await Basalt.PacksAsync(f, ct);
            if (IsDisposed || ct.IsCancellationRequested || !ReferenceEquals(hfResults.SelectedItem, f)) return;
            hfVariants.BeginUpdate();
            foreach (BasaltPack p in packs) hfVariants.Items.Add(p);
            hfVariants.EndUpdate();
            HfReport(packs.Count == 0 ? Lang.T("basalt.noFiles") : Lang.T("basalt.filesFound", packs.Count), packs.Count == 0 ? ThemeColors.Red : ThemeColors.Dimmed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!IsDisposed) HfReport(ex.Message, ThemeColors.Red); }
        CheckHfButton();
    }

    private void DrawBasaltVariant(DrawItemEventArgs e, BasaltPack v)
    {
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Skin.FillItem(g, r, this, selected, ThemeColors.Surface);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
        r.Width = Math.Min(r.Width, hfVariants.ClientSize.Width - r.X);
        bool have = File.Exists(Basalt.Full(v.Target));
        TextRenderer.DrawText(g, v.FileName + (have ? Lang.T("models.loadedCheck") : ""), Font, new Rectangle(r.X + S(10), r.Y, r.Width - S(380), r.Height),
                              have ? ThemeColors.Green : ThemeColors.Text, tf);
        TextRenderer.DrawText(g, "↓ " + Gb(v.Size), Font, new Rectangle(r.Right - S(370), r.Y, S(90), r.Height), ThemeColors.Dimmed, tf | TextFormatFlags.Right);
        (Fitness fit, string mark, _) = Basalt.Fit(v.Size, v.Family.ExpertsInRam, gpu);
        TextRenderer.DrawText(g, mark, Font, new Rectangle(r.Right - S(270), r.Y, S(260), r.Height), PlacementSwitch.ColorOf(fit), tf | TextFormatFlags.Right);
    }

    private void BasaltVariantChanged()
    {
        if (download != null || hfVariants.SelectedItem is not BasaltPack v) return;
        (Fitness fit, _, string text) = Basalt.Fit(v.Size, v.Family.ExpertsInRam, gpu);
        HfReport($"{v.FileName} · {Lang.T("models.download2")}{Gb(v.Size)} · {text}", fit == Fitness.Bad ? ThemeColors.Red : ThemeColors.Dimmed);
    }

    /// <summary>Gewählte .basalt-Datei laden (falls nötig) und als Modell eintragen.</summary>
    private async Task BasaltDownloadAsync()
    {
        if (hfVariants.SelectedItem is not BasaltPack v) return;
        if (!Basalt.Present()) { HfReport(Lang.T("basalt.notInstalled"), ThemeColors.Red); return; }
        if (Basalt.Used().Contains(v.Target)
            && MessageBox.Show(this, Lang.T("basalt.alreadyAdded", v.FileName), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        download = new CancellationTokenSource();
        hfLoad.Enabled = false;
        hfCancel.Text = Lang.T("models.cancelDownload");
        hfProgress.Visible = true;
        hfProgress.Maximum = 1000;
        hfProgress.Value = 0;
        var progress = new Progress<(string Text, double Share)>(x =>
        {
            if (IsDisposed) return;
            HfReport(x.Text, ThemeColors.Yellow);
            if (x.Share >= 0) hfProgress.Value = Math.Clamp((int)(x.Share * 1000), 0, 1000);
        });
        try
        {
            await Basalt.LoadAsync(v, progress, download.Token);
            string id = Basalt.AddEntry(v.Target, v.Family.Name, 1800, false, null);
            download.Dispose();
            download = null;
            HfReport(Lang.T("models.added"), ThemeColors.Yellow);
            hfProgress.Visible = false;
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            Status(Lang.T("basalt.addedStatus", id) + (restarted ? Lang.T("models.adjustTheSettingsHere") : RestartDeferred),
                   restarted ? ThemeColors.Green : ThemeColors.Yellow);
        }
        catch (OperationCanceledException) { HfReport(Lang.T("basalt.cancelled"), ThemeColors.Red); }
        catch (Exception ex) { HfReport(ex.Message, ThemeColors.Red); }
        finally
        {
            download?.Dispose();
            download = null;
            hfCancel.Text = Lang.T("models.cancel");
            if (!IsDisposed) { hfProgress.Visible = false; CheckHfButton(); hfVariants.Invalidate(); }
        }
    }
}
