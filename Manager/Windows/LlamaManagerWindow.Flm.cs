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

    private bool hfFlm;
    private Label hfHeading = null!, hfVariantsTitle = null!;
    private ComboBox fContext = null!;
    private Label fContextHint = null!;
    /// <summary>Kontext im Formular; null = Standard des Modells.</summary>
    private int? flmContext;
    private readonly List<Control> flmRows = new();

    /// <summary>Tray „NPU-Modelle …“ bei offenem Fenster: zum Reiter FastFlowLM wechseln.</summary>
    public Task ShowNpuAsync() => tabs.Any(t => t.Tag is Engine.Flm) ? SwitchEngineAsync(Engine.Flm) : Task.CompletedTask;

    private bool IsFlmCurrent => current is FlmTagItem || current is ModelItem { IsFlm: true };

    // ================================================================== Formular

    /// <summary>Zusätzliche Zeile im Strata-Formular: Kontext (--ctx-len). Nur bei FastFlowLM sichtbar.</summary>
    private void BuildFlmRows(Panel f, ToolTip tips)
    {
        const string ctxTip = "Wie viel Text das Modell auf einmal sieht (flm serve --ctx-len). Standard = Vorgabe des Modells. " +
                              "Mehr Kontext braucht mehr Arbeitsspeicher.";
        flmRows.Add(Caption(f, "Kontext", 14, 14 + GRowH, ctxTip));
        var items = new List<string> { "Standard" };
        items.AddRange(FlmContextSteps.Select(k => k + "k"));
        fContext = At(f, Dropdown(0, items.ToArray()), GField, 14 + GRowH);
        FitWidth(fContext, 140);
        tips.SetToolTip(fContext, ctxTip);
        flmRows.Add(fContext);
        fContextHint = Hint(f, "", GCol2Label, 14 + GRowH, GInner + 14 - GCol2Label);
        flmRows.Add(fContextHint);
        foreach (Control c in flmRows) c.Visible = false;
        fContext.SelectedIndexChanged += (_, _) =>
        {
            if (filling || sEdited == null) return;
            flmContext = fContext.SelectedIndex <= 0 ? null : FlmContextSteps[fContext.SelectedIndex - 1] * 1024;
            StrataFormChanged();
            ShowTests();
        };
    }

    /// <summary>Vor jeder Anzeige: FastFlowLM-Zeilen aus, Strata-Angaben an ihren Platz.</summary>
    private void ResetFlmRows()
    {
        foreach (Control c in flmRows) c.Visible = false;
        infoSection.Top = S(62);
        infoTable.Top = S(92);
        infoSection.Text = "Strata-Preset";
        vramText.Height = S(60);
        flmContext = null;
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
            subtitle.Text = $"{m.Model.Id}  ·  FastFlowLM  ·  {tag}" + (m.Group != null ? $"  ·  Gruppe {m.Group}" : "");
            ShowRunning(m);
            infoId.Text = m.Model.Id;
            save.Text = "Speichern";
            remove.Text = "Entfernen …";
            measure.Visible = true;
        }
        else
        {
            var t = (FlmTagItem)p;
            tag = t.Tag;
            info = t.Info;
            title.Text = tag;
            subtitle.Text = $"{tag}  ·  in FastFlowLM geladen, noch nicht in config.yaml";
            runningText.Text = "";
            infoId.Text = "(wird beim Eintragen vergeben: " + ConfigFile.FreeId(Flm.SuggestId(tag), ConfigFile.ModelIds(File.ReadAllLines(Paths.SwapConfig))) + ")";
            save.Text = "Eintragen";
            remove.Text = "Modell löschen …";
            measure.Visible = false;
            alias.Visible = false;
        }

        // Fähigkeiten aus dem Katalog
        capabilities.Controls.Add(Flm.IsGpu(tag)
            ? Chip("GPU", ThemeColors.Blue, "Läuft auf der Radeon-GPU (FastFlowLM, Backend oga-hipep) – neben einem NPU-Modell")
            : Chip("NPU", ThemeColors.Blue, "Läuft auf der NPU von AMD Ryzen AI (FastFlowLM) – die Grafikkarte bleibt frei"));
        capabilities.Controls.Add(Chip("Text", ThemeColors.Text));
        capabilities.Controls.Add(info?.Vision == true ? Chip("Bild ✓", ThemeColors.Green, "Laut Katalog von FastFlowLM ein Bild-Modell") : Chip("kein Bild", ThemeColors.Dimmed));
        if (info?.Tools == true) capabilities.Controls.Add(Chip("Werkzeuge", ThemeColors.Blue, "Unterstützt Tool-Aufrufe"));
        if (info?.Think == true) capabilities.Controls.Add(Chip("Denken", ThemeColors.Blue, "Kennt einen Denk-/Reasoning-Modus"));
        if (info?.Parameters is string ps) capabilities.Controls.Add(Chip(ps + " Parameter", ThemeColors.Text));
        if (info?.Quant is string q) capabilities.Controls.Add(Chip(q, ThemeColors.Text, "Quantisierung"));
        if (info?.Context > 0) capabilities.Controls.Add(Chip($"{info.Context / 1024}k Kontext", ThemeColors.Dimmed, "Standard-Kontext des Modells"));
        if (info?.Url is string url)
        {
            sourceLink.Text = "Hugging Face: " + url.Replace("https://huggingface.co/", "");
            sourceLink.Tag = url;
            sourceLink.Visible = true;
        }
        bool missing = p is ModelItem { FileMissing: true };
        Warn(missing
            ? $"Das Modell {tag} ist in FastFlowLM nicht geladen – „+ Modell laden …“ lädt es (oder Eintrag entfernen)."
            : (Flm.IsGpu(tag)
                ? "Läuft auf der GPU (Radeon, hip-ep) – teilt sie sich mit llama.cpp und ComfyUI, neben einem NPU-Modell. "
                : "Läuft auf der NPU – neben einem Modell auf der Grafikkarte. ")
              + "Entfernen löscht auch das Modell in FastFlowLM (wenn kein Alias es nutzt).",
            missing ? ThemeColors.Red : ThemeColors.Dimmed);

        // Formular: Name, Bild, Entladen nach (wie Strata), dazu Kontext
        activeForm = infoArea;
        ShowIdentity(2);
        sName.ReadOnly = false;
        otherText.Visible = false;
        foreach (Control c in strataRows) c.Visible = true;
        foreach (Control c in flmRows) c.Visible = true;
        infoSection.Top = S(62 + GRowH);
        infoTable.Top = S(92 + GRowH);
        sEdited = block != null
            ? new StrataEdit { Name = ModelBlock.ReadName(block), Ttl = ModelBlock.ReadTtl(block), Vision = ModelBlock.ReadVision(block), Params = ModelBlock.ReadParams(block) }
            : new StrataEdit { Name = ModelBlock.WithPrefix(Flm.PrefixKind(tag), tag), Ttl = 900, Vision = info?.Vision == true };
        sName.Text = ModelBlock.WithoutPrefix(sEdited.Name);
        sTtl.Value = Math.Clamp(sEdited.Ttl / 60, 0, 10000);
        sVision.SelectedIndex = sEdited.Vision ? 1 : 0;
        flmContext = block != null ? Flm.ReadContext(block) : null;
        int ci = flmContext is int k ? Array.IndexOf(FlmContextSteps, k / 1024) + 1 : 0;
        fContext.SelectedIndex = ci > 0 ? ci : 0;
        if (flmContext != null && ci <= 0) { fContext.SelectedIndex = 0; flmContext = null; }
        fContextHint.Text = info?.Context > 0 ? $"Standard: {info.Context / 1024}k" : "";
        FillParams(sEdited.Params, Flm.FolderOf(tag) != null || Flm.RepoOf(tag) != null);
        ShowFlmInfo(tag, info);

        save.Visible = discard.Visible = true;
        tune.Visible = false;
        changed = p is FlmTagItem;
        save.Enabled = changed;
        discard.Enabled = false;
        ApplyTab();
        ShowFlmEstimate();
        ShowTests();
        LayoutSourceLine();
    }

    private void ShowFlmInfo(string tag, FlmModel? f)
    {
        infoTable.Controls.Clear();
        infoTable.RowCount = 0;
        infoSection.Text = "FastFlowLM-Modell";
        infoSection.Visible = infoTable.Visible = true;
        InfoRow("Modell", tag);
        if (f == null)
        {
            InfoRow("Angaben", Flm.Catalog == null ? "werden gelesen … („Neu einlesen“)" : "nicht im Katalog von FastFlowLM");
            return;
        }
        if (f.Name != null) InfoRow("Repo", f.Name);
        InfoRow("Familie", f.Family);
        if (f.Parameters != null) InfoRow("Parameter", f.Parameters);
        if (f.Quant != null) InfoRow("Quantisierung", f.Quant);
        if (f.Context > 0) InfoRow("Kontext (Standard)", $"{f.Context:N0} ({f.Context / 1024}k)");
        if (f.Bytes > 0) InfoRow("Download", Gb(f.Bytes));
        if (f.Footprint > 0) InfoRow("Arbeitsspeicher", $"≈ {f.Footprint:0.0} GB");
        if (f.Labels.Count > 0) InfoRow("Fähigkeiten", string.Join(", ", f.Labels.Select(LabelText)));
        if (f.Base != null) InfoRow("braucht", f.Base);
        InfoRow("Geladen", f.Installed ? "ja (" + Flm.ModelFolder + ")" : "nein");
    }

    private static string LabelText(string l) => l.ToLowerInvariant() switch
    {
        "vision" => "Bild",
        "reasoning" => "Denken",
        "tool-calling" => "Werkzeuge",
        "translation" => "Übersetzen",
        "single-turn" => "nur eine Frage je Chat",
        "audio" or "asr" => "Sprache",
        "embedding" or "embeddings" => "Embeddings",
        "speculative" or "mtp" => "schneller (spekulativ)",
        _ => l,
    };

    /// <summary>
    /// Passt das Modell in diesen PC? Die NPU nutzt den Arbeitsspeicher: Bedarf laut FastFlowLM gegen den jetzt freien bzw.
    /// den gesamten RAM (4 GB bleiben für das System). Ergebnis: kurzer Text, Farbe, Erklärung.
    /// </summary>
    private static (string Short, Color Color, string Text) FlmFit(FlmModel v)
    {
        if (v.Footprint <= 0) return ("", ThemeColors.Dimmed, "Bedarf unbekannt");
        (double used, double total) = SystemInfo.Ram();
        double free = total - used, usable = total - 4;
        if (v.Footprint <= free - 2) return ("✓ passt", ThemeColors.Green, $"passt: braucht ≈ {v.Footprint:0.0} GB, frei sind {free:0.0} von {total:0} GB");
        if (v.Footprint <= free) return ("~ knapp", ThemeColors.Yellow, $"knapp: braucht ≈ {v.Footprint:0.0} GB, frei sind nur {free:0.0} GB – andere Programme schließen");
        if (v.Footprint <= usable) return ("~ RAM belegt", ThemeColors.Yellow, $"passt in den PC ({total:0} GB), aber jetzt sind nur {free:0.0} GB frei – andere Modelle entladen oder Programme schließen");
        return ("✗ zu groß", ThemeColors.Red, $"zu groß: braucht ≈ {v.Footprint:0.0} GB, der PC hat {total:0} GB");
    }

    /// <summary>Speicherbedarf: kein Balken (die NPU nutzt den Arbeitsspeicher), Angabe aus dem Katalog und gemessener RAM.</summary>
    private void ShowFlmEstimate()
    {
        bar.Visible = fit.Visible = false;
        vramText.Top = S(44);
        vramText.Height = S(200);
        FlmModel? f = current switch { ModelItem m => m.F, FlmTagItem t => t.Info, _ => null };
        string text = Flm.IsGpu(CurrentFlmTag)
            ? "Läuft auf der GPU (Radeon über hip-ep); bei einer Grafik im Prozessor liegen die Gewichte im gemeinsamen Arbeitsspeicher."
            : "Läuft auf der NPU; die Gewichte liegen im Arbeitsspeicher, die Grafikkarte bleibt frei.";
        if (f?.Footprint > 0) text += $"\n\nBedarf laut FastFlowLM: ≈ {f.Footprint:0.0} GB Arbeitsspeicher.";
        if (MeasuredNow() is { Ram: long ram } && ram > 0) text += $"\nGemessen („Testen“): {ram / 1073741824.0:0.0} GB RAM.";
        (double used, double total) = SystemInfo.Ram();
        text += $"\n\nArbeitsspeicher jetzt: {used:0.0} von {total:0.0} GB belegt.";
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
        if (ModelBlock.WithoutPrefix(sEdited.Name).Length == 0) { Status("Bitte einen Namen angeben.", ThemeColors.Red); return; }
        if (!ParamsValid()) return;
        save.Enabled = false;
        try
        {
            string id;
            if (current is ModelItem mp)
            {
                id = mp.Model.Id;
                List<string> b = ConfigFile.Block(id) ?? throw new Exception($"Modell {id} steht nicht in config.yaml.");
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
            Status("Gespeichert – llama-swap startet neu …", ThemeColors.Yellow);
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            if (restarted) Status("Gespeichert. llama-swap ist neu gestartet – „Testen“ misst das Tempo auf der " + Flm.Device(CurrentFlmTag) + ".", ThemeColors.Green);
            else Status("Gespeichert." + RestartDeferred, ThemeColors.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); save.Enabled = true; }
    }

    private async Task RemoveFlmAsync()
    {
        if (current is FlmTagItem t)
        {
            if (MessageBox.Show(this, $"Das Modell {t.Tag}" + (t.Info?.Bytes > 0 ? $" ({Gb(t.Info.Bytes)})" : "") + " in FastFlowLM löschen (flm remove)?",
                                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            remove.Enabled = false;
            try
            {
                Status($"lösche {t.Tag} …", ThemeColors.Yellow);
                await Flm.RemoveModelAsync(t.Tag);
                current = null;
                changed = false;
                await LoadListAsync();
                Status($"{t.Tag} gelöscht.", ThemeColors.Green);
            }
            catch (Exception ex) { Status(ex.Message, ThemeColors.Red); }
            finally { remove.Enabled = true; }
            return;
        }
        if (current is not ModelItem mp) return;
        ConfigFile.Model m = mp.Model;
        List<string>? aliases = AskAliases(mp);
        if (aliases == null) return;
        var ids = new List<string> { m.Id };
        ids.AddRange(aliases);
        string? tag = mp.FlmTag;
        // Modell in FastFlowLM nur löschen, wenn es geladen ist und kein verbleibender Eintrag es nutzt.
        // Sonst trüge der Manager es beim nächsten Start wieder ein.
        bool deleteModel = tag != null && Flm.Installed?.Contains(tag, StringComparer.OrdinalIgnoreCase) == true
            && !ConfigFile.Models().Any(o => !ids.Contains(o.Id) && o.Kind == "FastFlowLM" && ConfigFile.Block(o.Id) is { } ob
                                             && string.Equals(Flm.TagOf(string.Join("\n", ob)), tag, StringComparison.OrdinalIgnoreCase));
        if (MessageBox.Show(this, $"„{mp.Name}“ ({m.Id}) wirklich entfernen?" +
                (deleteModel ? $"\n\nDas Modell {tag} wird auch in FastFlowLM gelöscht" + (mp.F?.Bytes > 0 ? $" ({Gb(mp.F.Bytes)} frei)" : "") +
                               " – sonst trüge der Manager es beim nächsten Start wieder ein." : ""),
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        remove.Enabled = false;
        try
        {
            foreach (string id in ids.Where(loaded.Contains)) await swap.UnloadAsync(id);
            ConfigFile.Remove(ids);
            foreach (string id in ids) ModelTests.Forget(id);
            current = null;
            changed = false;
            Status("Entfernt – llama-swap startet neu …", ThemeColors.Yellow);
            // Modell löschen: sofort neu starten (beendet auch „flm serve“)
            bool restarted = await RestartAsync(now: deleteModel);
            if (deleteModel)
            {
                Status($"lösche {tag} in FastFlowLM …", ThemeColors.Yellow);
                await Flm.RemoveModelAsync(tag!);
            }
            await LoadListAsync();
            Status($"„{m.Id}“ entfernt" + (aliases.Count > 0 ? $" (mit {aliases.Count} Alias(en))" : "") + (deleteModel ? $", Modell {tag} gelöscht." : ".") + (restarted ? "" : RestartDeferred),
                   restarted ? ThemeColors.Green : ThemeColors.Yellow);
        }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); await LoadListAsync(); }
        finally { remove.Enabled = true; }
    }

    private async Task ReloadFlmAsync()
    {
        leftB.Enabled = false;
        try
        {
            Flm.Forget();
            if (Flm.Present()) await Flm.ReadCatalogAsync();
            if (hfFlm && hf.Visible) FillFlmFamilies(hfSearch.Text.Trim());
            else await LoadListAsync();
        }
        catch (Exception ex) { Status("FastFlowLM: " + ex.Message, ThemeColors.Red); }
        finally { if (!IsDisposed) leftB.Enabled = true; }
    }

    // ================================================================== Seite „Modell laden“ (Katalog)

    /// <summary>Seite „Von Hugging Face“ als Katalog von FastFlowLM: oben die Familien, darunter die Größen.</summary>
    private void PrepareFlm()
    {
        if (!hfFlm)
        {
            hfFlm = true;
            hfExl = false;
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
        hfHeading.Text = "FastFlowLM-Modelle laden";
        hfDescription.Text = "Modelle aus dem Katalog von FastFlowLM: für die NPU (AMD Ryzen AI) und – Familien auf „-oga-hipep“, nur Windows – für die Radeon-GPU. " +
                             "Sie kommen von Hugging Face und liegen danach im Modellordner von FastFlowLM (" + Flm.ModelFolder + ").";
        hfSearch.PlaceholderText = "Filter, z. B. qwen, gemma, llama, Bild …";
        hfSort.Visible = false;
        hfSettingsLine.Visible = false;
        hfVariantsTitle.Text = "Größe";
        hfVariantsHint.Text = "größer = klüger, aber langsamer und mehr Arbeitsspeicher · ✓ = schon geladen";
        if (Flm.Catalog != null && hfResults.Items.Count == 0) FillFlmFamilies(hfSearch.Text.Trim());
        CheckHfButton();
    }

    private async Task LoadFlmCatalogAsync()
    {
        if (!Flm.Present()) { HfReport("FastFlowLM ist nicht installiert.", ThemeColors.Red); return; }
        HfReport("lese den Katalog von FastFlowLM …", ThemeColors.Yellow);
        try
        {
            await Flm.ReadCatalogAsync();
            if (!IsDisposed && hfFlm) FillFlmFamilies(hfSearch.Text.Trim());
        }
        catch (Exception ex) { HfReport("Katalog nicht lesbar: " + ex.Message, ThemeColors.Red); }
    }

    /// <summary>Familien des Katalogs, gefiltert nach Name, Tag oder Fähigkeit.</summary>
    private void FillFlmFamilies(string filter)
    {
        List<FlmModel> all = Flm.Catalog ?? new();
        bool Match(FlmModel m) => filter.Length == 0
            || m.Tag.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (m.Name?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
            || m.Labels.Any(l => l.Contains(filter, StringComparison.OrdinalIgnoreCase) || LabelText(l).Contains(filter, StringComparison.OrdinalIgnoreCase));
        string? keep = (hfResults.SelectedItem as FlmFamily)?.Name;
        var families = all.Where(Match).GroupBy(m => m.Family, StringComparer.OrdinalIgnoreCase)
                          .Select(g => new FlmFamily { Name = g.Key, Models = g.ToList() }).ToList();
        hfResults.BeginUpdate();
        hfResults.Items.Clear();
        foreach (FlmFamily f in families) hfResults.Items.Add(f);
        hfResults.EndUpdate();
        int index = families.FindIndex(f => f.Name == keep);
        if (index >= 0) hfResults.SelectedIndex = index;
        else
        {
            hfVariants.Items.Clear();
            hfChips.Controls.Clear();
            hfTitle.Text = hfInfo.Text = "";
            hfLink.Visible = false;
        }
        int loadedCount = all.Count(m => m.Installed);
        HfReport(all.Count == 0 ? "Der Katalog ist leer – „Neu einlesen“ oder FastFlowLM aktualisieren."
                 : families.Count == 0 ? "Nichts gefunden."
                 : $"{families.Count} Familien, {all.Count(Match)} Modelle · {loadedCount} geladen – eine Familie auswählen.",
                 families.Count == 0 ? ThemeColors.Red : ThemeColors.Dimmed);
        CheckHfButton();
    }

    private void DrawFlmFamily(DrawItemEventArgs e, FlmFamily f)
    {
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Skin.FillItem(g, r, this, selected, ThemeColors.Surface);
        using var bold = new Font(Font, FontStyle.Bold);
        using var small = new Font(Font.FontFamily, Font.Size * 0.88f);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        int have = f.Models.Count(m => m.Installed);
        TextRenderer.DrawText(g, f.Name, bold, new Rectangle(r.X + S(10), r.Y + S(4), r.Width - S(150), S(20)), ThemeColors.Text, tf);
        if (have > 0)
            TextRenderer.DrawText(g, $"✓ {have} geladen", small, new Rectangle(r.Right - S(140), r.Y + S(5), S(130), S(20)), ThemeColors.Green, tf | TextFormatFlags.Right);
        var parts = new List<string> { (f.Models.Count > 0 && f.Models[0].Gpu ? "GPU" : "NPU") + ":  " + string.Join(" · ", f.Models.Select(m => m.Size)) };
        var labels = f.Models.SelectMany(m => m.Labels).Distinct(StringComparer.OrdinalIgnoreCase).Select(LabelText).ToList();
        if (labels.Count > 0) parts.Add(string.Join(", ", labels));
        TextRenderer.DrawText(g, string.Join("   ·   ", parts), small, new Rectangle(r.X + S(10), r.Y + S(23), r.Width - S(20), S(18)), ThemeColors.Dimmed, tf);
    }

    private void ShowFlmFamily(FlmFamily f)
    {
        if (download != null) return;
        hfTitle.Text = f.Name;
        hfChips.Controls.Clear();
        hfChips.Controls.Add(Chip(f.Models.Count > 0 && f.Models[0].Gpu ? "GPU" : "NPU", ThemeColors.Blue));
        foreach (string l in f.Models.SelectMany(m => m.Labels).Distinct(StringComparer.OrdinalIgnoreCase))
            hfChips.Controls.Add(Chip(LabelText(l), ThemeColors.Text));
        hfInfo.Text = f.Models.Count > 0 && f.Models[0].Gpu
            ? $"{f.Models.Count} Größe(n). Läuft auf der GPU (Radeon über hip-ep), neben einem NPU-Modell ({SystemInfo.Ram().Total:0} GB Arbeitsspeicher im PC)."
            : $"{f.Models.Count} Größe(n). Läuft auf der NPU, die Gewichte liegen im Arbeitsspeicher ({SystemInfo.Ram().Total:0} GB im PC).";
        hfLink.Visible = false;
        hfVariants.BeginUpdate();
        hfVariants.Items.Clear();
        foreach (FlmModel m in f.Models) hfVariants.Items.Add(m);
        hfVariants.EndUpdate();
        CheckHfButton();
    }

    private void DrawFlmVariant(DrawItemEventArgs e, FlmModel v)
    {
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Skin.FillItem(g, r, this, selected, ThemeColors.Surface);
        var tf = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
        // nie breiter als der sichtbare Teil der Liste
        r.Width = Math.Min(r.Width, hfVariants.ClientSize.Width - r.X);
        string left = v.Tag + (v.Context > 0 ? $"  ·  {v.Context / 1024}k Kontext" : "") + (v.Installed ? "  ·  geladen ✓" : "");
        TextRenderer.DrawText(g, left, Font, new Rectangle(r.X + S(10), r.Y, r.Width - S(380), r.Height), v.Installed ? ThemeColors.Green : ThemeColors.Text, tf);
        if (v.Bytes > 0)
            TextRenderer.DrawText(g, "↓ " + Gb(v.Bytes), Font, new Rectangle(r.Right - S(370), r.Y, S(90), r.Height), ThemeColors.Dimmed, tf | TextFormatFlags.Right);
        if (v.Footprint > 0)
        {
            (string mark, Color c, _) = FlmFit(v);
            TextRenderer.DrawText(g, $"RAM ≈ {v.Footprint:0.0} GB  {mark}", Font, new Rectangle(r.Right - S(270), r.Y, S(260), r.Height), c, tf | TextFormatFlags.Right);
        }
    }

    private void FlmVariantChanged()
    {
        if (download != null || hfVariants.SelectedItem is not FlmModel v) return;
        if (v.Url != null)
        {
            hfLink.Text = "Hugging Face: " + v.Url.Replace("https://huggingface.co/", "");
            hfLink.Tag = v.Url;
            hfLink.Visible = true;
        }
        var parts = new List<string> { v.Tag };
        if (v.Parameters != null) parts.Add(v.Parameters + " Parameter");
        if (v.Bytes > 0) parts.Add("Download " + Gb(v.Bytes));
        if (v.Footprint > 0) parts.Add(FlmFit(v).Text);
        if (v.Base != null) parts.Add("braucht " + v.Base);
        HfReport(string.Join(" · ", parts) + (v.Installed ? " – schon geladen; „Herunterladen & eintragen“ trägt es nur ein." : ""), ThemeColors.Dimmed);
    }

    /// <summary>Gewähltes Modell mit „flm pull“ laden (falls nötig) und als Modell in config.yaml eintragen.</summary>
    private async Task FlmDownloadAsync()
    {
        if (hfVariants.SelectedItem is not FlmModel v) return;
        if (!Flm.Present()) { HfReport("FastFlowLM ist nicht installiert.", ThemeColors.Red); return; }
        bool entered = ConfigFile.Models().Any(o => o.Kind == "FastFlowLM" && ConfigFile.Block(o.Id) is { } ob
                                                    && string.Equals(Flm.TagOf(string.Join("\n", ob)), v.Tag, StringComparison.OrdinalIgnoreCase));
        if (entered && v.Installed
            && MessageBox.Show(this, $"{v.Tag} ist schon geladen und eingetragen. Trotzdem einen weiteren Eintrag anlegen (z. B. mit anderem Kontext)?",
                               Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        download = new CancellationTokenSource();
        hfLoad.Enabled = false;
        hfCancel.Text = "Download abbrechen";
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
            if (!v.Installed) await Flm.PullAsync(v.Tag, progress, download.Token);
            string id = entered && v.Installed || !entered
                ? Flm.AddEntry(v.Tag, v.Tag, 900, v.Vision, null)
                : ConfigFile.Models().First(o => o.Kind == "FastFlowLM" && ConfigFile.Block(o.Id) is { } ob
                                                 && string.Equals(Flm.TagOf(string.Join("\n", ob)), v.Tag, StringComparison.OrdinalIgnoreCase)).Id;
            download.Dispose();
            download = null;
            HfReport("Eingetragen.", ThemeColors.Yellow);
            hfProgress.Visible = false;
            bool restarted = await RestartAsync();
            await LoadListAsync(selectedId: id);
            Status($"„{id}“ ist eingetragen und läuft über llama-swap auf der {Flm.Device(v.Tag)}." + (restarted ? " Einstellungen hier anpassen, dann „Testen“." : RestartDeferred),
                   restarted ? ThemeColors.Green : ThemeColors.Yellow);
        }
        catch (OperationCanceledException) { HfReport("Abgebrochen. FastFlowLM setzt den Download beim nächsten Mal fort.", ThemeColors.Red); }
        catch (Exception ex) { HfReport(ex.Message, ThemeColors.Red); }
        finally
        {
            download?.Dispose();
            download = null;
            hfCancel.Text = "Abbrechen";
            if (!IsDisposed) { hfProgress.Visible = false; CheckHfButton(); hfVariants.Invalidate(); hfResults.Invalidate(); }
        }
    }
}
